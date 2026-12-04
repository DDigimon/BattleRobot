using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DGRobotWar.Roster;
using DGRobotWar.RosterPreview;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

// Disposable integration checks for Native persistence and energy authority.
// Live authored-robot contact/AI checks are run separately in the isolated player.
public static class CoreWarsValidation
{
    [Serializable] sealed class Report {
        public bool passed;
        public string unity_version, error, scope = "Disposable actual Rigidbody energy consumption; stable match power resumes and checkpoint reloads; mirror battery isolation; dual scoped health guards; ten-member ACK and explicit round reset. Authored robot collision damage is a separate live-player check.";
        public int checks, global_ack_count, damage_rules, distinct_spin_damage_rates;
        public double blue_energy_before, red_energy_before, blue_energy_after, red_energy_after, blue_resume_wh, red_resume_wh;
        public float blue_travel_m, red_travel_m;
    }
    public static void Run()
    {
        EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
        var bridge = Object.FindFirstObjectByType<RosterPlayerBridge>();
        Verify(bridge);
    }
    public static void Verify(RosterPlayerBridge bridge)
    {
        string folder = Path.GetFullPath(Path.Combine(Application.dataPath, "../../core-validation-data-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(folder);
        var report = new Report { unity_version = Application.unityVersion };
        var preview = EditorSceneManager.NewPreviewScene();
        preview.name = "WARS disposable persistence and physical energy validation";
        void Check(bool value, string reason) { report.checks++; if (!value) throw new InvalidOperationException(reason); }
        try {
            Check(bridge != null && bridge.Robots.Length == 10 && bridge.Wars != null && bridge.Wars.RedRobots.Length == 10,
                "The production scene must have exactly ten blue and ten independent red actors");
            var policy = BatteryPolicy.Load();
            var robots = RuntimeRoster.Load().robots.Select(row => Fixture(row.id, preview)).ToArray();
            foreach (var r in robots) { r.Battery = new RobotBattery(r, folder, policy); r.Physics.Battery = r.Battery; }
            var rounds = new RoundCoordinator(robots, folder);
            Check(rounds.HasConfirmedRound && rounds.CompletedRevision == 0, "Disposable initial round must be confirmed: " + rounds.Error + "; sample=" + JsonUtility.ToJson(robots[0].Battery.Snapshot()));
            var ack = JsonUtility.FromJson<RoundAck>(File.ReadAllText(Path.Combine(folder, "roster_round_ack.json")));
            report.global_ack_count = ack.robot_count;
            Check(ack.robot_count == 10 && ack.robot_ids.Distinct().Count() == 10, "Red participants must never expand the global ACK to twenty");
            var blue = robots.Single(r => r.Id == "behemoth");
            var red = Fixture("behemoth", preview);
            red.Battery = new RobotBattery(red, folder, policy, Path.Combine(folder, "wars", "red"));
            red.Battery.Rounds = rounds; red.Physics.Battery = red.Battery;
            Check(red.Battery.JoinParticipantRound(0, "initial"), "New red participant must join without global roster membership changes");
            report.blue_energy_before = blue.Battery.Snapshot().remaining_wh;
            report.red_energy_before = red.Battery.Snapshot().remaining_wh;
            string match = Guid.NewGuid().ToString(), blueSession = "wars:" + match + ":blue", redSession = "wars:" + match + ":red";
            blue.Battery.ObserveControl(blueSession, true, true); red.Battery.ObserveControl(redSession, true, true);
            Check(blue.Battery.Powered && red.Battery.Powered, "Both physical actors must power from separate match sessions");
            Check(Math.Abs(blue.Battery.Snapshot().remaining_wh - (report.blue_energy_before - .25)) < 1e-9
                && Math.Abs(red.Battery.Snapshot().remaining_wh - (report.red_energy_before - .25)) < 1e-9,
                "Each side must debit one startup, including a mirror match");
            blue.Root.SetActive(true); red.Root.SetActive(true);
            blue.Physics.Body.position = new Vector3(-2, .5f, 0); red.Physics.Body.position = new Vector3(2, .5f, 0);
            blue.SubmitDrive(Vector2.up); red.SubmitDrive(Vector2.up);
            Vector3 blueStart = blue.Physics.Body.position, redStart = red.Physics.Body.position;
            var physicalWorld = preview.GetPhysicsScene();
            for (int step = 0; step < 100; step++) {
                Vector3 a = Vector3.right * 100, b = Vector3.left * 100;
                Check(blue.Battery.ConsumeStep(.01f, a, 0, Array.Empty<PhysicsWeapon>())
                    && red.Battery.ConsumeStep(.01f, b, 0, Array.Empty<PhysicsWeapon>()), "Real movement energy must remain finite on both sides");
                blue.Physics.Body.AddForce(a); red.Physics.Body.AddForce(b); physicalWorld.Simulate(.01f);
            }
            report.blue_travel_m = Vector3.Distance(blueStart, blue.Physics.Body.position);
            report.red_travel_m = Vector3.Distance(redStart, red.Physics.Body.position);
            report.blue_energy_after = blue.Battery.Snapshot().remaining_wh; report.red_energy_after = red.Battery.Snapshot().remaining_wh;
            Check(report.blue_travel_m > .1f && report.red_travel_m > .1f, "Both independent actual rigidbodies must move");
            Check(report.blue_energy_after < report.blue_energy_before - .25 && report.red_energy_after < report.red_energy_before - .25,
                "Both batteries must consume actual simulated movement work");
            blue.Battery.SuspendPower(blueSession); red.Battery.SuspendPower(redSession);
            Check(!blue.Battery.Powered && !red.Battery.Powered, "Suspending must stop idle electrical consumption");
            blue.Battery.ObserveControl(blueSession, true, true); red.Battery.ObserveControl(redSession, true, true);
            report.blue_resume_wh = blue.Battery.Snapshot().remaining_wh; report.red_resume_wh = red.Battery.Snapshot().remaining_wh;
            Check(report.blue_resume_wh == report.blue_energy_after && report.red_resume_wh == report.red_energy_after,
                "A resumed match must not pay startup again");
            Check(blue.Battery.Save(true) && red.Battery.Save(true), "Both participant checkpoints must persist");
            blue.Battery = new RobotBattery(blue, folder, policy); blue.Battery.Rounds = rounds;
            red.Battery = new RobotBattery(red, folder, policy, Path.Combine(folder, "wars", "red")); red.Battery.Rounds = rounds;
            blue.Battery.ObserveControl(blueSession, true, true); red.Battery.ObserveControl(redSession, true, true);
            Check(blue.Battery.Snapshot().remaining_wh == report.blue_resume_wh && red.Battery.Snapshot().remaining_wh == report.red_resume_wh,
                "Native reload must retain Wh and the stable startup fence");
            red.Battery.ConsumeStep(.1f, Vector3.right * 400, 10, Array.Empty<PhysicsWeapon>());
            Check(blue.Battery.Snapshot().remaining_wh == report.blue_resume_wh
                && red.Battery.Snapshot().remaining_wh < report.red_resume_wh, "Mirror energy files must never alias");
            var blueView = new GameObject("blue observer").AddComponent<PhysicsDebugScene>(); SceneManager.MoveGameObjectToScene(blueView.gameObject, preview);
            var redView = new GameObject("red observer").AddComponent<PhysicsDebugScene>(); SceneManager.MoveGameObjectToScene(redView.gameObject, preview);
            blueView.BindBattle(blue.Physics, red, bridge.Arena); redView.BindBattle(red.Physics, blue, bridge.Arena);
            var blueHp = new TargetHealthRuntime(redView, rounds, folder, "blue");
            var redHp = new TargetHealthRuntime(blueView, rounds, folder, "red");
            blueHp.PollRound(); redHp.PollRound();
            Check(blueHp.Snapshot().hp == 1000 && redHp.Snapshot().hp == 1000, "Initial participant HP must be independently guarded");
            // Simulate an already committed Native hit, then reload through the
            // production validator. No test-only damage API enters the Player.
            var statePath = Path.Combine(folder, "wars_blue_health.json");
            var saved = JsonUtility.FromJson<HealthCheckpoint>(File.ReadAllText(statePath));
            saved.hp = 975; File.WriteAllText(statePath, JsonUtility.ToJson(saved));
            blueHp = new TargetHealthRuntime(redView, rounds, folder, "blue"); blueHp.PollRound();
            Check(blueHp.Snapshot().hp == 975 && redHp.Snapshot().hp == 1000, "Health reload must retain each participant independently");
            // One observer can commit fatal damage before the other observer
            // commits its hit from the same step, including at the time limit.
            // Exercise the actual Native flush and winner transaction.
            var fixtureRoot = new GameObject("Disposable WARS finish coordinator");
            fixtureRoot.SetActive(false); SceneManager.MoveGameObjectToScene(fixtureRoot, preview);
            var fixtureBridge = fixtureRoot.AddComponent<RosterPlayerBridge>(); fixtureBridge.enabled = false;
            var runtime = fixtureRoot.AddComponent<WarsBattleRuntime>();
            typeof(WarsBattleRuntime).GetProperty("Blue").SetValue(runtime, blue);
            typeof(WarsBattleRuntime).GetProperty("Red").SetValue(runtime, red);
            void Set(string name, object value) => typeof(WarsBattleRuntime).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, value);
            Set("_blueHp", blueHp); Set("_redHp", redHp); Set("_bridge", fixtureBridge); Set("_rounds", rounds);
            Set("_phase", "running"); Set("_checkpoint", Path.Combine(folder, "dual-ko-checkpoint.json"));
            Set("_state", new WarsCheckpoint { version = 1, started = true, match_id = match, start_id = Guid.NewGuid().ToString(),
                blue_robot_id = blue.Id, red_robot_id = red.Id, algorithm = "hfsm", round_id = "initial", round_revision = 0,
                active_microseconds = 180_000_000,
                blue_bodies = Array.Empty<WarsBodyPose>(), red_bodies = Array.Empty<WarsBodyPose>() });
            var stage = typeof(TargetHealthRuntime).GetMethod("Stage", BindingFlags.Instance | BindingFlags.NonPublic);
            var spin = DamagePolicy.Load().weapons.First(rule => rule.kind == "spin");
            double lethalFixtureDamage = 1001d / DamagePolicy.WeaponDamageScale;
            stage.Invoke(blueHp, new object[] { spin, lethalFixtureDamage, 1000d, 50d, 3d, 120d });
            stage.Invoke(redHp, new object[] { spin, lethalFixtureDamage, 1000d, 50d, 3d, 120d });
            redHp.EndScene();
            float priorScale = Time.timeScale;
            SimulationMode priorSimulation = Physics.simulationMode;
            blue.Physics.enabled = red.Physics.enabled = true;
            try {
                typeof(WarsBattleRuntime).GetMethod("CheckOutcome", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(runtime, null);
            } finally {
                blue.Physics.enabled = red.Physics.enabled = false;
                Time.timeScale = priorScale;
                Physics.simulationMode = priorSimulation;
            }
            var outcome = runtime.Snapshot();
            Check(outcome.terminal && outcome.winner_side == "draw" && outcome.end_reason == "both_disabled" && !outcome.judging_required
                && blueHp.Snapshot().hp == 0 && redHp.Snapshot().hp == 0,
                "Simultaneous pending fatal hits must flush both checkpoints before choosing draw");
            File.Delete(statePath);
            blueHp = new TargetHealthRuntime(redView, rounds, folder, "blue"); blueHp.PollRound();
            Check(blueHp.Snapshot().hp == 0 && blueHp.Snapshot().error.Length > 0, "Missing HP checkpoint with a surviving guard must fail closed, never heal");
            string nextRound = Guid.NewGuid().ToString();
            Check(blueHp.PrepareExplicitRound(1, nextRound) && redHp.PrepareExplicitRound(1, nextRound)
                && blueHp.DurableRound(1, nextRound) && redHp.DurableRound(1, nextRound), "A newer explicit round may durably restore both HP guards");
            Check(blue.Battery.ApplyExplicitRound(1, nextRound) && red.Battery.ApplyExplicitRound(1, nextRound), "Explicit new round may refill each independent participant");
            Check(blue.Battery.Snapshot().remaining_wh == blue.Battery.Snapshot().capacity_wh
                && red.Battery.Snapshot().remaining_wh == red.Battery.Snapshot().capacity_wh, "Round reset must refill to each configured capacity");
            Check(!blue.Battery.ApplyExplicitRound(0, "initial") && !red.Battery.ApplyExplicitRound(0, "initial"), "Older round authorization cannot replay a refill");
            string redState = Path.Combine(folder, "wars", "red", "behemoth_battery_state.json");
            File.Delete(redState);
            var missingRed = new RobotBattery(red, folder, policy, Path.Combine(folder, "wars", "red"), true);
            Check(missingRed.Snapshot().remaining_wh == 0 && missingRed.Snapshot().error.Length > 0,
                "A participant initialization guard must fence a lost red checkpoint without granting energy again");
            var damage = DamagePolicy.Load();
            Check(damage.weapons.Where(rule => rule.robot_id == "behemoth" || rule.robot_id == "chaos2").All(rule => rule.kind == "none" && rule.hp_per_joule == 0 && rule.hp_per_n_s == 0),
                "Push/lift/flipper rules must retain zero direct damage");
            Check(damage.weapons.Any(rule => rule.kind == "spin" && rule.hp_per_joule > 0) && damage.cap_to_joint_kinetic_energy,
                "Spinner damage must use the shared actual kinetic-energy budget");
            Check(damage.weapons.Where(rule => rule.kind == "none").All(rule => rule.hp_per_joule == 0 && rule.hp_per_n_s == 0),
                "Every nondamaging push/lift channel must remain exactly zero");
            var spinners = damage.weapons.Where(rule => rule.kind == "spin").ToArray();
            Check(spinners.All(rule => rule.hp_per_joule > 0 && rule.hp_per_n_s == 0),
                "Every spinner must use positive contact-energy damage without force-time damage");
            Check(damage.weapons.Where(rule => rule.kind == "swing").All(rule => rule.hp_per_joule > 0 && rule.hp_per_n_s == 0),
                "Swing weapons must use positive contact-energy damage without force-time damage");
            var grips = damage.weapons.Where(rule => rule.kind == "grip").ToArray();
            Check(grips.Length > 0 && grips.All(rule => rule.hp_per_joule == 0 && rule.hp_per_n_s > 0),
                "Grip weapons must use positive force-time damage without contact-energy damage");
            report.damage_rules = damage.weapons.Length;
            report.distinct_spin_damage_rates = spinners.Select(rule => rule.hp_per_joule).Distinct().Count();
            Check(spinners.Length > 1 && report.distinct_spin_damage_rates > 1,
                "Spinner balance must distinguish at least two trusted weapon energy coefficients");
            // Exact legacy saved shape seen during deployment: actual Pussycat
            // spinner tuning has no later-added grip-force array. Run the real
            // opponent reader against an isolated byte-for-byte fixture copy.
            var legacyRoot = Object.Instantiate(bridge.Wars.RedRobots.Single(r => r.Id == "pussycat").Root);
            legacyRoot.SetActive(false); SceneManager.MoveGameObjectToScene(legacyRoot, preview);
            var legacyRobot = new RosterRobot { Id = "pussycat", Root = legacyRoot,
                Control = legacyRoot.GetComponentInChildren<RosterController>(true), Physics = legacyRoot.GetComponent<PhysicsActor>(),
                Nodes = Array.Empty<Transform>() };
            legacyRobot.Physics.Robot = legacyRobot; legacyRobot.InitializeTuning();
            const string legacyJson = "{\"robot_id\":\"pussycat\",\"revision\":5,\"updated_at\":1795843702.4271498,\"tuning_id\":\"6223b986-9a14-4eae-a1c5-626f6ff3bd0b\",\"values\":{\"drive_speed_m_s\":1.2,\"turn_speed_deg_s\":90,\"weapon_rpm\":[337,0,0,0],\"weapon_cycle_speed\":[1,1,1,1]}}";
            string legacyPath = Path.Combine(folder, "pussycat_tuning.json"); File.WriteAllText(legacyPath, legacyJson);
            Set("_directory", folder);
            typeof(WarsBattleRuntime).GetMethod("ReadRedTuning", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(runtime, new object[] { legacyRobot });
            Check(legacyRobot.AppliedTuning.drive_speed_m_s == 1.2 && legacyRobot.AppliedTuning.turn_speed_deg_s == 90
                && legacyRobot.AppliedTuning.weapon_rpm.SequenceEqual(new[] { 337d, 0d, 0d, 0d })
                && legacyRobot.AppliedTuning.weapon_cycle_speed.SequenceEqual(new[] { 1d, 1d, 1d, 1d })
                && legacyRobot.AppliedTuning.weapon_grip_force_n.SequenceEqual(new[] { 0d, 0d, 0d, 0d })
                && legacyRobot.TuningRevision == 5 && legacyRobot.TuningId == "6223b986-9a14-4eae-a1c5-626f6ff3bd0b",
                "Legacy Pussycat opponent tuning must load through the real reader with every saved value intact");
            Check(File.ReadAllText(legacyPath) == legacyJson, "Legacy normalization must never rewrite the saved JSON");
            Check(!ReferenceEquals(legacyRobot.AppliedTuning.weapon_grip_force_n, legacyRobot.DefaultTuning.weapon_grip_force_n),
                "Compatibility defaults must not alias mutable default tuning arrays");
            var explicitNull = JsonUtility.FromJson<LegacyTuningEnvelope>(legacyJson.Replace("\"weapon_cycle_speed\"", "\"weapon_grip_force_n\":null,\"weapon_cycle_speed\""));
            string explicitNullJson = legacyJson.Replace("\"weapon_cycle_speed\"", "\"weapon_grip_force_n\":null,\"weapon_cycle_speed\"");
            legacyRobot.NormalizeLegacyTuning(explicitNull.values, explicitNullJson);
            bool invalidNullRejected = false;
            try { legacyRobot.ValidateTuning(explicitNull.values); } catch (InvalidDataException) { invalidNullRejected = true; }
            Check(invalidNullRejected, "Explicitly null grip tuning must remain invalid rather than being silently defaulted");
            var legacyRazer = Fixture("razer", preview);
            var razerValues = legacyRazer.DefaultTuning.Copy(); razerValues.weapon_grip_force_n = null;
            legacyRazer.NormalizeLegacyTuning(razerValues, "{\"values\":{}}");
            Check(razerValues.weapon_grip_force_n.SequenceEqual(new[] { 1000d, 0d, 0d, 0d }),
                "Legacy grip-capable profiles must inherit their own robot's approved grip default");
            VerifyDebugInheritance(bridge, preview, folder, Check);
            VerifyReadyBatteryStart(bridge, preview, folder, Check);
            InputClockValidation.Verify(bridge, preview, folder, Check);
            report.passed = true;
        } catch (Exception error) { report.error = error.ToString(); }
        finally { EditorSceneManager.ClosePreviewScene(preview); Directory.Delete(folder, true); }
        string output = Path.GetFullPath(Path.Combine(Application.dataPath, "../../core-wars-validation.json"));
        File.WriteAllText(output, JsonUtility.ToJson(report, true));
        if (!report.passed) throw new InvalidOperationException("WARS Native core validation failed: " + JsonUtility.ToJson(report));
        Debug.Log("WARS_CORE_VALIDATED " + JsonUtility.ToJson(report));
    }
    static void VerifyDebugInheritance(RosterPlayerBridge authored, Scene preview, string parentDirectory, Action<bool, string> check)
    {
        string folder = Path.Combine(parentDirectory, "debug-handoff"); Directory.CreateDirectory(folder);
        var robots = RuntimeRoster.Load().robots.Select(row => row.id == "razer" || row.id == "pussycat"
            ? CloneConfiguredActor(authored.Robots.Single(r => r.Id == row.id), preview) : Fixture(row.id, preview)).ToArray();
        var policy = BatteryPolicy.Load();
        foreach (var robot in robots) { robot.Battery = new RobotBattery(robot, folder, policy); robot.Physics.Battery = robot.Battery; }
        var blue = robots.Single(r => r.Id == "razer"); var red = robots.Single(r => r.Id == "pussycat");
        Vector3 authoredBluePosition = authored.Robots.Single(r => r.Id == "razer").Physics.Body.transform.position;
        // A selected Player actor stays active through a reset. In an Editor
        // preview world, querying a deactivated Rigidbody can return zero/identity
        // instead of its transform pose, so use the same active lifecycle as Play.
        blue.Root.SetActive(true);
        foreach (var body in blue.Root.GetComponentsInChildren<Rigidbody>(true)) {
            body.position = body.transform.position; body.rotation = body.transform.rotation;
            body.linearVelocity = body.angularVelocity = Vector3.zero; body.PublishTransform();
        }
        Physics.SyncTransforms();
        var rounds = new RoundCoordinator(robots, folder, false);
        var root = new GameObject("Disposable debug inheritance boundary"); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, preview);
        var bridge = root.AddComponent<RosterPlayerBridge>(); bridge.enabled = false; bridge.Robots = robots; bridge.Arena = authored.Arena;
        void SetBridge(string field, object value) => typeof(RosterPlayerBridge).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(bridge, value);
        SetBridge("_active", blue); SetBridge("_directory", folder); SetBridge("_rounds", rounds);
        var target = GameObject.CreatePrimitive(PrimitiveType.Cube); SceneManager.MoveGameObjectToScene(target, preview);
        var targetBody = target.AddComponent<Rigidbody>();
        var view = root.AddComponent<PhysicsDebugScene>(); view.TargetRoot = target; view.TargetBody = targetBody; view.Arena = authored.Arena;
        view.Initialize(folder); view.Select(blue.Physics); view.RoundScope = rounds; bridge.PhysicsScene = view;
        view.Health = new TargetHealthRuntime(view, rounds, folder);
        rounds.ResetForNewRound = request => (RoundResetReceipt)typeof(RosterPlayerBridge).GetMethod("ResetForRound", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(bridge, new object[] { request });
        rounds.RoundCheckpointsDurable = request => view.Health.DurableRound(request.revision, request.round_id);
        rounds.Initialize(); view.Health.PollRound();
        var runtime = root.AddComponent<WarsBattleRuntime>();
        typeof(WarsBattleRuntime).GetProperty("Blue").SetValue(runtime, blue); typeof(WarsBattleRuntime).GetProperty("Red").SetValue(runtime, red);
        void SetRuntime(string field, object value) => typeof(WarsBattleRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, value);
        var blueHp = new TargetHealthRuntime(view, rounds, folder, "blue");
        var redHp = new TargetHealthRuntime(view, rounds, folder, "red");
        blueHp.PollRound(); redHp.PollRound();
        SetRuntime("_bridge", bridge); SetRuntime("_rounds", rounds); SetRuntime("_directory", folder); SetRuntime("_bound", true);
        SetRuntime("_blueHp", blueHp); SetRuntime("_redHp", redHp);
        SetRuntime("_legacyBlueHp", blueHp); SetRuntime("_legacyRedHp", redHp);
        SetRuntime("_checkpoint", Path.Combine(folder, "match-test.json"));
        SetRuntime("_intent", new WarsIntent { version = 1, revision = 1, match_id = Guid.NewGuid().ToString(), start_id = Guid.NewGuid().ToString(),
            blue_robot_id = blue.Id, red_robot_id = red.Id, algorithm = "hybrid", round_id = "initial", round_revision = 0 });
        string blueTuningId = Guid.NewGuid().ToString(), redTuningId = Guid.NewGuid().ToString(), batteryId = Guid.NewGuid().ToString();
        var blueValues = blue.DefaultTuning.Copy(); blueValues.drive_speed_m_s = 2.1; blueValues.turn_speed_deg_s = 135;
        blueValues.weapon_cycle_speed[0] = 2.75; blueValues.weapon_grip_force_n[0] = 1789;
        var redValues = red.DefaultTuning.Copy(); redValues.drive_speed_m_s = 1.7; redValues.turn_speed_deg_s = 111; redValues.weapon_rpm[0] = 337;
        var blueFile = new DebugTuningFixture { robot_id = blue.Id, revision = 7, tuning_id = blueTuningId, values = blueValues, updated_at = UtcNow() };
        var redFile = new DebugTuningFixture { robot_id = red.Id, revision = 8, tuning_id = redTuningId, values = redValues, updated_at = UtcNow() };
        string blueJson = JsonUtility.ToJson(blueFile), redJson = JsonUtility.ToJson(redFile);
        string bluePath = Path.Combine(folder, blue.Id + "_tuning.json"), redPath = Path.Combine(folder, red.Id + "_tuning.json");
        File.WriteAllText(bluePath, blueJson); File.WriteAllText(redPath, redJson);
        var batteryFile = new BatteryProfile { robot_id = blue.Id, revision = 1, battery_id = batteryId, updated_at = UtcNow(),
            values = new BatteryValues { voltage_v = 30, capacity_ah = 6, mass_kg = 8 } };
        string batteryJson = JsonUtility.ToJson(batteryFile); string batteryPath = Path.Combine(folder, blue.Id + "_battery.json");
        File.WriteAllText(batteryPath, batteryJson);
        SetBridge("_nextTuningCheck", Time.realtimeSinceStartupAsDouble + .1);
        typeof(RosterPlayerBridge).GetMethod("ReadTuning", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(bridge, new object[] { false });
        check(!SameTuning(blue.AppliedTuning, blueValues), "The ordinary100ms poll must still be pending in the start-race fixture");
        typeof(RobotBattery).GetField("_nextPoll", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(blue.Battery, Time.realtimeSinceStartupAsDouble + .1);
        var start = typeof(WarsBattleRuntime).GetMethod("StartMatch", BindingFlags.Instance | BindingFlags.NonPublic);
        float previousScale = Time.timeScale;
        try {
            start.Invoke(runtime, null);
            var snapshot = runtime.Snapshot();
            check(snapshot.started && snapshot.participants.blue.tuning_revision == 7 && snapshot.participants.blue.tuning_id == blueTuningId
                && snapshot.participants.blue.tuning_error == "" && SameTuning(snapshot.participants.blue.applied_tuning, blueValues),
                "A save inside the normal tuning poll window must be force-applied before the first WARS latch");
            check(snapshot.participants.red.tuning_revision == 8 && snapshot.participants.red.tuning_id == redTuningId
                && SameTuning(snapshot.participants.red.applied_tuning, redValues), "Red telemetry must expose its actual model's saved spinner profile");
            var battery = blue.Battery.Snapshot();
            check(battery.config_revision == 1 && battery.battery_id == batteryId && battery.voltage_v == 30 && battery.capacity_ah == 6
                && battery.battery_mass_kg == 8 && battery.remaining_wh == 120,
                "Forced battery polling must apply saved configuration without silently refilling Wh");
            check(File.ReadAllText(bluePath) == blueJson && File.ReadAllText(redPath) == redJson && File.ReadAllText(batteryPath) == batteryJson,
                "Start confirmation must leave all raw debug configuration files unchanged");
            SetRuntime("_state", null); SetRuntime("_phase", "ready");
            var invalidValues = blueValues.Copy(); invalidValues.weapon_grip_force_n[0] = -1;
            blueFile.values = invalidValues; blueFile.revision = 9; File.WriteAllText(bluePath, JsonUtility.ToJson(blueFile));
            SetBridge("_nextTuningCheck", Time.realtimeSinceStartupAsDouble + 100);
            bool rejected = false;
            try { start.Invoke(runtime, null); } catch (TargetInvocationException error) { rejected = error.InnerException is InvalidDataException; }
            check(rejected && !runtime.Started && blue.Battery.Snapshot().remaining_wh == 120 && blue.TuningError.Length > 0,
                "Invalid just-saved blue tuning must fail closed before the started latch or startup debit");
            File.WriteAllText(bluePath, blueJson); bridge.ConfirmBattleConfiguration(blue);
            blue.Battery.ObserveControl("play-debug-fixture", true, true);
            blue.Battery.ConsumeStep(.1f, Vector3.right * 100, 0, blue.Physics.Weapons);
            blue.Battery.SuspendPower("play-debug-fixture");
            double spentWh = blue.Battery.Snapshot().remaining_wh;
            check(spentWh < 120 && blue.Battery.Snapshot().capacity_wh == 180, "Changing debug battery capacity must preserve consumed absolute Wh until an authorized round");
            Vector3 restPosition = authoredBluePosition;
            blue.Physics.Body.position += Vector3.right; blue.Physics.Body.PublishTransform();
            blue.Control.Slots[0].Active = true; blue.Control.Slots[0].Time = .7f;
            var next = new RoundIntent { revision = 1, round_id = Guid.NewGuid().ToString(), robot_id = blue.Id, selection_revision = 0,
                battery_revision = 1, updated_at = UtcNow(), physics_reset_required = true, reset_version = 1, previous_round_ids = Array.Empty<string>() };
            File.WriteAllText(Path.Combine(folder, "roster_round.json"), JsonUtility.ToJson(next));
            rounds.Poll();
            check(rounds.HasConfirmedRound && rounds.CompletedId == next.round_id && rounds.LastResetReceipt.physics_reset_complete,
                "New WARS preparation must use the real explicit ten-robot round/reset transaction");
            check(SameTuning(blue.AppliedTuning, blueValues) && blue.TuningRevision == 7 && blue.TuningId == blueTuningId
                && SameTuning(red.AppliedTuning, redValues), "Authorized pose/weapon reset must preserve drive, turn, RPM, grip and cycle tuning exactly");
            battery = blue.Battery.Snapshot();
            check(battery.voltage_v == 30 && battery.capacity_ah == 6 && battery.battery_mass_kg == 8 && battery.config_revision == 1
                && battery.battery_id == batteryId && battery.remaining_wh == 180,
                "Only the authorized new round may refill Wh while preserving the saved battery configuration");
            var cachedBodies = (Rigidbody[])typeof(RosterRobot).GetField("_bodies", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(blue);
            var cachedPositions = (Vector3[])typeof(RosterRobot).GetField("_bodyPositions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(blue);
            Vector3 cachedRest = cachedPositions[Array.IndexOf(cachedBodies, blue.Physics.Body)];
            check(blue.Root.activeInHierarchy && Vector3.Distance(blue.Physics.Body.position, restPosition) < .0001f
                && !blue.Control.Slots[0].Active && !blue.Physics.GripRequested && !blue.Active(0)
                && Mathf.Abs(blue.Physics.ActualAngle()[0]) < .1f
                && blue.Physics.Body.linearVelocity.sqrMagnitude == 0 && blue.Physics.Body.angularVelocity.sqrMagnitude == 0,
                "New-round preparation must reset physical pose and weapon activation separately from tuning; actual=" + blue.Physics.Body.position.ToString("F6")
                + "; snapshot=" + restPosition.ToString("F6") + "; cached=" + cachedRest.ToString("F6")
                + "; active=" + blue.Active(0) + "; raw_active=" + blue.Control.Slots[0].Active + "; angle=" + blue.Physics.ActualAngle()[0]
                + "; requested=" + blue.Physics.RequestedAngle()[0] + "; proof=" + JsonUtility.ToJson(rounds.LastResetReceipt.robots.Single(r => r.robot_id == blue.Id)));
            check(File.ReadAllText(bluePath) == blueJson && File.ReadAllText(redPath) == redJson && File.ReadAllText(batteryPath) == batteryJson,
                "Round preparation must preserve raw debug configuration files byte-for-byte");
        } finally { Time.timeScale = previousScale; }
    }
    static void VerifyReadyBatteryStart(RosterPlayerBridge authored, Scene preview, string parentDirectory, Action<bool, string> check)
    {
        string folder = Path.Combine(parentDirectory, "ready-profile-start"); Directory.CreateDirectory(folder);
        string firstId = Guid.NewGuid().ToString(), latestId = Guid.NewGuid().ToString();
        string profilePath = Path.Combine(folder, "behemoth_battery.json");
        File.WriteAllText(profilePath, JsonUtility.ToJson(new BatteryProfile { robot_id = "behemoth", revision = 1, battery_id = firstId,
            updated_at = UtcNow(), values = new BatteryValues { voltage_v = 30, capacity_ah = 6, mass_kg = 8 } }));
        var policy = BatteryPolicy.Load();
        var robots = RuntimeRoster.Load().robots.Select(row => Fixture(row.id, preview)).ToArray();
        foreach (var robot in robots) { robot.Battery = new RobotBattery(robot, folder, policy); robot.Physics.Battery = robot.Battery; }
        var rounds = new RoundCoordinator(robots, folder);
        var blue = robots.Single(r => r.Id == "behemoth"); blue.Physics.enabled = true; blue.Root.SetActive(true);
        var red = Fixture("behemoth", preview); red.Battery = new RobotBattery(red, folder, policy, Path.Combine(folder, "red"));
        red.Battery.Rounds = rounds; red.Physics.Battery = red.Battery; red.Battery.JoinParticipantRound(0, "initial");
        var root = new GameObject("Disposable real Ready battery handoff"); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, preview);
        var bridge = root.AddComponent<RosterPlayerBridge>(); bridge.enabled = false; bridge.Robots = robots; bridge.Arena = authored.Arena;
        void SetBridge(string field, object value) => typeof(RosterPlayerBridge).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(bridge, value);
        SetBridge("_active", blue); SetBridge("_directory", folder); SetBridge("_rounds", rounds);
        var target = GameObject.CreatePrimitive(PrimitiveType.Cube); SceneManager.MoveGameObjectToScene(target, preview);
        var mainView = root.AddComponent<PhysicsDebugScene>(); mainView.TargetRoot = target; mainView.TargetBody = target.AddComponent<Rigidbody>();
        mainView.Arena = authored.Arena; mainView.Initialize(folder); mainView.Select(blue.Physics); bridge.PhysicsScene = mainView;
        var blueView = root.AddComponent<PhysicsDebugScene>(); var redView = root.AddComponent<PhysicsDebugScene>();
        var blueHp = new TargetHealthRuntime(redView, rounds, folder, "blue");
        var redHp = new TargetHealthRuntime(blueView, rounds, folder, "red");
        blueView.Health = redHp; redView.Health = blueHp;
        var runtime = root.AddComponent<WarsBattleRuntime>(); runtime.RedRobots = new[] { red };
        void SetRuntime(string field, object value) => typeof(WarsBattleRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, value);
        SetRuntime("_bridge", bridge); SetRuntime("_rounds", rounds); SetRuntime("_directory", folder);
        SetRuntime("_checkpoint", Path.Combine(folder, "match_checkpoint.json")); SetRuntime("_blueView", blueView); SetRuntime("_redView", redView);
        SetRuntime("_blueHp", blueHp); SetRuntime("_redHp", redHp);
        SetRuntime("_legacyBlueHp", blueHp); SetRuntime("_legacyRedHp", redHp);
        SetRuntime("_initialized", true); SetRuntime("_roundParticipantsBound", true);
        string match = Guid.NewGuid().ToString(), connection = Guid.NewGuid().ToString(), session = "wars:" + match + ":blue";
        var intent = new WarsIntent { version = 1, revision = 1, match_id = match, blue_robot_id = blue.Id, red_robot_id = red.Id,
            algorithm = "hybrid", selection_revision = 0, round_revision = 0, round_id = "initial", started = false, start_id = "", updated_at = UtcNow() };
        void WriteConnection(long seq, bool connected) {
            double now = UtcNow(); File.WriteAllText(Path.Combine(folder, "roster_wars_connection.json"), JsonUtility.ToJson(new WarsConnection {
                match_id = match, session_id = connection, revision = 1, seq = seq, connected = connected, updated_at = now, sent_at = now, valid_until = now + 1.8 }));
        }
        float previousScale = Time.timeScale;
        try {
            File.WriteAllText(Path.Combine(folder, "roster_wars.json"), JsonUtility.ToJson(intent)); WriteConnection(1, true); runtime.Tick(UtcNow());
            check(runtime.Phase == "ready" && runtime.Blue == blue && runtime.Red == red && !runtime.Started && !blue.Battery.Powered && !red.Battery.Powered,
                "The regression must enter real BindActors/Ready before changing the battery configuration");
            check((string)typeof(RobotBattery).GetField("_currentSession", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(blue.Battery) == "",
                "An unstarted Ready view must never claim the future stable match power session");
            // Reproduce the deployed preview-only fence and its persisted form:
            // a future session was observed while off, then the saved profile
            // advanced. That key has never paid startup or operated a machine.
            blue.Battery.SuspendPower(session);
            File.WriteAllText(profilePath, JsonUtility.ToJson(new BatteryProfile { robot_id = blue.Id, revision = 2, battery_id = latestId,
                updated_at = UtcNow(), values = new BatteryValues { voltage_v = 36, capacity_ah = 5, mass_kg = 9 } }));
            blue.Battery.PollProfile(true);
            blue.Battery = new RobotBattery(blue, folder, policy); blue.Battery.Rounds = rounds; blue.Physics.Battery = blue.Battery;
            var poisoned = JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(Path.Combine(folder, "behemoth_battery_state.json")));
            check(poisoned.requires_neutral && poisoned.blocked_session_id == session && poisoned.last_start_session != session && poisoned.remaining_wh == 120,
                "The fixture must persist the exact unused future-session fence without granting or spending energy");
            intent.started = true; intent.start_id = Guid.NewGuid().ToString(); intent.revision = 2; intent.updated_at = UtcNow();
            File.WriteAllText(Path.Combine(folder, "roster_wars.json"), JsonUtility.ToJson(intent)); WriteConnection(2, true); runtime.Tick(UtcNow());
            var started = runtime.Snapshot();
            check(runtime.Running && started.started && started.participants.blue.powered && started.participants.red.powered,
                "Ready followed by the newest saved profile must start both actual batteries through normal Native Tick");
            check(started.participants.blue.battery.config_revision == 2 && started.participants.blue.battery.battery_id == latestId
                && started.participants.blue.battery.voltage_v == 36 && started.participants.blue.battery.capacity_ah == 5
                && started.participants.blue.battery.battery_mass_kg == 9 && started.participants.blue.battery.capacity_wh == 180,
                "First start must inherit the last approved V/Ah/mass configuration after Ready");
            check(started.participants.blue.battery.remaining_wh == 119.75 && started.participants.red.battery.remaining_wh == 119.75,
                "Preview-fence retirement must not credit Wh and startup must debit exactly once per side");
            runtime.Tick(UtcNow());
            check(blue.Battery.Snapshot().remaining_wh == 119.75 && red.Battery.Snapshot().remaining_wh == 119.75,
                "A repeated first-start intent must never repeat the startup debit");
            var prepare = typeof(RobotBattery).GetMethod("PrepareFirstMatchStart", BindingFlags.Instance | BindingFlags.NonPublic);
            bool Prepare(RobotBattery battery, string key) => (bool)prepare.Invoke(battery, new object[] { key });
            check(!Prepare(blue.Battery, session), "An operating session cannot be rearmed by first-start preparation");
            WriteConnection(3, false); runtime.Tick(UtcNow());
            check(runtime.Paused && !Prepare(blue.Battery, session) && blue.Battery.Snapshot().remaining_wh == 119.75,
                "A previously started session cannot be rearmed even while paused and unpowered");
            WriteConnection(4, true); runtime.Tick(UtcNow());
            check(runtime.Running && blue.Battery.Powered && red.Battery.Powered
                && blue.Battery.Snapshot().remaining_wh == 119.75 && red.Battery.Snapshot().remaining_wh == 119.75,
                "Started reconnect must bypass first-start preparation and preserve the exact startup debit");
            var depleted = Fixture("behemoth", preview); string depletedDirectory = Path.Combine(folder, "depleted");
            var empty = new RobotBattery(depleted, depletedDirectory, policy);
            string depletedPath = Path.Combine(depletedDirectory, "behemoth_battery_state.json");
            var emptyState = JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(depletedPath)); emptyState.remaining_wh = 0;
            File.WriteAllText(depletedPath, JsonUtility.ToJson(emptyState)); empty = new RobotBattery(depleted, depletedDirectory, policy);
            check(!Prepare(empty, "wars:" + Guid.NewGuid() + ":blue") && empty.Snapshot().remaining_wh == 0,
                "First-start preparation cannot revive a legitimately depleted battery");
            var faulted = new RobotBattery(depleted, Path.Combine(folder, "faulted"), policy, null, true);
            check(!Prepare(faulted, "wars:" + Guid.NewGuid() + ":blue") && faulted.Snapshot().remaining_wh == 0 && faulted.Snapshot().error.Length > 0,
                "First-start preparation cannot clear a missing or faulted checkpoint");
        } finally { Time.timeScale = previousScale; }
    }
    static bool SameTuning(TuningValues a, TuningValues b) => a != null && b != null && a.drive_speed_m_s == b.drive_speed_m_s
        && a.turn_speed_deg_s == b.turn_speed_deg_s && a.weapon_rpm.SequenceEqual(b.weapon_rpm)
        && a.weapon_cycle_speed.SequenceEqual(b.weapon_cycle_speed) && a.weapon_grip_force_n.SequenceEqual(b.weapon_grip_force_n);
    static double UtcNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    [Serializable] sealed class DebugTuningFixture { public string robot_id, tuning_id; public long revision; public double updated_at; public TuningValues values; }
    static RosterRobot CloneConfiguredActor(RosterRobot source, Scene preview)
    {
        GameObject root = Object.Instantiate(source.Root); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, preview);
        var oldNodes = source.Root.GetComponentsInChildren<Transform>(true); var newNodes = root.GetComponentsInChildren<Transform>(true);
        var nodes = oldNodes.Select((node, index) => new { node, clone = newNodes[index] }).ToDictionary(row => row.node, row => row.clone);
        T Map<T>(T component) where T : Component => component == null ? null : nodes[component.transform].GetComponent<T>();
        var robot = new RosterRobot { Id = source.Id, Root = root, Control = Map(source.Control), Physics = Map(source.Physics),
            Nodes = source.Nodes.Select(node => nodes[node]).ToArray() };
        robot.Physics.Robot = robot; robot.Physics.enabled = false;
        robot.Control.PollKeyboard = false; robot.Control.AllowUnfocusedExternalInput = true;
        robot.CachePose(); robot.InitializeTuning(); return robot;
    }
    [Serializable] sealed class LegacyTuningEnvelope { public TuningValues values; }
    static RosterRobot Fixture(string id, Scene scene)
    {
        var root = new GameObject("Disposable " + id); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, scene);
        var body = root.AddComponent<Rigidbody>(); body.useGravity = false;
        var control = root.AddComponent<RosterController>(); control.PollKeyboard = false; control.AllowUnfocusedExternalInput = true;
        control.PreviewDrive = false; control.ApplyActionTransforms = false;
        var actor = root.AddComponent<PhysicsActor>(); actor.enabled = false;
        actor.Body = body; actor.Weapons = Array.Empty<PhysicsWeapon>(); actor.Wheels = Array.Empty<PhysicsWheel>();
        actor.ChassisProbe = root.AddComponent<PhysicsContactProbe>(); actor.ChassisProbe.Actor = actor;
        var robot = new RosterRobot { Id = id, Root = root, Control = control, Physics = actor, Nodes = Array.Empty<Transform>() };
        actor.Robot = robot; robot.CachePose(); robot.InitializeTuning();
        return robot;
    }
}
