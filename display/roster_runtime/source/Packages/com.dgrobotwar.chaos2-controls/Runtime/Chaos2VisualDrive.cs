using UnityEngine;

namespace DGRobotWar.Chaos2
{
    /// <summary>
    /// Optional Transform-based preview. Disable this component when a physics
    /// motor consumes RobotKeyboardController.DriveCommand / DriveChanged.
    /// </summary>
    public sealed class Chaos2VisualDrive : MonoBehaviour
    {
        public RobotKeyboardController Input;
        public RobotMotorProfile MotorProfile;
        public Transform MotionRoot;
        public Transform LeftWheel;
        public Transform RightWheel;

        [Tooltip("The delivered mesh points along local +X. Adjust if your importer changes orientation.")]
        public Vector3 ModelForwardAxis = Vector3.right;

        [Tooltip("Blender Y axle maps to -Z in the delivered glTF coordinate convention.")]
        public Vector3 WheelRotationAxis = Vector3.back;

        private void Update()
        {
            if (Input == null || MotorProfile == null || MotionRoot == null)
                return;
            Vector2 command = Input.DriveCommand;
            float distance = command.y * Mathf.Max(0f, MotorProfile.MaximumLinearSpeed) * Time.deltaTime;
            float yaw = command.x * Mathf.Max(0f, MotorProfile.MaximumTurnSpeed) * Time.deltaTime;
            if (ModelForwardAxis.sqrMagnitude < 0.0001f)
                return;
            MotionRoot.Rotate(Vector3.up, yaw, Space.World);
            MotionRoot.position += MotionRoot.TransformDirection(ModelForwardAxis.normalized) * distance;

            float radius = Mathf.Max(0.001f, MotorProfile.WheelRadius);
            float turnDistance = yaw * Mathf.Deg2Rad * Mathf.Max(0f, MotorProfile.WheelTrackWidth) * 0.5f;
            Vector3 axle = WheelRotationAxis.sqrMagnitude > 0.0001f
                ? WheelRotationAxis.normalized : Vector3.back;
            if (LeftWheel != null)
                LeftWheel.Rotate(axle, (distance + turnDistance) / radius * Mathf.Rad2Deg, Space.Self);
            if (RightWheel != null)
                RightWheel.Rotate(axle, (distance - turnDistance) / radius * Mathf.Rad2Deg, Space.Self);
        }
    }
}
