#!/usr/bin/env python3
"""
agent_arm.py — Claude Vision agent for the 5-DOF Unity Cartesian Robotic Arm.
"""

import argparse
import base64
import io
import json
import math
import os
import sys
import time
from datetime import datetime

import requests
from PIL import Image, ImageChops, ImageDraw, ImageFont, ImageStat

ENGINE_URL = os.environ.get("ENGINE_URL", "http://127.0.0.1:8000").rstrip("/")
DEFAULT_MODEL = os.environ.get("ROBOT_MODEL", "claude-sonnet-5-5")
MAX_STEPS = 45
SOFT_STEPS = 16
MAX_RETRIES = 6
MAX_OUTPUT_TOKENS = 800
EFFORT = os.environ.get("ROBOT_EFFORT", "low")
HTTP_TIMEOUT_S = 30
STALE_FRAME_WAIT_S = 1.5

IMG_W, IMG_H = 640, 480

PRICES = {
    "claude-sonnet-5-5": (2.00, 10.00, 2.50, 0.10),
    "claude-haiku-5-5": (0.10, 0.50, 0.125, 0.01),
}

SYSTEM_PROMPT = """You control a 5-DOF Cartesian/Translational robotic arm above a 3.0m x 3.0m workspace table (X: -1.5 to +1.5m, Y: -1.5 to +1.5m, Z height: 0.15 to 1.20m) using its downward-angled wrist camera (640x480) and downward laser depth sensor.

HUD & STATE ON EVERY FRAME:
- Center crosshair (0, 0) marks the gripper's grasp point directly below the wrist.
- Grid ticks around the crosshair show planar offsets in metres (-0.4m to +0.4m in dx / dy).
- State fields: current (x, y, z, yaw), holding (bool), depth_m (laser distance from gripper to surface/object below), collided (bool).

FAST EXECUTION PROTOCOL:
1. SCAN: Call `look` first. If the target isn't visible, move the gantry across the workspace grid in large steps (`move_arm` to corners/quadrants at safe height `z = 0.85`). If you sweep all 4 workspace quadrants and the requested object does NOT exist anywhere on the table, call `object_not_found` immediately.
2. ALIGN & PLUNGE: Center the target under the crosshair in X and Y (`dx`, `dy`), align `dyaw` with the object's orientation if needed, then lower `dz` down until `depth_m <= 0.18` (grasp height) and call `grip`.
3. LIFT & CARRY: Once `holding: true`, lift `dz = +0.40` (to `z >= 0.65m`) BEFORE translating in X/Y so the carried object clears clutter and other blocks on the table.
4. DROP: Position over the target drop tray/zone, lower `dz` to ~`0.25m` above the tray, and call `release`. `in_zone: true` completes the run.
5. COLLISION RECOVERY: Neither the gripper nor a carried block can pass through obstacles. If `collided: true`, NEVER push horizontally into it—lift `dz = +0.35` first to clear the obstacle overhead, then translate in X/Y.

RULES:
- Exactly ONE tool call per reply. Keep `reason` under 15 words.
- Never repeat identical zero-progress moves."""

_REASON = {"type": "string", "description": "Brief action reason (<15 words)."}

