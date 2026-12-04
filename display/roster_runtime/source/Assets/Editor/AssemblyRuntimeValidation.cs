using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using DGRobotWar.RosterPreview;
using DGRobotWar.Actions;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class AssemblyRuntimeValidation
{
    [Serializable] sealed class Report { public bool passed; public int checks, models, before_count, after_count, damage_rules_verified; public string error, unity_version, parts_revision, data_directory; public ModelReport[] robots; public string scope = "12 real numbered GLB assemblies: Native hot registration, blue/red physical graph isolation, canonical mass/weapon defaults/explicit AI profiles, exact damage kind and both coefficients inherited from neutral part capabilities, acknowledged SHA, append-only round/guard migration preserving all old Wh/HP and current pose. Physics graph/controls run in Editor; actual Player collision/AI smoke is separate."; }
    [Serializable] sealed class ModelReport { public string robot_id; public int renderers, colliders, joints, wheels; public float mass_kg; }
    public static void Run()
    {
        EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
        var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
        CoreWarsValidation.Verify(bridge);
        Verify(bridge);
    }
    public static void Verify(RosterPlayerBridge bridge)
    {
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        string fixtures = Path.Combine(repository, "verification", "custom-native-fixtures");
        string work = Path.Combine(repository, "verification", "custom-native-test-" + Guid.NewGuid().ToString("N"));
        string data = Path.Combine(work, "data"); Directory.CreateDirectory(data);
        var report = new Report { unity_version = Application.unityVersion, data_directory = data }; var rows = new List<ModelReport>();
        void Check(bool value, string reason) { report.checks++; if (!value) throw new InvalidOperationException(reason); }
        try {
            foreach (string name in new[] { "assembly_runtime_catalogue.json", "assembly_parts_runtime.json" }) File.Copy(Path.Combine(fixtures, name), Path.Combine(work, name));
            var registry = JsonUtility.FromJson<AssemblyRegistry>(File.ReadAllText(Path.Combine(fixtures, "data", "custom_robots", "registry.json")));
            string publicationRoot = Path.Combine(data, "custom_robots"); Directory.CreateDirectory(publicationRoot);
            foreach (var entry in registry.robots) File.Copy(Path.Combine(fixtures, "data", "custom_robots", entry.robot_id + ".json"), Path.Combine(publicationRoot, entry.robot_id + ".json"));
            AssemblyRuntimeRegistry.Write(Path.Combine(publicationRoot, "registry.json"), new AssemblyRegistry { schema_version = 1, revision = 1, robots = Array.Empty<AssemblyRegistryRow>() });
            var policy = BatteryPolicy.Load();
            foreach (var robot in bridge.Robots) Init(robot, data, policy);
            var oldRound = new RoundCoordinator(bridge.Robots, data);
            foreach (var robot in bridge.Robots) Spend(robot.Battery, "before-blue:" + robot.Id);
            foreach (var robot in bridge.Wars.RedRobots) {
                robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot;
                robot.Battery = new RobotBattery(robot, data, policy, Path.Combine(data, "wars", "red")); robot.Battery.Rounds = oldRound;
                robot.Battery.JoinParticipantRound(0, "initial"); Spend(robot.Battery, "before-red:" + robot.Id);
            }
            AssemblyRuntimeRegistry.Write(Path.Combine(data, "wars", "participant_guard.json"), new WarsParticipantGuard { version = 1, robot_ids = bridge.Wars.RedRobots.Select(r => r.Id).OrderBy(id => id).ToArray() });
            var passive = new TargetHealthRuntime(bridge.PhysicsScene, oldRound, data); passive.PollRound(); DebitHp(passive, 88);
            var blueHp = new TargetHealthRuntime(bridge.PhysicsScene, oldRound, Path.Combine(data, "wars"), "blue"); blueHp.PollRound(); DebitHp(blueHp, 19);
            var redHp = new TargetHealthRuntime(bridge.PhysicsScene, oldRound, Path.Combine(data, "wars"), "red"); redHp.PollRound(); DebitHp(redHp, 23);
            var beforeBlue = bridge.Robots.ToDictionary(r => r.Id, r => r.Battery.Snapshot().remaining_wh);
            var beforeRed = bridge.Wars.RedRobots.ToDictionary(r => r.Id, r => r.Battery.Snapshot().remaining_wh);
            string[] healthFiles = { "roster_target_health.json", "wars/wars_blue_health.json", "wars/wars_red_health.json" };
            var beforeHealth = healthFiles.ToDictionary(name => name, name => AssemblyRuntimeRegistry.Hash(Path.Combine(data, name)));
            bridge.InitializeForData(data);
            Check(bridge.Rounds.HasConfirmedRound && bridge.Robots.Length == 10 && bridge.Wars.RedRobots.Length == 10, "The fixture must begin with the real confirmed builtin ten");
            report.before_count = bridge.Robots.Length;
            var active = bridge.ActiveRobot; active.Physics.Body.position += Vector3.forward * .15f; active.Physics.Body.PublishTransform(); Vector3 heldPosition = active.Physics.Body.position;
            AssemblyRuntimeRegistry.Write(Path.Combine(publicationRoot, "registry.json"), registry);
            typeof(RosterPlayerBridge).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bridge, null);
            var ack = JsonUtility.FromJson<AssemblyNativeAck>(File.ReadAllText(Path.Combine(publicationRoot, "native.json")));
            Check(ack != null && ack.robots.Length == registry.robots.Length && ack.robots.All(r => r.state == "ready" && r.error == ""), "All published assemblies must be genuinely acknowledged ready: " + JsonUtility.ToJson(ack));
            Check(ack.pid == System.Diagnostics.Process.GetCurrentProcess().Id && ack.registry_revision == registry.revision, "Custom ACK must be scoped to this real Native process and registry revision");
            report.parts_revision = ack.parts_revision; report.models = registry.robots.Length; report.after_count = bridge.Robots.Length;
            Check(bridge.Robots.Length == 10 + registry.robots.Length && bridge.Wars.RedRobots.Length == bridge.Robots.Length && bridge.Rounds.HasConfirmedRound, "Round blue membership and independent red actor list must both include the publications");
            Check(Vector3.Distance(active.Physics.Body.position, heldPosition) < .0001f, "Appending new models must never reset the active old robot pose");
            foreach (var pair in beforeBlue) Check(bridge.Robots.Single(r => r.Id == pair.Key).Battery.Snapshot().remaining_wh == pair.Value, "Old blue Wh changed during membership append: " + pair.Key);
            foreach (var pair in beforeRed) Check(bridge.Wars.RedRobots.Single(r => r.Id == pair.Key).Battery.Snapshot().remaining_wh == pair.Value, "Old red Wh changed during membership append: " + pair.Key);
            foreach (var pair in beforeHealth) Check(AssemblyRuntimeRegistry.Hash(Path.Combine(data, pair.Key)) == pair.Value, "Existing HP checkpoint changed during membership append: " + pair.Key);
            var roundAck = JsonUtility.FromJson<RoundAck>(File.ReadAllText(Path.Combine(data, "roster_round_ack.json")));
            Check(roundAck.robot_count == bridge.Robots.Length && roundAck.round_revision == 0 && roundAck.round_id == "initial", "Membership append must not fabricate a new round or count the red clones");
            var customRegistry = typeof(RosterPlayerBridge).GetField("_custom", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bridge);
            var factory = (AssemblyRuntimeFactory)typeof(AssemblyRuntimeRegistry).GetField("_factory", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(customRegistry);
            var trustedParts = factory.Meta.parts.ToDictionary(part => part.part_id);
            var inheritedKinds = new HashSet<string>();
            foreach (var publication in registry.robots) {
                var artifact = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(publicationRoot, publication.robot_id + ".json")));
                var blue = bridge.Robots.Single(r => r.Id == publication.robot_id); var red = bridge.Wars.RedRobots.Single(r => r.Id == publication.robot_id);
                Check(ack.robots.Single(r => r.robot_id == publication.robot_id).publication_sha256 == publication.publication_sha256, "ACK publication digest mismatch");
                Check(blue.Root != red.Root && blue.Physics.Body != red.Physics.Body && blue.Control != red.Control && blue.Control.Slots != red.Control.Slots, "Custom mirror instances must not share mutable physical/control objects");
                Check(blue.Root.GetComponentsInChildren<MeshRenderer>(true).All(r => r.GetComponent<MeshFilter>().sharedMesh != null)
                    && blue.Root.GetComponentsInChildren<MeshFilter>(true).Any(f => f.sharedMesh.vertexCount > 20), "Actual GLB triangle geometry must reach Native renderers");
                float mass = blue.Root.GetComponentsInChildren<Rigidbody>(true).Sum(b => b.mass);
                Check(Math.Abs(mass - artifact.runtime_entry.mass.reference_total_mass_kg) < .001, "Physical compound mass must match published parts/internal/battery accounting");
                Check(blue.Physics.Weapons.Length == artifact.design.weapon_bindings.Length && blue.Physics.Wheels.Length > 0, "Published wheel and multiple weapon graph was not built");
                foreach (var binding in artifact.design.weapon_bindings) {
                    var weapon = blue.Physics.Weapons.Single(w => w.Slot == binding.slot);
                    Check(weapon.Joint.connectedBody == weapon.Connected && weapon.Body != weapon.Connected && weapon.Probe.Actor == blue.Physics
                        && weapon.Joint.transform.IsChildOf(blue.Root.transform), "Weapon hinge/probe must use its own physical subtree");
                    var registeredDamage = AssemblyRuntimeRegistry.FindDamage(blue.Id, binding.slot);
                    var instance = artifact.design.instances.Single(row => row.instance_id == binding.instance_id);
                    var sourceDamage = trustedParts[instance.part_id].damage_rule;
                    Check(registeredDamage != null && registeredDamage.robot_id == blue.Id && registeredDamage.slot == binding.slot,
                        "Custom damage registration must preserve its own robot identity and actual bound slot");
                    Check(registeredDamage.kind == sourceDamage.kind,
                        "Custom damage kind must follow the bound part's explicit neutral capability");
                    Check(registeredDamage.hp_per_joule == sourceDamage.hp_per_joule && registeredDamage.hp_per_n_s == sourceDamage.hp_per_n_s,
                        "Both custom damage coefficients must exactly inherit the bound part's neutral capability");
                    inheritedKinds.Add(sourceDamage.kind); report.damage_rules_verified++;
                }
                Check(RobotProfiles.Find(blue.Id).Id == blue.Id && RobotProfiles.Find(blue.Id).AttackSlot >= 0, "The actual actions package must resolve the custom robot profile");
                var selectedBinding = artifact.design.weapon_bindings.OrderBy(binding => {
                    var motion = trustedParts[artifact.design.instances.Single(instance => instance.instance_id == binding.instance_id).part_id].motion;
                    return motion.kind == "grip" ? 0 : motion.continuous ? 2 : 1;
                }).ThenBy(binding => binding.slot).FirstOrDefault();
                var expectedAi = selectedBinding == null ? factory.Meta.fallback_ai_profile
                    : trustedParts[artifact.design.instances.Single(instance => instance.instance_id == selectedBinding.instance_id).part_id].ai_profile;
                var actualAi = RobotProfiles.Find(blue.Id);
                Check(typeof(RobotProfile).GetFields().Where(field => field.Name != "Id" && field.Name != "AttackSlot" && field.Name != "SpinSlot")
                    .All(field => Equals(field.GetValue(expectedAi), field.GetValue(actualAi))),
                    "Every AI parameter must follow the selected neutral capability without lookup by provenance");
                Check(blue.Battery.Snapshot().remaining_wh == Math.Min(120, artifact.default_battery.voltage_v * artifact.default_battery.capacity_ah), "A newly registered model may receive its initial budget only once");
                rows.Add(new ModelReport { robot_id = blue.Id, renderers = blue.Root.GetComponentsInChildren<MeshRenderer>(true).Length,
                    colliders = blue.Root.GetComponentsInChildren<Collider>(true).Length, joints = blue.Physics.Weapons.Length, wheels = blue.Physics.Wheels.Length, mass_kg = mass });
            }
            Check(report.damage_rules_verified > 0 && inheritedKinds.SetEquals(new[] { "none", "spin", "swing", "grip" }),
                "Real custom fixtures must verify inheritance for nondamaging, spinning, swinging and grip channels");
            report.passed = true;
        } catch (Exception error) { report.error = error.ToString(); }
        finally { report.robots = rows.ToArray(); }
        string output = Path.Combine(repository, "verification", "custom-native-validation.json"); File.WriteAllText(output, JsonUtility.ToJson(report, true));
        if (!report.passed) throw new InvalidOperationException("Custom Native validation failed: " + JsonUtility.ToJson(report));
        Debug.Log("CUSTOM_NATIVE_VALIDATED " + JsonUtility.ToJson(report));
    }
    public static void Restart()
    {
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        var prior = JsonUtility.FromJson<Report>(File.ReadAllText(Path.Combine(repository, "verification", "custom-native-validation.json")));
        string data = prior.data_directory;
        var beforeBlue = Directory.GetFiles(data, "*_battery_state.json").ToDictionary(Path.GetFileName, p => JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(p)).remaining_wh);
        var beforeRed = Directory.GetFiles(Path.Combine(data, "wars", "red"), "*_battery_state.json").ToDictionary(Path.GetFileName, p => JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(p)).remaining_wh);
        var health = new[] { "roster_target_health.json", "wars/wars_blue_health.json", "wars/wars_red_health.json" }.ToDictionary(p => p, p => AssemblyRuntimeRegistry.Hash(Path.Combine(data, p)));
        EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity"); var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
        bridge.InitializeForData(data); typeof(RosterPlayerBridge).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bridge, null);
        foreach (var pair in beforeBlue) if (JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(Path.Combine(data, pair.Key))).remaining_wh != pair.Value) throw new InvalidOperationException("Cold registration replay increased/changed blue energy " + pair.Key);
        foreach (var pair in beforeRed) if (JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(Path.Combine(data, "wars", "red", pair.Key))).remaining_wh != pair.Value) throw new InvalidOperationException("Cold registration replay increased/changed red energy " + pair.Key);
        foreach (var pair in health) if (AssemblyRuntimeRegistry.Hash(Path.Combine(data, pair.Key)) != pair.Value) throw new InvalidOperationException("Cold registration replay changed HP " + pair.Key);
        var native = JsonUtility.FromJson<AssemblyNativeAck>(File.ReadAllText(Path.Combine(data, "custom_robots", "native.json")));
        if (!bridge.Rounds.HasConfirmedRound || bridge.Robots.Length != 22 || native.robots.Any(r => r.state != "ready")) throw new InvalidOperationException("Cold registration did not restore all twelve physical actors and ready membership");
        var result = new RestartReport { passed = true, checks = beforeBlue.Count + beforeRed.Count + health.Count + 1, unity_version = Application.unityVersion,
            preserved_blue = beforeBlue.Count, preserved_red = beforeRed.Count, count = bridge.Robots.Length, data_directory = data };
        File.WriteAllText(Path.Combine(repository, "verification", "custom-native-restart.json"), JsonUtility.ToJson(result, true));
        Debug.Log("CUSTOM_NATIVE_COLD_RESTART_VALIDATED " + JsonUtility.ToJson(result));
        PreparePendingFixture(repository, data, bridge);
    }
    public static void RecoverPending()
    {
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        var fixture = JsonUtility.FromJson<PendingFixture>(File.ReadAllText(Path.Combine(repository, "verification", "custom-native-pending-fixture.json")));
        string data = fixture.data_directory;
        var before = Directory.GetFiles(data, "*_battery_state.json").Concat(Directory.GetFiles(Path.Combine(data, "wars", "red"), "*_battery_state.json"))
            .ToDictionary(p => p, p => JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(p)).remaining_wh);
        var hp = new[] { "roster_target_health.json", "wars/wars_blue_health.json", "wars/wars_red_health.json" }.ToDictionary(p => p, p => AssemblyRuntimeRegistry.Hash(Path.Combine(data, p)));
        EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity"); var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
        bridge.InitializeForData(data); typeof(RosterPlayerBridge).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bridge, null);
        foreach (var pair in before) if (JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(pair.Key)).remaining_wh != pair.Value) throw new InvalidOperationException("Pending recovery changed an existing participant energy");
        foreach (var pair in hp) if (AssemblyRuntimeRegistry.Hash(Path.Combine(data, pair.Key)) != pair.Value) throw new InvalidOperationException("Pending recovery changed existing HP");
        var native = JsonUtility.FromJson<AssemblyNativeAck>(File.ReadAllText(Path.Combine(data, "custom_robots", "native.json")));
        var guard = JsonUtility.FromJson<AssemblyAdmissionGuard>(File.ReadAllText(Path.Combine(data, "custom_robots", "native_membership.json")));
        var blue = bridge.Robots.Single(r => r.Id == fixture.robot_id); var red = bridge.Wars.RedRobots.Single(r => r.Id == fixture.robot_id);
        if (bridge.Robots.Length != 23 || !bridge.Rounds.HasConfirmedRound || native.robots.Single(r => r.robot_id == fixture.robot_id).state != "ready"
            || !guard.robots.Single(r => r.robot_id == fixture.robot_id).native_ready || blue.Battery.Snapshot().remaining_wh != 120 || red.Battery.Snapshot().remaining_wh != 120)
            throw new InvalidOperationException("Unexposed pending registration could not recover its first initialization");
        string lostPath = Path.Combine(data, fixture.robot_id + "_battery_state.json"); File.Delete(lostPath);
        var locked = new RobotBattery(blue, data, BatteryPolicy.Load(), null, AssemblyRuntimeRegistry.RequiresExisting(blue.Id));
        if (locked.Snapshot().remaining_wh != 0 || string.IsNullOrEmpty(locked.Snapshot().error)) throw new InvalidOperationException("A lost ever-ready checkpoint was incorrectly regranted energy");
        var result = new RestartReport { passed = true, checks = before.Count + hp.Count + 2, unity_version = Application.unityVersion,
            preserved_blue = before.Count / 2, preserved_red = before.Count / 2, count = bridge.Robots.Length, data_directory = data };
        File.WriteAllText(Path.Combine(repository, "verification", "custom-native-pending-recovery.json"), JsonUtility.ToJson(result, true));
        Debug.Log("CUSTOM_NATIVE_PENDING_RECOVERY_VALIDATED " + JsonUtility.ToJson(result));
    }
    static void PreparePendingFixture(string repository, string data, RosterPlayerBridge bridge)
    {
        string root = Path.Combine(data, "custom_robots");
        var registry = JsonUtility.FromJson<AssemblyRegistry>(File.ReadAllText(Path.Combine(root, "registry.json")));
        var artifact = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(root, registry.robots[0].robot_id + ".json")));
        string designId = Guid.NewGuid().ToString(); artifact.robot_id = "custom_" + Guid.Parse(designId).ToString("N") + "_v1";
        artifact.design_id = designId; artifact.design_revision = 1; artifact.runtime_entry.id = artifact.robot_id;
        string artifactPath = Path.Combine(root, artifact.robot_id + ".json"); File.WriteAllText(artifactPath, JsonUtility.ToJson(artifact));
        var entry = new AssemblyRegistryRow { robot_id = artifact.robot_id, design_id = designId, design_revision = 1, publication_sha256 = AssemblyRuntimeRegistry.Hash(artifactPath) };
        registry.robots = registry.robots.Concat(new[] { entry }).ToArray(); registry.revision++;
        AssemblyRuntimeRegistry.Write(Path.Combine(root, "registry.json"), registry);
        var guard = JsonUtility.FromJson<AssemblyAdmissionGuard>(File.ReadAllText(Path.Combine(root, "native_membership.json")));
        guard.robots = guard.robots.Concat(new[] { new AssemblyAdmissionRow { robot_id = entry.robot_id, design_id = designId, design_revision = 1,
            publication_sha256 = entry.publication_sha256, native_ready = false } }).ToArray();
        guard.member_sets = guard.member_sets.Concat(new[] { new AssemblyMemberSet { ids = bridge.Robots.Select(r => r.Id).ToArray() } }).ToArray();
        AssemblyRuntimeRegistry.Write(Path.Combine(root, "native_membership.json"), guard);
        File.WriteAllText(Path.Combine(repository, "verification", "custom-native-pending-fixture.json"), JsonUtility.ToJson(new PendingFixture { data_directory = data, robot_id = entry.robot_id }, true));
    }
    [Serializable] sealed class PendingFixture { public string data_directory, robot_id; }
    [Serializable] sealed class RestartReport { public bool passed; public int checks, preserved_blue, preserved_red, count; public string unity_version, data_directory; }
    static void Init(RosterRobot robot, string directory, BatteryPolicy policy) { robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot; robot.Battery = new RobotBattery(robot, directory, policy); robot.Physics.Battery = robot.Battery; }
    static void Spend(RobotBattery battery, string session) { battery.ObserveControl(session, true, true); battery.ConsumeStep(.1f, Vector3.right * 100, 0, battery.Robot.Physics.Weapons); battery.SuspendPower(session); }
    static void DebitHp(TargetHealthRuntime health, double damage) {
        var rule = DamagePolicy.Load().weapons.First(r => r.kind == "spin");
        double nominal = damage / DamagePolicy.WeaponDamageScale;
        typeof(TargetHealthRuntime).GetMethod("Stage", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(health, new object[] { rule, nominal, damage, 50d, 3d, 120d }); health.EndScene();
    }
}
