using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using DGRobotWar.RosterPreview;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

// Runs only while building. Real robot geometry, joints and contact materials
// are exercised in disposable local physics worlds; no game/battery files open.
public static class LowFenceContainmentCheck
{
    const float Dt = .01f, Speed = 1.2f;
    [Serializable] sealed class WallResult {
        public string wall, floor;
        public bool passed, contact, remained_inside;
        public float height_m, mass_kg, drive_speed_m_s, approach_travel_m;
        public float minimum_contact_gap_m, maximum_com_projection_m, inside_plane_m, final_outward_speed_m_s;
    }
    [Serializable] sealed class Report {
        public bool passed;
        public string robot = "huge", method = "isolated_actual_rigidbody_bounded_push", error;
        public float settle_seconds = 1, push_seconds = 4, timestep_seconds = Dt;
        public WallResult[] walls;
    }

    public static bool Verify(RosterPlayerBridge bridge, ArenaRuntime arena)
    {
        var report = new Report();
        var rows = new List<WallResult>();
        try {
            var original = bridge.Robots.Single(robot => robot.Id == "huge");
            string[] names = { "Barrier_West", "Barrier_East", "Barrier_South", "Barrier_North" };
            foreach (string name in names) rows.Add(Check(original, arena, name));
            report.passed = rows.Count == 4 && rows.All(row => row.passed);
            if (!report.passed) report.error = "An actual HUGE push was not contained by its quarter-height wall";
        } catch (Exception error) { report.error = error.ToString(); }
        report.walls = rows.ToArray();
        File.WriteAllText(Path.GetFullPath(Path.Combine(Application.dataPath, "../../low-fence-containment.json")), JsonUtility.ToJson(report, true));
        if (!report.passed) throw new InvalidOperationException("Low fence containment failed: " + JsonUtility.ToJson(report));
        Debug.Log("LOW_FENCE_CONTAINMENT_VERIFIED " + JsonUtility.ToJson(report));
        return true;
    }