TOOLS = [
    {
        "name": "look",
        "description": "Capture initial wrist camera frame, state, and laser depth reading.",
        "input_schema": {"type": "object", "properties": {"reason": _REASON},
                         "required": ["reason"], "additionalProperties": False},
    },
    {
        "name": "move_arm",
        "description": "Translate Cartesian gantry by relative offsets (dx, dy, dz in metres) and rotate wrist (dyaw in deg).",
        "input_schema": {
            "type": "object",
            "properties": {
                "reason": _REASON,
                "dx": {"type": "number", "description": "Relative X move in metres (-1.5 to 1.5)"},
                "dy": {"type": "number", "description": "Relative Y planar move in metres (-1.5 to 1.5)"},
                "dz": {"type": "number", "description": "Relative Z vertical lift/plunge in metres (-0.9 to 0.9)"},
                "dyaw": {"type": "number", "description": "Relative wrist yaw rotation in degrees (-180 to 180)"},
            },
            "required": ["reason", "dx", "dy", "dz", "dyaw"],
            "additionalProperties": False,
        },
    },
    {
        "name": "grip",
        "description": "Close gripper jaws and attach target object via FixedJoint. Returns ok true/false.",
        "input_schema": {"type": "object", "properties": {"reason": _REASON},
                         "required": ["reason"], "additionalProperties": False},
    },
    {
        "name": "release",
        "description": "Open gripper jaws and release held object. Returns ok and in_zone.",
        "input_schema": {"type": "object", "properties": {"reason": _REASON},
                         "required": ["reason"], "additionalProperties": False},
    },
    {
        "name": "finish",
        "description": "Complete a grip-only command once holding the target object.",
        "input_schema": {"type": "object", "properties": {"reason": _REASON},
                         "required": ["reason"], "additionalProperties": False},
    },
    {
        "name": "object_not_found",
        "description": "Stop immediately ONLY after scanning the workspace confirms the requested object does not exist.",
        "input_schema": {"type": "object", "properties": {"reason": _REASON},
                         "required": ["reason"], "additionalProperties": False},
    },
]

for _tool in TOOLS:
    _tool["strict"] = True

SYSTEM_BLOCKS = [{"type": "text", "text": SYSTEM_PROMPT, "cache_control": {"type": "ephemeral"}}]
TOOL_CHOICE = {"type": "auto", "disable_parallel_tool_use": True}
NUDGE = "Reply with one tool call now."


def _font():
    try:
        return ImageFont.load_default(size=13)
    except TypeError:
        return ImageFont.load_default()


_FONT = None


def draw_cartesian_hud(img, state):
    """Draws X/Y planar offset crosshair and live Z/depth telemetry onto the wrist camera frame."""
    global _FONT
    _FONT = _FONT or _font()
    img = img.convert("RGB")
    d = ImageDraw.Draw(img)
    ink, edge = (56, 189, 248), (0, 0, 0)
    cx, cy = IMG_W // 2, IMG_H // 2

    # Center crosshair + 0.2m / 0.4m planar guide rings
    d.line([(cx - 24, cy), (cx + 24, cy)], fill=edge, width=4)
    d.line([(cx, cy - 24), (cx, cy + 24)], fill=edge, width=4)
    d.line([(cx - 24, cy), (cx + 24, cy)], fill=ink, width=2)
    d.line([(cx, cy - 24), (cx, cy + 24)], fill=ink, width=2)

    for px, label in ((95, "0.2m"), (190, "0.4m")):
        d.rectangle([cx - px, cy - px, cx + px, cy + px], outline=(255, 235, 59), width=1)
        d.text((cx + px - 4, cy - px + 2), label, fill=(255, 235, 59), font=_FONT, anchor="rt",
               stroke_width=2, stroke_fill=edge)

    hud_txt = "X:%+.2f  Y:%+.2f  Z:%.2f  Yaw:%.0f°  Depth:%s  Hold:%s" % (
        float(state.get("x", 0.0)),
        float(state.get("y", 0.0)),
        float(state.get("z", 0.0)),
        float(state.get("yaw", 0.0)),
        str(state.get("depth_m", "N/A")),
        "YES" if state.get("holding") else "NO",
    )
    d.text((12, 12), hud_txt, fill=(74, 222, 128), font=_FONT, anchor="lt", stroke_width=2, stroke_fill=edge)
    return img


class UnityArmEngine:
    def __init__(self, base_url=ENGINE_URL):
        self.base = base_url
        self.http = requests.Session()

    def _get(self, path):
        r = self.http.get(self.base + path, timeout=HTTP_TIMEOUT_S)
        r.raise_for_status()
        return r

    def _post(self, path, body=None):
        r = self.http.post(self.base + path, json=body if body is not None else {}, timeout=HTTP_TIMEOUT_S)
        r.raise_for_status()
        return r.json()

    def state(self):
        try:
            return self._get("/state").json()
        except Exception:
            return {}

    def look_jpeg(self):
        return self._get("/look").content

    def move_arm(self, dx, dy, dz, dyaw):
        return self._post("/move_arm", {"dx": dx, "dy": dy, "dz": dz, "dyaw": dyaw})

    def grip(self):
        return self._post("/grip")

    def release(self):
        return self._post("/release")

    def reset(self):
        return self._post("/reset")

    def jumble(self):
        return self._post("/jumble")

    def spawn_random(self, count=5):
        return self._post("/spawn_random", {"count": count})


