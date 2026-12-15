using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CartesianArm.Arm;
using UnityEngine;

namespace CartesianArm.Bridge
{
    public class UnitySimServer : MonoBehaviour
    {
        [Header("Server Settings")]
        public int port = 8000;
        public ArmController armController;
        public CameraStreamer cameraStreamer;
        [Tooltip("Optional: Assign Person 1's WorkspaceManager GameObject once merged")]
        public GameObject workspaceManagerObj;

        private HttpListener _listener;
        private Thread _listenerThread;
        private volatile bool _running;
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        private void Start()
        {
            Application.runInBackground = true;
            StartServer();
        }

        private void OnDestroy()
        {
            StopServer();
        }

        private void Update()
        {
            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try { action?.Invoke(); }
                catch (Exception ex) { Debug.LogError($"[UnitySimServer] MainThread error: {ex}"); }
            }
        }

        public void StartServer()
        {
            if (_running) return;
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _running = true;

            _listenerThread = new Thread(ListenLoop) { IsBackground = true, Name = "UnitySimHttpListener" };
            _listenerThread.Start();
            Debug.Log($"[UnitySimServer] Listening on http://127.0.0.1:{port}/");
        }

        public void StopServer()
        {
            _running = false;
            try { _listener?.Stop(); _listener?.Close(); } catch { }
        }

