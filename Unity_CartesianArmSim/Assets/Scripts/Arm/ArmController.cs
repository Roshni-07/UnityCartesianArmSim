using System;
using System.Collections.Generic;
using UnityEngine;

namespace CartesianArm.Arm
{
    [Serializable]
    public class ArmStateDto
    {
        public float x;
        public float y;
        public float z;
        public float yaw;
        public bool grip_open;
        public string holding;
        public bool collided;
        public float depth_m;
    }

    public class ArmController : MonoBehaviour
    {
        [Header("Articulation Joints (5-DOF)")]
        public ArticulationBody xCarriage;
        public ArticulationBody yBridge;
        public ArticulationBody zColumn;
        public ArticulationBody wristYaw;
        public ArticulationBody leftFinger;
        public ArticulationBody rightFinger;

        [Header("End-Effector & Sensors")]
        public Transform gripperTip;
        public LayerMask grabbableLayer;
        public LayerMask obstacleLayer;

        [Header("Workspace Limits (Day-1 Contract)")]
        public Vector2 xLimits = new Vector2(-1.5f, 1.5f);
        public Vector2 yLimits = new Vector2(-1.5f, 1.5f);
        public Vector2 zHeightLimits = new Vector2(0.15f, 1.20f);

        private float _targetX;
        private float _targetY;        // planar depth (world Z)
        private float _targetZ = 0.85f; // vertical height (world Y)
        private float _targetYaw;
        private bool _gripOpen = true;
        private bool _lastCollided;

        private Rigidbody _heldBody;
        private FixedJoint _gripJoint;

        private void Start()
        {
            ResetArm();
        }

        public void ResetArm()
        {
            ReleaseObject();
            _targetX = 0f;
            _targetY = 0f;
            _targetZ = 0.85f;
            _targetYaw = 0f;
            _gripOpen = true;
            _lastCollided = false;
            ApplyDriveTargets();
        }

        private void FixedUpdate()
        {
            ApplyDriveTargets();
        }

        private void ApplyDriveTargets()
        {
            SetPrismaticTarget(xCarriage, _targetX);
            SetPrismaticTarget(yBridge, _targetY);
            float zDrive = Mathf.Clamp(_targetZ - 1.05f, -0.95f, 0.15f);
            SetPrismaticTarget(zColumn, zDrive);
            SetRevoluteTarget(wristYaw, _targetYaw);

            float fingerPos = _gripOpen ? 0.07f : 0.005f;
            SetPrismaticTarget(leftFinger, fingerPos);
            SetPrismaticTarget(rightFinger, fingerPos);
        }

        private static void SetPrismaticTarget(ArticulationBody body, float target)
        {
            if (body == null) return;
            var drive = body.xDrive;
            drive.target = target;
            body.xDrive = drive;
        }

        private static void SetRevoluteTarget(ArticulationBody body, float targetDeg)
        {
            if (body == null) return;
            var drive = body.xDrive;
            drive.target = targetDeg;
            body.xDrive = drive;
        }

        public ArmStateDto GetState()
        {
            Vector3 tipPos = gripperTip != null ? gripperTip.position : new Vector3(_targetX, _targetZ, _targetY);
            return new ArmStateDto
            {
                x = (float)Math.Round(tipPos.x, 3),
                y = (float)Math.Round(tipPos.z, 3),
                z = (float)Math.Round(tipPos.y, 3),
                yaw = (float)Math.Round(_targetYaw, 1),
                grip_open = _gripOpen,
                holding = _heldBody != null ? _heldBody.gameObject.name : null,
                collided = _lastCollided,
                depth_m = GetDownwardDepth()
            };
        }

        public float GetDownwardDepth()
        {
            Vector3 origin = gripperTip != null ? gripperTip.position : new Vector3(_targetX, _targetZ, _targetY);
            int mask = ~(1 << LayerMask.NameToLayer("RobotArm"));
            if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 3.0f, mask))
            {
                return (float)Math.Round(hit.distance, 3);
            }
            return 3.0f;
        }

        public Dictionary<string, object> MoveArm(float? x, float? y, float? z, float? yaw)
        {
            _lastCollided = false;
            float nextX = Mathf.Clamp(x ?? _targetX, xLimits.x, xLimits.y);
            float nextY = Mathf.Clamp(y ?? _targetY, yLimits.x, yLimits.y);
            float nextZ = Mathf.Clamp(z ?? _targetZ, zHeightLimits.x, zHeightLimits.y);
            float nextYaw = Mathf.Clamp(yaw ?? _targetYaw, -180f, 180f);

            Vector3 start = new Vector3(_targetX, _targetZ, _targetY);
            Vector3 end = new Vector3(nextX, nextZ, nextY);
            Vector3 delta = end - start;
            float dist = delta.magnitude;

            if (dist > 0.01f)
            {
                float radius = _heldBody != null ? 0.16f : 0.10f;
                int mask = obstacleLayer | (_heldBody == null ? grabbableLayer : 0);
                if (Physics.SphereCast(start, radius, delta.normalized, out RaycastHit hit, dist, mask))
                {
                    float safeDist = Mathf.Max(0f, hit.distance - 0.05f);
                    Vector3 safePos = start + delta.normalized * safeDist;
                    nextX = safePos.x;
                    nextZ = safePos.y;
                    nextY = safePos.z;
                    _lastCollided = true;
                }
            }

            _targetX = nextX;
            _targetY = nextY;
            _targetZ = nextZ;
            _targetYaw = nextYaw;
            ApplyDriveTargets();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "collided", _lastCollided },
                { "state", GetState() }
            };
        }

        public Dictionary<string, object> GripObject()
        {
            _gripOpen = false;
            ApplyDriveTargets();

            if (_heldBody != null)
            {
                return new Dictionary<string, object> { { "ok", true }, { "holding", _heldBody.name } };
            }

            Vector3 origin = gripperTip != null ? gripperTip.position : new Vector3(_targetX, _targetZ, _targetY);
            Collider[] hits = Physics.OverlapSphere(origin, 0.18f, grabbableLayer);
            Rigidbody best = null;
            float bestDist = float.MaxValue;

            foreach (var col in hits)
            {
                if (col.attachedRigidbody == null) continue;
                float d = Vector3.Distance(origin, col.bounds.center);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = col.attachedRigidbody;
                }
            }

            if (best != null && wristYaw != null)
            {
                _heldBody = best;
                _gripJoint = best.gameObject.AddComponent<FixedJoint>();
                _gripJoint.connectedArticulationBody = wristYaw;
                _gripJoint.breakForce = Mathf.Infinity;
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "holding", _heldBody.gameObject.name }
                };
            }

            _gripOpen = true;
            ApplyDriveTargets();
            return new Dictionary<string, object> { { "ok", false }, { "holding", null } };
        }

        public Dictionary<string, object> ReleaseObject()
        {
            _gripOpen = true;
            ApplyDriveTargets();

            bool wasHolding = _heldBody != null;
            string releasedName = wasHolding ? _heldBody.gameObject.name : null;
            bool inDropZone = false;

            if (_gripJoint != null)
            {
                Destroy(_gripJoint);
                _gripJoint = null;
            }

            if (_heldBody != null)
            {
                if (Physics.Raycast(_heldBody.worldCenterOfMass, Vector3.down, out RaycastHit hit, 1.5f))
                {
                    if (hit.collider.CompareTag("DropZone"))
                    {
                        inDropZone = true;
                    }
                }
                _heldBody = null;
            }

            return new Dictionary<string, object>
            {
                { "ok", wasHolding },
                { "released", releasedName },
                { "in_zone", inDropZone }
            };
        }
    }
}
