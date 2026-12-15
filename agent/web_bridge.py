#!/usr/bin/env python3
"""FastAPI web bridge for the Unity Cartesian Arm agent console (port 8001)."""

import json
import os
import sys
import threading
import time
from pathlib import Path

from fastapi import FastAPI, HTTPException
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import HTMLResponse, JSONResponse
from pydantic import BaseModel
import uvicorn

BASE_DIR = Path(__file__).resolve().parent
if str(BASE_DIR) not in sys.path:
    sys.path.insert(0, str(BASE_DIR))

from agent_arm import (  # noqa: E402
    CartesianArmAgent,
    ClaudeBrain,
    DEFAULT_MODEL,
    UnityArmEngine,
)

INDEX_PATH = BASE_DIR / "index.html"
LOG_ROOT = str(BASE_DIR / "logs")
WEB_PORT = int(os.environ.get("WEB_BRIDGE_PORT", "8001"))

MAX_LOGS = 500

app = FastAPI(title="Unity Cartesian Arm Web Bridge")
app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_credentials=False,
    allow_methods=["*"],
    allow_headers=["*"],
)

_engine = UnityArmEngine()
_brain = None
_brain_lock = threading.Lock()

_log_lock = threading.Lock()
_logs = []
_next_log_id = 1

_job_lock = threading.Lock()
_job = {
    "running": False,
    "command": None,
    "status": "idle",
    "started_at": None,
    "finished_at": None,
    "run_dir": None,
    "result": None,
    "error": None,
}


def _log(kind, text, **data):
    global _next_log_id
    entry = {
        "id": _next_log_id,
        "time": time.strftime("%H:%M:%S"),
        "kind": kind,
        "text": text,
    }
    if data:
        entry["data"] = data
    with _log_lock:
        _logs.append(entry)
        _next_log_id += 1
        if len(_logs) > MAX_LOGS:
            del _logs[: len(_logs) - MAX_LOGS]


def _get_brain():
    global _brain
    with _brain_lock:
        if _brain is None:
            _brain = ClaudeBrain(DEFAULT_MODEL)
        return _brain


class RunRequest(BaseModel):
    command: str


class LiveAgent(CartesianArmAgent):
    """CartesianArmAgent that reports each executed step to the live log."""

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.last_done = None
        self.last_step = 0

    def execute(self, step, name, args):
        self.last_step = step
        _log(
            "step",
            "Step %d: %s(%s)" % (
                step,
                name,
                ", ".join("%s=%s" % kv for kv in args.items()),
            ),
            step=step,
            tool=name,
            args=args,
        )
        result, payload, content, frame_path, done = super().execute(step, name, args)
        if done:
            self.last_done = done
        detail = json.dumps(result, separators=(",", ":"), default=str)
        _log(
            "result",
            "Step %d %s -> %s%s" % (
                step,
                name,
                detail[:400],
                " [DONE: %s]" % done if done else "",
            ),
        )
        return result, payload, content, frame_path, done


def _set_job(**fields):
    with _job_lock:
        _job.update(fields)


def _run_job(command):
    mode = command.strip().lower()
    _log("info", "Command received: %s" % command)

    try:
        if mode in ("reset", "reset workspace"):
            result = _engine.reset()
            _log("result", "Workspace reset: %s" % json.dumps(result, default=str))
            _set_job(status="completed", result="reset")

        elif mode == "jumble":
            result = _engine.jumble()
            _log("result", "Workspace jumbled: %s" % json.dumps(result, default=str))
            _set_job(status="completed", result="jumble")

        elif mode in ("random", "spawn_random"):
            result = _engine.spawn_random(5)
            _log("result", "Spawned random elements: %s" % json.dumps(result, default=str))
            _set_job(status="completed", result="random")

        else:
            brain = _get_brain()
            agent = LiveAgent(command, brain, _engine, hud=True, log_root=LOG_ROOT)
            _set_job(run_dir=agent.run_dir)
            _log("info", "Agent started (log dir: %s)" % agent.run_dir)
            agent.run()
            label = agent.last_done or "stopped"
            _log(
                "done",
                "Agent finished: %s | steps=%d | collisions=%d | cost=$%.4f" % (
                    label,
                    agent.last_step,
                    agent.collisions,
                    agent.total_cost,
                ),
            )
            _set_job(status="completed", result=label)

    except Exception as exc:
        message = "%s: %s" % (type(exc).__name__, exc)
        _log("error", "Job failed: %s" % message)
        _set_job(status="failed", error=message)

    finally:
        _set_job(running=False, finished_at=time.strftime("%Y-%m-%d %H:%M:%S"))


def _start_job(command):
    with _job_lock:
        if _job["running"]:
            return False
        _job.update({
            "running": True,
            "command": command,
            "status": "running",
            "started_at": time.strftime("%Y-%m-%d %H:%M:%S"),
            "finished_at": None,
            "run_dir": None,
            "result": None,
            "error": None,
        })

    thread = threading.Thread(
        target=_run_job, args=(command,), daemon=True, name="AgentJob"
    )
    thread.start()
    return True


@app.get("/", response_class=HTMLResponse)
def index():
    return HTMLResponse(INDEX_PATH.read_text(encoding="utf-8"))


@app.post("/run")
def run_command(req: RunRequest):
    command = req.command.strip()
    if not command:
        raise HTTPException(status_code=400, detail="command is required")
    if not _start_job(command):
        return JSONResponse(
            status_code=409,
            content={
                "ok": False,
                "error": "A command is already running.",
                "running": True,
            },
        )
    return {"ok": True, "command": command}


@app.get("/logs")
def get_logs():
    with _log_lock:
        logs = list(_logs)
    with _job_lock:
        job = dict(_job)
    return {"ok": True, "running": job["running"], "job": job, "logs": logs}


def main():
    uvicorn.run(app, host="127.0.0.1", port=WEB_PORT, log_level="info")


if __name__ == "__main__":
    main()
