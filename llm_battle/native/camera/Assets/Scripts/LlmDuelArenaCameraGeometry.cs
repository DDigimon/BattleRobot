using System;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // Authored separately from the legacy camera so its pose and materials are
    // unchanged outside a red capture, including in the existing replay viewer.
    public sealed class LlmDuelArenaCameraGeometry : MonoBehaviour
    {
        [Serializable]
        public sealed class Fence
        {
            public MeshRenderer Renderer;
            public Material[] BlueMaterials;
            public Material[] RedMaterials;
        }

        public Vector3[] FramingPoints;
        public Fence[] Fences = Array.Empty<Fence>();
        const float NearClip = .05f;
        bool _fitValid;
        float _fitAspect, _fitHeight, _farClip;
        Vector3 _position;
        Quaternion _rotation;

        public static Quaternion ViewOrientation(ArenaRuntime arena) =>
            Quaternion.AngleAxis(180f, Vector3.up) * arena.ViewOrientation();

        public void Frame(Camera camera, ArenaRuntime arena, float aspect)
        {
            if (!_fitValid || _fitAspect != aspect || _fitHeight != arena.OperatingHeight)
                Fit(arena, aspect);
            camera.orthographic = false;
            camera.fieldOfView = ArenaRuntime.CameraFieldOfViewDegrees;
            camera.aspect = aspect;
            camera.nearClipPlane = NearClip;
            camera.farClipPlane = _farClip;
            camera.transform.SetPositionAndRotation(_position, _rotation);
        }

        void Fit(ArenaRuntime arena, float aspect)
        {
            if (FramingPoints == null || FramingPoints.Length < 4)
                throw new InvalidOperationException("Authored red arena framing points are missing");
            _rotation = ViewOrientation(arena);
            Quaternion inverse = Quaternion.Inverse(_rotation);
            Vector3 center = arena.ReferenceCenter;
            double vertical = Math.Tan(ArenaRuntime.CameraFieldOfViewDegrees * .5 * Mathf.Deg2Rad)
                * (1 - 2 * ArenaRuntime.ViewportMargin);
            double horizontal = vertical * aspect;
            double left = double.NegativeInfinity, right = double.PositiveInfinity;
            double bottom = double.NegativeInfinity, top = double.PositiveInfinity;
            double minimumDepth = double.PositiveInfinity, maximumDepth = double.NegativeInfinity;
            void Include(Vector3 point)
            {
                Vector3 local = inverse * (point - center);
                left = Math.Max(left, local.x - horizontal * local.z);
                right = Math.Min(right, local.x + horizontal * local.z);
                bottom = Math.Max(bottom, local.y - vertical * local.z);
                top = Math.Min(top, local.y + vertical * local.z);
                minimumDepth = Math.Min(minimumDepth, local.z);
                maximumDepth = Math.Max(maximumDepth, local.z);
            }
            foreach (Vector3 point in FramingPoints) Include(point);
            foreach (Vector3 point in arena.OperatingEnvelope) Include(point);
            double distance = Math.Max(1, Math.Max((left - right) / (2 * horizontal),
                Math.Max((bottom - top) / (2 * vertical), NearClip - minimumDepth))) + .01;
            Vector3 pan = new Vector3((float)((left + right) * .5), (float)((bottom + top) * .5), -(float)distance);
            _position = center + _rotation * pan;
            _farClip = Mathf.Max(150f, (float)(distance + maximumDepth + 10));
            _fitAspect = aspect;
            _fitHeight = arena.OperatingHeight;
            _fitValid = true;
        }

        public void Render(Camera camera)
        {
            try {
                foreach (var fence in Fences) fence.Renderer.sharedMaterials = fence.RedMaterials;
                camera.Render();
            } finally {
                foreach (var fence in Fences) fence.Renderer.sharedMaterials = fence.BlueMaterials;
            }
        }
    }
}