API_KEY_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "api_key.txt")


def _clean_key(raw):
    key = "".join(raw.split())
    if key.upper().startswith("ANTHROPIC_API_KEY="):
        key = key.split("=", 1)[1]
    return key.strip(chr(34) + chr(39))


def load_api_key(override_key=None):
    if override_key and _clean_key(override_key):
        return _clean_key(override_key), "request parameter"
    if os.path.exists(API_KEY_FILE):
        with open(API_KEY_FILE, encoding="utf-8-sig") as fh:
            key = _clean_key(fh.read())
        if key:
            return key, API_KEY_FILE
    key = _clean_key(os.environ.get("ANTHROPIC_API_KEY", ""))
    if key:
        return key, "ANTHROPIC_API_KEY environment variable"
    raise RuntimeError("No Anthropic API key found. Add it to agent/api_key.txt.")


class ClaudeBrain:
    def __init__(self, model=DEFAULT_MODEL, api_key=None):
        import anthropic
        self.anthropic = anthropic
        key, source = load_api_key(api_key)
        print("API key from %s (%d chars)" % (source, len(key)))
        self.client = anthropic.Anthropic(api_key=key, max_retries=4)
        self.model = model
        self.effort = EFFORT or None

    def decide(self, messages):
        usage_total = {}
        ask = messages
        for attempt in range(4):
            try:
                extra = {"output_config": {"effort": self.effort}} if self.effort else None
                msg = self.client.messages.create(
                    model=self.model,
                    max_tokens=MAX_OUTPUT_TOKENS,
                    system=SYSTEM_BLOCKS,
                    tools=TOOLS,
                    tool_choice=TOOL_CHOICE,
                    messages=ask,
                    extra_body=extra,
                )
            except self.anthropic.BadRequestError as exc:
                if self.effort and ("effort" in str(exc) or "output_config" in str(exc)):
                    self.effort = None
                    continue
                raise RuntimeError("Claude request rejected (400): %s" % exc)
            except self.anthropic.APIError as exc:
                print("[claude] API error (%s), retrying..." % exc)
                time.sleep(2 * (attempt + 1))
                continue

            u = msg.usage
            for k, attr in (("input", "input_tokens"), ("output", "output_tokens"),
                            ("cache_write", "cache_creation_input_tokens"), ("cache_read", "cache_read_input_tokens")):
                usage_total[k] = usage_total.get(k, 0) + int(getattr(u, attr, 0) or 0)

            replay, call = [], None
            for block in msg.content:
                if block.type == "text" and block.text.strip():
                    replay.append({"type": "text", "text": block.text})
                elif block.type == "tool_use" and call is None:
                    call = {"type": "tool_use", "id": block.id, "name": block.name, "input": dict(block.input)}
                    replay.append(call)
            if call is not None:
                return call, usage_total, replay

            ask = [dict(m) for m in messages]
            ask[-1] = dict(ask[-1], content=list(ask[-1]["content"]) + [{"type": "text", "text": NUDGE}])
        raise RuntimeError("Claude did not return a tool call")


def step_cost(model, usage):
    p_in, p_out, p_write, p_read = PRICES.get(model, PRICES[DEFAULT_MODEL])
    return (usage.get("input", 0) * p_in + usage.get("output", 0) * p_out
            + usage.get("cache_write", 0) * p_write + usage.get("cache_read", 0) * p_read) / 1e6


