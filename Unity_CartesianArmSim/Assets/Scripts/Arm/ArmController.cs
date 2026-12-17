using System;
using UnityEngine;

[Serializable]
public class ArmState
{
    public float x;
    public float y;
    public float z;
    public float yaw;
    public bool grip_open;
    public bool holding;
    public string held_name;
    public bool collided;
    public float depth_m;
}

public class ArmController : MonoBehaviour
{
    [Header("ArticulationBody Joints")]
    public ArticulationBody xCarriage;
    public ArticulationBody yBridge;
    public ArticulationBody zColumn;
    public ArticulationBody wristYaw;
    public ArticulationBody leftFinger;
    public ArticulationBody rightFinger;

    [Header("Gripper & Sensor")]
    public Transform gripperTip;
    public LayerMask grabbableLayer = 1 << 8;
    public LayerMask obstacleLayer = 1 << 9;
    public float gripRadius = 0.22f;
    public float maxDepthM = 3.0f;

    [Header("Workspace Limits (Metres / Degrees)")]
    public Vector2 xLimits = new Vector2(-1.5f, 1.5f);
    public Vector2 yLimits = new Vector2(-1.5f, 1.5f);
    public Vector2 zLimits = new Vector2(-0.95f, 0.15f); // Z drive relative to mounted rail
    public Vector2 yawLimits = new Vector2(-180f, 180f);
    public float fingerOpenTarget = 0.08f;
    public float fingerClosedTarget = 0.0f;

    [Header("Motion Settings")]
    public float targetX = 0f;
    public float targetY = 0f;
    public float targetZ = 0f;
    public float targetYaw = 0f;
    public bool gripOpen = true;
    public bool lastCollided = false;

    private FixedJoint _grabJoint;
    private Rigidbody _heldBody;
    private float _currentDepth = -1f;

    void Start()
    {
        ApplyTargets();
        UpdateDepthRay();
    }

    void FixedUpdate()
    {
        ApplyTargets();
        UpdateDepthRay();
    }

    private void ApplyTargets()
    {
        SetDriveTarget(xCarriage, Mathf.Clamp(targetX, xLimits.x, xLimits.y));
        SetDriveTarget(yBridge, Mathf.Clamp(targetY, yLimits.x, yLimits.y));
        SetDriveTarget(zColumn, Mathf.Clamp(targetZ, zLimits.x, zLimits.y));
        SetDriveTarget(wristYaw, Mathf.Clamp(targetYaw, yawLimits.x, yawLimits.y));

        float fTarget = gripOpen ? fingerOpenTarget : fingerClosedTarget;
        SetDriveTarget(leftFinger, fTarget);
        SetDriveTarget(rightFinger, -fTarget);
    }

    private void SetDriveTarget(ArticulationBody body, float target)
    {
        if (body == null) return;
        ArticulationDrive drive = body.xDrive;
        drive.target = target;
        body.xDrive = drive;
    }

    private void UpdateDepthRay()
    {
        if (gripperTip == null)
        {
            _currentDepth = -1f;
            return;
        }
        Ray ray = new Ray(gripperTip.position, Vector3.down);
        if (Physics.Raycast(ray, out RaycastHit hit, maxDepthM, grabbableLayer | obstacleLayer | (1 << 0)))
        {
            _currentDepth = (float)Math.Round(hit.distance, 3);
        }
        else
        {
            _currentDepth = -1f;
        }
    }

    public ArmState MoveArmRelative(float dx, float dy, float dz, float dyaw)
    {
        lastCollided = false;

        Vector3 delta = new Vector3(dx, dz, dy);
        if (gripperTip != null && delta.magnitude > 0.02f)
        {
            if (Physics.SphereCast(gripperTip.position, 0.08f, delta.normalized, out RaycastHit hit, delta.magnitude, obstacleLayer))
            {
                lastCollided = true;
                float safeDist = Mathf.Max(0f, hit.distance - 0.06f);
                Vector3 safeDelta = delta.normalized * safeDist;
                targetX = Mathf.Clamp(targetX + safeDelta.x, xLimits.x, xLimits.y);
                targetY = Mathf.Clamp(targetY + safeDelta.z, yLimits.x, yLimits.y);
                targetZ = Mathf.Clamp(targetZ + safeDelta.y, zLimits.x, zLimits.y);
                ApplyTargets();
                UpdateDepthRay();
                return GetState();
            }
        }

        targetX = Mathf.Clamp(targetX + dx, xLimits.x, xLimits.y);
        targetY = Mathf.Clamp(targetY + dy, yLimits.x, yLimits.y);
        targetZ = Mathf.Clamp(targetZ + dz, zLimits.x, zLimits.y);
        targetYaw = Mathf.Clamp(targetYaw + dyaw, yawLimits.x, yawLimits.y);

        ApplyTargets();
        UpdateDepthRay();
        return GetState();
    }

    public bool TryGrip(out string heldName)
    {
        heldName = _heldBody != null ? _heldBody.gameObject.name : "";
        if (_heldBody != null) return true;

        gripOpen = false;
        ApplyTargets();

        if (gripperTip == null) return false;

        Collider[] hits = Physics.OverlapSphere(gripperTip.position, gripRadius, grabbableLayer);
        Rigidbody closest = null;
        float minDist = float.MaxValue;

        foreach (var col in hits)
        {
            if (col.attachedRigidbody == null) continue;
            float d = Vector3.Distance(gripperTip.position, col.ClosestPoint(gripperTip.position));
            if (d < minDist)
            {
                minDist = d;
                closest = col.attachedRigidbody;
            }
        }

        if (closest != null)
        {
            _heldBody = closest;
            _grabJoint = gripperTip.gameObject.AddComponent<FixedJoint>();
            _grabJoint.connectedBody = _heldBody;
            _grabJoint.breakForce = 5000f;
            _grabJoint.breakTorque = 5000f;
            heldName = _heldBody.gameObject.name;
            return true;
        }

        return false;
    }

    public bool Release(out bool inZone)
    {
        inZone = false;
        gripOpen = true;
        ApplyTargets();

        if (_heldBody == null) return false;

        GameObject releasedObj = _heldBody.gameObject;
        if (_grabJoint != null)
        {
            Destroy(_grabJoint);
            _grabJoint = null;
        }
        _heldBody = null;

        GameObject[] zones = GameObject.FindGameObjectsWithTag("DropZone");
        foreach (var z in zones)
        {
            Collider zCol = z.GetComponent<Collider>();
            if (zCol != null && zCol.bounds.Contains(releasedObj.transform.position))
            {
                inZone = true;
                break;
            }
        }

        return true;
    }

    public void ResetArm()
    {
        if (_grabJoint != null)
        {
            Destroy(_grabJoint);
            _grabJoint = null;
        }
        _heldBody = null;
        gripOpen = true;
        lastCollided = false;
        targetX = 0f;
        targetY = 0f;
        targetZ = 0f;
        targetYaw = 0f;
        ApplyTargets();
        UpdateDepthRay();
    }

    public ArmState GetState()
    {
        return new ArmState
        {
            x = (float)Math.Round(targetX, 3),
            y = (float)Math.Round(targetY, 3),
            z = (float)Math.Round(targetZ, 3),
            yaw = (float)Math.Round(targetYaw, 1),
            grip_open = gripOpen,
            holding = _heldBody != null,
            held_name = _heldBody != null ? _heldBody.gameObject.name : null,
            collided = lastCollided,
            depth_m = _currentDepth
        };
    }
}
