using System;
using System.Collections.Generic;
using UnityEngine;

namespace CartesianArm.Bridge
{
    public class CameraStreamer : MonoBehaviour
    {
        [Header("Cameras")]
        public Camera wristCamera;
        public Camera overviewCamera;
        public Transform followTarget;

        [Header("Stream Resolution")]
        public int width = 640;
        public int height = 480;
        [Range(50, 95)] public int jpegQuality = 84;

        [Header("Orbit Overview State")]
        public float yaw = 45f;
        public float pitch = 42f;
        public float distance = 3.8f;
        public Vector3 target = new Vector3(0f, 0.25f, 0f);
        public bool followGripper = false;

        private RenderTexture _wristRT;
        private RenderTexture _overviewRT;
        private Texture2D _readbackTex;

        private void Awake()
        {
            _wristRT = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
            _overviewRT = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
            _readbackTex = new Texture2D(width, height, TextureFormat.RGB24, false);
        }

        private void OnDestroy()
        {
            if (_wristRT != null) _wristRT.Release();
            if (_overviewRT != null) _overviewRT.Release();
            if (_readbackTex != null) Destroy(_readbackTex);
        }

        private void LateUpdate()
        {
            UpdateOverviewTransform();
        }

        private void UpdateOverviewTransform()
        {
            if (overviewCamera == null) return;
            Vector3 pivot = (followGripper && followTarget != null) ? followTarget.position : target;
            float yawRad = yaw * Mathf.Deg2Rad;
            float pitchRad = pitch * Mathf.Deg2Rad;
            float horiz = distance * Mathf.Cos(pitchRad);

            Vector3 offset = new Vector3(
                -horiz * Mathf.Cos(yawRad),
                distance * Mathf.Sin(pitchRad),
                -horiz * Mathf.Sin(yawRad)
            );
            overviewCamera.transform.position = pivot + offset;
            overviewCamera.transform.LookAt(pivot, Vector3.up);
        }

        public byte[] CaptureWristJpeg()
        {
            return RenderCameraToJpeg(wristCamera, _wristRT);
        }

        public byte[] CaptureOverviewJpeg()
        {
            UpdateOverviewTransform();
            return RenderCameraToJpeg(overviewCamera, _overviewRT);
        }

        private byte[] RenderCameraToJpeg(Camera cam, RenderTexture rt)
        {
            if (cam == null) return Array.Empty<byte>();
            var prevTarget = cam.targetTexture;
            var prevActive = RenderTexture.active;

            cam.targetTexture = rt;
            cam.Render();
            RenderTexture.active = rt;
            _readbackTex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            _readbackTex.Apply();

            cam.targetTexture = prevTarget;
            RenderTexture.active = prevActive;
            return _readbackTex.EncodeToJPG(jpegQuality);
        }

        public Dictionary<string, object> SetOrbit(float? newYaw, float? newPitch, float? newDist, float[] newTarget, bool? follow, bool reset)
        {
            if (reset)
            {
                yaw = 45f;
                pitch = 42f;
                distance = 3.8f;
                target = new Vector3(0f, 0.25f, 0f);
                followGripper = false;
            }
            else
            {
                if (newYaw.HasValue) yaw = (newYaw.Value % 360f + 360f) % 360f;
                if (newPitch.HasValue) pitch = Mathf.Clamp(newPitch.Value, 10f, 85f);
                if (newDist.HasValue) distance = Mathf.Clamp(newDist.Value, 0.9f, 8.0f);
                if (newTarget != null && newTarget.Length >= 2)
                {
                    target.x = Mathf.Clamp(newTarget[0], -2.5f, 2.5f);
                    target.z = Mathf.Clamp(newTarget[1], -2.5f, 2.5f);
                    if (newTarget.Length >= 3) target.y = Mathf.Clamp(newTarget[2], 0f, 1.5f);
                }
                if (follow.HasValue) followGripper = follow.Value;
            }
            UpdateOverviewTransform();
            return GetOrbitParams();
        }

        public Dictionary<string, object> GetOrbitParams()
        {
            return new Dictionary<string, object>
            {
                { "yaw", Math.Round(yaw, 1) },
                { "pitch", Math.Round(pitch, 1) },
                { "distance", Math.Round(distance, 2) },
                { "target", new[] { Math.Round(target.x, 2), Math.Round(target.z, 2), Math.Round(target.y, 2) } },
                { "follow_robot", followGripper }
            };
        }
    }
}