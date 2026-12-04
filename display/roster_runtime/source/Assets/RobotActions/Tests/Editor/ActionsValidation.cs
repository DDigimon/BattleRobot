using System;
using System.Collections.Generic;
using System.IO;
using DGRobotWar.Actions.Tests;
using UnityEngine;

namespace DGRobotWar.Actions.Editor
{
    public static class ActionsValidation
    {
        [Serializable] sealed class Result { public string unity_version; public int checks; public string[] robots; public string scope; }
        static int checks;
        static readonly List<string> tested = new List<string>();
        static void Check(bool value, string reason) { checks++; if (!value) throw new Exception("AI validation failed: " + reason); }

        [UnityEditor.MenuItem("Robot Actions/Run deterministic validation")]
        public static void Run()
        {
            CombatGraphBuilder.Build();
            RunPersistedGraph();
        }

        public static void RunPersistedGraph()
        {
            checks = 0; tested.Clear();
            Check(RobotProfiles.All.Length == 10, "ten profiles must be present");
            foreach (var profile in RobotProfiles.All) ValidateRobot(profile.Id);
            ValidatePriorityAndCleanup();
            ValidateSteering();
            ValidateAttackGeometry();
            ValidateIndependentAgents();
            var result = new Result { unity_version = Application.unityVersion, checks = checks, robots = tested.ToArray(),
                scope = "Real UnityHFSM + Unity Behavior graph + CrashKonijn GOAP native jobs with synthetic sensor/command fixture; not physical match validation." };
            string output = Path.GetFullPath("../validation-results.json");
            File.WriteAllText(output, JsonUtility.ToJson(result, true) + "\n");
            Debug.Log("ROBOT_ACTIONS_VALIDATION_PASS " + checks + " checks; report=" + output);
        }

