using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Events;

namespace DGRobotWar.Arena
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(BoxCollider))]
    public sealed class BattleBoxPit : MonoBehaviour
    {
        [Tooltip("Invoked once when a rigidbody crosses into this pit volume.")]
        public UnityEvent<Rigidbody> Entered = new UnityEvent<Rigidbody>();

        // A compound robot can overlap the same trigger with several colliders.
        private readonly HashSet<Collider> overlaps = new HashSet<Collider>();

        private void OnTriggerEnter(Collider other)
        {
            Rigidbody body = other.attachedRigidbody;
            if (other.isTrigger || body == null)
                return;

            // Physics can omit an exit event when an overlapping collider is deactivated.
            overlaps.RemoveWhere(collider => collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy);
            bool alreadyInside = overlaps.Any(overlapping => overlapping.attachedRigidbody == body);
            if (overlaps.Add(other) && !alreadyInside)
                Entered.Invoke(body);
        }

        private void OnTriggerExit(Collider other)
        {
            overlaps.Remove(other);
        }

        private void OnDisable()
        {
            overlaps.Clear();
        }
    }
}
