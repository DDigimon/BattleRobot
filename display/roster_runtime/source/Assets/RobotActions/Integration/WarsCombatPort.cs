using System;
using DGRobotWar.RosterPreview;
using UnityEngine;

namespace DGRobotWar.Actions
{
    // Red-side command adapter only. Match power and persistence belong to Native;
    // a planning session never acquires a battery session or changes player input.
    [DisallowMultipleComponent]
    public sealed class WarsCombatPort : CombatPort
    {
        public WarsBattleRuntime Runtime;
        public override string RobotId => Runtime != null && Runtime.Red != null ? Runtime.Red.Id : "";
        RosterRobot _owner;
        string _match, _session;
        Vector3 _forward = Vector3.forward;

        bool Authorized => Runtime != null && _owner != null && _owner == Runtime.Red
            && _match == Runtime.MatchId && Runtime.CanControl("red");

        public override bool TryAcquire(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId) || Runtime == null || !Runtime.CanControl("red")) return false;
            if (_owner != null && (_owner != Runtime.Red || _match != Runtime.MatchId || _session != sessionId)) {
                Release(); return false;
            }
            _owner = Runtime.Red; _match = Runtime.MatchId; _session = sessionId;
            return _owner != null && _owner.Battery != null && _owner.Battery.AllowsInput;
        }

        public override void Release()
        {
            if (_owner != null) _owner.StopForSessionChange();
            _owner = null; _match = _session = null;
        }

        public void ClearCommands()
        {
            if (_owner == null) return;
            // Pause revokes drive, preserving armed weapons and cycle progress.
            _owner.SubmitDrive(Vector2.zero);
        }

        public override void Drive(Vector2 command)
        {
            if (!Authorized) { if (_owner != null) _owner.SubmitDrive(Vector2.zero); return; }
            _owner.SubmitDrive(new Vector2(FiniteClamp(command.x), FiniteClamp(command.y)));
        }

        public override bool Trigger(int slot)
        {
            if (!Authorized || slot < 0 || slot >= 4 || _owner.Battery == null
                || !_owner.Battery.CanTrigger || _owner.Busy(slot) || !_owner.Trigger(slot)) return false;
            _owner.Counts[slot]++;
            _owner.Started[slot] = Time.realtimeSinceStartupAsDouble;
            return true;
        }

        public override CombatObservation Read()
        {
            var result = new CombatObservation();
            var robot = Runtime != null ? Runtime.Red : null;
            var target = Runtime != null ? Runtime.Blue : null;
            if (robot == null || robot.Physics == null || robot.Physics.Body == null) return result;
            var actor = robot.Physics; var body = actor.Body;
            result.Position = body.position;
            Vector3 planar = Vector3.ProjectOnPlane(actor.transform.TransformDirection(actor.LocalForward), Vector3.up);
            if (planar.sqrMagnitude > .0001f) _forward = planar.normalized;
            result.Forward = _forward;
            result.Velocity = body.linearVelocity; result.AngularVelocity = body.angularVelocity;
            result.SelfRadius = Radius(robot.Root, body.position);
            result.Grounded = actor.Grounded;
            result.Upright = Vector3.Dot(actor.transform.TransformDirection(actor.LocalUp).normalized, Vector3.up) > .4f;
            result.RoundReady = Runtime.RoundReady;
            result.ControlAllowed = Authorized;
            if (robot.Battery != null) result.EnergyFraction = Mathf.Clamp01((float)(robot.Battery.Snapshot().percent / 100d));
            result.HasTarget = target != null && target.Root != null && target.Root.activeInHierarchy
                && target.Physics != null && target.Physics.Body != null;
            if (result.HasTarget) {
                var targetActor = target.Physics; var targetBody = targetActor.Body;
                result.TargetPosition = targetBody.position;
                result.TargetVelocity = targetBody.linearVelocity;
                result.TargetForward = Vector3.ProjectOnPlane(targetActor.transform.TransformDirection(targetActor.LocalForward), Vector3.up).normalized;
                result.TargetRadius = Radius(target.Root, targetBody.position);
                result.TargetDestroyed = !Runtime.IsAlive("blue");
                result.HasGrip = Runtime.HasGrip("red");
                Vector3 toward = Vector3.ProjectOnPlane(result.TargetPosition - result.Position, Vector3.up);
                float distance = toward.magnitude;
                Vector3 direction = distance > .0001f ? toward / distance : result.Forward;
                // Raised arms do not increase the approach gap. Front scoops do.
                bool frontLifter = robot.Id == "chaos2" || robot.Id == "behemoth";
                if (AssemblyRuntimeRegistry.ValidRobotId(robot.Id)) {
                    var archetype = RobotProfiles.Find(robot.Id).Archetype;
                    frontLifter |= archetype == RobotArchetype.Flipper || archetype == RobotArchetype.Lifter;
                }
                result.AttackGap = distance - ProjectedSupport(robot, direction, frontLifter)
                    - ProjectedSupport(target, -direction, false);
            }
            for (int slot = 0; slot < 4; slot++) {
                result.WeaponActive[slot] = robot.Active(slot);
                result.WeaponBusy[slot] = robot.Busy(slot);
                if (robot.AppliedTuning != null && robot.AppliedTuning.weapon_rpm != null)
                    result.WeaponTargetRpm[slot] = (float)robot.AppliedTuning.weapon_rpm[slot];
                var weapon = actor.Weapons != null ? Array.Find(actor.Weapons, item => item.Slot == slot) : null;
                result.WeaponRpm[slot] = weapon != null ? Mathf.Abs(weapon.MeasuredRpm) : 0;
            }
            return result;
        }

        public override bool IsSafe(Vector3 point) => Runtime != null && Runtime.IsSafe("red", point);

        static float ProjectedSupport(RosterRobot robot, Vector3 direction, bool includeFrontWeapon)
        {
            var actor = robot.Physics; float support = float.NegativeInfinity;
            foreach (var collider in robot.Root.GetComponentsInChildren<Collider>(true)) {
                if (!collider.enabled || collider.isTrigger || !collider.gameObject.activeInHierarchy) continue;
                bool included = collider.attachedRigidbody == actor.Body;
                if (!included && includeFrontWeapon && actor.Weapons != null)
                    included = Array.Exists(actor.Weapons, weapon => weapon != null && weapon.Slot == (AssemblyRuntimeRegistry.ValidRobotId(robot.Id) ? RobotProfiles.Find(robot.Id).AttackSlot : 0)
                        && collider.attachedRigidbody == weapon.Body);
                if (included) support = Mathf.Max(support, ColliderProjectedSupport(collider, actor.Body.position, direction));
            }
            return float.IsFinite(support) ? Mathf.Max(0, support) : 0;
        }

        // The delivered adapter's oriented collider projection is shared by
        // WARS and its original deterministic attack-geometry verification.
        public static float ColliderProjectedSupport(Collider collider, Vector3 origin, Vector3 direction)
        {
            Bounds bounds; bool local = true;
            if (collider is MeshCollider mesh && mesh.sharedMesh != null) bounds = mesh.sharedMesh.bounds;
            else if (collider is BoxCollider box) bounds = new Bounds(box.center, box.size);
            else if (collider is SphereCollider sphere) bounds = new Bounds(sphere.center, Vector3.one * sphere.radius * 2);
            else if (collider is CapsuleCollider capsule) {
                Vector3 size = Vector3.one * capsule.radius * 2;
                size[capsule.direction] = Mathf.Max(capsule.height, size[capsule.direction]);
                bounds = new Bounds(capsule.center, size);
            } else { bounds = collider.bounds; local = false; }
            float support = float.NegativeInfinity;
            for (int i = 0; i < 8; i++) {
                Vector3 corner = bounds.center + Vector3.Scale(bounds.extents, new Vector3(
                    (i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                if (local) corner = collider.transform.TransformPoint(corner);
                support = Mathf.Max(support, Vector3.Dot(corner - origin, direction));
            }
            return support;
        }

        static float Radius(GameObject root, Vector3 center)
        {
            float radius = .1f;
            foreach (var collider in root.GetComponentsInChildren<Collider>(true)) {
                if (!collider.enabled || collider.isTrigger || !collider.gameObject.activeInHierarchy) continue;
                var bounds = collider.bounds;
                float x = Mathf.Max(Mathf.Abs(bounds.min.x - center.x), Mathf.Abs(bounds.max.x - center.x));
                float z = Mathf.Max(Mathf.Abs(bounds.min.z - center.z), Mathf.Abs(bounds.max.z - center.z));
                radius = Mathf.Max(radius, Mathf.Sqrt(x * x + z * z));
            }
            return radius;
        }
        static float FiniteClamp(float value) => float.IsFinite(value) ? Mathf.Clamp(value, -1, 1) : 0;
        void OnDisable() => Release();
    }
}