        static void ValidateRobot(string id)
        {
            var go = new GameObject("AI test " + id);
            try {
                var port = go.AddComponent<ScenarioCombatPort>(); port.Configure(id);
                var brain = go.AddComponent<RobotBrain>(); brain.Port = port; brain.ProfileId = id;
                brain.StartAI();
                bool moved = false, attacked = false, retreated = false;
                for (int i = 0; i < 1200; i++) {
                    port.Advance(.05f); brain.Step(.05f);
                    Check(brain.LastError == null, id + " brain error: " + brain.LastError);
                    moved |= port.LastDrive.sqrMagnitude > .001f;
                    attacked |= brain.Intent == CombatIntent.Attack;
                    retreated |= brain.Intent == CombatIntent.Retreat;
                    if (id == "chaos2" && i % 100 == 0) Debug.Log("AI_TRACE i=" + i + " intent=" + brain.Intent
                        + " elapsed=" + brain.IntentElapsed + " pos=" + port.State.Position + " forward=" + port.State.Forward
                        + " attack=" + brain.AttackWindow + " complete=" + brain.IntentComplete + " resolves=" + go.GetComponent<HybridTactics>().Planner.ResolveCount);
                    if (attacked && retreated && i > 200) break;
                }
                var tactics = go.GetComponent<HybridTactics>();
                Check(moved, id + " never moved");
                Check(attacked, id + " never reached attack: " + brain.Intent + "; pos=" + port.State.Position + "; plan=" + string.Join(",", tactics.Planner.LastPlan));
                Check(retreated, id + " never completed attack/retreat");
                Check(tactics.BehaviorTicks > 0 && tactics.Planner.ResolveCount > 0, id + " did not execute both toolkits");
                Check(brain.StatePath.Contains("Active"), id + " HFSM is inactive");
                Check(port.TriggerCounts[brain.Profile.AttackSlot] > 0, id + " never triggered weapon");
                if (brain.Profile.SpinSlot >= 0) Check(port.TriggerCounts[brain.Profile.SpinSlot] == 1, id + " spinner oscillated on/off");
                if (id == "razer") Check(port.TriggerCounts[0] >= 2 && !port.State.HasGrip, "crusher did not close then release");
                port.State.TargetDestroyed = true; brain.Step(.05f); brain.Step(.05f);
                Check(brain.Intent == CombatIntent.Idle && port.LastDrive == Vector2.zero, id + " did not stop on target destruction");
                brain.StopAI();
                Check(!brain.Running && !brain.Requested && port.Releases > 0, id + " did not release ownership");
                tested.Add(id);
            } finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        static void ValidatePriorityAndCleanup()
        {
            var go = new GameObject("AI priority test");
            try {
                var port = go.AddComponent<ScenarioCombatPort>(); port.Configure("minotaur");
                var brain = go.AddComponent<RobotBrain>(); brain.Port = port; brain.StartAI();
                for (int i = 0; i < 40; i++) { port.Advance(.05f); brain.Step(.05f); }
                port.HazardEverywhere = true;
                brain.Step(.05f); brain.Step(.05f);
                Check(brain.Intent == CombatIntent.EvadeHazard, "hazard must preempt combat");
                Check(port.HazardDriveViolations == 0, "drove toward unsupported ground");
                port.HazardEverywhere = false; port.FreezePosition = true;
                bool recovered = false;
                for (int i = 0; i < 300; i++) {
                    port.Advance(.05f); brain.Step(.05f);
                    recovered |= brain.Intent == CombatIntent.Recover;
                }
                Check(recovered, "stuck robot never recovered");
                port.State.EnergyFraction = .01f;
                for (int i = 0; i < 100; i++) { port.Advance(.05f); brain.Step(.05f); }
                Check(brain.Intent == CombatIntent.Idle && port.LastDrive == Vector2.zero, "low energy did not settle at Idle");
                port.PermitOwnership = false; brain.Step(.05f);
                Check(!brain.Requested && !brain.Running && port.LastDrive == Vector2.zero, "human ownership preemption did not stop brain");
            } finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        static void ValidateSteering()
        {
            var o = new CombatObservation { Forward = Vector3.forward };
            var p = RobotProfiles.Find("chaos2");
            Check(CombatSteering.Seek(o, Vector3.right, p).x > 0, "right target must command right turn");
            Check(CombatSteering.Seek(o, Vector3.left, p).x < 0, "left target must command left turn");
            Check(CombatSteering.Seek(o, Vector3.back, p).y == 0, "target behind must not cause blind forward charge");
            Check(CombatSteering.Seek(o, Vector3.zero, p) == Vector2.zero, "coincident positions must not oscillate");
            Check(CombatSteering.Seek(o, new Vector3(.01f, 0, .01f), p).x > 0, "near target must retain angular correction");
        }

        static void ValidateAttackGeometry()
        {
            var go = new GameObject("Directional attack geometry");
            try {
                var box = go.AddComponent<BoxCollider>(); box.size = new Vector3(2, .4f, 1);
                float front = WarsCombatPort.ColliderProjectedSupport(box, Vector3.zero, Vector3.forward);
                Check(Mathf.Abs(front - .5f) < .001f, "attack reach used diagonal safety radius");
                go.transform.rotation = Quaternion.Euler(0, 90, 0);
                Check(Mathf.Abs(WarsCombatPort.ColliderProjectedSupport(box, Vector3.zero, Vector3.forward) - 1) < .001f,
                    "attack reach did not follow authored orientation");
            } finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        static void ValidateIndependentAgents()
        {
            var a = new GameObject("First independent AI"); var b = new GameObject("Second independent AI");
            try {
                var first = a.AddComponent<ScenarioCombatPort>(); first.Configure("minotaur");
                var second = b.AddComponent<ScenarioCombatPort>(); second.Configure("shatter");
                var brainA = a.AddComponent<RobotBrain>(); brainA.Port = first;
                var brainB = b.AddComponent<RobotBrain>(); brainB.Port = second;
                brainA.StartAI(); brainB.StartAI();
                for (int i = 0; i < 100; i++) {
                    first.Advance(.05f); brainA.Step(.05f);
                    second.Advance(.05f); brainB.Step(.05f);
                }
                Check(a.GetComponent<Unity.Behavior.BehaviorGraphAgent>().Graph != b.GetComponent<Unity.Behavior.BehaviorGraphAgent>().Graph,
                    "agents shared a mutable graph instance");
                Check(first.TriggerCounts[0] == 1 && second.TriggerCounts[0] > 0, "independent agents interfered with weapon commands");
                brainA.StopAI(); brainB.Step(.05f);
                Check(brainB.Running && brainB.LastError == null, "stopping one agent stopped another");
            } finally { UnityEngine.Object.DestroyImmediate(a); UnityEngine.Object.DestroyImmediate(b); }
        }
    }
}
