using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace DGRobotWar.Roster
{
    public static class RosterSetup
    {
        [Serializable]
        private sealed class Configuration
        {
            public string assetId;
            public string displayName;
            public float maxLinearSpeed, maxTurnSpeed;
            public string[] wheelNodes;
            public Binding[] actions;
        }

        [Serializable]
        private sealed class Binding
        {
            public string key, node, kind, label;
            public float amplitude;
        }

        [MenuItem("Tools/DG Robot War/Set Up Selected Roster Robot")]
        public static void SetUpSelected()
        {
            GameObject selected = Selection.activeGameObject;
            if (selected == null || EditorUtility.IsPersistent(selected))
            {
                Debug.LogError("Select the imported roster FBX instance root in the Scene hierarchy.");
                return;
            }
            try
            {
                Selection.activeGameObject = SetUp(selected).gameObject;
            }
            catch (Exception failure)
            {
                Debug.LogError(failure.Message, selected);
            }
        }

        public static RosterController SetUp(GameObject model)
        {
            if (PrefabUtility.GetNearestPrefabInstanceRoot(model) != model ||
                model.GetComponentInParent<RosterController>() != null)
                throw new InvalidOperationException("Select a complete imported FBX instance that has no roster controls yet.");

            string modelPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(model);
            string configPath = Path.Combine(Path.GetDirectoryName(modelPath), "roster_controls.json");
            TextAsset configAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(configPath.Replace('\\', '/'));
            if (configAsset == null)
                throw new InvalidOperationException("Place roster_controls.json in the same Assets folder as the robot FBX.");
            Configuration config = JsonUtility.FromJson<Configuration>(configAsset.text);
            if (config == null || config.assetId != Path.GetFileNameWithoutExtension(modelPath) ||
                config.actions == null || config.wheelNodes == null)
                throw new InvalidOperationException("The roster configuration does not match this FBX.");

            // Unity can collapse the single FBX root and use the asset name for it.
            Transform root = model.transform.Find("guide_forward") != null &&
                model.transform.Find("guide_up") != null
                ? model.transform
                : Find(model.transform, "RosterRoot");
            Vector3 forward = (Find(root, "guide_forward").position - root.position).normalized;
            Vector3 up = (Find(root, "guide_up").position - root.position).normalized;
            Vector3 axle = Vector3.Cross(up, forward).normalized;
            Transform[] wheelNodes = config.wheelNodes.Select(id => Find(root, id)).ToArray();
            Transform leftDrive = Find(root, "drive_left");
            Vector3 leftward = Vector3.ProjectOnPlane(leftDrive.position - root.position, forward);
            leftward = Vector3.ProjectOnPlane(leftward, up).normalized;
            Vector3 wheelCenter = (leftDrive.position + Find(root, "drive_right").position) * .5f;
            RosterController.Wheel[] wheels = wheelNodes.Select(node => new RosterController.Wheel
            {
                Node = node,
                LocalAxle = node.InverseTransformDirection(axle).normalized,
                Radius = WheelRadius(node, up),
                LeftOffset = Vector3.Dot(node.position - wheelCenter, leftward),
            }).ToArray();

            RosterController.ActionSlot[] slots = new RosterController.ActionSlot[4];
            foreach (Binding binding in config.actions)
            {
                int slotIndex = "QWER".IndexOf(binding.key ?? "");
                if (string.IsNullOrEmpty(binding.key) || binding.key.Length != 1 || slotIndex < 0 ||
                    slots[slotIndex] != null || (binding.kind != "spin" && binding.kind != "swing"))
                    throw new InvalidOperationException("Invalid or duplicate action slot in roster_controls.json.");
                Transform node = Find(root, binding.node);
                Vector3 a = FindRadialGuide(node, "guide_radial_a").position - node.position;
                Vector3 b = FindRadialGuide(node, "guide_radial_b").position - node.position;
                Vector3 axis = Vector3.Cross(a, b).normalized;
                if (axis.sqrMagnitude < .5f)
                    throw new InvalidOperationException("Invalid axis guides on " + node.name);
                slots[slotIndex] = new RosterController.ActionSlot
                {
                    Label = binding.label,
                    Node = node,
                    LocalAxis = node.InverseTransformDirection(axis).normalized,
                    Continuous = binding.kind == "spin",
                    Amplitude = binding.amplitude,
                };
            }

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Set up roster robot");
            GameObject rig = new GameObject(config.displayName + " Controls");
            Undo.RegisterCreatedObjectUndo(rig, "Create roster control rig");
            rig.transform.SetPositionAndRotation(root.position, model.transform.rotation);
            Undo.SetTransformParent(rig.transform, model.transform.parent, "Parent control rig");
            Undo.SetTransformParent(model.transform, rig.transform, "Parent imported model");
            RosterController control = Undo.AddComponent<RosterController>(rig);
            control.LocalForward = rig.transform.InverseTransformDirection(forward).normalized;
            control.MaximumLinearSpeed = config.maxLinearSpeed;
            control.MaximumTurnSpeed = config.maxTurnSpeed;
            control.Wheels = wheels;
            control.Slots = slots;
            EditorUtility.SetDirty(control);
            Undo.CollapseUndoOperations(group);
            return control;
        }

        private static Transform Find(Transform root, string name)
        {
            Transform node = root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
            if (node == null)
                throw new InvalidOperationException("Missing model node " + name);
            return node;
        }

        private static Transform FindRadialGuide(Transform pivot, string name)
        {
            // Blender suffixes duplicate guide names across separate pivots.
            foreach (Transform child in pivot)
                if (child.name.StartsWith(name, StringComparison.Ordinal))
                    return child;
            throw new InvalidOperationException("Missing " + name + " on " + pivot.name);
        }

        private static float WheelRadius(Transform wheel, Vector3 up)
        {
            MeshRenderer[] renderers = wheel.GetComponentsInChildren<MeshRenderer>(true);
            float radius = 0f;
            foreach (MeshRenderer renderer in renderers)
            {
                Bounds box = renderer.bounds;
                float extent = Vector3.Dot(box.extents,
                    new Vector3(Mathf.Abs(up.x), Mathf.Abs(up.y), Mathf.Abs(up.z)));
                radius = Mathf.Max(radius, extent + Mathf.Abs(Vector3.Dot(box.center - wheel.position, up)));
            }
            if (radius <= 0f)
                throw new InvalidOperationException("No visible wheel geometry on " + wheel.name);
            return radius;
        }
    }
}
