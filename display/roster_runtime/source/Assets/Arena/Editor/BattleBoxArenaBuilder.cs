using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DGRobotWar.Arena.Editor
{
    public static class BattleBoxArenaBuilder
    {
        private const string MenuPath = "Tools/DG Robot War/Create Arena Prefab and Scene";
        private const string LayoutName = "arena_layout.json";
        private const string ModelName = "dg_arena.fbx";

        [Serializable]
        private sealed class Layout
        {
            public int schemaVersion;
            public float[] floorSize;
            public Box[] colliders;
            public Box[] pits;
            public Spawn[] spawns;
            public Roller[] rollers;
        }

        [Serializable]
        private sealed class Box
        {
            public string id;
            public float[] center;
            public float[] size;
        }

        [Serializable]
        private sealed class Spawn
        {
            public string id;
            public float[] position;
            public float yawDegrees;
        }

        [Serializable]
        private sealed class Roller
        {
            public string id;
            public string node;
            public float[] center;
            public float[] axis;
            public float radius;
            public float length;
            public float rpm;
        }

        private readonly struct Basis
        {
            public readonly Vector3 X;
            public readonly Vector3 Y;
            public readonly Vector3 Z;

            public Basis(Vector3 x, Vector3 y, Vector3 z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            public Vector3 Point(float[] point) => X * point[0] + Y * point[1] + Z * point[2];

            // Rotation axes reverse sign when the imported basis is a reflection.
            public Vector3 RotationAxis(float[] axis) =>
                Point(axis).normalized * Mathf.Sign(Vector3.Dot(Vector3.Cross(X, Y), Z));
        }

        [MenuItem(MenuPath, true)]
        private static bool CanBuildSelected() => Selection.activeObject is TextAsset &&
            Path.GetFileName(AssetDatabase.GetAssetPath(Selection.activeObject)) == LayoutName;

        [MenuItem(MenuPath)]
        private static void BuildSelected()
        {
            var layout = (TextAsset)Selection.activeObject;
            string folder = Path.GetDirectoryName(AssetDatabase.GetAssetPath(layout)).Replace('\\', '/');
            var model = AssetDatabase.LoadAssetAtPath<GameObject>($"{folder}/{ModelName}");
            if (model == null)
                throw new InvalidOperationException($"Import {ModelName} beside {LayoutName}.");

            string prefabPath = CreateAssets(layout, model, folder);
            Selection.activeObject = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        }

        public static string CreateAssets(TextAsset layoutAsset, GameObject model, string outputFolder)
        {
            if (layoutAsset == null || model == null)
                throw new ArgumentException("The arena layout and imported FBX are required.");

            Layout layout = JsonUtility.FromJson<Layout>(layoutAsset.text);
            Validate(layout);
            string materialPath = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/Arena Glazing.mat");
            string contactPath = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/Arena Roller Contact.physicMaterial");
            string prefabPath = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/DG Arena.prefab");
            string scenePath = AssetDatabase.GenerateUniqueAssetPath($"{outputFolder}/DG Arena.unity");
            var oldScene = SceneManager.GetActiveScene();
            bool replaceEmpty = SceneManager.sceneCount == 1 && string.IsNullOrEmpty(oldScene.path) &&
                !oldScene.isDirty && oldScene.rootCount == 0;
            if (!replaceEmpty && Enumerable.Range(0, SceneManager.sceneCount)
                .Any(index => string.IsNullOrEmpty(SceneManager.GetSceneAt(index).path)))
                throw new InvalidOperationException("Save open Untitled scenes before creating the arena preview scene.");

            var preview = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                replaceEmpty ? NewSceneMode.Single : NewSceneMode.Additive);
            SceneManager.SetActiveScene(preview);
            try
            {
                var arena = new GameObject("DG Arena");
                var visuals = (GameObject)PrefabUtility.InstantiatePrefab(model, preview);
                visuals.name = "Visuals";
                visuals.transform.SetParent(arena.transform, true);
                Basis basis = NormalizeVisuals(visuals.transform);
                SetGlazingMaterial(visuals, materialPath);

                var collision = Child(arena.transform, "Collision");
                foreach (Box box in layout.colliders)
                    AddBox(collision, box, basis, false);

                if (layout.rollers?.Length > 0)
                    AddRollers(arena.transform, visuals, layout.rollers, basis, contactPath);

                var pits = Child(arena.transform, "Pits");
                foreach (Box box in layout.pits)
                    AddBox(pits, box, basis, true);

                var spawns = Child(arena.transform, "Spawns");
                foreach (Spawn spawn in layout.spawns)
                {
                    var marker = Child(spawns, spawn.id);
                    marker.localPosition = basis.Point(spawn.position);
                    float yaw = Mathf.Deg2Rad * spawn.yawDegrees;
                    marker.localRotation = Quaternion.LookRotation(basis.X * Mathf.Cos(yaw) + basis.Y * Mathf.Sin(yaw), basis.Z);
                }

                var prefab = PrefabUtility.SaveAsPrefabAssetAndConnect(arena, prefabPath, InteractionMode.AutomatedAction);
                if (prefab == null)
                    throw new IOException("Could not save the arena prefab.");

                AddPreviewRig(visuals);
                if (!EditorSceneManager.SaveScene(preview, scenePath))
                    throw new IOException("Could not save the arena preview scene.");

                AssetDatabase.SaveAssets();
                Debug.Log($"Created {prefabPath} and {scenePath}.");
                return prefabPath;
            }
            catch
            {
                foreach (string path in new[] { scenePath, prefabPath, materialPath, contactPath })
                    AssetDatabase.DeleteAsset(path);
                throw;
            }
            finally
            {
                if (replaceEmpty)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                {
                    EditorSceneManager.CloseScene(preview, true);
                    if (oldScene.IsValid() && oldScene.isLoaded)
                        SceneManager.SetActiveScene(oldScene);
                }
            }
        }

        // The browser game already owns its scene, camera and lighting. Build
        // only the authored environment here; the menu above remains a useful
        // standalone prefab/preview workflow for editing the arena.
        public static GameObject CreateIntegratedArena(TextAsset layoutAsset, GameObject model, string outputFolder)
        {
            if (layoutAsset == null || model == null)
                throw new ArgumentException("The arena layout and imported FBX are required.");
            Layout layout = JsonUtility.FromJson<Layout>(layoutAsset.text);
            Validate(layout);
            var arena = new GameObject("DG Arena");
            var visuals = (GameObject)PrefabUtility.InstantiatePrefab(model);
            visuals.name = "Visuals";
            visuals.transform.SetParent(arena.transform, true);
            Basis basis = NormalizeVisuals(visuals.transform);
            SetGlazingMaterial(visuals, $"{outputFolder}/Arena Glazing.mat");
            var collision = Child(arena.transform, "Collision");
            foreach (Box box in layout.colliders) AddBox(collision, box, basis, false);
            if (layout.rollers?.Length > 0)
                AddRollers(arena.transform, visuals, layout.rollers, basis,
                    $"{outputFolder}/Arena Roller Contact.physicMaterial");
            var pits = Child(arena.transform, "Pits");
            foreach (Box box in layout.pits) AddBox(pits, box, basis, true);
            var spawns = Child(arena.transform, "Spawns");
            foreach (Spawn spawn in layout.spawns)
            {
                var marker = Child(spawns, spawn.id);
                marker.localPosition = basis.Point(spawn.position);
                float yaw = Mathf.Deg2Rad * spawn.yawDegrees;
                marker.localRotation = Quaternion.LookRotation(
                    basis.X * Mathf.Cos(yaw) + basis.Y * Mathf.Sin(yaw), basis.Z);
            }
            var footprint = Child(arena.transform, "Floor Footprint");
            for (int i = 0; i < 4; i++)
                Child(footprint, "Corner " + i).localPosition = basis.Point(new[] {
                    layout.floorSize[0] * ((i & 1) == 0 ? -.5f : .5f),
                    layout.floorSize[1] * ((i & 2) == 0 ? -.5f : .5f), 0f });
            foreach (Transform node in arena.GetComponentsInChildren<Transform>(true))
                node.gameObject.layer = 9;
            return arena;
        }

        private static void AddBox(Transform parent, Box box, Basis basis, bool isPit)
        {
            var node = Child(parent, box.id);
            node.localPosition = basis.Point(box.center);
            node.localRotation = Quaternion.LookRotation(basis.Y, basis.Z);
            var collider = node.gameObject.AddComponent<BoxCollider>();
            collider.size = new Vector3(box.size[0], box.size[2], box.size[1]);
            if (isPit)
            {
                collider.isTrigger = true;
                node.gameObject.AddComponent<BattleBoxPit>();
            }
        }

        private static void AddRollers(Transform arena, GameObject visuals, Roller[] rollers, Basis basis,
            string contactPath)
        {
            // Runtime physics drives both pivots instead of playing the FBX preview clip.
            IEnumerable<Behaviour> animations = visuals.GetComponentsInChildren<Animator>(true)
                .Cast<Behaviour>().Concat(visuals.GetComponentsInChildren<Animation>(true));
            foreach (Behaviour animation in animations)
            {
                animation.enabled = false;
                PrefabUtility.RecordPrefabInstancePropertyModifications(animation);
            }

            var contact = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(contactPath);
            if (contact == null) {
                contact = new PhysicsMaterial("Arena Roller Contact");
                AssetDatabase.CreateAsset(contact, contactPath);
            }
            contact.staticFriction = 0.95f; contact.dynamicFriction = 0.8f;
            contact.frictionCombine = PhysicsMaterialCombine.Maximum; contact.bounciness = 0f;
            EditorUtility.SetDirty(contact);

            Transform[] visualNodes = visuals.GetComponentsInChildren<Transform>(true);
            Transform parent = Child(arena, "Rollers");
            foreach (Roller roller in rollers)
            {
                Transform[] pivots = visualNodes.Where(node => node.name == roller.node).ToArray();
                if (pivots.Length != 1 || pivots[0].GetComponentInChildren<MeshRenderer>(true) == null)
                    throw new InvalidDataException($"Expected one FBX pivot with a visible mesh named {roller.node}.");

                Transform body = Child(parent, roller.id);
                body.localPosition = basis.Point(roller.center);
                if (Vector3.Distance(body.position, pivots[0].position) > 0.005f)
                    throw new InvalidDataException($"FBX pivot {roller.node} does not match its layout center.");

                Vector3 axis = basis.RotationAxis(roller.axis);
                body.localRotation = Quaternion.LookRotation(Vector3.Cross(axis, basis.Z), basis.Z);
                var rigidbody = body.gameObject.AddComponent<Rigidbody>();
                rigidbody.isKinematic = true;
                rigidbody.useGravity = false;
                rigidbody.interpolation = RigidbodyInterpolation.Interpolate;
                rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;

                // Unity's built-in closed cylinder is two units long and one unit in diameter.
                var shape = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                shape.name = "Cylinder Contact";
                shape.transform.SetParent(body, false);
                shape.transform.localRotation = Quaternion.AngleAxis(-90f, Vector3.forward);
                float diameter = roller.radius * 2f;
                shape.transform.localScale = new Vector3(diameter, roller.length * 0.5f, diameter);
                var filter = shape.GetComponent<MeshFilter>();
                Mesh mesh = filter.sharedMesh;
                Object.DestroyImmediate(shape.GetComponent<MeshRenderer>());
                Object.DestroyImmediate(shape.GetComponent<Collider>());
                Object.DestroyImmediate(filter);
                var collider = shape.AddComponent<MeshCollider>();
                collider.convex = true;
                collider.sharedMesh = mesh;
                collider.sharedMaterial = contact;

                body.gameObject.AddComponent<BattleBoxDeckRoller>().SetUp(pivots[0], roller.rpm);
            }
        }

        private static Transform Child(Transform parent, string name)
        {
            var child = new GameObject(name).transform;
            child.SetParent(parent, false);
            return child;
        }

        private static Basis NormalizeVisuals(Transform visuals)
        {
            Transform[] nodes = visuals.GetComponentsInChildren<Transform>(true);
            Transform Witness(string name)
            {
                Transform[] witnesses = nodes.Where(node => node.name == name).ToArray();
                if (witnesses.Length != 1)
                    throw new InvalidDataException($"Expected one FBX transform named {name}.");
                return witnesses[0];
            }

            var origin = Witness("BasisOrigin");
            var x = Witness("BasisX");
            var y = Witness("BasisY");
            var z = Witness("BasisZ");
            Vector3 axisX = x.position - origin.position;
            Vector3 axisY = y.position - origin.position;
            Vector3 axisZ = z.position - origin.position;
            float unit = axisX.magnitude;
            if (unit < 0.0001f || Mathf.Abs(axisY.magnitude / unit - 1f) > 0.001f ||
                Mathf.Abs(axisZ.magnitude / unit - 1f) > 0.001f ||
                Mathf.Abs(Vector3.Dot(axisX.normalized, axisY.normalized)) > 0.001f ||
                Mathf.Abs(Vector3.Dot(axisX.normalized, axisZ.normalized)) > 0.001f ||
                Mathf.Abs(Vector3.Dot(axisY.normalized, axisZ.normalized)) > 0.001f)
                throw new InvalidDataException("Invalid FBX coordinate witnesses. Re-export the arena without non-uniform scaling.");

            visuals.rotation = Quaternion.FromToRotation(axisZ.normalized, Vector3.up) * visuals.rotation;
            visuals.localScale /= unit;
            visuals.position -= origin.position;
            return new Basis(x.position - origin.position, y.position - origin.position, z.position - origin.position);
        }

        private static void SetGlazingMaterial(GameObject visuals, string materialPath)
        {
            MeshRenderer[] panels = visuals.GetComponentsInChildren<MeshRenderer>(true)
                .Where(renderer => renderer.name.StartsWith("Barrier_Glass_", StringComparison.Ordinal)).ToArray();
            if (panels.Length == 0)
                return;

            string pipeline = GraphicsSettings.currentRenderPipeline?.GetType().Name;
            bool universal = pipeline == "UniversalRenderPipelineAsset";
            Shader shader = Shader.Find(universal ? "Universal Render Pipeline/Lit" : "Standard");
            if (shader == null)
                throw new InvalidOperationException("No supported glazing shader is available.");

            var glass = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            if (glass == null) {
                glass = new Material(shader) { name = "Arena Glazing" };
                AssetDatabase.CreateAsset(glass, materialPath);
            }
            glass.color = new Color(0.55f, 0.79f, 0.87f, 0.17f);
            glass.SetOverrideTag("RenderType", "Transparent");
            glass.SetFloat("_ZWrite", 0f);
            if (universal)
            {
                glass.SetFloat("_Surface", 1f);
                glass.SetFloat("_SrcBlend", (int)BlendMode.SrcAlpha);
                glass.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                glass.SetShaderPassEnabled("DepthOnly", false);
            }
            else
            {
                glass.SetFloat("_Mode", 3f);
                glass.SetFloat("_SrcBlend", (int)BlendMode.One);
                glass.EnableKeyword("_ALPHAPREMULTIPLY_ON");
            }
            glass.SetFloat("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            glass.renderQueue = (int)RenderQueue.Transparent;
            EditorUtility.SetDirty(glass);
            foreach (MeshRenderer panel in panels)
            {
                panel.sharedMaterial = glass;
                panel.shadowCastingMode = ShadowCastingMode.Off;
                PrefabUtility.RecordPrefabInstancePropertyModifications(panel);
            }
        }

        private static void AddPreviewRig(GameObject visuals)
        {
            Renderer[] renderers = visuals.GetComponentsInChildren<Renderer>(true);
            Bounds bounds = renderers[0].bounds;
            foreach (Renderer renderer in renderers.Skip(1))
                bounds.Encapsulate(renderer.bounds);

            var camera = new GameObject("Arena Preview Camera").AddComponent<Camera>();
            camera.tag = "MainCamera";
            float radius = bounds.extents.magnitude;
            camera.transform.position = bounds.center + new Vector3(0.9f, 1.05f, -0.9f).normalized * radius * 2f;
            camera.transform.LookAt(bounds.center);
            camera.orthographic = true;
            camera.orthographicSize = radius * 0.87f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.055f, 0.075f, 0.10f);

            var key = new GameObject("Arena Key Light").AddComponent<Light>();
            key.type = LightType.Directional;
            key.transform.rotation = Quaternion.Euler(54f, -34f, 0f);
            key.intensity = 1.25f;
            key.shadows = LightShadows.Soft;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.56f, 0.59f, 0.64f);
        }

        private static void Validate(Layout layout)
        {
            if (layout == null || layout.schemaVersion != 1 || layout.colliders == null || layout.colliders.Length == 0 ||
                layout.pits == null || layout.pits.Length == 0 || layout.spawns == null || layout.spawns.Length < 2)
                throw new InvalidDataException("Invalid arena layout schema or missing colliders, pits, or spawns.");
            if (layout.floorSize == null || layout.floorSize.Length != 2 ||
                layout.floorSize.Any(value => !float.IsFinite(value) || value <= 0))
                throw new InvalidDataException("Invalid arena floor dimensions.");

            void CheckIds(IEnumerable<string> ids)
            {
                var unique = new HashSet<string>(StringComparer.Ordinal);
                foreach (string id in ids)
                    if (string.IsNullOrWhiteSpace(id) || id.Contains("/") || id.Contains("\\") || !unique.Add(id))
                        throw new InvalidDataException($"Invalid or repeated arena ID: {id}");
            }

            bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
            bool ValidVector(float[] vector) => vector?.Length == 3 && vector.All(Finite);

            Roller[] rollers = layout.rollers ?? Array.Empty<Roller>();
            CheckIds(layout.colliders.Select(box => box?.id).Concat(rollers.Select(roller => roller?.id)));
            CheckIds(rollers.Select(roller => roller?.node));
            CheckIds(layout.pits.Select(box => box?.id));
            CheckIds(layout.spawns.Select(spawn => spawn?.id));
            foreach (Box box in layout.colliders.Concat(layout.pits))
                if (!ValidVector(box.center) || !ValidVector(box.size) || box.size.Any(value => value <= 0f))
                    throw new InvalidDataException($"Invalid position or size for arena box {box.id}.");

            foreach (Spawn spawn in layout.spawns)
                if (!ValidVector(spawn.position) || !Finite(spawn.yawDegrees))
                    throw new InvalidDataException($"Invalid pose for spawn {spawn.id}.");

            foreach (Roller roller in rollers)
                if (!ValidVector(roller.center) || !ValidVector(roller.axis) ||
                    Mathf.Abs(roller.axis[2]) > 0.001f ||
                    Mathf.Abs(roller.axis[0]) + Mathf.Abs(roller.axis[1]) < 0.001f ||
                    !Finite(roller.radius) || roller.radius <= 0f || !Finite(roller.length) || roller.length <= 0f ||
                    !Finite(roller.rpm))
                    throw new InvalidDataException($"Invalid position, axis, size, or speed for roller {roller.id}.");
        }
    }
}
