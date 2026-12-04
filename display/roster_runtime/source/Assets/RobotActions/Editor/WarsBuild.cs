using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DGRobotWar.Actions.Tests;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEngine;

namespace DGRobotWar.Actions.Editor
{
    public static class WarsBuild
    {
        public static void CreateAndValidate(RosterPlayerBridge bridge)
        {
            if (bridge.Robots == null || bridge.Robots.Length != 10 || bridge.Arena == null)
                throw new InvalidOperationException("WARS requires the ten-member placed roster and authored arena");
            var runtime = bridge.GetComponent<WarsBattleRuntime>() ?? bridge.gameObject.AddComponent<WarsBattleRuntime>();
            runtime.Bridge = bridge; bridge.Wars = runtime;
            var red = new List<RosterRobot>();
            foreach (var source in bridge.Robots) red.Add(CloneRed(source, bridge.Arena.RedSpawn));
            runtime.RedRobots = red.ToArray();
            var driver = bridge.GetComponent<WarsActionsDriver>() ?? bridge.gameObject.AddComponent<WarsActionsDriver>();
            driver.Runtime = runtime;
            CombatGraphBuilder.Build();
            int sceneChecks = ValidateScene(bridge, runtime);
            ActionsValidation.RunPersistedGraph();
            int algorithmChecks = ValidateAlgorithms();
            CoreWarsValidation.Verify(bridge);
            var result = new ValidationResult {
                passed = true, unity_version = Application.unityVersion,
                roster_count = bridge.Robots.Length, red_count = runtime.RedRobots.Length,
                scene_checks = sceneChecks, algorithm_checks = algorithmChecks,
                algorithms = new[] { "hybrid", "goap", "hfsm" },
                scope = "Real ten red physical-root clones, mirror command/reference isolation and all ten profiles in all three actual toolchain modes. Algorithm fixtures are synthetic perception; live two-body collision/energy validation is separate."
            };
            File.WriteAllText(Path.GetFullPath("../wars-actions-validation.json"), JsonUtility.ToJson(result, true) + "\n");
            Debug.Log("WARS_ACTIONS_SCENE_VALIDATED " + sceneChecks + " scene checks; " + algorithmChecks + " algorithm checks");
        }

        static RosterRobot CloneRed(RosterRobot source, Transform spawn)
        {
            GameObject root = UnityEngine.Object.Instantiate(source.Root);
            root.name = "WARS Red " + source.Id; root.SetActive(false);
            var oldNodes = source.Root.GetComponentsInChildren<Transform>(true);
            var newNodes = root.GetComponentsInChildren<Transform>(true);
            if (oldNodes.Length != newNodes.Length) throw new InvalidOperationException("Incomplete red hierarchy clone: " + source.Id);
            var transforms = new Dictionary<Transform, Transform>();
            for (int i = 0; i < oldNodes.Length; i++) transforms.Add(oldNodes[i], newNodes[i]);
            T Map<T>(T component) where T : Component => component == null ? null : transforms[component.transform].GetComponent<T>();
            var robot = new RosterRobot {
                Id = source.Id, Root = root, Control = Map(source.Control),
                ChaosInput = Map(source.ChaosInput), ChaosWeapon = Map(source.ChaosWeapon), ChaosDrive = Map(source.ChaosDrive),
                Physics = Map(source.Physics), Nodes = source.Nodes.Select(node => transforms[node]).ToArray(),
                CameraScale = source.CameraScale, TargetHeight = source.TargetHeight
            };
            robot.Physics.Robot = robot;
            if (robot.Control != null) { robot.Control.PollKeyboard = false; robot.Control.AllowUnfocusedExternalInput = true; }
            if (robot.ChaosInput != null) { robot.ChaosInput.PollKeyboard = false; robot.ChaosInput.AllowUnfocusedExternalInput = true; }
            if (robot.ChaosDrive != null) {
                // MotorProfile is mutable. Meshes/materials/animation clips stay
                // shared assets; the red motor parameters get their own asset.
                const string path = "Assets/Scenes/WarsRedChaosMotor.asset";
                var profile = UnityEngine.Object.Instantiate(robot.ChaosDrive.MotorProfile);
                profile.name = "WARS Red Chaos2 motor";
                AssetDatabase.DeleteAsset(path); AssetDatabase.CreateAsset(profile, path);
                robot.ChaosDrive.MotorProfile = profile;
            }
            foreach (var node in newNodes) node.gameObject.layer = 11;
            Vector3 forward = Vector3.ProjectOnPlane(root.transform.TransformDirection(robot.Physics.LocalForward), Vector3.up).normalized;
            root.transform.rotation = Quaternion.AngleAxis(Vector3.SignedAngle(forward, spawn.forward, Vector3.up), Vector3.up) * root.transform.rotation;
            Bounds bounds = PhysicsDebugScene.VisibleBounds(root);
            root.transform.position += new Vector3(spawn.position.x - root.transform.position.x,
                spawn.position.y - bounds.min.y, spawn.position.z - root.transform.position.z);
            foreach (var body in root.GetComponentsInChildren<Rigidbody>(true)) {
                body.position = body.transform.position; body.rotation = body.transform.rotation;
                body.linearVelocity = body.angularVelocity = Vector3.zero;
            }
            return robot;
        }

