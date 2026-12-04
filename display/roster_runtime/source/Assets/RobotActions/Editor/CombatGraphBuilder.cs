using System;
using System.IO;
using Unity.Behavior;
using Unity.Behavior.GraphFramework;
using UnityEditor;
using UnityEngine;

namespace DGRobotWar.Actions.Editor
{
    // Unity Behavior 1.0.17 grants Assembly-CSharp-Editor access to its graph
    // compiler representation. No reflection, patched package or runtime
    // internals are used. Keep this script in the default Editor assembly.
    public static class CombatGraphBuilder
    {
        public const string AssetPath = "Assets/RobotActions/Runtime/Resources/RobotCombatTactics.asset";

        [MenuItem("Robot Actions/Build tactical graph")]
        public static void Build()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AssetPath));
            BehaviorGraph graph = AssetDatabase.LoadAssetAtPath<BehaviorGraph>(AssetPath);
            if (graph == null) {
                graph = ScriptableObject.CreateInstance<BehaviorGraph>();
                graph.name = "RobotCombatTactics";
                AssetDatabase.CreateAsset(graph, AssetPath);
            }
            var root = new CombatPriorityNode { ID = new SerializableGUID(0x524F424F544149UL, 0) };
            foreach (CombatBranch branch in Enum.GetValues(typeof(CombatBranch)))
                root.Add(new CombatBranchNode { Branch = branch, ID = new SerializableGUID(0x524F424F544149UL, (ulong)branch + 1) });
            var module = new BehaviorGraphModule { Root = root };
            graph.Graphs.Clear();
            graph.Graphs.Add(module);
            EditorUtility.SetDirty(graph);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("Robot Actions: created Unity Behavior tactical graph at " + AssetPath);
        }
    }
}
