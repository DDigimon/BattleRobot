using UnityEngine;

namespace DGRobotWar.Actions
{
    public static class CombatSteering
    {
        public static Vector3 Planar(Vector3 vector) => new Vector3(vector.x, 0, vector.z);
        public static float Distance(Vector3 a, Vector3 b) => Planar(a - b).magnitude;
        public static float HeadingError(Vector3 forward, Vector3 direction)
        {
            forward = Planar(forward); direction = Planar(direction);
            if (forward.sqrMagnitude < .0001f || direction.sqrMagnitude < .0001f) return 0;
            return Vector3.SignedAngle(forward, direction, Vector3.up);
        }
        public static Vector2 Seek(CombatObservation o, Vector3 destination, RobotProfile p, bool reverse = false)
        {
            Vector3 delta = Planar(destination - o.Position);
            if (delta.sqrMagnitude < .00000001f) return Vector2.zero;
            float angle = HeadingError(reverse ? -o.Forward : o.Forward, delta);
            float turn = Mathf.Clamp(angle / 90f * p.TurnGain - o.AngularVelocity.y * .08f, -1, 1);
            // First turn toward the destination, then add forward traction.
            float throttle = Mathf.Clamp01(1 - Mathf.Abs(angle) / 85f) * Mathf.Clamp01(delta.magnitude / .5f) * p.MaxThrottle;
            return new Vector2(turn, reverse ? -throttle : throttle);
        }
        public static Vector3 Intercept(CombatObservation o, RobotProfile p)
            => o.TargetPosition + Planar(o.TargetVelocity) * Mathf.Clamp(p.LeadSeconds, 0, .75f);
        public static Vector3 FlankPoint(CombatObservation o, RobotProfile p, int side)
        {
            Vector3 targetForward = Planar(o.TargetForward).normalized;
            if (targetForward.sqrMagnitude < .1f) targetForward = Planar(o.Position - o.TargetPosition).normalized;
            Vector3 lateral = Vector3.Cross(Vector3.up, targetForward) * side;
            float spacing = o.SelfRadius + o.TargetRadius + .4f;
            return Intercept(o, p) + (lateral - targetForward * .5f).normalized * spacing;
        }
        public static Vector3 Ahead(CombatObservation o, Vector2 command, float distance)
        {
            Vector3 heading = Quaternion.AngleAxis(command.x * 35f, Vector3.up) * Planar(o.Forward).normalized;
            return o.Position + heading * Mathf.Sign(command.y) * distance;
        }
    }
}