        public static int ValidateScene(RosterPlayerBridge bridge, WarsBattleRuntime runtime)
        {
            int checks = 0;
            void Check(bool value, string reason) { checks++; if (!value) throw new InvalidOperationException("WARS scene: " + reason); }
            Check(bridge.Robots.Length == 10 && runtime.RedRobots.Length == 10, "global roster must stay ten; red must supply ten clones");
            Check(runtime.RedRobots.Select(robot => robot.Id).Distinct().Count() == 10, "red IDs must be unique");
            foreach (var red in runtime.RedRobots) {
                var blue = bridge.Robots.Single(robot => robot.Id == red.Id);
                Check(red != blue && red.Root != blue.Root && red.Physics != blue.Physics, red.Id + " mirror actor aliases blue");
                Check(!red.Root.activeSelf, red.Id + " red must be inactive before runtime selection");
                Check(red.Root.GetComponentsInChildren<Transform>(true).All(node => node.gameObject.layer == 11), red.Id + " red layer");
                Check(red.Nodes.All(node => node.IsChildOf(red.Root.transform)), red.Id + " mechanism references escaped root");
                Check(red.Physics.Body != blue.Physics.Body && red.Physics.Body.transform.IsChildOf(red.Root.transform), red.Id + " chassis is shared");
                Check(red.Physics.Weapons != blue.Physics.Weapons && red.Physics.Wheels != blue.Physics.Wheels, red.Id + " mutable arrays shared");
                foreach (var weapon in red.Physics.Weapons) {
                    Check(!blue.Physics.Weapons.Contains(weapon) && weapon.Body.transform.IsChildOf(red.Root.transform)
                        && weapon.Connected.transform.IsChildOf(red.Root.transform) && weapon.Joint.connectedBody == weapon.Connected
                        && weapon.Probe.Actor == red.Physics, red.Id + " weapon joint/probe cross-reference");
                }
                foreach (var wheel in red.Physics.Wheels)
                    Check(!blue.Physics.Wheels.Contains(wheel) && wheel.Body.transform.IsChildOf(red.Root.transform)
                        && wheel.Probe.Actor == red.Physics, red.Id + " wheel/probe cross-reference");
                foreach (var joint in red.Root.GetComponentsInChildren<Joint>(true))
                    Check(joint.connectedBody == null || joint.connectedBody.transform.IsChildOf(red.Root.transform), red.Id + " joint connects blue");
                if (red.Control != null) {
                    Check(red.Control.Slots != blue.Control.Slots, red.Id + " action array aliases blue");
                    for (int slot = 0; slot < 4; slot++) if (red.Control.Slots[slot] != null)
                        Check(!ReferenceEquals(red.Control.Slots[slot], blue.Control.Slots[slot]), red.Id + " action state aliases blue");
                } else Check(red.ChaosDrive.MotorProfile != blue.ChaosDrive.MotorProfile
                    && red.ChaosInput.Weapons[0] == red.ChaosWeapon, "Chaos2 ghost/motor references alias blue");
                Vector2 blueCommand = blue.Drive;
                // Controllers reject external commands while inactive. Activate
                // only this isolated clone for the command wiring check.
                red.Root.SetActive(true);
                red.SubmitDrive(new Vector2(.25f, .5f));
                Check(blue.Drive == blueCommand && red.Drive == new Vector2(.25f, .5f), red.Id + " commands cross mirror boundary");
                red.SubmitDrive(Vector2.zero); red.Root.SetActive(false);
                Transform spawn = bridge.Arena.RedSpawn;
                Check(Vector2.Distance(new Vector2(red.Root.transform.position.x, red.Root.transform.position.z),
                    new Vector2(spawn.position.x, spawn.position.z)) < .0001f, red.Id + " red spawn");
                Check(Vector3.Dot(Vector3.ProjectOnPlane(red.Root.transform.TransformDirection(red.Physics.LocalForward), Vector3.up).normalized,
                    spawn.forward) > .9999f, red.Id + " red heading");
                Check(!bridge.Robots.Contains(red), red.Id + " red joined global round roster");
            }
            Check(!bridge.GetComponents<MonoBehaviour>().Any(component => component.GetType().Name == "RosterCombatBootstrap"),
                "selected-player AI bootstrap must not be installed");
            return checks;
        }

