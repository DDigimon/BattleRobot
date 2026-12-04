using System.Linq;
using UnityEditor;
using UnityEngine;

namespace DGRobotWar.Chaos2.Editor
{
    public static class Chaos2ControlsMenu
    {
        [MenuItem("Tools/DG Robot War/Set Up Selected Chaos2")]
        public static void SetUpSelected()
        {
            GameObject selected = Selection.activeGameObject;
            if (selected == null)
            {
                Debug.LogWarning("Select the imported Chaos2 model root in the Scene hierarchy first.");
                return;
            }
            if (EditorUtility.IsPersistent(selected))
            {
                Debug.LogWarning("Drag the Chaos2 FBX into a Scene, then select its model root.");
                return;
            }
            if (selected.GetComponentInParent<RobotKeyboardController>() != null
                || selected.GetComponentInChildren<RobotKeyboardController>(true) != null)
            {
                Debug.LogWarning("This model is already under a robot keyboard rig.");
                return;
            }
            GameObject prefabRoot = PrefabUtility.GetNearestPrefabInstanceRoot(selected);
            if (prefabRoot != null && prefabRoot != selected)
            {
                Debug.LogWarning("Select the complete imported model instance root, not an internal Chaos2 node.");
                return;
            }
            Transform flipper = Find(selected.transform, "Flipper_Pivot");
            if (flipper == null)
            {
                Debug.LogError("Flipper_Pivot was not found. Select the full imported Chaos2 root.");
                return;
            }
            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Set up Chaos2 controls");
            GameObject rig = new GameObject("Chaos2_ControlRig");
            Undo.RegisterCreatedObjectUndo(rig, "Create Chaos2 control rig");
            rig.transform.SetPositionAndRotation(selected.transform.position, selected.transform.rotation);
            Undo.SetTransformParent(rig.transform, selected.transform.parent, "Parent control rig");
            Undo.SetTransformParent(selected.transform, rig.transform, "Parent model");
            RobotKeyboardController input = Undo.AddComponent<RobotKeyboardController>(rig);
            Chaos2VisualDrive drive = Undo.AddComponent<Chaos2VisualDrive>(rig);
            Chaos2FlipperPlayer weapon = Undo.AddComponent<Chaos2FlipperPlayer>(selected);
            Animator animator = selected.GetComponent<Animator>();
            if (animator == null)
                animator = Undo.AddComponent<Animator>(selected);
            weapon.TargetAnimator = animator;

            string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(selected);
            if (!string.IsNullOrEmpty(path))
            {
                AnimationClip[] clips = AssetDatabase.LoadAllAssetsAtPath(path)
                    .OfType<AnimationClip>().Where(c => !c.name.StartsWith("__preview__")).ToArray();
                weapon.Clip = clips.FirstOrDefault(c => c.name.Contains("Flipper_Demo"))
                    ?? clips.FirstOrDefault();
            }
            input.Weapons = new RobotWeaponAction[4];
            input.Weapons[0] = weapon;
            drive.Input = input;
            drive.MotionRoot = rig.transform;
            drive.LeftWheel = Find(selected.transform, "DriveWheel_L");
            drive.RightWheel = Find(selected.transform, "DriveWheel_R");
            Vector3 worldForward = drive.MotionRoot.TransformDirection(drive.ModelForwardAxis.normalized);
            Vector3 worldAxle = Vector3.Cross(Vector3.up, worldForward).normalized;
            if (drive.LeftWheel != null && worldAxle.sqrMagnitude > 0.000001f)
            {
                drive.WheelRotationAxis = drive.LeftWheel.InverseTransformDirection(worldAxle).normalized;
                if (drive.RightWheel != null
                    && Vector3.Dot(drive.RightWheel.TransformDirection(drive.WheelRotationAxis).normalized, worldAxle) < 0.999f)
                    Debug.LogWarning("Wheel local frames differ; configure per-wheel rotation axes before using the rolling preview.", drive);
            }
            drive.MotorProfile = GetOrCreateProfile();
            if (weapon.Clip == null)
                Debug.LogWarning("Assign the imported full flipper AnimationClip to Chaos2FlipperPlayer.Clip before Q playback.", weapon);
            if (animator.runtimeAnimatorController != null)
                Debug.LogWarning("The flipper player requires an exclusive Animator with no Animator Controller. Clear it or use another runtime adapter.", animator);
            if (weapon.Clip != null && (weapon.Clip.legacy || weapon.Clip.isLooping))
                Debug.LogWarning("Use a non-Legacy, non-looping complete flipper clip. Set the model Rig to Generic and Loop Time off in its import settings.", weapon);
            Selection.activeGameObject = rig;
            EditorUtility.SetDirty(rig);
            Undo.CollapseUndoOperations(undoGroup);
        }

        private static RobotMotorProfile GetOrCreateProfile()
        {
            const string folder = "Assets/Chaos2Controls";
            const string path = folder + "/Chaos2MotorProfile.asset";
            RobotMotorProfile profile = AssetDatabase.LoadAssetAtPath<RobotMotorProfile>(path);
            if (profile != null)
                return profile;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", "Chaos2Controls");
            profile = ScriptableObject.CreateInstance<RobotMotorProfile>();
            AssetDatabase.CreateAsset(profile, path);
            AssetDatabase.SaveAssets();
            return profile;
        }

        private static Transform Find(Transform root, string name)
        {
            return root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
        }
    }
}
