using System.Collections.Generic;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    public sealed class PhysicsContactProbe : MonoBehaviour
    {
        public PhysicsActor Actor;
        public bool Weapon;
        public int Slot;
        public float TargetForce;
        public float TargetStepDuration;
        public int TargetContacts;
        public Vector3 TargetNormal;
        public Vector3 TargetPoint;
        public bool LowerJaw, AcceptGripBase;
        public float LastContactTime = -100;
        public int ContactCount;
        public float LastGroundContactTime = -100;
        public Vector3 GroundForce;
        public string GroundCollider, GroundMaterial;
        Vector3 _loadedNormal, _loadedPoint;
        float _loadedImpulse;
        readonly Dictionary<Collider, float> _groundContacts = new Dictionary<Collider, float>();

        void OnCollisionEnter(Collision collision) { Record(collision); }
        void OnCollisionStay(Collision collision) { Record(collision); }

        void Record(Collision collision)
        {
            LastContactTime = Time.fixedTime;
            ContactCount = collision.contactCount;
            if (collision.gameObject.layer == 9) {
                bool supported = false;
                foreach (var contact in collision.contacts)
                    if (Vector3.Dot(contact.normal, Vector3.up) > 0.4f) {
                        LastGroundContactTime = Time.fixedTime; supported = true;
                        _groundContacts[contact.thisCollider] = Time.fixedTime;
                        GroundCollider = contact.thisCollider.name;
                        var mat = contact.thisCollider.sharedMaterial;
                        GroundMaterial = mat == null ? "default" : mat.name + " static=" + mat.staticFriction + " dynamic=" + mat.dynamicFriction + " " + mat.frictionCombine;
                    }
                if (supported) GroundForce += collision.impulse / Time.fixedDeltaTime;
            }
            if (Actor == null || Actor.Scene == null || !Actor.Scene.Enabled ||
                !Actor.Scene.IsTargetBody(collision.rigidbody)) return;
            TargetStepDuration = Time.fixedDeltaTime;
            if (Weapon && Actor.Scene.Health != null) Actor.Scene.Health.RecordContact(Actor, Slot, collision);
            bool lower = false;
            Vector3 normal = Vector3.zero;
            Vector3 point = Vector3.zero;
            int count = 0;
            float impulse = 0;
            foreach (var contact in collision.contacts) {
                bool match = Weapon || AcceptGripBase; lower |= !Weapon && AcceptGripBase;
                if (!Weapon && !AcceptGripBase) {
                    Transform node = contact.thisCollider.transform;
                    while (node != null && node != Actor.transform) {
                        if (node.name == "lower_jaw") { match = true; lower = true; break; }
                        node = node.parent;
                    }
                }
                if (!match) continue;
                normal += contact.normal; point += contact.point; count++;
                float weight = contact.impulse.magnitude;
                _loadedNormal += contact.normal * weight; _loadedPoint += contact.point * weight;
                _loadedImpulse += weight; impulse += weight;
            }
            if (count == 0) return;
            TargetForce += impulse / Mathf.Max(Time.fixedDeltaTime, 0.001f);
            TargetPoint = (TargetPoint * TargetContacts + point) / (TargetContacts + count);
            TargetNormal = (TargetNormal * TargetContacts + normal).normalized;
            TargetContacts += count; LowerJaw |= lower;
            if (_loadedImpulse > 0.00001f) { TargetNormal = _loadedNormal.normalized; TargetPoint = _loadedPoint / _loadedImpulse; }
        }

        public bool FreshTarget => Time.fixedTime - LastContactTime < Time.fixedDeltaTime * 2.5f && TargetContacts > 0;
        public bool Supports(Collider[] colliders, bool sleeping, float maximumAge)
        {
            foreach (var collider in colliders)
                if (collider != null && _groundContacts.TryGetValue(collider, out float when)
                    && (Time.fixedTime - when < maximumAge || sleeping && when >= 0)) return true;
            return false;
        }
        public void ClearStep()
        {
            TargetForce = 0; TargetContacts = 0; TargetNormal = Vector3.zero; LowerJaw = false;
            TargetStepDuration = 0;
            GroundForce = Vector3.zero;
            _loadedNormal = _loadedPoint = Vector3.zero; _loadedImpulse = 0;
        }
        public void ResetForRound()
        {
            ClearStep(); LastContactTime = LastGroundContactTime = -100; ContactCount = 0;
            GroundCollider = GroundMaterial = null;
            _groundContacts.Clear();
        }
    }
}
