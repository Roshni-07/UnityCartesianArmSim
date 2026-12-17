using UnityEngine;

public class CameraStreamer : MonoBehaviour
{
    [Header("Cameras")]
    public Camera wristCamera;
    public Camera overviewCamera;
    public Transform followTarget;

    [Header("Stream Resolution")]
    public int width = 640;
    public int height = 480;
    [Range(50, 95)] public int jpegQuality = 82;

    [Header("Orbit Overview Settings")]
    public float yaw = 45f;
    public float pitch = 42f;
    public float distance = 4.2f;
    public Vector3 target = new Vector3(0f, 0.3f, 0f);
    public bool followGripper = false;

    private RenderTexture _wristRT;
    private RenderTexture _overviewRT;
    private Texture2D _readTex;

    void Awake()
    {
        _wristRT = new RenderTexture(width, height, 24);
        _overviewRT = new RenderTexture(width, height, 24);
        _readTex = new Texture2D(width, height, TextureFormat.RGB24, false);
        UpdateOverviewTransform();
    }

    void OnDestroy()
    {
        if (_wristRT != null) _wristRT.Release();
        if (_overviewRT != null) _overviewRT.Release();
        if (_readTex != null) Destroy(_readTex);
    }

    public void SetOrbit(float? newYaw, float? newPitch, float? newDist, bool? follow, bool reset)
    {
        if (reset)
        {
            yaw = 45f;
            pitch = 42f;
            distance = 4.2f;
            target = new Vector3(0f, 0.3f, 0f);
            followGripper = false;
        }
        else
        {
            if (newYaw.HasValue) yaw = Mathf.Repeat(newYaw.Value, 360f);
            if (newPitch.HasValue) pitch = Mathf.Clamp(newPitch.Value, 10f, 85f);
            if (newDist.HasValue) distance = Mathf.Clamp(newDist.Value, 1.2f, 9.5f);
            if (follow.HasValue) followGripper = follow.Value;
        }
        UpdateOverviewTransform();
    }

    public void UpdateOverviewTransform()
    {
        if (overviewCamera == null) return;
        Vector3 lookAt = (followGripper && followTarget != null) ? followTarget.position : target;
        Quaternion rot = Quaternion.Euler(pitch, yaw, 0f);
        overviewCamera.transform.position = lookAt - rot * Vector3.forward * distance;
        overviewCamera.transform.LookAt(lookAt);
    }

    public byte[] CaptureWristJpeg()
    {
        return CaptureCamera(wristCamera, _wristRT);
    }

    public byte[] CaptureOverviewJpeg()
    {
        UpdateOverviewTransform();
        return CaptureCamera(overviewCamera, _overviewRT);
    }

    private byte[] CaptureCamera(Camera cam, RenderTexture rt)
    {
        if (cam == null) return new byte[0];
        RenderTexture prevTarget = cam.targetTexture;
        RenderTexture prevActive = RenderTexture.active;

        cam.targetTexture = rt;
        cam.Render();
        RenderTexture.active = rt;

        _readTex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
        _readTex.Apply();

        cam.targetTexture = prevTarget;
        RenderTexture.active = prevActive;

        return _readTex.EncodeToJPG(jpegQuality);
    }
}