    static WallResult Check(RosterRobot original, ArenaRuntime authored, string name)
    {
        Scene previous = SceneManager.GetActiveScene();
        Scene scene = EditorSceneManager.NewPreviewScene();
        scene.name = "Low fence check " + name;
        try {
            PhysicsScene isolated = scene.GetPhysicsScene();
            if (!isolated.IsValid() || isolated == Physics.defaultPhysicsScene)
                throw new InvalidOperationException("The editor preview scene does not own an isolated physics world");
            GameObject arena = Object.Instantiate(authored.gameObject);
            SceneManager.MoveGameObjectToScene(arena, scene);
            foreach (var script in arena.GetComponentsInChildren<MonoBehaviour>(true)) script.enabled = false;
            Physics.SyncTransforms();
            var wall = arena.transform.Find("Collision/" + name).GetComponent<BoxCollider>();
            Bounds wb = wall.bounds;
            Vector3 normal = Mathf.Abs(wb.center.x) > Mathf.Abs(wb.center.z)
                ? Vector3.right * Mathf.Sign(wb.center.x) : Vector3.forward * Mathf.Sign(wb.center.z);
            Vector3 tangent = Vector3.Cross(Vector3.up, normal);
            float plane = Vector3.Dot(wb.center, normal) - Vector3.Dot(wb.extents, Abs(normal));
            Vector3 lane = normal * (plane - 1.7f) + tangent * 3.5f;
            PhysicsScene physics = scene.GetPhysicsScene();
            if (!physics.Raycast(lane + Vector3.up * 1.5f, Vector3.down, out RaycastHit floor, 2f, 1 << 9, QueryTriggerInteraction.Ignore)
                || !floor.collider.name.StartsWith("Floor_", StringComparison.Ordinal))
                throw new InvalidOperationException("Fence test lane is not clear floor: " + name);
            GameObject robot = Object.Instantiate(original.Root);
            SceneManager.MoveGameObjectToScene(robot, scene);
            foreach (var script in robot.GetComponentsInChildren<MonoBehaviour>(true)) script.enabled = false;
            robot.SetActive(true);
            Rigidbody body = robot.GetComponent<Rigidbody>();
            var bodies = robot.GetComponentsInChildren<Rigidbody>(true);
            var colliders = robot.GetComponentsInChildren<Collider>(true).Where(c => !c.isTrigger && c.enabled).ToArray();
            float mass = (float)RuntimeRoster.Load().Find("huge").mass.reference_total_mass_kg;
            body.mass = mass - bodies.Where(b => b != body).Sum(b => b.mass); body.ResetInertiaTensor();
            Vector3 forward = Vector3.ProjectOnPlane(robot.transform.TransformDirection(original.Physics.LocalForward), Vector3.up).normalized;
            robot.transform.rotation = Quaternion.AngleAxis(Vector3.SignedAngle(forward, normal, Vector3.up), Vector3.up) * robot.transform.rotation;
            Sync(bodies);
            Bounds bounds = colliders[0].bounds; foreach (var c in colliders.Skip(1)) bounds.Encapsulate(c.bounds);
            float front = Vector3.Dot(bounds.center - robot.transform.position, normal) + Vector3.Dot(bounds.extents, Abs(normal));
            Vector3 destination = normal * (plane - front - .6f) + tangent * 3.5f;
            destination.y = robot.transform.position.y + .025f - bounds.min.y;
            robot.transform.position = destination; Sync(bodies);
            for (int i = 0; i < colliders.Length; i++)
                for (int j = i + 1; j < colliders.Length; j++) Physics.IgnoreCollision(colliders[i], colliders[j], true);
            for (int i = 0; i < 100; i++) physics.Simulate(Dt);
            float start = Vector3.Dot(body.worldCenterOfMass, normal), maxCom = start, integral = 0, gap = float.PositiveInfinity;
            float traction = Mathf.Min(1600, .8f * mass * 9.81f);
            for (int i = 0; i < 400; i++) {
                float error = Speed - Vector3.Dot(body.linearVelocity, normal);
                float candidate = Mathf.Clamp(integral + error * mass * 20 * Dt, -traction, traction);
                float total = error * mass * 10 + candidate;
                if (Mathf.Abs(total) <= traction || Mathf.Sign(error) != Mathf.Sign(total)) integral = candidate;
                body.AddForce(normal * Mathf.Clamp(error * mass * 10 + integral, -traction, traction), ForceMode.Force);
                physics.Simulate(Dt);
                maxCom = Mathf.Max(maxCom, Vector3.Dot(body.worldCenterOfMass, normal));
                if (i % 10 == 0) foreach (var c in colliders) gap = Mathf.Min(gap, Gap(c, wall));
            }
            float travel = Vector3.Dot(body.worldCenterOfMass, normal) - start;
            bool contact = gap <= .025f, inside = maxCom <= plane + .03f;
            return new WallResult { wall = name, floor = floor.collider.name, height_m = wb.size.y,
                mass_kg = mass, drive_speed_m_s = Speed, approach_travel_m = travel,
                minimum_contact_gap_m = gap, maximum_com_projection_m = maxCom, inside_plane_m = plane,
                final_outward_speed_m_s = Vector3.Dot(body.linearVelocity, normal), contact = contact, remained_inside = inside,
                passed = contact && inside && travel > .35f && float.IsFinite(body.position.sqrMagnitude)
                    && Mathf.Abs(wb.size.y - .7625f) < .001f };
        } finally {
            if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
            EditorSceneManager.ClosePreviewScene(scene);
        }
    }
    static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
    static void Sync(Rigidbody[] bodies) {
        foreach (var b in bodies) { b.position = b.transform.position; b.rotation = b.transform.rotation;
            b.linearVelocity = b.angularVelocity = Vector3.zero; b.WakeUp(); }
        Physics.SyncTransforms();
    }
    static float Gap(Collider robot, Collider wall) {
        Vector3 point = wall.ClosestPoint(robot.bounds.center), other = point;
        for (int i = 0; i < 5; i++) { other = robot.ClosestPoint(point); point = wall.ClosestPoint(other); }
        return Vector3.Distance(point, other);
    }
}