class CartesianArmAgent:
    def __init__(self, command, brain, engine, hud=True, log_root="logs"):
        self.command = command
        self.brain = brain
        self.engine = engine
        self.hud = hud
        self.run_dir = os.path.join(log_root, "arm_" + datetime.now().strftime("%Y%m%d_%H%M%S"))
        os.makedirs(self.run_dir, exist_ok=True)
        self.log_path = os.path.join(self.run_dir, "run_log.jsonl")

        self.history = []
        self.last_call = None
        self.last_turn = None
        self.last_result = None
        self.collisions = 0
        self.holding = False
        self.needs_z_lift = False
        self.visited_quadrants = set()
        self.total_cost = 0.0
        self._last_error = None
        self._summary_line = ""

    def build_messages(self):
        head = [{"type": "text", "text": "Command: %s" % self.command}]
        head += [{"type": "text", "text": line} for line in self.history]
        head[-1] = dict(head[-1], cache_control={"type": "ephemeral"})
        messages = [{"role": "user", "content": head}]
        if self.last_call is None:
            return messages
        messages.append({"role": "assistant", "content": self.last_turn or [self.last_call]})
        messages.append({"role": "user", "content": [{
            "type": "tool_result", "tool_use_id": self.last_call["id"], "content": self.last_result,
            "is_error": bool(self._last_error)}]})
        return messages

    def _capture(self, step, state):
        img = Image.open(io.BytesIO(self.engine.look_jpeg())).convert("RGB")
        if img.size != (IMG_W, IMG_H):
            img = img.resize((IMG_W, IMG_H))
        if self.hud:
            img = draw_cartesian_hud(img, state)
        frame_path = os.path.join(self.run_dir, "step_%03d.png" % step)
        img.save(frame_path)
        buf = io.BytesIO()
        img.save(buf, format="JPEG", quality=85)
        block = {"type": "image",
                 "source": {"type": "base64", "media_type": "image/jpeg",
                            "data": base64.b64encode(buf.getvalue()).decode("ascii")}}
        return block, frame_path

    def execute(self, step, name, args):
        result, frame_path, done, image = {}, None, None, None
        self._last_error = None

        try:
            if name == "look":
                state = self.engine.state()
                image, frame_path = self._capture(step, state)
                result = {"status": "frame captured"}

            elif name == "move_arm":
                dx = max(-1.5, min(1.5, float(args.get("dx", 0.0))))
                dy = max(-1.5, min(1.5, float(args.get("dy", 0.0))))
                dz = max(-0.9, min(0.9, float(args.get("dz", 0.0))))
                dyaw = max(-180.0, min(180.0, float(args.get("dyaw", 0.0))))

                if self.needs_z_lift and dz < 0.20 and (abs(dx) > 0.05 or abs(dy) > 0.05):
                    self._last_error = True
                    result = {
                        "error": "Z-LIFT REQUIRED: You collided with an obstacle. "
                                 "Lift vertically first (move_arm dx=0, dy=0, dz=0.35, dyaw=0) before translating in X/Y!"
                    }
                else:
                    if dz >= 0.20:
                        self.needs_z_lift = False
                    result = dict(self.engine.move_arm(dx, dy, dz, dyaw))
                    if result.get("collided"):
                        self.collisions += 1
                        self.needs_z_lift = True
                        result["note"] = (
                            "COLLIDED (%d/%d): Obstacle hit. Lift Z upward (dz=+0.35) to clear overhead."
                            % (self.collisions, MAX_RETRIES)
                        )
                    state = self.engine.state()
                    image, frame_path = self._capture(step, state)

            elif name == "grip":
                result = dict(self.engine.grip())
                if result.get("ok"):
                    self.holding = True
                    self.needs_z_lift = False
                state = self.engine.state()
                image, frame_path = self._capture(step, state)

            elif name == "release":
                result = dict(self.engine.release())
                if result.get("ok"):
                    self.holding = False
                if result.get("in_zone"):
                    done = "pass"
                state = self.engine.state()
                image, frame_path = self._capture(step, state)

            elif name == "finish":
                if self.holding:
                    result = {"status": "run complete"}
                    done = "pass"
                else:
                    self._last_error = True
                    result = {"error": "Not holding any object yet."}

            elif name == "object_not_found":
                result = {"status": "object not found in workspace"}
                done = "object_not_found"

            else:
                self._last_error = True
                result = {"error": "unknown tool %r" % name}

        except requests.RequestException as exc:
            self._last_error = True
            result = {"error": "Unity bridge request failed: %s" % exc}

        state = self.engine.state()
        if isinstance(state.get("holding"), bool):
            self.holding = state["holding"]

        # Track visited workspace quadrants during search for missing-object detection
        if not self.holding and "x" in state and "y" in state:
            qx = 1 if float(state["x"]) >= 0 else -1
            qy = 1 if float(state["y"]) >= 0 else -1
            self.visited_quadrants.add((qx, qy))
            if done is None and len(self.visited_quadrants) >= 4 and step >= 6:
                note = result.get("note", "")
                result["note"] = (note + " FULL WORKSPACE SCANNED (all 4 quadrants): "
                                  "Call object_not_found now if the requested item does not exist.").strip()

        if done is None and self.collisions > MAX_RETRIES:
            done = "fail_collision"

        payload = dict(result, **{
            "x": state.get("x"),
            "y": state.get("y"),
            "z": state.get("z"),
            "yaw": state.get("yaw"),
            "depth_m": state.get("depth_m"),
            "holding": self.holding,
            "steps_used": "%d/%d" % (step, MAX_STEPS),
        })

        content = [{"type": "text", "text": json.dumps(payload, separators=(",", ":"))}]
        if image is not None:
            content.append(image)
        return result, payload, content, frame_path, done

    def run(self):
        print("Command: %s | Engine: %s | model: %s" % (self.command, self.engine.base, self.brain.model))
        result_label = "fail_not_reached"
        step = 0
        for step in range(1, MAX_STEPS + 1):
            t0 = time.time()
            call, usage, turn = self.brain.decide(self.build_messages())
            think_s = time.time() - t0
            name, args = call["name"], dict(call["input"])
            reason = str(args.pop("reason", ""))[:300]

            result, payload, content, frame_path, done = self.execute(step, name, args)
            cost = step_cost(self.brain.model, usage) if usage else 0.0
            self.total_cost += cost

            print("%2d %-14s %-34s %-36s | %s" % (
                step, name, json.dumps(args)[:34], json.dumps(result)[:36], reason[:65]
            ))
            with open(self.log_path, "a", encoding="utf-8") as fh:
                fh.write(json.dumps({"step": step, "tool": name, "args": args, "result": result,
                                     "reason": reason, "claude_s": round(think_s, 2), "cost_usd": round(cost, 5)}) + "\n")

            if self.last_call is not None:
                self.history.append(self._summary_line)
            self._summary_line = "Step %d: %s(%s) -> %s | %s" % (
                step, name, ", ".join("%s=%s" % kv for kv in args.items()),
                json.dumps(payload, separators=(",", ":")), reason)
            self.last_call, self.last_turn, self.last_result = call, turn, content

            if done:
                result_label = done
                break

        print("Done: %s in %d steps, %d collisions, cost $%.4f." % (
            result_label, step, self.collisions, self.total_cost
        ))


def main():
    ap = argparse.ArgumentParser(description="Claude Vision agent for Unity Cartesian Arm")
    ap.add_argument("--model", default=DEFAULT_MODEL)
    ap.add_argument("--engine", default=ENGINE_URL)
    ap.add_argument("--no-hud", action="store_true")
    a = ap.parse_args()

    engine = UnityArmEngine(a.engine)
    brain = ClaudeBrain(a.model)

    while True:
        try:
            cmd = input("Command ('reset' / 'jumble' / 'random' / 'exit'): ").strip()
        except (EOFError, KeyboardInterrupt):
            return 0
        if not cmd:
            continue
        if cmd.lower() in ("exit", "quit", "q"):
            return 0
        if cmd.lower() == "reset":
            print("Reset:", engine.reset())
            continue
        if cmd.lower() == "jumble":
            print("Jumbled:", engine.jumble())
            continue
        if cmd.lower() == "random":
            print("Spawned random:", engine.spawn_random(5))
            continue

        CartesianArmAgent(cmd, brain, engine, hud=not a.no_hud).run()


if __name__ == "__main__":
    sys.exit(main())