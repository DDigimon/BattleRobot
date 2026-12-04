using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using DGRobotWar.Arena;
using DGRobotWar.Arena.Editor;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class RosterArenaBuild
{
    const string Folder = "Assets/Arena";

    public static void Create(RosterPlayerBridge bridge)
    {
        var importer = AssetImporter.GetAtPath(Folder + "/dg_arena.fbx") as ModelImporter;
        if (importer == null) throw new InvalidOperationException("Arena FBX importer missing");
        importer.isReadable = true;
        importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
        importer.importAnimation = true;
        importer.SaveAndReimport();
        GameObject root = BattleBoxArenaBuilder.CreateIntegratedArena(
            AssetDatabase.LoadAssetAtPath<TextAsset>(Folder + "/arena_layout.json"),
            AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/dg_arena.fbx"), Folder);
        var arena = root.AddComponent<ArenaRuntime>();
        arena.BlueSpawn = root.transform.Find("Spawns/Blue");
        arena.RedSpawn = root.transform.Find("Spawns/Red");
        arena.FloorCorners = root.transform.Find("Floor Footprint").Cast<Transform>().Select(t => t.position).ToArray();
        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        arena.ArenaBounds = renderers[0].bounds;
        foreach (Renderer renderer in renderers.Skip(1)) arena.ArenaBounds.Encapsulate(renderer.bounds);
        Vector3[] geometry = CollectGeometry(root);
        arena.SourceVertexCount = geometry.Length;
        arena.FramingPoints = FramingHull(geometry, arena);
        arena.SolidColliderCount = root.GetComponentsInChildren<Collider>().Count(c => !c.isTrigger);
        arena.RollerCount = root.GetComponentsInChildren<BattleBoxDeckRoller>().Length;
        string[] fencePrefixes = { "Barrier_", "Glazing_", "Sill_Reflector_", "Door_", "Top_Box_Beam_",
            "Top_Beam_Edge_", "Column_Shoe_", "Lower_Kickrail_", "Kickrail_", "Corner_" };
        arena.PerimeterVisualCount = root.transform.Find("Visuals").GetComponentsInChildren<MeshRenderer>(true)
            .Count(renderer => fencePrefixes.Any(prefix => renderer.name.StartsWith(prefix, StringComparison.Ordinal)));
        arena.PerimeterColliderCount = root.transform.Find("Collision").GetComponentsInChildren<Collider>(true)
            .Count(collider => collider.name.StartsWith("Barrier_", StringComparison.Ordinal));
        arena.PerimeterFenceHeight = root.transform.Find("Collision").GetComponentsInChildren<Collider>(true)
            .Where(collider => collider.name.StartsWith("Barrier_", StringComparison.Ordinal))
            .Select(collider => collider.bounds.size.y).DefaultIfEmpty(0).Max();
        bridge.Arena = arena;
    }

    public static void PlaceAndValidate(RosterPlayerBridge bridge)
    {
        ArenaRuntime arena = bridge.Arena;
        foreach (RosterRobot robot in bridge.Robots) {
            Place(robot.Root.transform, robot.Physics.LocalForward, arena.BlueSpawn);
            SyncBodies(robot.Root);
        }
        Place(bridge.PhysicsScene.TargetRoot.transform, Vector3.left, arena.RedSpawn);
        SyncBodies(bridge.PhysicsScene.TargetRoot);
        Physics.SyncTransforms();

        // An arena-only fit can crop the far robot's raised weapon. Cover an
        // upright operating prism over the whole playable floor, including the
        // maximum mesh/hinge sweep and the raised deck, before reducing support.
        Vector3[] allGeometry = CollectGeometry(arena.gameObject);
        RobotGeometry[] robotGeometry = bridge.Robots.Select(CollectRobotGeometry).ToArray();
        float sweptHeight = robotGeometry.Max(row => row.maximum_swept_height_m);
        arena.OperatingHeight = Mathf.Max(2.2f, sweptHeight + .1524f + .1f);
        arena.OperatingEnvelope = new Vector3[8];
        for (int i = 0; i < 8; i++) {
            Vector3 corner = arena.FloorCorners[i & 3];
            corner.y = (i & 4) == 0 ? .025f : arena.OperatingHeight;
            arena.OperatingEnvelope[i] = corner;
        }
        arena.FramingPoints = FramingHull(allGeometry.Concat(arena.OperatingEnvelope).ToArray(), arena);

        bool placed = bridge.Robots.All(robot =>
            Vector2.Distance(new Vector2(robot.Root.transform.position.x, robot.Root.transform.position.z),
                new Vector2(arena.BlueSpawn.position.x, arena.BlueSpawn.position.z)) < .0001f
            && Vector3.Dot(Vector3.ProjectOnPlane(robot.Root.transform.TransformDirection(robot.Physics.LocalForward), Vector3.up).normalized,
                arena.BlueSpawn.forward) > .9999f);
        Transform target = bridge.PhysicsScene.TargetRoot.transform;
        bool targetPlaced = Vector2.Distance(new Vector2(target.position.x, target.position.z),
                new Vector2(arena.RedSpawn.position.x, arena.RedSpawn.position.z)) < .0001f
            && Vector3.Dot(target.TransformDirection(Vector3.left).normalized, arena.RedSpawn.forward) > .9999f;
        bool layers = arena.GetComponentsInChildren<Collider>().All(c => c.gameObject.layer == 9);
        bool noOldFloor = GameObject.Find("Physical floor") == null && GameObject.Find("Visual floor (no collisions)") == null;
        var pit = arena.GetComponentInChildren<BattleBoxPit>().GetComponent<BoxCollider>();
        Vector3 ray = pit.bounds.center; ray.y = 1;
        bool openPit = Physics.Raycast(ray, Vector3.down, out RaycastHit hit, 6f, 1 << 9, QueryTriggerInteraction.Ignore)
            && hit.collider.name == "Pit_Bed" && Mathf.Abs(hit.point.y + 2.5f) < .01f;
        bool view = true, tight = true, closer = true, actorsInFrame = true;
        bool envelopeVisible = true, edgeMeshesVisible = true;
        float minimumMargin = 1, minimumCoverage = 1;
        float[] aspects = new[] { 960f / 600f, 320f / 1200f, 1920f / 200f };
        var coverageByAspect = new List<Vector2>();
        var zoomByAspect = new List<float>();
        foreach (float aspect in aspects) {
            arena.FrameCamera(bridge.CaptureCamera, aspect);
            foreach (Vector3 corner in allGeometry.Concat(arena.FloorCorners)) {
                Vector3 point = bridge.CaptureCamera.WorldToViewportPoint(corner);
                float margin = Mathf.Min(point.x, point.y, 1 - point.x, 1 - point.y);
                minimumMargin = Mathf.Min(minimumMargin, margin);
                view &= point.z > bridge.CaptureCamera.nearClipPlane && point.z < bridge.CaptureCamera.farClipPlane
                    && margin >= ArenaRuntime.ViewportMargin - .0001f;
            }
            envelopeVisible &= arena.OperatingEnvelope.All(point => InFrame(bridge.CaptureCamera, point));
            edgeMeshesVisible &= robotGeometry.All(row => EdgeMeshesInFrame(row, arena, bridge.CaptureCamera));
            foreach (Vector3 center in bridge.Robots.Select(robot => PhysicsDebugScene.VisibleBounds(robot.Root).center)
                .Append(PhysicsDebugScene.VisibleBounds(bridge.PhysicsScene.TargetRoot).center)) {
                Vector3 point = bridge.CaptureCamera.WorldToViewportPoint(center);
                actorsInFrame &= point.z > bridge.CaptureCamera.nearClipPlane && point.z < bridge.CaptureCamera.farClipPlane
                    && point.x >= ArenaRuntime.ViewportMargin && point.x <= 1 - ArenaRuntime.ViewportMargin
                    && point.y >= ArenaRuntime.ViewportMargin && point.y <= 1 - ArenaRuntime.ViewportMargin;
            }
            ArenaSnapshot fit = arena.Snapshot(bridge.CaptureCamera);
            float coverage = Mathf.Max(fit.framing_viewport_coverage.x, fit.framing_viewport_coverage.y);
            minimumCoverage = Mathf.Min(minimumCoverage, coverage);
            tight &= coverage >= .95f && coverage <= .961f;
            closer &= fit.camera_zoom_factor > 1.001f;
            coverageByAspect.Add(fit.framing_viewport_coverage); zoomByAspect.Add(fit.camera_zoom_factor);
        }
        arena.FrameCamera(bridge.CaptureCamera, 960f / 600f);
        bool nearFenceTransparent = FadeNearFence(arena, bridge.CaptureCamera);
        Vector3 cameraBefore = bridge.CaptureCamera.transform.position;
        Quaternion rotationBefore = bridge.CaptureCamera.transform.rotation;
        float fieldOfViewBefore = bridge.CaptureCamera.fieldOfView;
        RosterRobot sample = bridge.Robots[0];
        Vector3 born = sample.Root.transform.position;
        sample.Root.transform.position += new Vector3(2, 0, 1);
        arena.FrameCamera(bridge.CaptureCamera, 960f / 600f);
        bool fixedView = bridge.CaptureCamera.transform.position == cameraBefore
            && Quaternion.Angle(bridge.CaptureCamera.transform.rotation, rotationBefore) < .0001f
            && bridge.CaptureCamera.fieldOfView == fieldOfViewBefore && !bridge.CaptureCamera.orthographic;
        sample.Root.transform.position = born; SyncBodies(sample.Root); Physics.SyncTransforms();
        bool hugeReversed = bridge.Robots.Single(r => r.Id == "huge").Control.Slots[0].Amplitude == -420;
        ArenaSnapshot camera = arena.Snapshot(bridge.CaptureCamera);
        // Compare the actual mesh footprint with the deployed low-fence
        // camera. Distance alone is not an enlargement metric after a yaw
        // change, and its old AABB-based zoom value has a different reference.
        Vector3 oldCameraPosition = new Vector3(-15.654518127441406f, 12.733389854431152f, -10.810662269592285f);
        Quaternion oldCameraRotation = new Quaternion(.3205340504646301f, .4175097644329071f, -.16026698052883148f, .8350197672843933f);
        float[] projectedZoom = robotGeometry.Select(row => Mathf.Sqrt(
            ProjectedArea(row.points, bridge.CaptureCamera.transform.position, bridge.CaptureCamera.transform.rotation)
            / ProjectedArea(row.points, oldCameraPosition, oldCameraRotation))).ToArray();
        float hugeProjectedZoom = projectedZoom[Array.FindIndex(robotGeometry, row => row.robot_id == "huge")];
        bool projectedLarger = hugeProjectedZoom > 1.01f;
        bool perspective = !bridge.CaptureCamera.orthographic && Mathf.Abs(camera.camera_field_of_view_deg - 42) < .001f;
        bool oblique = camera.camera_elevation_deg >= 35 - .001f && camera.camera_elevation_deg <= 55 + .001f;
        Vector3 blueProbe = arena.BlueSpawn.position + Vector3.up * .3f;
        Vector3 blueSight = blueProbe - bridge.CaptureCamera.transform.position;
        bool blueVisible = !Physics.Raycast(bridge.CaptureCamera.transform.position, blueSight.normalized,
            out RaycastHit obstruction, blueSight.magnitude - .05f, 1 << 9, QueryTriggerInteraction.Ignore);
        bool robotCentersVisible = bridge.Robots.All(robot => {
            Vector3 sight = PhysicsDebugScene.VisibleBounds(robot.Root).center - bridge.CaptureCamera.transform.position;
            return !Physics.Raycast(bridge.CaptureCamera.transform.position, sight.normalized,
                sight.magnitude - .05f, 1 << 9, QueryTriggerInteraction.Ignore);
        });
        bool speeds = bridge.Robots.All(robot => Mathf.Abs(robot.LinearSpeed - 1.2f) < .0001f
            && Mathf.Abs(robot.TurnSpeed - 90) < .0001f);
        float hugeAuthoredAmplitude = bridge.Robots.Single(r => r.Id == "huge").Control.Slots[0].Amplitude;
        TuningValues[] defaults = bridge.Robots.Select(robot => robot.CreateDefaultTuning()).ToArray();
        bool canonicalDefaults = defaults.All(value => {
            TuningValues roundTrip = JsonUtility.FromJson<TuningValues>(JsonUtility.ToJson(value));
            return value.drive_speed_m_s == 1.2d && value.turn_speed_deg_s == 90d
                && roundTrip.drive_speed_m_s == 1.2d && roundTrip.turn_speed_deg_s == 90d;
        });
        bool defaultFactoryPure = hugeAuthoredAmplitude == -420
            && bridge.Robots.Single(r => r.Id == "huge").Control.Slots[0].Amplitude == hugeAuthoredAmplitude;
        const float priorDistance = 25.39284896850586f;
        Collider[] walls = arena.transform.Find("Collision").GetComponentsInChildren<Collider>(true)
            .Where(collider => collider.name.StartsWith("Barrier_", StringComparison.Ordinal)).ToArray();
        bool quarterFences = arena.PerimeterVisualCount == 194;
        bool quarterCollision = walls.Length == 4 && walls.All(wall => Mathf.Abs(wall.bounds.size.y - .7625f) < .001f
            && Mathf.Abs(wall.bounds.min.y) < .001f);
        bool stopsExit = quarterCollision && walls.All(wall => {
            Vector3 direction = Vector3.ProjectOnPlane(wall.bounds.center - arena.ReferenceCenter, Vector3.up).normalized;
            Vector3 start = wall.bounds.center - direction;
            bool blocks = Physics.Raycast(start, direction, out RaycastHit boundaryHit, 2f, 1 << 9,
                QueryTriggerInteraction.Ignore) && boundaryHit.collider == wall;
            start.y = wall.bounds.max.y + .1f;
            return blocks && !Physics.Raycast(start, direction, 2f, 1 << 9, QueryTriggerInteraction.Ignore);
        });
        bool closerThanEnclosed = camera.camera_distance_m < priorDistance - .01f;
        bool hugeContainment = LowFenceContainmentCheck.Verify(bridge, arena);
        var report = new Report {
            passed = placed && targetPlaced && layers && noOldFloor && openPit && view && fixedView && hugeReversed
                && perspective && oblique && blueVisible && robotCentersVisible && speeds && tight && closer
                && canonicalDefaults && defaultFactoryPure && actorsInFrame && quarterFences && quarterCollision && stopsExit && closerThanEnclosed && hugeContainment
                && envelopeVisible && edgeMeshesVisible && nearFenceTransparent && projectedLarger
                && bridge.Robots.Length == 10 && arena.SolidColliderCount == 18 && arena.RollerCount == 2,
            perimeter_fences_quarter_height = quarterFences, perimeter_collision_quarter_height = quarterCollision,
            low_fence_stops_exit = stopsExit,
            huge_four_wall_physics_containment = hugeContainment,
            operating_envelope_covers_all_robot_weapon_sweeps = arena.OperatingHeight >= sweptHeight + .1524f + .099f,
            all_robot_meshes_visible_at_arena_edges_all_capture_aspects = edgeMeshesVisible,
            operating_envelope_visible_all_capture_aspects = envelopeVisible,
            operating_envelope_height_m = arena.OperatingHeight,
            maximum_robot_weapon_swept_height_m = sweptHeight,
            robot_pose_checks_per_aspect = robotGeometry.Length * 8 * 4,
            robot_operating_geometry = robotGeometry.Select(row => new RobotEnvelopeReport {
                robot_id = row.robot_id, vertex_count = row.points.Length,
                maximum_swept_height_m = row.maximum_swept_height_m }).ToArray(),
            near_fence_visuals_transparent = nearFenceTransparent,
            near_fence_transparent_renderer_count = arena.NearFenceTransparentRendererCount,
            near_fence_opacity = arena.NearFenceOpacity,
            blue_spawn_projected_larger_than_low_fence_baseline = projectedLarger,
            blue_spawn_projected_zoom_factor = hugeProjectedZoom,
            robot_projected_zoom_factors = projectedZoom,
            all_robot_centers_in_frame_all_capture_aspects = actorsInFrame,
            prior_camera_distance_m = priorDistance, camera_closer_than_enclosed_arena = closerThanEnclosed,
            enclosed_to_low_fence_camera_zoom_factor = priorDistance / camera.camera_distance_m,
            unity_version = Application.unityVersion, robot_count = bridge.Robots.Length,
            all_robots_blue_facing_red = placed, target_red_facing_blue = targetPlaced,
            ground_collision_layers_valid = layers, legacy_full_floor_removed = noOldFloor,
            pit_open_to_bed = openPit, pit_first_hit_name = hit.collider != null ? hit.collider.name : "missing",
            arena_corners_visible_all_capture_aspects = view, minimum_viewport_margin = minimumMargin,
            actual_geometry_visible_all_capture_aspects = view, tight_frame_coverage = tight,
            camera_closer_than_previous_fit_all_aspects = closer,
            source_vertex_count = arena.SourceVertexCount, framing_hull_point_count = arena.FramingPoints.Length,
            minimum_dominant_axis_coverage = minimumCoverage, coverage_by_aspect = coverageByAspect.ToArray(),
            zoom_factor_by_aspect = zoomByAspect.ToArray(),
            camera_fixed_when_robot_moves = fixedView, huge_rotation_reversed = hugeReversed,
            camera_has_perspective_projection = perspective, camera_oblique_elevation = oblique,
            blue_spawn_visible_without_wall_occlusion = blueVisible,
            all_robot_centers_visible_without_wall_occlusion = robotCentersVisible,
            blue_spawn_obstruction = obstruction.collider != null ? obstruction.collider.name : "none",
            all_default_drive_speeds_1_2_and_turn_90 = speeds,
            default_drive_speeds_m_s = bridge.Robots.Select(robot => robot.LinearSpeed).ToArray(),
            canonical_default_tuning_roundtrip = canonicalDefaults,
            default_tuning_factory_preserves_authored_spin_amplitude = defaultFactoryPure,
            canonical_default_drive_speeds_m_s = defaults.Select(value => value.drive_speed_m_s).ToArray(),
            solid_colliders = arena.SolidColliderCount, rollers = arena.RollerCount,
            blue_spawn = arena.BlueSpawn.position, red_spawn = arena.RedSpawn.position,
            camera = camera
        };
        File.WriteAllText(Path.GetFullPath(Path.Combine(Application.dataPath, "../../quality-view-verification.json")),
            JsonUtility.ToJson(report, true));
        if (!report.passed) throw new InvalidOperationException("Arena integration validation failed: " + JsonUtility.ToJson(report));
        Debug.Log("ROSTER_ARENA_VERIFIED " + JsonUtility.ToJson(report));
    }

    static Vector3[] CollectGeometry(GameObject root)
    {
        var points = new List<Vector3>();
        foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>(true)) {
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) continue;
            foreach (Vector3 local in filter.sharedMesh.vertices)
                points.Add(filter.transform.TransformPoint(local));
        }
        if (points.Count < 4) throw new InvalidOperationException("Arena visible mesh geometry is missing");
        return points.ToArray();
    }

    sealed class RobotGeometry
    {
        public string robot_id;
        public Vector3 origin;
        public Vector3[] points;
        public float maximum_swept_height_m;
    }

    static RobotGeometry CollectRobotGeometry(RosterRobot robot)
    {
        var points = new List<Vector3>();
        float maximum = float.NegativeInfinity, minimum = float.PositiveInfinity;
        foreach (MeshRenderer renderer in robot.Root.GetComponentsInChildren<MeshRenderer>(true)) {
            if (!renderer.enabled || renderer.name.Contains("guide_")) continue;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) continue;
            PhysicsWeapon[] chain = robot.Physics.Weapons
                .Where(weapon => filter.transform.IsChildOf(weapon.Body.transform)).ToArray();
            foreach (Vector3 vertex in filter.sharedMesh.vertices) {
                Vector3 point = filter.transform.TransformPoint(vertex);
                points.Add(point); minimum = Mathf.Min(minimum, point.y); maximum = Mathf.Max(maximum, point.y);
                if (chain.Length == 0) continue;
                if (chain.Length == 1) {
                    PhysicsWeapon weapon = chain[0];
                    Vector3 pivot = weapon.Body.transform.TransformPoint(weapon.Joint.anchor);
                    Vector3 axis = weapon.Body.transform.TransformDirection(weapon.Axis).normalized;
                    Vector3 delta = point - pivot;
                    float parallel = Vector3.Dot(delta, axis);
                    float radius = (delta - axis * parallel).magnitude;
                    // Exact vertical extremum of a complete hinge revolution.
                    // Cycle mechanisms use the same conservative full sweep.
                    maximum = Mathf.Max(maximum, pivot.y + axis.y * parallel
                        + Mathf.Sqrt(Mathf.Max(0, 1 - axis.y * axis.y)) * radius);
                } else {
                    // Nested arm + spinner: enclose each inner rotation by a
                    // sphere, then propagate it to the outer hinge. Rotation
                    // cannot move any child vertex outside these radii.
                    PhysicsWeapon[] ordered = chain.OrderByDescending(weapon => Depth(weapon.Body.transform)).ToArray();
                    Vector3 center = point; float radius = 0;
                    foreach (PhysicsWeapon weapon in ordered) {
                        Vector3 pivot = weapon.Body.transform.TransformPoint(weapon.Joint.anchor);
                        radius += Vector3.Distance(center, pivot); center = pivot;
                    }
                    maximum = Mathf.Max(maximum, center.y + radius);
                }
            }
        }
        if (points.Count == 0 || !float.IsFinite(maximum) || !float.IsFinite(minimum))
            throw new InvalidOperationException("Robot operating geometry missing: " + robot.Id);
        return new RobotGeometry { robot_id = robot.Id, origin = robot.Root.transform.position,
            points = points.ToArray(), maximum_swept_height_m = maximum - minimum };
    }

    static int Depth(Transform node)
    {
        int depth = 0; while (node.parent != null) { depth++; node = node.parent; } return depth;
    }

    static bool InFrame(Camera camera, Vector3 point)
    {
        Vector3 projected = camera.WorldToViewportPoint(point);
        const float tolerance = .0002f;
        return projected.z > camera.nearClipPlane && projected.z < camera.farClipPlane
            && projected.x >= ArenaRuntime.ViewportMargin - tolerance && projected.x <= 1 - ArenaRuntime.ViewportMargin + tolerance
            && projected.y >= ArenaRuntime.ViewportMargin - tolerance && projected.y <= 1 - ArenaRuntime.ViewportMargin + tolerance;
    }

    static float ProjectedArea(Vector3[] points, Vector3 cameraPosition, Quaternion cameraRotation)
    {
        Quaternion inverse = Quaternion.Inverse(cameraRotation);
        float vertical = Mathf.Tan(ArenaRuntime.CameraFieldOfViewDegrees * .5f * Mathf.Deg2Rad);
        Vector2 min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
        Vector2 max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
        foreach (Vector3 point in points) {
            Vector3 local = inverse * (point - cameraPosition);
            if (local.z <= 0) throw new InvalidOperationException("Robot is behind a comparison camera");
            Vector2 projected = new Vector2(.5f + local.x / (2 * vertical * 1.6f * local.z),
                .5f + local.y / (2 * vertical * local.z));
            min = Vector2.Min(min, projected); max = Vector2.Max(max, projected);
        }
        return Mathf.Max(.000000001f, (max.x - min.x) * (max.y - min.y));
    }

    static bool EdgeMeshesInFrame(RobotGeometry robot, ArenaRuntime arena, Camera camera)
    {
        float left = arena.FloorCorners.Min(point => point.x), right = arena.FloorCorners.Max(point => point.x);
        float near = arena.FloorCorners.Min(point => point.z), far = arena.FloorCorners.Max(point => point.z);
        foreach (float yaw in new[] { 0f, 90f, 180f, 270f }) {
            Quaternion turn = Quaternion.AngleAxis(yaw, Vector3.up);
            Vector3[] rotated = Array.ConvertAll(robot.points, point => turn * (point - robot.origin));
            float minX = rotated.Min(point => point.x), maxX = rotated.Max(point => point.x);
            float minZ = rotated.Min(point => point.z), maxZ = rotated.Max(point => point.z);
            float minY = rotated.Min(point => point.y);
            float[] xs = { left - minX, (left + right - minX - maxX) * .5f, right - maxX };
            float[] zs = { near - minZ, (near + far - minZ - maxZ) * .5f, far - maxZ };
            for (int x = 0; x < 3; x++) for (int z = 0; z < 3; z++) {
                if (x == 1 && z == 1) continue;
                Vector3 at = new Vector3(xs[x], .025f - minY, zs[z]);
                foreach (Vector3 point in rotated)
                    if (!InFrame(camera, at + point)) return false;
            }
        }
        return true;
    }

    static bool FadeNearFence(ArenaRuntime arena, Camera camera)
    {
        const float opacity = .28f;
        var nearSides = new HashSet<string>(arena.transform.Find("Collision").GetComponentsInChildren<Collider>()
            .Where(wall => wall.name.StartsWith("Barrier_", StringComparison.Ordinal)
                && Vector3.Dot(Vector3.ProjectOnPlane(wall.bounds.center - arena.ReferenceCenter, Vector3.up),
                    Vector3.ProjectOnPlane(camera.transform.position - arena.ReferenceCenter, Vector3.up)) > 0)
            .Select(wall => wall.name.Substring("Barrier_".Length)));
        var materials = new Dictionary<Material, Material>();
        string[] prefixes = { "Barrier_", "Glazing_", "Sill_Reflector_", "Door_", "Top_Box_Beam_",
            "Top_Beam_Edge_", "Column_Shoe_", "Lower_Kickrail_", "Kickrail_", "Corner_" };
        int count = 0;
        foreach (MeshRenderer renderer in arena.transform.Find("Visuals").GetComponentsInChildren<MeshRenderer>(true)) {
            string name = renderer.name;
            if (!prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) continue;
            bool near = nearSides.Any(side => name.EndsWith("_" + side, StringComparison.Ordinal))
                || name.StartsWith("Corner_", StringComparison.Ordinal)
                    && nearSides.Any(side => name.Substring(name.LastIndexOf('_') + 1).Contains(side.Substring(0, 1)));
            if (!near) continue;
            Material[] assigned = renderer.sharedMaterials;
            for (int i = 0; i < assigned.Length; i++) {
                Material original = assigned[i];
                if (original == null) continue;
                if (!materials.TryGetValue(original, out Material faded)) {
                    string path = Folder + "/Near Fence " + original.name.Replace('/', '_') + ".mat";
                    faded = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (faded == null) { faded = new Material(original); AssetDatabase.CreateAsset(faded, path); }
                    faded.CopyPropertiesFromMaterial(original);
                    Color color = faded.color; color.a = Mathf.Min(color.a, opacity); faded.color = color;
                    faded.SetOverrideTag("RenderType", "Transparent"); faded.SetFloat("_ZWrite", 0);
                    bool universal = GraphicsSettings.currentRenderPipeline?.GetType().Name == "UniversalRenderPipelineAsset";
                    if (universal) {
                        faded.SetFloat("_Surface", 1); faded.SetFloat("_SrcBlend", (int)BlendMode.SrcAlpha);
                        faded.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); faded.SetShaderPassEnabled("DepthOnly", false);
                    } else {
                        faded.SetFloat("_Mode", 3); faded.SetFloat("_SrcBlend", (int)BlendMode.One);
                        faded.EnableKeyword("_ALPHAPREMULTIPLY_ON");
                    }
                    faded.SetFloat("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                    faded.renderQueue = (int)RenderQueue.Transparent; EditorUtility.SetDirty(faded);
                    materials.Add(original, faded);
                }
                assigned[i] = faded;
            }
            renderer.sharedMaterials = assigned; count++;
        }
        arena.NearFenceTransparentRendererCount = count; arena.NearFenceOpacity = opacity;
        return nearSides.Count == 2 && count > 0 && materials.Values.All(material => material.color.a <= .3f
            && material.renderQueue == (int)RenderQueue.Transparent);
    }

    static Vector3[] FramingHull(Vector3[] world, ArenaRuntime arena)
    {
        Quaternion inverse = Quaternion.Inverse(arena.ViewOrientation());
        Vector3[] local = Array.ConvertAll(world, p => inverse * (p - arena.ReferenceCenter));
        var chosen = new HashSet<int>();
        foreach (int axis in new[] { 0, 1 }) {
            var sorted = Enumerable.Range(0, local.Length).OrderBy(i => local[i][axis]).ThenBy(i => local[i].z).ToArray();
            var unique = new List<int>();
            foreach (int i in sorted)
                if (unique.Count == 0 || local[unique[unique.Count - 1]][axis] != local[i][axis]
                    || local[unique[unique.Count - 1]].z != local[i].z) unique.Add(i);
            var hull = new List<int>();
            foreach (int i in unique) {
                while (hull.Count >= 2 && Cross(local[hull[hull.Count - 2]], local[hull[hull.Count - 1]], local[i], axis) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(i);
            }
            int lower = hull.Count;
            for (int n = unique.Count - 2; n >= 0; n--) {
                int i = unique[n];
                while (hull.Count > lower && Cross(local[hull[hull.Count - 2]], local[hull[hull.Count - 1]], local[i], axis) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(i);
            }
            foreach (int i in hull) chosen.Add(i);
        }
        return chosen.OrderBy(i => i).Select(i => world[i]).ToArray();
    }

    static double Cross(Vector3 a, Vector3 b, Vector3 c, int axis) =>
        ((double)b[axis] - a[axis]) * ((double)c.z - a.z) - ((double)b.z - a.z) * ((double)c[axis] - a[axis]);

    static void Place(Transform root, Vector3 localForward, Transform spawn)
    {
        Vector3 forward = Vector3.ProjectOnPlane(root.TransformDirection(localForward), Vector3.up).normalized;
        root.rotation = Quaternion.AngleAxis(Vector3.SignedAngle(forward, spawn.forward, Vector3.up), Vector3.up) * root.rotation;
        Bounds bounds = PhysicsDebugScene.VisibleBounds(root.gameObject);
        root.position += new Vector3(spawn.position.x - root.position.x, spawn.position.y - bounds.min.y,
            spawn.position.z - root.position.z);
    }

    static void SyncBodies(GameObject root)
    {
        foreach (Rigidbody body in root.GetComponentsInChildren<Rigidbody>(true)) {
            body.position = body.transform.position; body.rotation = body.transform.rotation;
            body.linearVelocity = body.angularVelocity = Vector3.zero;
        }
    }

    [Serializable] sealed class Report
    {
        public bool passed, all_robots_blue_facing_red, target_red_facing_blue, ground_collision_layers_valid;
        public bool legacy_full_floor_removed, pit_open_to_bed, arena_corners_visible_all_capture_aspects;
        public bool camera_fixed_when_robot_moves, huge_rotation_reversed;
        public bool camera_has_perspective_projection, camera_oblique_elevation, all_default_drive_speeds_1_2_and_turn_90;
        public bool blue_spawn_visible_without_wall_occlusion, all_robot_centers_visible_without_wall_occlusion;
        public bool canonical_default_tuning_roundtrip, default_tuning_factory_preserves_authored_spin_amplitude;
        public bool actual_geometry_visible_all_capture_aspects, tight_frame_coverage, camera_closer_than_previous_fit_all_aspects;
        public bool perimeter_fences_quarter_height, perimeter_collision_quarter_height, low_fence_stops_exit;
        public bool huge_four_wall_physics_containment;
        public bool operating_envelope_covers_all_robot_weapon_sweeps, all_robot_meshes_visible_at_arena_edges_all_capture_aspects;
        public bool operating_envelope_visible_all_capture_aspects, near_fence_visuals_transparent;
        public float operating_envelope_height_m, maximum_robot_weapon_swept_height_m, near_fence_opacity;
        public int robot_pose_checks_per_aspect, near_fence_transparent_renderer_count;
        public bool blue_spawn_projected_larger_than_low_fence_baseline;
        public float blue_spawn_projected_zoom_factor;
        public float[] robot_projected_zoom_factors;
        public RobotEnvelopeReport[] robot_operating_geometry;
        public bool all_robot_centers_in_frame_all_capture_aspects;
        public bool camera_closer_than_enclosed_arena;
        public float prior_camera_distance_m, enclosed_to_low_fence_camera_zoom_factor;
        public int source_vertex_count, framing_hull_point_count;
        public float minimum_dominant_axis_coverage;
        public Vector2[] coverage_by_aspect;
        public float[] zoom_factor_by_aspect;
        public string unity_version, pit_first_hit_name, blue_spawn_obstruction;
        public int robot_count, solid_colliders, rollers;
        public float minimum_viewport_margin;
        public float[] default_drive_speeds_m_s;
        public double[] canonical_default_drive_speeds_m_s;
        public Vector3 blue_spawn, red_spawn;
        public ArenaSnapshot camera;
    }
    [Serializable] sealed class RobotEnvelopeReport
    {
        public string robot_id;
        public int vertex_count;
        public float maximum_swept_height_m;
    }
}
