using System;
using System.Linq;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // The pose is derived only from the arena and capture aspect, never a robot.
    public sealed class ArenaRuntime : MonoBehaviour
    {
        public Transform BlueSpawn, RedSpawn;
        public Bounds ArenaBounds;
        public Vector3[] FloorCorners;
        // The union of camera-space X/Z and Y/Z convex hulls exactly preserves
        // the perspective silhouette/support of all authored mesh vertices.
        public Vector3[] FramingPoints;
        public int SourceVertexCount;
        public Vector3[] OperatingEnvelope;
        public float OperatingHeight;
        public int NearFenceTransparentRendererCount;
        public float NearFenceOpacity;
        public int SolidColliderCount, RollerCount;
        public int PerimeterVisualCount, PerimeterColliderCount;
        public float PerimeterFenceHeight;
        public const float CameraElevationDegrees = 35f;
        public const float CameraAzimuthDegrees = 18f;
        public const float CameraFieldOfViewDegrees = 42f;
        public const float ViewportMargin = .02f;
        const float NearClip = .05f;
        [SerializeField] Vector3 _fitLookAt, _fitPosition;
        [SerializeField] Quaternion _fitRotation;
        [SerializeField] float _fitDistance, _fitFarClip, _legacyDistance, _blueZoom;
        bool _fitValid;
        float _fitAspect;
        Vector3[] _supportViewport;
        Vector3 _viewportMin, _viewportMax;
        public Vector3 CameraLookAt => _fitLookAt;
        public Vector3 ReferenceCenter => new Vector3(ArenaBounds.center.x, .35f, ArenaBounds.center.z);

        public void IncludeOperatingHeight(float height)
        {
            if (!float.IsFinite(height) || height <= OperatingHeight) return;
            OperatingHeight = height;
            if (OperatingEnvelope != null) {
                float floor = OperatingEnvelope.Min(point => point.y);
                for (int i = 0; i < OperatingEnvelope.Length; i++) if (OperatingEnvelope[i].y > floor + .001f) OperatingEnvelope[i].y = height;
                FramingPoints = FramingPoints.Concat(OperatingEnvelope).ToArray();
            }
            _fitValid = false;
        }
        public Quaternion ViewOrientation()
        {
            Vector3 blueForward = Vector3.ProjectOnPlane(BlueSpawn.forward, Vector3.up).normalized;
            Vector3 side = Vector3.Cross(Vector3.up, blueForward).normalized;
            float azimuth = CameraAzimuthDegrees * Mathf.Deg2Rad;
            Vector3 horizontal = -blueForward * Mathf.Cos(azimuth) + side * Mathf.Sin(azimuth);
            float elevation = CameraElevationDegrees * Mathf.Deg2Rad;
            Vector3 outward = horizontal * Mathf.Cos(elevation) + Vector3.up * Mathf.Sin(elevation);
            return Quaternion.LookRotation(-outward, Vector3.up);
        }

        public void FrameCamera(Camera camera, float aspect)
        {
            aspect = Mathf.Max(.1f, aspect);
            if (!_fitValid || Mathf.Abs(aspect - _fitAspect) > .000001f) Fit(aspect);
            camera.orthographic = false;
            camera.fieldOfView = CameraFieldOfViewDegrees;
            camera.aspect = aspect;
            camera.nearClipPlane = NearClip;
            camera.farClipPlane = _fitFarClip;
            camera.transform.SetPositionAndRotation(_fitPosition, _fitRotation);
            if (_supportViewport == null) MeasureFrame(camera);
        }

        void Fit(float aspect)
        {
            if (FramingPoints == null || FramingPoints.Length < 4)
                throw new InvalidOperationException("Authored arena framing points are missing");
            _fitRotation = ViewOrientation();
            Quaternion inverse = Quaternion.Inverse(_fitRotation);
            Vector3 center = ReferenceCenter;
            double vertical = Math.Tan(CameraFieldOfViewDegrees * .5 * Mathf.Deg2Rad) * (1 - 2 * ViewportMargin);
            double horizontal = vertical * aspect;
            double left = double.NegativeInfinity, right = double.PositiveInfinity;
            double bottom = double.NegativeInfinity, top = double.PositiveInfinity;
            double minimumDepth = double.PositiveInfinity, maximumDepth = double.NegativeInfinity;
            foreach (Vector3 point in FramingPoints) {
                Vector3 local = inverse * (point - center);
                left = Math.Max(left, local.x - horizontal * local.z);
                right = Math.Min(right, local.x + horizontal * local.z);
                bottom = Math.Max(bottom, local.y - vertical * local.z);
                top = Math.Min(top, local.y + vertical * local.z);
                minimumDepth = Math.Min(minimumDepth, local.z);
                maximumDepth = Math.Max(maximumDepth, local.z);
            }
            // These are the exact feasibility inequalities for a translated
            // perspective frustum. Pan and distance are solved together, rather
            // than fitting imaginary global-AABB corners around a fixed target.
            double distance = Math.Max(1, Math.Max((left - right) / (2 * horizontal),
                Math.Max((bottom - top) / (2 * vertical), NearClip - minimumDepth)));
            distance += .01; // Numerical cushion, not visible empty padding.
            _fitDistance = (float)distance;
            Vector3 pan = new Vector3((float)((left + right) * .5), (float)((bottom + top) * .5), 0);
            _fitLookAt = center + _fitRotation * pan;
            _fitPosition = _fitLookAt + _fitRotation * (Vector3.back * _fitDistance);
            _fitFarClip = Mathf.Max(150f, (float)(distance + maximumDepth + 10));
            _legacyDistance = LegacyDistance(aspect);
            float blueDepth = (inverse * (BlueSpawn.position - center)).z;
            _blueZoom = (_legacyDistance + blueDepth) / (_fitDistance + blueDepth);
            _fitAspect = aspect; _fitValid = true; _supportViewport = null;
        }

        public float LegacyDistance(float aspect)
        {
            Quaternion inverse = Quaternion.Inverse(ViewOrientation());
            float v = Mathf.Tan(CameraFieldOfViewDegrees * .5f * Mathf.Deg2Rad) * (1 - 2 * .045f);
            float h = v * aspect, distance = 1;
            foreach (Vector3 corner in BoundsCorners()) {
                Vector3 local = inverse * (corner - ReferenceCenter);
                distance = Mathf.Max(distance, Mathf.Abs(local.y) / v - local.z,
                    Mathf.Abs(local.x) / h - local.z, NearClip - local.z);
            }
            return distance + .02f;
        }

        void MeasureFrame(Camera camera)
        {
            Vector3[] projected = Array.ConvertAll(FramingPoints, p => camera.WorldToViewportPoint(p));
            _viewportMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            _viewportMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            var extremes = new Vector3[6];
            bool first = true;
            foreach (Vector3 p in projected) {
                if (first || p.x < _viewportMin.x) extremes[0] = p;
                if (first || p.x > _viewportMax.x) extremes[1] = p;
                if (first || p.y < _viewportMin.y) extremes[2] = p;
                if (first || p.y > _viewportMax.y) extremes[3] = p;
                if (first || p.z < _viewportMin.z) extremes[4] = p;
                if (first || p.z > _viewportMax.z) extremes[5] = p;
                _viewportMin = Vector3.Min(_viewportMin, p); _viewportMax = Vector3.Max(_viewportMax, p); first = false;
            }
            _supportViewport = extremes;
        }

        public Vector3[] BoundsCorners()
        {
            var points = new Vector3[8];
            for (int i = 0; i < points.Length; i++)
                points[i] = ArenaBounds.center + Vector3.Scale(ArenaBounds.extents,
                    new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            return points;
        }

        public ArenaSnapshot Snapshot(Camera camera)
        {
            if (!_fitValid || Mathf.Abs(camera.aspect - _fitAspect) > .000001f) FrameCamera(camera, camera.aspect);
            if (_supportViewport == null) MeasureFrame(camera);
            return new ArenaSnapshot {
                name = "DG Robot War Arena", camera_mode = "oblique_arena_overview",
                framing_mode = "safe_operating_envelope",
                controlled_team = "blue", target_team = "red",
                blue_spawn_position = BlueSpawn.position, red_spawn_position = RedSpawn.position,
                blue_spawn_forward = BlueSpawn.forward, red_spawn_forward = RedSpawn.forward,
                bounds_center = ArenaBounds.center, bounds_size = ArenaBounds.size,
                camera_position = camera.transform.position, camera_rotation = camera.transform.rotation,
                camera_orthographic = camera.orthographic, camera_orthographic_size = camera.orthographicSize,
                camera_aspect = camera.aspect, viewport_margin = ViewportMargin,
                camera_field_of_view_deg = camera.fieldOfView,
                camera_elevation_deg = Mathf.Asin((camera.transform.position - CameraLookAt).normalized.y) * Mathf.Rad2Deg,
                camera_azimuth_deg = CameraAzimuthDegrees,
                camera_distance_m = _fitDistance, camera_look_at_position = CameraLookAt,
                camera_near_clip_m = camera.nearClipPlane, camera_far_clip_m = camera.farClipPlane,
                legacy_camera_distance_m = _legacyDistance, camera_zoom_factor = _legacyDistance / _fitDistance,
                blue_spawn_zoom_factor = _blueZoom,
                framing_point_count = FramingPoints.Length, source_vertex_count = SourceVertexCount,
                operating_envelope_height_m = OperatingHeight,
                operating_envelope_corner_count = OperatingEnvelope.Length,
                operating_envelope_viewport = Array.ConvertAll(OperatingEnvelope, p => camera.WorldToViewportPoint(p)),
                near_fence_transparent_renderer_count = NearFenceTransparentRendererCount,
                near_fence_opacity = NearFenceOpacity,
                framing_viewport_min = _viewportMin, framing_viewport_max = _viewportMax,
                framing_viewport_coverage = new Vector2(_viewportMax.x - _viewportMin.x, _viewportMax.y - _viewportMin.y),
                geometry_min_depth = _viewportMin.z, geometry_max_depth = _viewportMax.z,
                framing_support_viewport = _supportViewport,
                // Diagnostic only: global AABB corners can be outside the image.
                bounds_corners_viewport = Array.ConvertAll(BoundsCorners(), p => camera.WorldToViewportPoint(p)),
                floor_corners_viewport = Array.ConvertAll(FloorCorners, p => camera.WorldToViewportPoint(p)),
                solid_collider_count = SolidColliderCount, roller_count = RollerCount,
                perimeter_visual_count = PerimeterVisualCount,
                perimeter_collider_count = PerimeterColliderCount,
                fence_absent = PerimeterVisualCount == 0 && PerimeterColliderCount == 0,
                fence_height_m = PerimeterFenceHeight,
                fence_mode = PerimeterColliderCount == 0 ? "open"
                    : Mathf.Abs(PerimeterFenceHeight - .7625f) < .001f ? "quarter_height" : "custom_height"
            };
        }
    }

    [Serializable] public sealed class ArenaSnapshot
    {
        public string name, camera_mode, framing_mode, controlled_team, target_team, fence_mode;
        public Vector3 blue_spawn_position, red_spawn_position, blue_spawn_forward, red_spawn_forward;
        public Vector3 bounds_center, bounds_size, camera_position, camera_look_at_position;
        public Quaternion camera_rotation;
        public bool camera_orthographic;
        public float camera_orthographic_size, camera_aspect, viewport_margin;
        public float camera_field_of_view_deg, camera_elevation_deg, camera_azimuth_deg, camera_distance_m;
        public float camera_near_clip_m, camera_far_clip_m, legacy_camera_distance_m, camera_zoom_factor, blue_spawn_zoom_factor;
        public int framing_point_count, source_vertex_count;
        public float operating_envelope_height_m;
        public int operating_envelope_corner_count;
        public Vector3[] operating_envelope_viewport;
        public int near_fence_transparent_renderer_count;
        public float near_fence_opacity;
        public Vector3 framing_viewport_min, framing_viewport_max;
        public Vector2 framing_viewport_coverage;
        public float geometry_min_depth, geometry_max_depth;
        public Vector3[] framing_support_viewport, bounds_corners_viewport, floor_corners_viewport;
        public int solid_collider_count, roller_count;
        public int perimeter_visual_count, perimeter_collider_count;
        public bool fence_absent;
        public float fence_height_m;
    }
}