        public static int ValidateAlgorithms()
        {
            int checks = 0;
            void Check(bool value, string reason) { checks++; if (!value) throw new InvalidOperationException("WARS algorithm: " + reason); }
            foreach (CombatAlgorithm mode in Enum.GetValues(typeof(CombatAlgorithm)))
            foreach (var profile in RobotProfiles.All) {
                var go = new GameObject("WARS " + mode + " " + profile.Id);
                try {
                    var port = go.AddComponent<ScenarioCombatPort>(); port.Configure(profile.Id);
                    var brain = go.AddComponent<RobotBrain>(); brain.Port = port; brain.Algorithm = mode; brain.ManualClock = true;
                    brain.StartAI(); bool moved = false, attacked = false, retreated = false;
                    for (int step = 0; step < 1200; step++) {
                        port.Advance(.05f); brain.Step(.05f);
                        Check(brain.LastError == null, mode + "/" + profile.Id + " " + brain.LastError);
                        moved |= port.LastDrive.sqrMagnitude > .001f;
                        attacked |= brain.Intent == CombatIntent.Attack;
                        retreated |= brain.Intent == CombatIntent.Retreat;
                        if (moved && attacked && retreated && step > 200) break;
                    }
                    var tactics = go.GetComponent<HybridTactics>();
                    Check(moved && attacked && retreated && port.TriggerCounts[profile.AttackSlot] > 0,
                        mode + "/" + profile.Id + " did not execute movement, weapon and retreat");
                    Check(brain.StatePath.Contains("Active"), mode + " did not execute real UnityHFSM state");
                    Check(mode == CombatAlgorithm.Hfsm ? tactics.Planner == null
                        : tactics.Planner != null && tactics.Planner.ResolveCount > 0, mode + " GOAP execution mismatch");
                    Check(mode == CombatAlgorithm.Hybrid ? tactics.BehaviorTicks > 0 : tactics.BehaviorTicks == 0 && tactics.RuleTicks > 0,
                        mode + " Unity Behavior execution mismatch");
                    port.State.TargetDestroyed = true; brain.Step(.05f); brain.Step(.05f);
                    Check(brain.Intent == CombatIntent.Idle && port.LastDrive == Vector2.zero, mode + " ignored target destruction");
                    brain.StopAI();
                    Check(!brain.Requested && !brain.Running && port.Releases > 0, mode + " did not dispose/release");
                } finally { UnityEngine.Object.DestroyImmediate(go); }
            }
            return checks;
        }

        [Serializable] sealed class ValidationResult
        {
            public bool passed; public string unity_version, scope;
            public int roster_count, red_count, scene_checks, algorithm_checks;
            public string[] algorithms;
        }
    }
}
