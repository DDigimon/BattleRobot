using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[InitializeOnLoad]
public static class AssemblyDriveValidation
{
    const string Pending = "DG.AssemblyDriveValidation.Pending";
    [Serializable] sealed class Report
    {
        public bool passed, hull_floor_contact_observed, floating_wheels_unsupported;
        public int checks, wheel_count;
        public string unity_version, error, fixtures_directory, data_directory;
        public float[] unit_radius_m, resized_radius_m, tire_radius_m;
        public bool[] resized_support, tire_support;
        public Vector3 chassis_world_scale, wheel_world_scale, wheel_local_scale, inertia;
        public double mass_kg, expected_mass_kg, energy_before_wh, energy_after_wh, unpowered_energy_before_wh, unpowered_energy_after_wh, razer_unpowered_wh, armor_unpowered_wh, armor_mass_kg;
        public float razer_unpowered_angle_deg, razer_powered_angle_deg, custom_grip_powered_angle_deg, razer_off_hold_delta_deg, custom_grip_off_hold_delta_deg, razer_reset_angle_deg;
        public float travel_m, maximum_drive_force_n, floating_maximum_drive_force_n;
        public string scope = "Actual PlayMode gravity/contact callbacks on published schema3/v4 meshes: independent drive scale, real wheel support/traction and hull-only refusal, off-state nonzero command rejection without Wh loss, material-weighted166kg settling, and authored/custom Razer grip passive brake with powered Q release, off hold and pose reset. No telemetry or contact-state injection.";
    }
    static Report _report;
    static string _repository;
    static List<RosterRobot> _robots;
    static RosterRobot _unit, _resized, _floating, _tires, _razer, _armor, _customGrip;
    static bool _running, _driving, _gripTriggered;
    static double _deadline;
    static float _phaseAt;
    static Vector3 _start;
    static int _powerStage;
    static float _razerHeld, _customHeld;
    static double _razerOffWh, _customOffWh;

