using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

[Serializable] public class MoveArmReq { public float dx; public float dy; public float dz; public float dyaw; }
[Serializable] public class SpawnReq { public int count = 5; }
[Serializable] public class OrbitReq { public float yaw; public float pitch; public float distance; public bool follow_robot; public bool reset; }

public class UnitySimServer : MonoBehaviour
{
    public string urlPrefix = "http://127.0.0.1:8000/";
    public ArmController arm;
    public CameraStreamer cameras;

    private HttpListener _listener;
    private Thread _listenerThread;
    private bool _running;
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

    void Start()
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add(urlPrefix);
        _listener.Start();
        _running = true;

        _listenerThread = new Thread(ListenLoop) { IsBackground = true };
        _listenerThread.Start();
        Debug.Log($"[UnitySimServer] Listening at {urlPrefix}");
    }

    void Update()
    {
        while (_mainThreadQueue.TryDequeue(out Action action))
        {
            action?.Invoke();
        }
    }

    void OnDestroy()
    {
        _running = false;
        try { _listener?.Stop(); _listener?.Close(); } catch { }
    }

    private void ListenLoop()
    {
        while (_running)
        {
            try
            {
                var ctx = _listener.GetContext();
                HandleRequest(ctx);
            }
            catch
            {
                if (!_running) break;
            }
        }
    }

    private Task<T> RunOnMainThread<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>();
        _mainThreadQueue.Enqueue(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private async void HandleRequest(HttpListenerContext ctx)
    {
        string path = ctx.Request.Url.AbsolutePath.ToLowerInvariant();
        string method = ctx.Request.HttpMethod.ToUpperInvariant();
        string body = "";

        if (method == "POST")
        {
            using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
            body = reader.ReadToEnd();
        }

        ctx.Response.AddHeader("Access-Control-Allow-Origin", "*");
        ctx.Response.AddHeader("Cache-Control", "no-store");

        try
        {
            if (path == "/state" && method == "GET")
            {
                var state = await RunOnMainThread(() => arm.GetState());
                SendJson(ctx, JsonUtility.ToJson(state));
            }
            else if (path == "/look" && method == "GET")
            {
                byte[] jpg = await RunOnMainThread(() => cameras.CaptureWristJpeg());
                SendBytes(ctx, jpg, "image/jpeg");
            }
            else if (path == "/overview" && method == "GET")
            {
                byte[] jpg = await RunOnMainThread(() => cameras.CaptureOverviewJpeg());
                SendBytes(ctx, jpg, "image/jpeg");
            }
            else if (path == "/move_arm" && method == "POST")
            {
                var req = JsonUtility.FromJson<MoveArmReq>(body) ?? new MoveArmReq();
                var state = await RunOnMainThread(() => arm.MoveArmRelative(req.dx, req.dy, req.dz, req.dyaw));
                SendJson(ctx, JsonUtility.ToJson(state));
            }
            else if (path == "/grip" && method == "POST")
            {
                string held = "";
                bool ok = await RunOnMainThread(() => arm.TryGrip(out held));
                SendJson(ctx, $"{{\"ok\":{ok.ToString().ToLower()},\"held\":\"{held}\"}}");
            }
            else if (path == "/release" && method == "POST")
            {
                bool inZone = false;
                bool ok = await RunOnMainThread(() => arm.Release(out inZone));
                SendJson(ctx, $"{{\"ok\":{ok.ToString().ToLower()},\"in_zone\":{inZone.ToString().ToLower()}}}");
            }
            else if (path == "/reset" && method == "POST")
            {
                await RunOnMainThread(() => { arm.ResetArm(); return true; });
                SendJson(ctx, "{\"status\":\"reset\"}");
            }
            else if (path == "/camera/orbit" && method == "POST")
            {
                var req = JsonUtility.FromJson<OrbitReq>(body) ?? new OrbitReq();
                await RunOnMainThread(() =>
                {
                    cameras.SetOrbit(req.yaw, req.pitch, req.distance, req.follow_robot, req.reset);
                    return true;
                });
                SendJson(ctx, "{\"status\":\"ok\"}");
            }
            else if (path == "/jumble" && method == "POST")
            {
                SendJson(ctx, "{\"status\":\"jumble_stub_ok\"}");
            }
            else if (path == "/spawn_random" && method == "POST")
            {
                SendJson(ctx, "{\"status\":\"spawn_stub_ok\"}");
            }
            else
            {
                ctx.Response.StatusCode = 404;
                SendJson(ctx, "{\"error\":\"not_found\"}");
            }
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            SendJson(ctx, $"{{\"error\":\"{ex.Message.Replace("\"", "'")}\"}}");
        }
    }

    private void SendJson(HttpListenerContext ctx, string json)
    {
        SendBytes(ctx, Encoding.UTF8.GetBytes(json), "application/json");
    }

    private void SendBytes(HttpListenerContext ctx, byte[] data, string contentType)
    {
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = data.Length;
        ctx.Response.OutputStream.Write(data, 0, data.Length);
        ctx.Response.OutputStream.Close();
    }
}
