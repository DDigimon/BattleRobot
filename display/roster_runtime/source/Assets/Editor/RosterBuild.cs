using System;
using System.IO;
using System.Linq;
using DGRobotWar.Chaos2;
using DGRobotWar.Chaos2.Editor;
using DGRobotWar.Roster;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class RosterBuild
{
    const string ModelPath = "Assets/Chaos2Model/chaos2.fbx";
    const string ScenePath = "Assets/Scenes/RosterArena.unity";
    static string WorkRoot => Directory.GetParent(Application.dataPath).Parent.FullName;

    public static void CheckImport()
    {
        try { ValidateImport(); EditorApplication.Exit(0); }
        catch (Exception error) { Debug.LogException(error); EditorApplication.Exit(1); }
    }

    static AnimationClip ConfigureImport()
    {
        ModelImporter importer = AssetImporter.GetAtPath(ModelPath) as ModelImporter;
        Require(importer != null, "FBX importer missing");
        importer.animationType = ModelImporterAnimationType.Generic;
        importer.importAnimation = true;
        importer.isReadable = true;
        importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
        ModelImporterClipAnimation[] settings = importer.defaultClipAnimations;
        foreach (var setting in settings) { setting.name = "Flipper_Demo"; setting.loopTime = false; setting.loopPose = false; }
        importer.clipAnimations = settings;
        importer.SaveAndReimport();
        AnimationClip[] clips = AssetDatabase.LoadAllAssetsAtPath(ModelPath).OfType<AnimationClip>()
            .Where(c => !c.name.StartsWith("__preview__")).ToArray();
        Require(clips.Length == 1, "Expected one complete FBX animation, got " + clips.Length);
        AnimationClip clip = clips[0];
        Require(!clip.legacy && !clip.isLooping && clip.length > 3.8f && clip.length < 4.1f,
            "Expected a complete, nonlooping ~4s Generic clip");
        return clip;
    }

    static void ValidateImport()
    {
        AnimationClip clip = ConfigureImport();
        GameObject model = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath));
        try
        {
            var bindings = AnimationUtility.GetCurveBindings(clip);
            var paths = bindings.Select(b => b.path).Distinct().ToArray();
            Require(paths.Any(p => p.EndsWith("Flipper_Pivot")), "Flipper curve missing");
            Require(paths.Any(p => p.EndsWith("FlipActuator")), "Actuator curve missing");
            Require(paths.Any(p => p.Contains("actuator_rod")), "Actuator rod curve missing");
            Require(paths.Any(p => p.Contains("actuator_shaft")), "Actuator shaft curve missing");
            var transforms = model.GetComponentsInChildren<Transform>(true);
            clip.SampleAnimation(model, 0);
            var start = transforms.Select(t => new PoseState(t)).ToArray();
            clip.SampleAnimation(model, clip.length * 0.5f);
            string[] moving = transforms.Where((t, i) => start[i].Difference(t) > 0.001f).Select(t => t.name).ToArray();
            Require(moving.Contains("Flipper_Pivot") && moving.Contains("FlipActuator")
                && moving.Any(n => n.Contains("actuator_rod")) && moving.Any(n => n.Contains("actuator_shaft")),
                "Full clip must animate all four mechanism nodes: " + string.Join(",", moving));
            clip.SampleAnimation(model, clip.length);
            Require(transforms.Select((t, i) => start[i].Difference(t)).Max() < 0.01f, "Clip does not finish closed");
            for (int mask = 0; mask < 16; mask++)
            {
                Vector2 command = RobotKeyboardController.CalculateDrive((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, (mask & 8) != 0);
                Require(command == new Vector2(((mask & 8) != 0 ? 1 : 0) - ((mask & 4) != 0 ? 1 : 0),
                    ((mask & 1) != 0 ? 1 : 0) - ((mask & 2) != 0 ? 1 : 0)), "Direction mapping incorrect");
            }
            var report = new ImportReport { passed = true, unity_version = Application.unityVersion,
                clip_name = clip.name, clip_seconds = clip.length, animated_paths = paths,
                moving_nodes = moving, direction_combinations = 16,
                source_fbx = Path.GetFullPath(ModelPath), scope = "Source import and complete four-node clip sampling; runtime uses Rigidbody articulation and contact simulation" };
            File.WriteAllText(Path.Combine(WorkRoot, "import-verification.json"), JsonUtility.ToJson(report, true));
            Debug.Log("CHAOS2_IMPORT_VERIFIED " + JsonUtility.ToJson(report));
        }
        finally { UnityEngine.Object.DestroyImmediate(model); }
    }

    public static void BuildLinux() { Build(BuildTarget.StandaloneLinux64, "linux/Roster.x86_64"); }
    public static void BuildMac() { Build(BuildTarget.StandaloneOSX, "mac/Roster.app"); }

    static void Build(BuildTarget target, string relative)
    {
        try
        {
            ValidateImport();
            CreateScene();
            PlayerSettings.companyName = "DG Robot War";
            PlayerSettings.productName = "Robot Roster Arena";
            PlayerSettings.runInBackground = true;
            PlayerSettings.defaultScreenWidth = 960;
            PlayerSettings.defaultScreenHeight = 600;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            PlayerSettings.SetUseDefaultGraphicsAPIs(target, false);
            PlayerSettings.SetGraphicsAPIs(target, target == BuildTarget.StandaloneLinux64
                ? new[] { GraphicsDeviceType.OpenGLCore } : new[] { GraphicsDeviceType.Metal });
            string output = Path.Combine(WorkRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            BuildReport result = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
                scenes = new[] { ScenePath }, locationPathName = output, target = target, options = BuildOptions.None });
            Require(result.summary.result == BuildResult.Succeeded, "Build failed: " + result.summary.result);
            File.WriteAllText(Path.Combine(WorkRoot, target == BuildTarget.StandaloneLinux64 ? "linux-build.json" : "mac-build.json"),
                "{\"succeeded\":true,\"unity_version\":\"" + Application.unityVersion + "\",\"size_bytes\":" + result.summary.totalSize + "}");
            Debug.Log("ROSTER_PLAYER_BUILD_SUCCEEDED " + output);
            EditorApplication.Exit(0);
        }
        catch (Exception error) { Debug.LogException(error); EditorApplication.Exit(1); }
    }

    static Material Material(string name, Color color, float metallic = 0)
    {
        string path = "Assets/Scenes/" + name + ".mat";
        var material = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (material == null) {
            material = new Material(Shader.Find("Standard"));
            AssetDatabase.CreateAsset(material, path);
        }
        material.color = color; material.SetFloat("_Metallic", metallic); material.SetFloat("_Glossiness", 0.25f);
        EditorUtility.SetDirty(material);
        return material;
    }

    static GameObject Box(string name, Vector3 position, Vector3 scale, Material material)
    {
        var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = name; box.transform.position = position; box.transform.localScale = scale;
        UnityEngine.Object.DestroyImmediate(box.GetComponent<Collider>());
        box.GetComponent<Renderer>().sharedMaterial = material;
        return box;
    }

    static void CreateScene()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        AnimationClip clip = AssetDatabase.LoadAllAssetsAtPath(ModelPath).OfType<AnimationClip>()
            .First(c => !c.name.StartsWith("__preview__"));
        GameObject model = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath));
        model.name = "Chaos2_Model";
        Selection.activeGameObject = model;
        Chaos2ControlsMenu.SetUpSelected();
        var rig = Selection.activeGameObject;
        Require(rig != model, "Plugin could not create rig");
        var input = rig.GetComponent<RobotKeyboardController>(); input.PollKeyboard = false;
        var weapon = model.GetComponent<Chaos2FlipperPlayer>(); weapon.Clip = clip;
        weapon.TargetAnimator.runtimeAnimatorController = null;
        weapon.TargetAnimator.applyRootMotion = false;
        weapon.TargetAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        clip.SampleAnimation(model, 0);
        Bounds bounds = model.GetComponentsInChildren<Renderer>().First().bounds;
        foreach (var renderer in model.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(renderer.bounds);
        rig.transform.position += Vector3.up * (0.015f - bounds.min.y);
        var drive = rig.GetComponent<Chaos2VisualDrive>();
        var chaosDefaults = RuntimeRoster.Load().Find("chaos2");
        drive.MotorProfile.MaximumLinearSpeed = (float)chaosDefaults.drive_speed_m_s;
        drive.MotorProfile.MaximumTurnSpeed = (float)chaosDefaults.turn_speed_deg_s;
        EditorUtility.SetDirty(drive.MotorProfile);
        // The FBX axis conversion is taken from the actual front flipper position.
        Transform flipper = model.GetComponentsInChildren<Transform>().First(t => t.name == "Flipper_Pivot");
        // Unity uses Blender's exported CHAOS2_Root as the imported model root.
        Transform robotRoot = model.transform;
        var modelTransforms = model.GetComponentsInChildren<Transform>();
        Vector3 front = (modelTransforms.First(t => t.name == "FrontRoller_L").position
            + modelTransforms.First(t => t.name == "FrontRoller_R").position) * 0.5f - robotRoot.position;
        front.y = 0;
        drive.ModelForwardAxis = rig.transform.InverseTransformDirection(front.normalized);
        if (drive.LeftWheel != null)
            drive.WheelRotationAxis = drive.LeftWheel.InverseTransformDirection(Vector3.Cross(Vector3.up, front.normalized)).normalized;
        var bridge = new GameObject("Roster Camera and Browser Bridge").AddComponent<RosterPlayerBridge>();
        var robots = new System.Collections.Generic.List<RosterRobot>();
        robots.Add(new RosterRobot { Id = "chaos2", Root = rig, ChaosInput = input, ChaosWeapon = weapon,
            ChaosDrive = drive, CameraScale = 1, TargetHeight = 0.25f,
            Nodes = model.GetComponentsInChildren<Transform>(true).Where(t => t.name == "Flipper_Pivot" || t.name == "FlipActuator" || t.name.EndsWith("__chaos2_actuator_rod") || t.name.EndsWith("__chaos2_actuator_shaft")).ToArray() });
        foreach (var entry in RuntimeRoster.Load().robots.Where(row => row.id != "chaos2"))
            robots.Add(CreateRosterRobot(entry));
        bridge.Robots = robots.ToArray();
        foreach (var robot in bridge.Robots) robot.Root.SetActive(false);
        RosterArenaBuild.Create(bridge);
        var camera = new GameObject("Main Camera").AddComponent<Camera>(); camera.tag = "MainCamera";
        camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = new Color(0.1f, 0.14f, 0.18f);
        camera.fieldOfView = 36; camera.nearClipPlane = 0.05f; camera.farClipPlane = 150;
        bridge.CaptureCamera = camera;
        
        var sun = new GameObject("Key Light").AddComponent<Light>(); sun.type = LightType.Directional;
        sun.intensity = 1.1f; sun.transform.rotation = Quaternion.Euler(48, -30, 0);
        RenderSettings.ambientMode = AmbientMode.Flat; RenderSettings.ambientLight = new Color(0.55f, 0.59f, 0.65f);
        QualitySettings.shadows = ShadowQuality.Disable; QualitySettings.antiAliasing = 0;
        PhysicsBuild.Configure(bridge);
        Razer45Validation.VerifyScene(bridge);
        RosterArenaBuild.PlaceAndValidate(bridge);
        DGRobotWar.Actions.Editor.WarsBuild.CreateAndValidate(bridge);
        AssetDatabase.SaveAssets();
        EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        Debug.Log("CHAOS2_SCENE_READY bounds=" + bounds + " forward=" + drive.ModelForwardAxis);
    }

    static RosterRobot CreateRosterRobot(RuntimeRosterEntry entry)
    {
        string id = entry.id;
        string path = "Assets/RosterModels/" + id + "/" + id + ".fbx";
        var importer = (ModelImporter)AssetImporter.GetAtPath(path);
        importer.animationType = ModelImporterAnimationType.Generic;
        importer.importAnimation = true;
        importer.isReadable = true;
        importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
        var settings = importer.defaultClipAnimations;
        foreach (var setting in settings) { setting.loopTime = false; setting.loopPose = false; }
        importer.clipAnimations = settings; importer.SaveAndReimport();
        GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        Require(asset != null, "Missing FBX model " + id);
        GameObject model = (GameObject)PrefabUtility.InstantiatePrefab(asset);
        var clip = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().FirstOrDefault(c => !c.name.StartsWith("__preview__"));
        if (clip != null) clip.SampleAnimation(model, 0);
        var controller = RosterSetup.SetUp(model);
        controller.PollKeyboard = false; controller.AllowUnfocusedExternalInput = true;
        // The product's normalized defaults own simulation speed. Authored
        // model controls retain their original slower preview values.
        controller.MaximumLinearSpeed = (float)entry.drive_speed_m_s;
        controller.MaximumTurnSpeed = (float)entry.turn_speed_deg_s;
        // Setup adds an enabled component before assigning Slots. Initialize the
        // editor rest poses before the first SetActive(false) invokes OnDisable.
        foreach (var slot in controller.Slots)
            if (slot != null && slot.Node != null) slot.Rest = slot.Node.localRotation;
        foreach (var animator in model.GetComponentsInChildren<Animator>(true)) UnityEngine.Object.DestroyImmediate(animator);
        Bounds bounds = model.GetComponentsInChildren<Renderer>().First().bounds;
        foreach (var renderer in model.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(renderer.bounds);
        controller.transform.position += Vector3.up * (0.015f - bounds.min.y);
        for (int slot = 0; slot < 4; slot++) {
            var action = controller.Slots[slot];
            bool installed = action != null && action.Node != null;
            Require(installed == (entry.modes[slot] != "empty"), "Slot binding mismatch " + id + " " + slot);
            if (installed) Require(action.Continuous == (entry.modes[slot] == "toggle"), "Slot mode mismatch " + id + " " + slot);
        }
        Require(Mathf.Approximately(controller.MaximumLinearSpeed, (float)entry.drive_speed_m_s)
            && Mathf.Approximately(controller.MaximumTurnSpeed, (float)entry.turn_speed_deg_s), "Motor profile mismatch " + id);
        Debug.Log("ROSTER_MODEL_VERIFIED " + id + " forward=" + controller.LocalForward + " bounds=" + bounds + " Q=" + controller.Slots[0].Node.name);
        return new RosterRobot { Id = id, Root = controller.gameObject, Control = controller,
            CameraScale = Mathf.Max(1, Mathf.Max(bounds.size.x, bounds.size.z) / 1.1f, bounds.size.y / 0.8f),
            TargetHeight = Mathf.Max(0.25f, bounds.size.y * 0.45f),
            Nodes = controller.Slots.Where(slot => slot != null && slot.Node != null).Select(slot => slot.Node).ToArray() };
    }

    static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    sealed class PoseState {
        Vector3 position, scale; Quaternion rotation;
        public PoseState(Transform t) { position = t.localPosition; scale = t.localScale; rotation = t.localRotation; }
        public float Difference(Transform t) => Vector3.Distance(position, t.localPosition) + Vector3.Distance(scale, t.localScale) + Quaternion.Angle(rotation, t.localRotation);
    }
    [Serializable] sealed class ImportReport {
        public bool passed; public string unity_version, clip_name, source_fbx, scope;
        public float clip_seconds; public string[] animated_paths, moving_nodes; public int direction_combinations;
    }
}
