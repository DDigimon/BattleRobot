using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEngine;

public static class AssemblySizingValidation
{
    [Serializable] sealed class Report
    {
        public bool passed;
        public int checks, legacy_publications, renderers, colliders;
        public string unity_version, parts_revision, error, fixtures_directory, data_directory;
        public double base_mass_kg, resized_mass_kg, nested_mass_kg, resized_battery_capacity_wh, first_registration_wh;
        public float weapon_mass_ratio, weapon_lever_ratio;
        public Vector3 weapon_visual_size_ratio, weapon_collider_size_ratio, weapon_inertia_ratio;
        public string scope = "Actual Native v1/v2 parsing and factory meshes, convex colliders, dynamic mass/inertia, inherited scales, default battery pack count and no hot-registration refill; isolated Editor data only.";
    }

    public static void Run()
    {
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        string display = Path.Combine(repository, "display");
        string fixtures = Path.Combine(repository, "verification", "assembly-live-native-fixtures");
        string data = Path.Combine(repository, "verification", "assembly-live-native-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var report = new Report { unity_version = Application.unityVersion, fixtures_directory = fixtures, data_directory = data };
        var models = new List<RosterRobot>();
        var registered = new List<string>();
        void Check(bool value, string reason) { report.checks++; if (!value) throw new InvalidOperationException(reason); }
        AssemblyArtifact Read(string name) => JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(Path.Combine(fixtures, name + ".json")));
        try {
            var factory = new AssemblyRuntimeFactory(display);
            report.parts_revision = factory.Meta.parts_revision;
            string legacyRoot = Path.Combine(repository, "verification", "custom-native-fixtures", "data", "custom_robots");
            var oldRegistry = JsonUtility.FromJson<AssemblyRegistry>(File.ReadAllText(Path.Combine(legacyRoot, "registry.json")));
            foreach (var row in oldRegistry.robots) {
                string path = Path.Combine(legacyRoot, row.robot_id + ".json");
                Check(AssemblyRuntimeRegistry.Hash(path) == row.publication_sha256, "Legacy immutable publication bytes changed");
                factory.Validate(JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(path)));
                report.legacy_publications++;
            }
            Check(report.legacy_publications == 12, "Expected all twelve real legacy publications");

            var spawn = new GameObject("Sizing validation spawn");
            try {
                spawn.transform.forward = Vector3.right;
                RosterRobot Build(AssemblyArtifact artifact) {
                    RuntimeRoster.Load().RegisterCustom(artifact.runtime_entry); registered.Add(artifact.robot_id);
                    var robot = factory.Build(artifact, spawn.transform, 10); models.Add(robot);
                    robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot;
                    robot.Battery = new RobotBattery(robot, data, BatteryPolicy.Load()); robot.Physics.Battery = robot.Battery;
                    robot.Root.SetActive(true);
                    return robot;
                }
                var baseArtifact = Read("base-v2");
                var resizedArtifact = Read("scaled-v2");
                var nestedArtifact = Read("nested-v2");
                factory.Validate(baseArtifact); factory.Validate(resizedArtifact); factory.Validate(nestedArtifact);
                void Reject(Action<AssemblyArtifact> change, string reason, string fixture = "base-v2") {
                    var artifact = Read(fixture); change(artifact); bool rejected = false;
                    try { factory.Validate(artifact); } catch (InvalidDataException) { rejected = true; }
                    Check(rejected, reason);
                }
                Reject(a => a.design.schema_version = 5, "Unknown recipe schema was admitted");
                Reject(a => a.design.instances[0].scale = 0, "Missing/zero v2 scale was admitted");
                Reject(a => a.design.instances[0].scale = double.NaN, "Non-finite scale was admitted");
                Reject(a => a.design.instances.Single(i => i.part_id == "P-0041").scale = 2.01, "Oversized part was admitted");
                Reject(a => a.design.instances.Single(i => i.part_id == "P-0039").scale = .5, "Drive wheel resizing was admitted");
                Reject(a => a.design.instances.Single(i => i.part_id == "P-0038").scale = 2, "Inherited effective scale above200% was admitted", "nested-v2");
                Reject(a => a.design.battery.count = 0, "Zero battery packs were admitted");
                Reject(a => a.design.battery.count = 6, "Battery count above the supported mass budget was admitted");
                Reject(a => a.default_battery.capacity_ah = 6, "An edited battery specification bypassed pack-count defaults");
                Reject(a => a.runtime_entry.mass.reference_total_mass_kg = 80, "A resized model bypassed actual volume mass accounting", "scaled-v2");
                Reject(a => a.design.instances[0].scale = 1.1, "A legacy publication gained a non-unit scale", "legacy");

                var unit = Build(baseArtifact);
                var resized = Build(resizedArtifact);
                var nested = Build(nestedArtifact);
                Physics.SyncTransforms();
                var unitWeapon = unit.Physics.Weapons.Single(w => w.Slot == 0);
                var resizedWeapon = resized.Physics.Weapons.Single(w => w.Slot == 0);
                var nestedWeapon = nested.Physics.Weapons.Single(w => w.Slot == 0);
                unitWeapon.Body.ResetInertiaTensor(); resizedWeapon.Body.ResetInertiaTensor(); nestedWeapon.Body.ResetInertiaTensor();

                report.renderers = resized.Root.GetComponentsInChildren<MeshRenderer>().Length;
                report.colliders = resized.Root.GetComponentsInChildren<MeshCollider>().Length;
                Check(report.renderers == unit.Root.GetComponentsInChildren<MeshRenderer>().Length
                    && report.colliders == unit.Root.GetComponentsInChildren<MeshCollider>().Length && report.colliders > 0,
                    "Resizing changed mesh/collision membership instead of transforming the actual parts");
                Check(resized.Root.GetComponentsInChildren<MeshCollider>().All(c => c.convex && c.sharedMesh != null && c.bounds.size.sqrMagnitude > 0),
                    "Native resized parts require actual finite, active convex collision shapes");
                string weaponId = resizedArtifact.design.weapon_bindings.Single(b => b.slot == 0).instance_id;
                Transform unitPart = Instance(unit, weaponId), resizedPart = Instance(resized, weaponId);
                Check(Vector3.Distance(unit.Root.transform.InverseTransformPoint(unitPart.position),
                    resized.Root.transform.InverseTransformPoint(resizedPart.position)) < .00001f, "A size change drifted the selected part's mounting position");
                Check(Vector3.Distance(resizedPart.lossyScale, Vector3.one * 1.5f) < .00001f, "Weapon geometry did not receive its150% scale");
                report.weapon_visual_size_ratio = Ratio(MeshBounds(resizedWeapon.Body.gameObject).size, MeshBounds(unitWeapon.Body.gameObject).size);
                report.weapon_collider_size_ratio = Ratio(ColliderBounds(resizedWeapon.Body.gameObject).size, ColliderBounds(unitWeapon.Body.gameObject).size);
                Check(Near(report.weapon_visual_size_ratio, 1.5f, .0002f), "Native weapon triangle bounds do not scale uniformly");
                Check(Near(report.weapon_collider_size_ratio, 1.5f, .015f), "Actual convex collider bounds disagree with the resized weapon");
                report.weapon_mass_ratio = resizedWeapon.Body.mass / unitWeapon.Body.mass;
                report.weapon_lever_ratio = resizedWeapon.LeverArm / unitWeapon.LeverArm;
                Check(Mathf.Abs(report.weapon_mass_ratio - Mathf.Pow(1.5f, 3)) < .0001f, "Weapon rigidbody mass must scale with volume");
                Check(Mathf.Abs(report.weapon_lever_ratio - 1.5f) < .0001f, "The physical weapon lever arm must match its resized geometry");
                report.weapon_inertia_ratio = Ratio(resizedWeapon.Body.inertiaTensor, unitWeapon.Body.inertiaTensor);
                Check(Near(report.weapon_inertia_ratio, Mathf.Pow(1.5f, 5), .05f), "Physical inertia must include both resized geometry and increased weapon mass");

                report.base_mass_kg = unit.Battery.TotalMass;
                report.resized_mass_kg = resized.Battery.TotalMass;
                report.nested_mass_kg = nested.Battery.TotalMass;
                foreach (var pair in new[] { (unit, baseArtifact), (resized, resizedArtifact), (nested, nestedArtifact) })
                    Check(Math.Abs(pair.Item1.Battery.TotalMass - pair.Item2.runtime_entry.mass.reference_total_mass_kg) < .001,
                        "Native compound mass must match scaled parts, fixed internal budget and battery pack mass");
                var battery = resized.Battery.Snapshot(); report.resized_battery_capacity_wh = battery.capacity_wh; report.first_registration_wh = battery.remaining_wh;
                Check(battery.voltage_v == 24 && battery.capacity_ah == 10 && battery.battery_mass_kg == 12 && battery.capacity_wh == 240,
                    "Two default battery packs must supply24V/10Ah/12kg, not an arbitrary edited battery specification");
                Check(battery.remaining_wh == 120, "Hot registration must retain the existing one-time120Wh initial budget");
                string explicitRound = Guid.NewGuid().ToString();
                Check(resized.Battery.ApplyExplicitRound(1, explicitRound) && resized.Battery.Snapshot().remaining_wh == 240,
                    "A genuine explicit new-round transaction must fill the configured two-pack capacity");
                resized.Battery.ObserveControl("sizing-test", true, true);
                double spent = resized.Battery.Snapshot().remaining_wh;
                Check(spent == 239.75 && resized.Battery.ApplyExplicitRound(1, explicitRound)
                    && resized.Battery.Snapshot().remaining_wh == spent, "Replaying the same round must not refund startup energy");

                var nestedCarrier = nestedArtifact.design.instances.Single(i => i.part_id == "P-0038");
                Transform nestedParent = Instance(nested, nestedCarrier.parent_instance_id), nestedPart = Instance(nested, nestedCarrier.instance_id);
                Check(Vector3.Distance(nestedPart.lossyScale, Vector3.one) < .00001f, "Nested200% parent and50% child must produce100% effective child size");
                Check(Vector3.Distance(nestedPart.position, nestedParent.TransformPoint(AssemblyRuntimeFactory.Position(nestedCarrier.position_m))) < .00001f,
                    "Nested mount offsets must inherit the parent's local scale");
                var disc = factory.Meta.parts.Single(p => p.part_id == "P-0041");
                var carrier = factory.Meta.parts.Single(p => p.part_id == "P-0038");
                Check(Math.Abs(nestedWeapon.Body.mass - (disc.mass_kg * 8 + carrier.mass_kg)) < .001,
                    "Nested moving-body mass must use inherited volume scales exactly once");

                report.passed = true;
            } finally { UnityEngine.Object.DestroyImmediate(spawn); }
        } catch (Exception error) { report.error = error.ToString(); }
        finally {
            foreach (var robot in models) if (robot.Root != null) UnityEngine.Object.DestroyImmediate(robot.Root);
            foreach (string id in registered) RuntimeRoster.Load().RemoveCustom(id);
        }
        string output = Path.Combine(repository, "verification", "assembly-live-native-validation.json");
        File.WriteAllText(output, JsonUtility.ToJson(report, true) + "\n");
        if (!report.passed) { Debug.LogError("ASSEMBLY_SIZING_VALIDATION_FAILED " + JsonUtility.ToJson(report)); EditorApplication.Exit(1); return; }
        Debug.Log("ASSEMBLY_SIZING_VALIDATED " + JsonUtility.ToJson(report)); EditorApplication.Exit(0);
    }

    static Transform Instance(RosterRobot robot, string id) => robot.Root.GetComponentsInChildren<Transform>(true).Single(t => t.name == id);
    static Vector3 Ratio(Vector3 a, Vector3 b) => new Vector3(a.x / b.x, a.y / b.y, a.z / b.z);
    static bool Near(Vector3 value, float expected, float tolerance) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z)
        && Mathf.Abs(value.x - expected) < tolerance && Mathf.Abs(value.y - expected) < tolerance && Mathf.Abs(value.z - expected) < tolerance;
    static Bounds MeshBounds(GameObject root) {
        var filters = root.GetComponentsInChildren<MeshFilter>(); bool initialized = false; var bounds = new Bounds();
        foreach (var filter in filters) foreach (Vector3 point in filter.sharedMesh.vertices) {
            Vector3 world = filter.transform.TransformPoint(point);
            if (!initialized) { bounds = new Bounds(world, Vector3.zero); initialized = true; } else bounds.Encapsulate(world);
        }
        return bounds;
    }
    static Bounds ColliderBounds(GameObject root) {
        var colliders = root.GetComponentsInChildren<Collider>(); var bounds = colliders[0].bounds;
        foreach (var collider in colliders.Skip(1)) bounds.Encapsulate(collider.bounds); return bounds;
    }
}
