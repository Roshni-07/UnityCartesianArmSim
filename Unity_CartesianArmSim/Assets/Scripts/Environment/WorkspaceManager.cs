using System.Collections.Generic;
using UnityEngine;

namespace CartesianArm.Environment
{
    public class WorkspaceManager : MonoBehaviour
    {
        [Header("Spawn Bounds")]
        public Vector2 xBounds = new Vector2(-1.1f, 1.1f);
        public Vector2 zBounds = new Vector2(-1.1f, 1.1f);
        public float floorY = 0f;

        [Header("Drop Zone Keep-Out")]
        public bool avoidDropZone = true;
        public Vector3 dropZoneCenter = new Vector3(-0.45f, 0.01f, -0.35f);
        public float dropZoneClearRadius = 0.25f;

        [Header("Counts")]
        public bool spawnOnStart = true;
        public int minGrabbables = 3;
        public int maxGrabbables = 5;
        public int minObstacles = 2;
        public int maxObstacles = 4;

        [Header("Prefabs (optional; primitives are used when empty)")]
        public GameObject[] grabbablePrefabs;
        public GameObject[] obstaclePrefabs;

        [Header("Layers")]
        public LayerMask grabbableLayer;
        public LayerMask obstacleLayer;

        [Header("Sizes (fallback primitives only)")]
        public Vector2 grabbableSizeRange = new Vector2(0.10f, 0.18f);
        public Vector2 obstacleSizeRange = new Vector2(0.15f, 0.30f);

        private readonly List<GameObject> _spawned = new List<GameObject>();
        private readonly List<Material> _spawnedMaterials = new List<Material>();
        private Transform _spawnRoot;

        public int SpawnedCount
        {
            get
            {
                PruneSpawned();
                return _spawned.Count;
            }
        }

        private void Start()
        {
            if (spawnOnStart && _spawned.Count == 0)
                SpawnRandomElements();
        }

        public void ResetWorkspace()
        {
            ClearSpawned();
            SpawnRandomElements();
        }

        public void SpawnRandomElements()
        {
            ClearSpawned();

            int grabbableCount = Random.Range(minGrabbables, maxGrabbables + 1);
            int obstacleCount = Random.Range(minObstacles, maxObstacles + 1);

            for (int i = 0; i < grabbableCount; i++)
                SpawnElement(true, i);

            for (int i = 0; i < obstacleCount; i++)
                SpawnElement(false, i);
        }

        public void JumbleWorkspace()
        {
            PruneSpawned();
            if (_spawned.Count == 0)
            {
                SpawnRandomElements();
                return;
            }

            foreach (var go in _spawned)
            {
                if (go == null) continue;

                Vector3 pos = PickSpawnPosition();
                pos.y = go.transform.position.y;
                go.transform.position = pos;
                go.transform.rotation = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);

                var rb = go.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private void ClearSpawned()
        {
            PruneSpawned();
            for (int i = _spawned.Count - 1; i >= 0; i--)
            {
                var go = _spawned[i];
                if (go == null) continue;
                if (Application.isPlaying) Destroy(go);
                else DestroyImmediate(go);
            }
            _spawned.Clear();

            for (int i = _spawnedMaterials.Count - 1; i >= 0; i--)
            {
                var mat = _spawnedMaterials[i];
                if (mat == null) continue;
                if (Application.isPlaying) Destroy(mat);
                else DestroyImmediate(mat);
            }
            _spawnedMaterials.Clear();
        }

        private void PruneSpawned()
        {
            for (int i = _spawned.Count - 1; i >= 0; i--)
            {
                if (_spawned[i] == null)
                    _spawned.RemoveAt(i);
            }
        }

        private void SpawnElement(bool grabbable, int index)
        {
            GameObject go = CreateElementObject(grabbable);
            if (go == null) return;

            go.name = (grabbable ? "Grabbable_" : "Obstacle_") + index;
            Transform root = GetSpawnRoot();
            if (go.transform.parent != root)
                go.transform.SetParent(root, true);

            EnsurePhysics(go, grabbable);
            ApplyLayer(go, grabbable ? grabbableLayer : obstacleLayer, grabbable ? "Grabbable" : "Obstacle");
            ApplyRandomMaterial(go);
            PlaceOnFloor(go, PickSpawnPosition());
            go.transform.rotation = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);

            _spawned.Add(go);
        }