        private void ListenLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
            {
                try
                {
                    var ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ => HandleContext(ctx));
                }
                catch (HttpListenerException) { break; }
                catch (Exception ex) { if (_running) Debug.LogWarning($"[UnitySimServer] Accept warning: {ex.Message}"); }
            }
        }

        private T RunOnMainThread<T>(Func<T> func, int timeoutMs = 5000)
        {
            var tcs = new TaskCompletionSource<T>();
            _mainThreadQueue.Enqueue(() =>
            {
                try { tcs.SetResult(func()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (!tcs.Task.Wait(timeoutMs))
                throw new TimeoutException("Unity main thread timed out.");
            return tcs.Task.Result;
        }

        private void HandleContext(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            res.Headers.Add("Access-Control-Allow-Origin", "*");
            res.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            res.Headers.Add("Access-Control-Allow-Headers", "Content-Type");
            res.Headers.Add("Cache-Control", "no-store, no-cache, must-revalidate");

            if (req.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            string path = req.Url.AbsolutePath.ToLowerInvariant();
            string body = "";
            if (req.HasEntityBody)
            {
                using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
                    body = reader.ReadToEnd();
            }

            try
            {
                if (path == "/look")
                {
                    byte[] jpg = RunOnMainThread(() => cameraStreamer.CaptureWristJpeg());
                    WriteBytes(res, jpg, "image/jpeg");
                }
                else if (path == "/overview")
                {
                    byte[] jpg = RunOnMainThread(() => cameraStreamer.CaptureOverviewJpeg());
                    WriteBytes(res, jpg, "image/jpeg");
                }
                else if (path == "/state")
                {
                    var st = RunOnMainThread(() => armController.GetState());
                    WriteJson(res, JsonUtility.ToJson(st));
                }
                else if (path == "/depth")
                {
                    float d = RunOnMainThread(() => armController.GetDownwardDepth());
                    WriteJson(res, $"{{\"depth\":{d.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
                }
                else if (path == "/move_arm")
                {
                    var cmd = string.IsNullOrWhiteSpace(body) ? new MoveArmCmd() : JsonUtility.FromJson<MoveArmCmd>(body);
                    bool isDelta = body.Contains("\"dx\"") || body.Contains("\"dy\"") || body.Contains("\"dz\"") || body.Contains("\"dyaw\"");
                    var outObj = RunOnMainThread(() =>
                    {
                        if (isDelta)
                        {
                            var cur = armController.GetState();
                            return armController.MoveArm(
                                cur.x + cmd.dx,
                                cur.y + cmd.dy,
                                cur.z + cmd.dz,
                                cur.yaw + cmd.dyaw
                            );
                        }
                        return armController.MoveArm(
                            body.Contains("\"x\"") ? cmd.x : (float?)null,
                            body.Contains("\"y\"") ? cmd.y : (float?)null,
                            body.Contains("\"z\"") ? cmd.z : (float?)null,
                            body.Contains("\"yaw\"") ? cmd.yaw : (float?)null
                        );
                    });
                    WriteJson(res, MiniJson.Serialize(outObj));
                }
                else if (path == "/grip")
                {
                    var outObj = RunOnMainThread(() => armController.GripObject());
                    WriteJson(res, MiniJson.Serialize(outObj));
                }
                else if (path == "/release")
                {
                    var outObj = RunOnMainThread(() => armController.ReleaseObject());
                    WriteJson(res, MiniJson.Serialize(outObj));
                }
                else if (path == "/reset")
                {
                    var outObj = RunOnMainThread(() =>
                    {
                        armController.ResetArm();
                        if (workspaceManagerObj != null)
                            workspaceManagerObj.SendMessage("ResetWorkspace", SendMessageOptions.DontRequireReceiver);
                        return new Dictionary<string, object> { { "ok", true }, { "state", armController.GetState() } };
                    });
                    WriteJson(res, MiniJson.Serialize(outObj));
                }
                else if (path == "/jumble")
                {
                    RunOnMainThread(() =>
                    {
                        if (workspaceManagerObj != null)
                            workspaceManagerObj.SendMessage("JumbleWorkspace", SendMessageOptions.DontRequireReceiver);
                        return true;
                    });
                    WriteJson(res, "{\"ok\":true,\"mode\":\"jumble\"}");
                }
                else if (path == "/spawn_random")
                {
                    RunOnMainThread(() =>
                    {
                        if (workspaceManagerObj != null)
                            workspaceManagerObj.SendMessage("SpawnRandomElements", SendMessageOptions.DontRequireReceiver);
                        return true;
                    });
                    WriteJson(res, "{\"ok\":true,\"mode\":\"spawn_random\"}");
                }
                else if (path == "/camera/orbit")
                {
                    if (req.HttpMethod == "GET")
                    {
                        var p = RunOnMainThread(() => cameraStreamer.GetOrbitParams());
                        WriteJson(res, MiniJson.Serialize(p));
                    }
                    else
                    {
                        var orb = string.IsNullOrWhiteSpace(body) ? new OrbitCmd() : JsonUtility.FromJson<OrbitCmd>(body);
                        var p = RunOnMainThread(() => cameraStreamer.SetOrbit(
                            orb.has_yaw ? orb.yaw : (float?)null,
                            orb.has_pitch ? orb.pitch : (float?)null,
                            orb.has_distance ? orb.distance : (float?)null,
                            orb.target,
                            orb.has_follow ? orb.follow_robot : (bool?)null,
                            orb.reset
                        ));
                        WriteJson(res, MiniJson.Serialize(p));
                    }
                }
                else
                {
                    res.StatusCode = 404;
                    WriteJson(res, "{\"error\":\"not_found\"}");
                }
            }
            catch (Exception ex)
            {
                res.StatusCode = 500;
                WriteJson(res, MiniJson.Serialize(new Dictionary<string, object> { { "error", ex.Message } }));
            }
        }

        private static void WriteBytes(HttpListenerResponse res, byte[] data, string contentType)
        {
            res.ContentType = contentType;
            res.ContentLength64 = data.Length;
            res.OutputStream.Write(data, 0, data.Length);
            res.Close();
        }

        private static void WriteJson(HttpListenerResponse res, string json)
        {
            WriteBytes(res, Encoding.UTF8.GetBytes(json), "application/json");
        }

        [Serializable]
        private class MoveArmCmd
        {
            public float x; public bool has_x;
            public float y; public bool has_y;
            public float z; public bool has_z;
            public float yaw; public bool has_yaw;
            public float dx;
            public float dy;
            public float dz;
            public float dyaw;
        }

        [Serializable]
        private class OrbitCmd
        {
            public float yaw; public bool has_yaw;
            public float pitch; public bool has_pitch;
            public float distance; public bool has_distance;
            public float[] target;
            public bool follow_robot; public bool has_follow;
            public bool reset;
        }
    }

    internal static class MiniJson
    {
        public static string Serialize(object obj)
        {
            if (obj == null) return "null";
            if (obj is bool b) return b ? "true" : "false";
            if (obj is string s) return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            if (obj is int || obj is long || obj is float || obj is double)
                return Convert.ToString(obj, System.Globalization.CultureInfo.InvariantCulture);
            if (obj is ArmStateDto dto) return JsonUtility.ToJson(dto);
            if (obj is Array arr)
            {
                var items = new List<string>();
                foreach (var item in arr) items.Add(Serialize(item));
                return "[" + string.Join(",", items) + "]";
            }
            if (obj is IDictionary<string, object> dict)
            {
                var pairs = new List<string>();
                foreach (var kv in dict)
                    pairs.Add(Serialize(kv.Key) + ":" + Serialize(kv.Value));
                return "{" + string.Join(",", pairs) + "}";
            }
            return "\"" + obj + "\"";
        }
    }
}