    static AssemblyDriveValidation()
    {
        EditorApplication.playModeStateChanged += state => {
            if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetBool(Pending, false)) Begin();
        };
        if (EditorApplication.isPlaying && SessionState.GetBool(Pending, false)) EditorApplication.delayCall += Begin;
    }
    public static void Run()
    {
        if (EditorApplication.isPlaying) throw new InvalidOperationException("Start this disposable validation outside PlayMode");
        SessionState.SetBool(Pending, true);
        var authored = EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
        var source = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>().Robots.Single(r => r.Id == "razer");
        var clone = UnityEngine.Object.Instantiate(source.Root); clone.name = "Unpowered authored Razer validation"; clone.SetActive(false);
        var disposable = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        SceneManager.MoveGameObjectToScene(clone, disposable); SceneManager.SetActiveScene(disposable);
        EditorSceneManager.CloseScene(authored, true);
        EditorApplication.EnterPlaymode();
    }
    static void Check(bool value, string reason)
    {
        _report.checks++;
        if (!value) throw new InvalidOperationException(reason);
    }
    static void Begin()
    {
        if (_running) return;
        _running = true;
        _repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        string fixtures = Path.Combine(_repository, "verification", "assembly-drive-native-fixtures");
        string data = Path.Combine(_repository, "verification", "assembly-drive-native-test-" + Guid.NewGuid().ToString("N"));
        _report = new Report { unity_version = Application.unityVersion, fixtures_directory = fixtures, data_directory = data };
        _robots = new List<RosterRobot>();
        try {
            Time.timeScale = 1; Time.fixedDeltaTime = .01f; Physics.gravity = new Vector3(0, -9.81f, 0);
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube); floor.name = "Disposable real collision floor";
            floor.layer = 9; floor.transform.position = new Vector3(0, -.1f, 0); floor.transform.localScale = new Vector3(40, .2f, 40);
            var factory = new AssemblyRuntimeFactory(Path.Combine(_repository, "display"));
            var tireParts = new HashSet<string>(factory.Meta.parts.Where(part => part.kind == "tire").Select(part => part.part_id));
            string[] names = { "unit-v3", "independent-v3", "floating-v3", "tires-v3" };
            var artifacts = names.Select(name => JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(fixtures, name + ".json")))).ToArray();
            foreach (var artifact in artifacts) { factory.Validate(artifact); Check(artifact.design.schema_version == 3, "Drive fixtures must use schema3"); }
            var badTire = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(fixtures, "tires-v3.json")));
            badTire.design.instances.First(i => tireParts.Contains(i.part_id)).scale = .6;
            bool rejected = false; try { factory.Validate(badTire); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "A resized tire/rim size mismatch must be rejected");
            string armorFixtures = Path.Combine(_repository, "verification", "assembly-armor-native-fixtures", "canonical", "data", "custom_robots");
            var armorArtifact = Directory.GetFiles(armorFixtures, "custom_*.json").Select(path => JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(path)))
                .Single(a => a.runtime_entry.mass.reference_total_mass_kg == 166.34358);
            factory.Validate(armorArtifact);
            var gripArtifact = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(_repository, "verification", "custom-native-fixtures", "data", "custom_robots", "custom_00000000000040008000000000000059_v1.json")));
            factory.Validate(gripArtifact);
            for (int i = 0; i < artifacts.Length; i++) {
                var artifact = artifacts[i];
                RuntimeRoster.Load().RegisterCustom(artifact.runtime_entry);
                var spawn = new GameObject("Drive validation spawn " + i); spawn.transform.position = new Vector3(-9 + i * 6, 0, 0); spawn.transform.forward = Vector3.right;
                var robot = factory.Build(artifact, spawn.transform, 10);
                robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot;
                robot.Battery = new RobotBattery(robot, data, BatteryPolicy.Load()); robot.Physics.Battery = robot.Battery;
                robot.Root.SetActive(true); _robots.Add(robot); UnityEngine.Object.Destroy(spawn);
                Check(robot.Physics.Wheels.All(w => w.RequireWheelSupport && w.SupportColliders != null && w.SupportColliders.Length > 0), "Schema3 must use its own physical wheel support shapes");
                Check(Math.Abs(robot.Battery.TotalMass - artifact.runtime_entry.mass.reference_total_mass_kg) < .001, "Schema3 compound mass disagrees with independent part volumes");
            }
            _unit = _robots[0]; _resized = _robots[1]; _floating = _robots[2]; _tires = _robots[3];
            var razerActor = UnityEngine.Object.FindObjectsByType<PhysicsActor>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Single(actor => actor.name == "Unpowered authored Razer validation");
            razerActor.transform.position = new Vector3(0, 0, 6); razerActor.enabled = true;
            _razer = new RosterRobot { Id = "razer", Root = razerActor.gameObject, Physics = razerActor,
                Control = razerActor.GetComponentInChildren<DGRobotWar.Roster.RosterController>(true), Nodes = razerActor.GetComponentsInChildren<Transform>(true) };
            _razer.Control.PollKeyboard = false; _razer.Control.AllowUnfocusedExternalInput = true;
            _razer.CachePose(); _razer.InitializeTuning(); razerActor.Robot = _razer;
            _razer.Battery = new RobotBattery(_razer, data, BatteryPolicy.Load()); razerActor.Battery = _razer.Battery;
            _razer.Root.SetActive(true); _robots.Add(_razer);
            Check(Mathf.Abs(razerActor.ActualAngle()[0]) < .1f, "The authored45-degree Razer must begin at its physical open rest");
            _report.unpowered_energy_before_wh = _resized.Battery.Snapshot().remaining_wh;
            _resized.SubmitDrive(Vector2.up); _resized.Control.Slots[0].Active = true;
            RuntimeRoster.Load().RegisterCustom(armorArtifact.runtime_entry);
            var armorSpawn = new GameObject("Unpowered steel armor spawn"); armorSpawn.transform.position = new Vector3(0, 0, -6); armorSpawn.transform.forward = Vector3.right;
            _armor = factory.Build(armorArtifact, armorSpawn.transform, 10); _armor.CachePose(); _armor.InitializeTuning(); _armor.Physics.Robot = _armor;
            _armor.Battery = new RobotBattery(_armor, data, BatteryPolicy.Load()); _armor.Physics.Battery = _armor.Battery;
            Check(_armor.Battery.ApplyExplicitRound(1, Guid.NewGuid().ToString()), "The material battery must receive its one explicit new-round240Wh grant");
            _armor.Root.SetActive(true); _robots.Add(_armor); UnityEngine.Object.Destroy(armorSpawn);
            _armor.SubmitDrive(Vector2.up); _armor.Control.Slots[0].Active = true;
            _report.armor_mass_kg = _armor.Battery.TotalMass;
            Check(Math.Abs(_report.armor_mass_kg - 166.34358) < .001, "The unpowered regression must include real material-weighted166kg armor geometry");
            RuntimeRoster.Load().RegisterCustom(gripArtifact.runtime_entry);
            var gripSpawn = new GameObject("Unpowered custom grip spawn"); gripSpawn.transform.position = new Vector3(10, 0, 7); gripSpawn.transform.forward = Vector3.right;
            _customGrip = factory.Build(gripArtifact, gripSpawn.transform, 10); _customGrip.CachePose(); _customGrip.InitializeTuning(); _customGrip.Physics.Robot = _customGrip;
            _customGrip.Battery = new RobotBattery(_customGrip, data, BatteryPolicy.Load()); _customGrip.Physics.Battery = _customGrip.Battery;
            _customGrip.Root.SetActive(true); _robots.Add(_customGrip); UnityEngine.Object.Destroy(gripSpawn);
            foreach (var grip in new[] { _razer, _customGrip }) {
                var view = new GameObject("Disposable grip control view").AddComponent<PhysicsDebugScene>();
                view.BindBattle(grip.Physics, _armor, null);
            }
            var expected = artifacts[1];
            var chassis = expected.design.instances.Single(i => string.IsNullOrEmpty(i.parent_instance_id));
            var wheel = expected.design.instances.First(i => i.part_id == "P-0039");
            _report.chassis_world_scale = Instance(_resized, chassis.instance_id).lossyScale;
            _report.wheel_world_scale = Instance(_resized, wheel.instance_id).lossyScale;
            _report.wheel_local_scale = Instance(_resized, wheel.instance_id).localScale;
            Check(Vector3.Distance(_report.chassis_world_scale, Vector3.one * 2) < .00001f, "Chassis must reach its200% target");
            Check(Vector3.Distance(_report.wheel_world_scale, Vector3.one * .5f) < .00001f, "Wheel must remain50% while parent chassis is200%");
            Check(Vector3.Distance(_report.wheel_local_scale, Vector3.one * .25f) < .00001f, "Independent target scales require the correct parent compensation");
            _report.wheel_count = _resized.Physics.Wheels.Length;
            _report.unit_radius_m = _unit.Physics.WheelRadii(); _report.resized_radius_m = _resized.Physics.WheelRadii(); _report.tire_radius_m = _tires.Physics.WheelRadii();
            Check(_report.wheel_count == 2 && _report.unit_radius_m.Length == 2 && _report.tire_radius_m.Length == 2, "Both source drive wheels must be retained");
            for (int i = 0; i < 2; i++) {
                Check(Mathf.Abs(_report.resized_radius_m[i] - _report.unit_radius_m[i] * .5f) < .00001f, "Native wheel radius must reflect the actual independent half-size mesh");
                Check(Mathf.Abs(_report.tire_radius_m[i] - _report.resized_radius_m[i]) < .00001f, "Matching resized rim and tire must retain the same real rolling radius");
            }
            var tireIds = new HashSet<string>(artifacts[3].design.instances.Where(i => tireParts.Contains(i.part_id)).Select(i => i.instance_id));
            Check(_tires.Physics.Wheels.All(w => w.SupportColliders.All(c => c.GetComponentsInParent<Transform>(true).Any(t => tireIds.Contains(t.name)))),
                "Rim/tire support must use actual tire colliders rather than unrelated chassis or armor");
            _report.mass_kg = _resized.Battery.TotalMass; _report.expected_mass_kg = expected.runtime_entry.mass.reference_total_mass_kg;
            _resized.Physics.Body.ResetInertiaTensor(); _report.inertia = _resized.Physics.Body.inertiaTensor;
            Check(float.IsFinite(_report.inertia.sqrMagnitude) && Mathf.Min(_report.inertia.x, _report.inertia.y, _report.inertia.z) > 0,
                "Independent resized chassis requires finite positive physical inertia");
            _phaseAt = Time.fixedTime; _deadline = EditorApplication.timeSinceStartup + 25;
            EditorApplication.update += Tick;
        } catch (Exception error) { Finish(error); }
    }
    static void Tick()
    {
        try {
            if (EditorApplication.timeSinceStartup > _deadline) throw new TimeoutException("PlayMode contact/traction validation did not complete");
            if (_powerStage == 1) {
                if (Time.fixedTime - _phaseAt < .3f) return;
                _report.razer_off_hold_delta_deg = Mathf.Abs(_razer.Physics.ActualAngle()[0] - _razerHeld);
                _report.custom_grip_off_hold_delta_deg = Mathf.Abs(_customGrip.Physics.ActualAngle()[0] - _customHeld);
                Check(_report.razer_off_hold_delta_deg < 1 && _report.custom_grip_off_hold_delta_deg < 1,
                    "Off-state built-in/custom grip brakes must hold the current physical angle");
                Check(_razer.Battery.Snapshot().remaining_wh == _razerOffWh && _customGrip.Battery.Snapshot().remaining_wh == _customOffWh
                    && new[] { _razer, _customGrip }.All(r => r.Physics.Weapons.All(w => w.AppliedTorque == 0)),
                    "Mechanical grip holding while off must never consume Wh or apply a motor torque");
                foreach (var grip in new[] { _razer, _customGrip }) {
                    grip.Battery.ObserveControl("real-grip-validation", true, true);
                    Check(grip.Trigger(0), "An explicit powered Q must reopen the held built-in/custom grip");
                }
                _powerStage = 2; _phaseAt = Time.fixedTime; return;
            }
            if (_powerStage == 2) {
                if (Time.fixedTime - _phaseAt < .3f) return;
                Check(_razer.Physics.ActualAngle()[0] < _razerHeld - 2 && _customGrip.Physics.ActualAngle()[0] < _customHeld - 2
                    && new[] { _razer, _customGrip }.All(r => r.Physics.Weapons.All(w => !w.PassiveBrake)),
                    "Re-enabling and pressing Q must release both mid-angle brakes and cause real opening motion");
                foreach (var grip in new[] { _razer, _customGrip }) {
                    grip.Battery.SuspendPower("real-grip-validation");
                    Check(grip.ResetForRound().complete, "A physical new-round reset must release any old-angle passive grip brake");
                    Check(grip.Battery.ApplyExplicitRound(1, Guid.NewGuid().ToString()), "The explicit new round must refill its own grip battery once");
                }
                _powerStage = 3; _phaseAt = Time.fixedTime; return;
            }
            if (_powerStage == 3) {
                if (Time.fixedTime - _phaseAt < .3f) return;
                _report.razer_reset_angle_deg = _razer.Physics.ActualAngle()[0];
                Check(Mathf.Abs(_report.razer_reset_angle_deg) < 1 && Mathf.Abs(_customGrip.Physics.ActualAngle()[0]) < 1,
                    "New-round built-in/custom grips must return to their authored open rest without an old brake angle");
                Check(_razer.Battery.Snapshot().remaining_wh == 120 && _customGrip.Battery.Snapshot().remaining_wh == 120,
                    "Off-state post-reset settling must keep both new-round batteries exactly full");
                _report.passed = true; Finish(null); return;
            }
            if (!_driving) {
                if (Time.fixedTime - _phaseAt < 2) return;
                _report.resized_support = _resized.Physics.WheelSupports(); _report.tire_support = _tires.Physics.WheelSupports();
                _report.unpowered_energy_after_wh = _resized.Battery.Snapshot().remaining_wh;
                _report.razer_unpowered_wh = _razer.Battery.Snapshot().remaining_wh;
                _report.razer_unpowered_angle_deg = _razer.Physics.ActualAngle()[0];
                _report.armor_unpowered_wh = _armor.Battery.Snapshot().remaining_wh;
                Check(_report.unpowered_energy_before_wh == _report.unpowered_energy_after_wh && !_resized.Battery.Powered,
                    "Real heavy-robot gravity settling must preserve exact Wh while unpowered");
                Check(_resized.Physics.DriveForce == Vector3.zero && _resized.Physics.DriveTorque == 0
                    && _resized.Physics.Weapons.All(w => w.AppliedTorque == 0) && _resized.Battery.Snapshot().power_w == 0,
                    "Unpowered nonzero drive and weapon requests must authorize neither motor force nor electrical power");
                Check(_report.razer_unpowered_wh == 120 && _razer.Physics.Weapons.All(w => w.AppliedTorque == 0),
                    "Unpowered authored Razer must keep its exact Wh without a free position servo");
                Check(Mathf.Abs(_report.razer_unpowered_angle_deg) < 1,
                    "The passive Razer open stop must preserve its authored raised rest while off: " + _report.razer_unpowered_angle_deg);
                Check(_report.armor_unpowered_wh == 240 && !_armor.Battery.Powered && _armor.Battery.Snapshot().power_w == 0,
                    "Real steel-armor gravity settling must leave its fresh240Wh exactly full and electrically off");
                Check(_armor.Physics.DriveForce == Vector3.zero && _armor.Physics.DriveTorque == 0 && _armor.Physics.Weapons.All(w => w.AppliedTorque == 0),
                    "Off-state steel armor must not receive free drive or weapon actuation from nonzero requests");
                Check(_customGrip.Physics.Weapons.All(w => w.PassiveBrake) && Mathf.Abs(_customGrip.Physics.ActualAngle()[0]) < 1
                    && _customGrip.Battery.Snapshot().remaining_wh == 120, "Custom grip parts must also hold their passive open rest without electrical work");
                _resized.StopForSessionChange();
                Check(_report.resized_support.All(s => s) && _resized.Physics.Grounded, "Both independently resized wheels must actually support the published robot on the floor");
                Check(_report.tire_support.All(s => s) && _tires.Physics.Grounded, "The matching half-size tire pair must produce real floor support");
                _report.hull_floor_contact_observed = _floating.Physics.ChassisProbe.LastGroundContactTime >= 0;
                _report.floating_wheels_unsupported = _floating.Physics.WheelSupports().All(s => !s);
                Check(_report.hull_floor_contact_observed, "The raised-wheel counterexample must really contact the floor with its rigid hull");
                Check(_report.floating_wheels_unsupported && !_floating.Physics.Grounded, "Hull-only contact must never masquerade as driven-wheel support");
                _report.energy_before_wh = _resized.Battery.Snapshot().remaining_wh;
                _resized.Battery.ObserveControl("real-drive-validation", true, true);
                _floating.Battery.ObserveControl("floating-wheel-validation", true, true);
                _resized.SubmitDrive(Vector2.up); _floating.SubmitDrive(Vector2.up);
                foreach (var grip in new[] { _razer, _customGrip }) {
                    grip.Battery.ObserveControl("real-grip-validation", true, true);
                }
                _start = _resized.Physics.Body.position; _phaseAt = Time.fixedTime; _driving = true;
                return;
            }
            _resized.Battery.ObserveControl("real-drive-validation", true, false);
            _floating.Battery.ObserveControl("floating-wheel-validation", true, false);
            _report.maximum_drive_force_n = Mathf.Max(_report.maximum_drive_force_n, _resized.Physics.DriveForce.magnitude);
            _report.floating_maximum_drive_force_n = Mathf.Max(_report.floating_maximum_drive_force_n, _floating.Physics.DriveForce.magnitude);
            if (!_gripTriggered && Time.fixedTime - _phaseAt >= .65f) {
                foreach (var grip in new[] { _razer, _customGrip }) Check(grip.Trigger(0), "Powered Q must be accepted for the built-in and custom grip");
                _gripTriggered = true;
            }
            if (Time.fixedTime - _phaseAt < .9f) return;
            _report.travel_m = Vector3.Distance(_start, _resized.Physics.Body.position);
            _report.energy_after_wh = _resized.Battery.Snapshot().remaining_wh;
            _report.razer_powered_angle_deg = _razer.Physics.ActualAngle()[0]; _report.custom_grip_powered_angle_deg = _customGrip.Physics.ActualAngle()[0];
            Check(_report.razer_powered_angle_deg > 2 && _report.razer_powered_angle_deg < 70
                && _report.custom_grip_powered_angle_deg > 2 && _report.custom_grip_powered_angle_deg < 70
                && new[] { _razer, _customGrip }.All(r => r.Physics.Weapons.All(w => !w.PassiveBrake) && r.Battery.Snapshot().remaining_wh < 119.75),
                "Powered Q must release both passive brakes and produce real paid grip motion");
            Check(_report.travel_m > .1f && _report.maximum_drive_force_n > 1, "The actual resized robot must create traction and move at least0.1m");
            Check(_report.energy_after_wh < _report.energy_before_wh - .25, "Actual resized-robot motion must consume energy beyond startup");
            Check(_report.floating_maximum_drive_force_n == 0 && !_floating.Physics.Grounded, "Floating driven wheels must not apply an active chassis drive force");
            _resized.Battery.SuspendPower("real-drive-validation");
            Check(!_resized.Battery.ConsumeStep(1, Vector3.one * 1600, 650, _resized.Physics.Weapons)
                && _resized.Battery.Snapshot().remaining_wh == _report.energy_after_wh && _resized.Battery.Snapshot().power_w == 0,
                "Suspending a previously powered session must reject candidate motor work without spending or granting Wh");
            _razerHeld = _razer.Physics.ActualAngle()[0]; _customHeld = _customGrip.Physics.ActualAngle()[0];
            foreach (var grip in new[] { _razer, _customGrip }) grip.Battery.SuspendPower("real-grip-validation");
            _razerOffWh = _razer.Battery.Snapshot().remaining_wh; _customOffWh = _customGrip.Battery.Snapshot().remaining_wh;
            _powerStage = 1; _phaseAt = Time.fixedTime;
        } catch (Exception error) { Finish(error); }
    }
    static void Finish(Exception error)
    {
        EditorApplication.update -= Tick; SessionState.SetBool(Pending, false);
        if (error != null) { _report.passed = false; _report.error = error.ToString(); }
        string path = Path.Combine(_repository, "verification", "assembly-drive-native-validation.json");
        File.WriteAllText(path, JsonUtility.ToJson(_report, true) + "\n");
        if (_report.passed) Debug.Log("ASSEMBLY_DRIVE_VALIDATED " + JsonUtility.ToJson(_report));
        else Debug.LogError("ASSEMBLY_DRIVE_VALIDATION_FAILED " + JsonUtility.ToJson(_report));
        EditorApplication.Exit(_report.passed ? 0 : 1);
    }
    static Transform Instance(RosterRobot robot, string id) => robot.Root.GetComponentsInChildren<Transform>(true).Single(t => t.name == id);
}