        private GameObject CreateElementObject(bool grabbable)
        {
            GameObject[] prefabs = grabbable ? grabbablePrefabs : obstaclePrefabs;
            if (prefabs != null && prefabs.Length > 0)
            {
                GameObject prefab = prefabs[Random.Range(0, prefabs.Length)];
                if (prefab != null)
                    return Instantiate(prefab, GetSpawnRoot());
            }

            bool isCylinder = Random.value < 0.5f;
            GameObject primitive = GameObject.CreatePrimitive(isCylinder ? PrimitiveType.Cylinder : PrimitiveType.Cube);
            primitive.transform.SetParent(GetSpawnRoot(), false);

            Vector2 sizeRange = grabbable ? grabbableSizeRange : obstacleSizeRange;
            float s = Random.Range(sizeRange.x, sizeRange.y);
            primitive.transform.localScale = isCylinder
                ? new Vector3(s, s * 0.5f, s)
                : new Vector3(s, s, s);

            return primitive;
        }

        private void EnsurePhysics(GameObject go, bool grabbable)
        {
            if (go.GetComponentInChildren<Collider>() == null)
                go.AddComponent<BoxCollider>();

            if (grabbable)
            {
                var rb = go.GetComponent<Rigidbody>();
                if (rb == null)
                    rb = go.AddComponent<Rigidbody>();
                rb.isKinematic = false;
                rb.useGravity = true;
            }
        }

        private void ApplyLayer(GameObject go, LayerMask mask, string fallbackName)
        {
            int layer = ExtractLayerIndex(mask);
            if (layer < 0)
                layer = LayerMask.NameToLayer(fallbackName);
            if (layer < 0)
                return;

            foreach (var t in go.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = layer;
        }

        private static int ExtractLayerIndex(LayerMask mask)
        {
            for (int i = 0; i < 32; i++)
            {
                if ((mask.value & (1 << i)) != 0)
                    return i;
            }
            return -1;
        }

        private void ApplyRandomMaterial(GameObject go)
        {
            Material mat = CreateRandomMaterial();
            if (mat == null) return;

            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                r.material = mat;
            _spawnedMaterials.Add(mat);
        }

        private Material CreateRandomMaterial()
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            if (shader == null) return null;

            var mat = new Material(shader);
            Color color = Color.HSVToRGB(Random.value, Random.Range(0.55f, 0.95f), Random.Range(0.55f, 0.95f));
            if (mat.HasProperty("_BaseColor"))
                mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color"))
                mat.SetColor("_Color", color);
            return mat;
        }

        private void PlaceOnFloor(GameObject go, Vector3 xzPosition)
        {
            go.transform.position = new Vector3(xzPosition.x, floorY + 1f, xzPosition.z);

            Bounds bounds;
            if (TryGetBounds(go, out bounds))
                go.transform.position += Vector3.up * (floorY - bounds.min.y);
        }

        private static bool TryGetBounds(GameObject go, out Bounds bounds)
        {
            Renderer[] renderers = go.GetComponentsInChildren<Renderer>();
            if (renderers.Length > 0)
            {
                bounds = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++)
                    bounds.Encapsulate(renderers[i].bounds);
                return true;
            }

            Collider[] colliders = go.GetComponentsInChildren<Collider>();
            if (colliders.Length > 0)
            {
                bounds = colliders[0].bounds;
                for (int i = 1; i < colliders.Length; i++)
                    bounds.Encapsulate(colliders[i].bounds);
                return true;
            }

            bounds = new Bounds(go.transform.position, Vector3.zero);
            return false;
        }

        private Vector3 PickSpawnPosition()
        {
            Vector3 best = Vector3.zero;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                float x = Random.Range(xBounds.x, xBounds.y);
                float z = Random.Range(zBounds.x, zBounds.y);
                best = new Vector3(x, floorY, z);

                if (!avoidDropZone)
                    break;

                Vector2 dxz = new Vector2(x - dropZoneCenter.x, z - dropZoneCenter.z);
                if (dxz.magnitude >= dropZoneClearRadius)
                    break;
            }
            return best;
        }

        private Transform GetSpawnRoot()
        {
            if (_spawnRoot != null) return _spawnRoot;

            var existing = transform.Find("SpawnedElements");
            if (existing != null)
            {
                _spawnRoot = existing;
                return _spawnRoot;
            }

            var root = new GameObject("SpawnedElements");
            root.transform.SetParent(transform, false);
            _spawnRoot = root.transform;
            return _spawnRoot;
        }
    }
}
