using UnityEngine;

namespace DGRobotWar.Arena
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Rigidbody))]
    public sealed class BattleBoxDeckRoller : MonoBehaviour
    {
        [SerializeField] private Transform visualPivot;
        [SerializeField, Tooltip("Signed revolutions per minute about this body's local X axis.")]
        private float rpm;

        private Rigidbody rollerBody;
        private Quaternion visualOffset;

        public float Rpm => rpm;
        public Transform VisualPivot => visualPivot;

        public void SetUp(Transform pivot, float revolutionsPerMinute)
        {
            visualPivot = pivot;
            rpm = revolutionsPerMinute;
        }

        private void OnEnable()
        {
            if (visualPivot == null)
            {
                Debug.LogError("The arena roller is missing its visual pivot.", this);
                enabled = false;
                return;
            }

            rollerBody = GetComponent<Rigidbody>();
            visualOffset = Quaternion.Inverse(transform.rotation) * visualPivot.rotation;
        }

        private void FixedUpdate()
        {
            float stepDegrees = rpm * 6f * Time.fixedDeltaTime;
            rollerBody.MoveRotation(rollerBody.rotation * Quaternion.AngleAxis(stepDegrees, Vector3.right));
        }

        private void LateUpdate()
        {
            visualPivot.rotation = transform.rotation * visualOffset;
        }
    }
}
