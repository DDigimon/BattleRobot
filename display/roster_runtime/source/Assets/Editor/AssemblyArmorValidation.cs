using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class AssemblyArmorValidation
{
    [Serializable] sealed class SelectionFile { public string robot_id; public long revision; public double updated_at; }
    [Serializable] sealed class ModelResult { public string robot_id; public double mass_kg, max_hp; }
    [Serializable] sealed class Report
    {
        public bool passed;
        public int checks, legacy_batteries_preserved, legacy_hp_preserved, registered_models, canonical_variants;
        public string unity_version, error, data_directory, materials_sha256;
        public double maximum_hp, hp_after_1100_damage, red_hp_after_reselect, hp_after_new_round, attached_weapon_mass_kg, full_hp_percent, partial_hp_percent;
        public ModelResult[] models;
        public string scope = "Actual Native registry, independently derived material masses/HP and real Rigidbody mass graphs. Scoped ledger damage is injected only in disposable Editor data to test >1000 debits, mirror identity, Ready rebind, cold restore, missing/corrupt guards and explicit-round recovery. Physical collision damage remains a separate Linux probe.";
    }
    static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    public static void Run()
    {
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        string fixtures = Path.Combine(repository, "verification", "assembly-armor-native-fixtures");
        string work = Path.Combine(repository, "verification", "assembly-armor-native-test-" + Guid.NewGuid().ToString("N"));
        string data = Path.Combine(work, "data"); Directory.CreateDirectory(data);
        var report = new Report { unity_version = Application.unityVersion, data_directory = data, materials_sha256 = AssemblyArmorPolicy.DefaultsSha256 };
        void Check(bool value, string reason) { report.checks++; if (!value) throw new InvalidOperationException(reason); }
        void Near(double value, double expected, string reason) => Check(Math.Abs(value - expected) < .000001, reason + ": " + value + " vs " + expected);
        void Tick(RosterPlayerBridge bridge) => typeof(RosterPlayerBridge).GetMethod("Update", Private).Invoke(bridge, null);
        Dictionary<string, TargetHealthRuntime> Health(WarsBattleRuntime wars, string side) =>
            (Dictionary<string, TargetHealthRuntime>)typeof(WarsBattleRuntime).GetField(side == "blue" ? "_blueArmorHp" : "_redArmorHp", Private).GetValue(wars);
        try {
            foreach (string name in new[] { "assembly_runtime_catalogue.json", "assembly_parts_runtime.json", "assembly_materials.json" })
                File.Copy(Path.Combine(repository, "display", name), Path.Combine(work, name));
            EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
            var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
            bridge.InitializeForData(data); bridge.Wars.Tick(Now());
            Check(bridge.Robots.Length == 10 && bridge.Rounds.HasConfirmedRound, "Material validation must begin with the confirmed old ten");
            var beforeBatteries = Directory.GetFiles(data, "*_battery_state.json").Concat(Directory.GetFiles(Path.Combine(data, "wars", "red"), "*_battery_state.json"))
                .ToDictionary(p => p, p => JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(p)).remaining_wh);
            string[] legacyFiles = { "roster_target_health.json", "wars/wars_blue_health.json", "wars/wars_red_health.json" };
            var beforeHealth = legacyFiles.ToDictionary(p => p, p => AssemblyRuntimeRegistry.Hash(Path.Combine(data, p)));
            string roundBefore = AssemblyRuntimeRegistry.Hash(Path.Combine(data, "roster_round_ack.json"));
            string publication = Path.Combine(data, "custom_robots"); Directory.CreateDirectory(publication);
            foreach (string source in Directory.GetFiles(Path.Combine(fixtures, "data", "custom_robots"))) File.Copy(source, Path.Combine(publication, Path.GetFileName(source)));
            Tick(bridge);
            var registry = JsonUtility.FromJson<AssemblyRegistry>(File.ReadAllText(Path.Combine(publication, "registry.json")));
            var ack = JsonUtility.FromJson<AssemblyNativeAck>(File.ReadAllText(Path.Combine(publication, "native.json")));
            Check(registry.robots.Length == 4 && ack.robots.Length == 4 && ack.robots.All(r => r.state == "ready" && r.error == ""), "All four material variants must hot-register with durable per-robot HP: " + JsonUtility.ToJson(ack));
            Check(bridge.Robots.Length == 14 && bridge.Wars.RedRobots.Length == 14 && bridge.Rounds.CompletedRevision == 0, "Registration must append both physical sides without creating a round");
            Check(roundBefore != AssemblyRuntimeRegistry.Hash(Path.Combine(data, "roster_round_ack.json")), "Membership ACK must actually expand");
            foreach (var pair in beforeBatteries) { Near(JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(pair.Key)).remaining_wh, pair.Value, "Registration changed an old battery"); report.legacy_batteries_preserved++; }
            foreach (var pair in beforeHealth) { Check(AssemblyRuntimeRegistry.Hash(Path.Combine(data, pair.Key)) == pair.Value, "Registration changed existing HP: " + pair.Key); report.legacy_hp_preserved++; }
            var artifacts = registry.robots.Select(row => JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(publication, row.robot_id + ".json")))).OrderBy(a => a.design_revision).ToArray();
            var blue = Health(bridge.Wars, "blue"); var red = Health(bridge.Wars, "red"); var models = new List<ModelResult>();
            foreach (var artifact in artifacts) {
                var robot = bridge.Robots.Single(r => r.Id == artifact.robot_id);
                Check(RuntimeRoster.Load().Find(robot.Id).HasArmorHealth, "Only a validated v4 recipe may use scoped armor health");
                Check(AssemblyRuntimeRegistry.RequiresExisting(robot.Id), "The lifecycle checks require a genuinely admitted ever-ready model");
                Check(Math.Abs(robot.Battery.TotalMass - artifact.runtime_entry.mass.reference_total_mass_kg) < .001, "Material mass did not reach the real Rigidbody graph");
                Near(blue[robot.Id].Snapshot().max_hp, artifact.runtime_entry.max_hp, "Blue maximum HP disagrees with its published profile");
                Near(red[robot.Id].Snapshot().max_hp, artifact.runtime_entry.max_hp, "Red maximum HP disagrees with its published profile");
                Near(blue[robot.Id].Snapshot().hp, artifact.runtime_entry.max_hp, "A newly admitted model did not receive its one-time HP initialization");
                Check(blue[robot.Id].Snapshot().percent == 100 && red[robot.Id].Snapshot().percent == 100,
                    "A full fractional-maximum HP snapshot must report exactly100 percent on both sides");
                models.Add(new ModelResult { robot_id = robot.Id, mass_kg = robot.Battery.TotalMass, max_hp = artifact.runtime_entry.max_hp });
            }
            report.models = models.ToArray(); report.registered_models = models.Count;
            Check(models[1].mass_kg > models[0].mass_kg && models[1].max_hp > models[0].max_hp && models[2].max_hp > models[1].max_hp,
                "Material and armor size must change physical mass and maximum HP");
            var custom = typeof(RosterPlayerBridge).GetField("_custom", Private).GetValue(bridge);
            var factory = (AssemblyRuntimeFactory)typeof(AssemblyRuntimeRegistry).GetField("_factory", Private).GetValue(custom);
            string canonical = Path.Combine(fixtures, "canonical", "data", "custom_robots");
            if (Directory.Exists(canonical)) foreach (string path in Directory.GetFiles(canonical, "custom_*.json")) {
                factory.Validate(JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(path))); report.canonical_variants++;
            }
            Check(report.canonical_variants == 6, "All six independently generated Al/steel/titanium/size/no-armor/mixed variants must validate");
            void Reject(Action<AssemblyArtifact> change, string reason) {
                var artifact = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(publication, artifacts[2].robot_id + ".json"))); change(artifact);
                bool rejected = false; try { factory.Validate(artifact); } catch (InvalidDataException) { rejected = true; }
                Check(rejected, reason);
            }
            Reject(a => a.runtime_entry.max_hp += .001, "Forged maximum HP bypassed Native independent derivation");
            Reject(a => a.runtime_entry.mass.reference_total_mass_kg += .001, "Forged total mass bypassed Native independent derivation");
            Reject(a => a.design.instances.First(i => i.armor_material == "steel").armor_material = "wood", "An unknown armor material was admitted");
            Reject(a => a.design.instances.First(i => i.armor_material == "steel").armor_material = null, "Missing required armor material was admitted");
            Reject(a => a.design.instances.First(i => i.part_id == "P-0041").armor_material = "steel", "Weapon geometry incorrectly gained an armor material override");
            var attached = bridge.Robots.Single(r => r.Id == artifacts[3].robot_id);
            var plate = artifacts[3].design.instances.Single(i => i.part_id == "P-0035");
            double expectedWeapon = 12.67 + 4.36 * Math.Pow(plate.scale, 3) * 7850 / 2700;
            report.attached_weapon_mass_kg = attached.Physics.Weapons.Single(w => w.Slot == 0).Body.mass;
            Check(Math.Abs(report.attached_weapon_mass_kg - expectedWeapon) < .001, "Material-weighted attached armor must reach its moving weapon body");

            var strong = artifacts[2]; string id = strong.robot_id; report.maximum_hp = strong.runtime_entry.max_hp;
            var rule = DamagePolicy.Load().Find("hypno_disc", 0);
            void Debit(TargetHealthRuntime health, double amount) {
                double nominal = amount / DamagePolicy.WeaponDamageScale;
                typeof(TargetHealthRuntime).GetMethod("Stage", Private).Invoke(health, new object[] { rule, nominal, amount, 50d, 3d, 300d }); health.EndScene();
            }
            report.full_hp_percent = blue[id].Snapshot().percent;
            Debit(blue[id], 1100); Debit(red[id], 100);
            report.hp_after_1100_damage = blue[id].Snapshot().hp;
            report.partial_hp_percent = blue[id].Snapshot().percent;
            Check(report.partial_hp_percent > 0 && report.partial_hp_percent < 100
                && Math.Abs(report.partial_hp_percent - 100 * (report.hp_after_1100_damage / strong.runtime_entry.max_hp)) < .000000001,
                "Partial fractional-maximum HP percentage must stay inside0..100 and match its balance");
            Check(red[id].Snapshot().percent > 0 && red[id].Snapshot().percent < 100,
                "The mirror partial HP percentage must stay inside0..100");
            Near(report.hp_after_1100_damage, strong.runtime_entry.max_hp - 1100, "HP above the old1000 ceiling must accept and persist a1100HP debit");
            Near(blue[id].Snapshot().last_hit.damage_hp, 1100, "A valid large debit was truncated to legacy HP");
            Near(red[id].Snapshot().hp, strong.runtime_entry.max_hp - 100, "Mirror HP must use a separate ledger");
            string hpPath(string side, string robot) => Path.Combine(data, "wars", "health", side, robot + ".json");
            string guardPath(string side, string robot) => Path.Combine(data, "wars", "health", side, robot + ".guard.json");
            TargetHealthRuntime Reload(string side, AssemblyArtifact artifact) {
                var value = new TargetHealthRuntime(bridge.PhysicsScene, bridge.Rounds, Path.Combine(data, "wars"), side, artifact.robot_id, artifact.runtime_entry.max_hp, true);
                value.PollRound(); return value;
            }
            string beforeState = AssemblyRuntimeRegistry.Hash(hpPath("blue", id)), beforeGuard = AssemblyRuntimeRegistry.Hash(guardPath("blue", id));
            var restored = Reload("blue", strong);
            Near(restored.Snapshot().hp, report.hp_after_1100_damage, "Same-round cold restore refilled armor HP");
            Check(AssemblyRuntimeRegistry.Hash(hpPath("blue", id)) == beforeState && AssemblyRuntimeRegistry.Hash(guardPath("blue", id)) == beforeGuard,
                "Same-round restore rewrote a valid HP checkpoint/guard");
            AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_selection.json"), new SelectionFile { robot_id = id, revision = 1, updated_at = Now() });
            string match = Guid.NewGuid().ToString(), connection = Guid.NewGuid().ToString();
            var intent = new WarsIntent { version = 1, revision = 1, match_id = match, blue_robot_id = id, red_robot_id = id, selection_revision = 1,
                round_revision = 0, round_id = "initial", algorithm = "hybrid", started = false, updated_at = Now() };
            AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_wars.json"), intent);
            AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_wars_connection.json"), new WarsConnection { match_id = match, session_id = connection, revision = 1, seq = 1,
                connected = true, updated_at = Now(), sent_at = Now(), valid_until = Now() + 2 });
            Tick(bridge);
            var bound = bridge.Wars.Snapshot();
            Check(bound.phase == "ready" && bound.error == "" && bound.participants.blue.robot_id == id && bound.participants.red.robot_id == id,
                "The actual Ready binding did not select both scoped armor subjects: " + JsonUtility.ToJson(bound));
            Near(bound.participants.blue.hp.hp, report.hp_after_1100_damage, "Ready binding healed blue");
            intent.revision++; intent.red_robot_id = artifacts[0].robot_id; intent.updated_at = Now(); AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_wars.json"), intent); Tick(bridge);
            Near(bridge.Wars.Snapshot().participants.red.hp.max_hp, artifacts[0].runtime_entry.max_hp, "Choosing another Ready red robot retained the wrong maximum HP");
            intent.revision++; intent.red_robot_id = id; intent.updated_at = Now(); AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_wars.json"), intent); Tick(bridge);
            report.red_hp_after_reselect = bridge.Wars.Snapshot().participants.red.hp.hp;
            Near(report.red_hp_after_reselect, strong.runtime_entry.max_hp - 100, "Unselecting/reselecting the same robot refilled its HP");
            Near(bridge.Wars.Snapshot().participants.blue.hp.hp, report.hp_after_1100_damage, "Changing the opponent healed blue");

            File.Copy(hpPath("blue", id), hpPath("red", id), true); File.Copy(guardPath("blue", id), guardPath("red", id), true);
            var wrongSide = Reload("red", strong);
            Check(wrongSide.Snapshot().hp == 0 && wrongSide.Snapshot().error != "", "A copied mirror checkpoint/guard bypassed the side binding");
            File.Delete(hpPath("blue", artifacts[0].robot_id)); File.Delete(guardPath("blue", artifacts[0].robot_id));
            var missing = Reload("blue", artifacts[0]);
            Check(missing.Snapshot().hp == 0 && missing.Snapshot().error != "", "Deleting both ever-ready HP files regranted full health");
            var badGuard = JsonUtility.FromJson<HealthGuard>(File.ReadAllText(guardPath("blue", artifacts[1].robot_id))); badGuard.max_hp += 1;
            AssemblyRuntimeRegistry.Write(guardPath("blue", artifacts[1].robot_id), badGuard);
            var corrupted = Reload("blue", artifacts[1]);
            Check(corrupted.Snapshot().hp == 0 && corrupted.Snapshot().error != "", "A forged maximum in the durable guard was accepted");

            string nextRound = Guid.NewGuid().ToString();
            AssemblyRuntimeRegistry.Write(Path.Combine(data, "roster_round.json"), new RoundIntent { revision = 1, round_id = nextRound, robot_id = id,
                selection_revision = 1, battery_revision = 0, updated_at = Now(), physics_reset_required = true, reset_version = 1, previous_round_ids = Array.Empty<string>() });
            System.Threading.Thread.Sleep(150); Tick(bridge);
            Check(bridge.Rounds.HasConfirmedRound && bridge.Rounds.CompletedRevision == 1 && bridge.Rounds.CompletedId == nextRound,
                "The real coordinator did not authorize and acknowledge a new round: " + bridge.Rounds.Error);
            foreach (var artifact in artifacts) foreach (string side in new[] { "blue", "red" }) {
                var health = Health(bridge.Wars, side)[artifact.robot_id];
                Near(health.Snapshot().hp, artifact.runtime_entry.max_hp, "A legitimate new round did not fill this exact robot's own maximum");
                Check(health.DurableRound(1, nextRound), "A new-round scoped HP checkpoint/guard is not durable");
            }
            report.hp_after_new_round = blue[id].Snapshot().hp;
            Debit(blue[id], 7); double finalHp = blue[id].Snapshot().hp;
            Check(blue[id].PrepareExplicitRound(1, nextRound), "Same-round receipt replay was not acknowledged");
            Near(blue[id].Snapshot().hp, finalHp, "Replaying an already completed round healed HP");
            report.passed = true;
        } catch (Exception error) { report.error = error.ToString(); }
        string output = Path.Combine(repository, "verification", "assembly-armor-native-validation.json");
        File.WriteAllText(output, JsonUtility.ToJson(report, true) + "\n");
        if (report.passed) Debug.Log("ASSEMBLY_ARMOR_VALIDATED " + JsonUtility.ToJson(report));
        else Debug.LogError("ASSEMBLY_ARMOR_VALIDATION_FAILED " + JsonUtility.ToJson(report));
        EditorApplication.Exit(report.passed ? 0 : 1);
    }
}
