using UnityEngine;

namespace DGRobotWar.Chaos2
{
    /// <summary>Game-facing limits supplied by a motor model or temporary defaults.</summary>
    [CreateAssetMenu(menuName = "DG Robot War/Motor Profile", fileName = "Chaos2MotorProfile")]
    public sealed class RobotMotorProfile : ScriptableObject
    {
        [Min(0f), Tooltip("Temporary maximum forward/reverse speed in metres per second. Replace with the motor model's limit.")]
        public float MaximumLinearSpeed = 1f;

        [Min(0f), Tooltip("Temporary maximum turning speed in degrees per second.")]
        public float MaximumTurnSpeed = 90f;

        [Min(0.001f), Tooltip("Wheel radius used only for rolling appearance, in metres.")]
        public float WheelRadius = 0.115f;

        [Min(0.001f), Tooltip("Distance between drive-wheel centres, used only for turning appearance.")]
        public float WheelTrackWidth = 0.556f;
    }
}
