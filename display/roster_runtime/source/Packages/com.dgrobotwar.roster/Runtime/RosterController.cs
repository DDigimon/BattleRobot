using System;
using UnityEngine;

namespace DGRobotWar.Roster
{
    [DisallowMultipleComponent]
    public sealed class RosterController : MonoBehaviour
    {
        [Serializable]
        public sealed class Wheel
        {
            public Transform Node;
            public Vector3 LocalAxle;
            public float Radius;
            public float LeftOffset;
        }

        [Serializable]
        public sealed class ActionSlot
        {
            public string Label;
            public Transform Node;
            public Vector3 LocalAxis;
            public bool Continuous;
            public float Amplitude;
            public float Duration = 1.35f;
            public float CycleSpeed = 1f;

            [NonSerialized] public bool Active;
            [NonSerialized] public float Time;
            [NonSerialized] public float SpinAngle;
            [NonSerialized] public float DesiredAngle;
            [NonSerialized] public Quaternion Rest;
        }

        public Vector3 LocalForward = Vector3.forward;
        public Wheel[] Wheels = Array.Empty<Wheel>();
        public ActionSlot[] Slots = new ActionSlot[4];
        [Min(0f)] public float MaximumLinearSpeed = 1f;
        [Min(0f)] public float MaximumTurnSpeed = 90f;
        public bool PollKeyboard = true;
        public bool AllowUnfocusedExternalInput = false;
        public bool PreviewDrive = true;
        public bool ApplyActionTransforms = true;
        public Vector2 DriveCommand { get; private set; }

        private static readonly KeyCode[] Keys = { KeyCode.Q, KeyCode.W, KeyCode.E, KeyCode.R };
        private bool focused;
        private bool paused;

        private void OnEnable()
        {
            focused = Application.isFocused;
            foreach (ActionSlot slot in Slots)
                if (slot != null && slot.Node != null)
                    slot.Rest = slot.Node.localRotation;
        }

        private void OnApplicationFocus(bool value)
        {
            focused = value;
            if (!value)
                DriveCommand = Vector2.zero;
        }

        private void OnApplicationPause(bool value)
        {
            paused = value;
            if (value)
                DriveCommand = Vector2.zero;
        }

        private void OnDisable()
        {
            DriveCommand = Vector2.zero;
            foreach (ActionSlot slot in Slots)
            {
                if (slot == null || slot.Node == null)
                    continue;
                slot.Active = false;
                slot.Time = 0f;
                slot.SpinAngle = 0f;
                slot.DesiredAngle = 0f;
                slot.Node.localRotation = slot.Rest;
            }
        }

        public void SubmitDrive(Vector2 value)
        {
            DriveCommand = isActiveAndEnabled && (focused || (!PollKeyboard && AllowUnfocusedExternalInput)) && !paused
                ? new Vector2(Mathf.Clamp(value.x, -1f, 1f), Mathf.Clamp(value.y, -1f, 1f))
                : Vector2.zero;
        }

        public bool TriggerSlot(int index)
        {
            if (!isActiveAndEnabled || (!focused && (PollKeyboard || !AllowUnfocusedExternalInput)) || paused || index < 0 || index >= Mathf.Min(4, Slots.Length))
                return false;
            ActionSlot slot = Slots[index];
            if (slot == null || slot.Node == null || (!slot.Continuous && slot.Active))
                return false;
            slot.Active = !slot.Active;
            if (!slot.Continuous)
                slot.Time = 0f;
            return true;
        }

        private void Update()
        {
            if ((!focused && (PollKeyboard || !AllowUnfocusedExternalInput)) || paused)
                return;
#if ENABLE_LEGACY_INPUT_MANAGER || !UNITY_2019_3_OR_NEWER
            if (PollKeyboard)
            {
                SubmitDrive(new Vector2(
                    (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f),
                    (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f)));
                for (int i = 0; i < Keys.Length; i++)
                    if (Input.GetKeyDown(Keys[i]))
                        TriggerSlot(i);
            }
#endif
            if (PreviewDrive)
                MoveVisuals(Time.deltaTime);
            foreach (ActionSlot slot in Slots)
                if (slot != null && slot.Node != null && slot.Active)
                    Animate(slot, Time.deltaTime);
        }

        private void MoveVisuals(float dt)
        {
            float metres = DriveCommand.y * MaximumLinearSpeed * dt;
            float angle = DriveCommand.x * MaximumTurnSpeed * dt;
            transform.Rotate(Vector3.up, angle, Space.World);
            transform.position += transform.TransformDirection(LocalForward) * metres;
            foreach (Wheel wheel in Wheels)
            {
                if (wheel == null || wheel.Node == null)
                    continue;
                float travel = metres + angle * Mathf.Deg2Rad * wheel.LeftOffset;
                wheel.Node.Rotate(wheel.LocalAxle, travel / Mathf.Max(.01f, wheel.Radius) * Mathf.Rad2Deg, Space.Self);
            }
        }

        private void Animate(ActionSlot slot, float dt)
        {
            float degrees;
            if (slot.Continuous) {
                slot.Time += dt;
                slot.SpinAngle = Mathf.Repeat(slot.SpinAngle + dt * slot.Amplitude, 360f);
                degrees = slot.SpinAngle;
            }
            else
            {
                slot.Time += dt * slot.CycleSpeed;
                float phase = Mathf.Clamp01(slot.Time / Mathf.Max(.05f, slot.Duration));
                degrees = slot.Amplitude * .5f * (1f - Mathf.Cos(2f * Mathf.PI * phase));
                slot.Active = phase < 1f;
            }
            slot.DesiredAngle = degrees;
            if (ApplyActionTransforms) slot.Node.localRotation = slot.Rest * Quaternion.AngleAxis(degrees, slot.LocalAxis);
        }
    }
}
