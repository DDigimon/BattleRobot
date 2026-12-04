using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    public sealed class PhysicsDebugScene : MonoBehaviour
    {
        public GameObject TargetRoot;
        public Rigidbody TargetBody;
        public ArenaRuntime Arena;
        public bool Enabled { get; private set; }
        public PhysicsActor Actor { get; private set; }
        public bool BattleView { get; private set; }
        public string TargetRobotId = "pussycat";
        public bool IsTargetBody(Rigidbody body) => body != null && TargetRoot != null &&
            (body.gameObject == TargetRoot || body.transform.IsChildOf(TargetRoot.transform));
        public void BindBattle(PhysicsActor actor, RosterRobot target, ArenaRuntime arena) {
            BattleView = true; Arena = arena; Actor = actor; TargetRoot = target.Root; TargetBody = target.Physics.Body;
            TargetRobotId = target.Id; Enabled = true; actor.Scene = this;
        }
        [NonSerialized] public TargetHealthRuntime Health;
        [NonSerialized] public RoundCoordinator RoundScope;
        public float MaxMotionRadiansPerSecond { get; private set; }
        string _directory, _sceneId;
        long _seq = -1, _resetSeq;
        long _resetApplied;
        double _validUntil;
        HashSet<string> _retired = new HashSet<string>();
        Bounds _targetRestBounds;
        float _restMinYOffset;
        float _penetrationSampleTime = -1, _maxPenetration;
        TargetResetState _lastTargetReset;

        public void Initialize(string directory)
        {
            _directory = directory; TargetRoot.SetActive(false);
            _targetRestBounds = VisibleBounds(TargetRoot);
            _restMinYOffset = _targetRestBounds.min.y - TargetRoot.transform.position.y;
            Time.fixedDeltaTime = 0.01f; Physics.gravity = new Vector3(0, -9.81f, 0);
            Physics.defaultSolverIterations = 18; Physics.defaultSolverVelocityIterations = 10;
            UnityEngine.Physics.IgnoreLayerCollision(10, 10, true);
            UnityEngine.Physics.IgnoreLayerCollision(10, 11, false);
            UnityEngine.Physics.IgnoreLayerCollision(10, 9, false);
            UnityEngine.Physics.IgnoreLayerCollision(11, 9, false);
        }

        public void Select(PhysicsActor actor)
        {
            Close(); Actor = actor;
            if (actor != null) actor.Scene = this;
        }

        public void Poll(string robotId, long selectionRevision)
        {
            if (_directory == null || BattleView) return;
            if (Actor == null || !Actor.FiniteState()) { Close(); return; }
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            try {
                string path = Path.Combine(_directory, "roster_debug_scene.json");
                if (!File.Exists(path)) { Close(); return; }
                var config = JsonUtility.FromJson<SceneCommand>(File.ReadAllText(path));
                if (config != null && !config.enabled && !string.IsNullOrEmpty(config.scene_id) && config.scene_id != _sceneId) {
                    _retired.Add(config.scene_id);
                    if (Enabled && now > _validUntil) Close();
                    return;
                }
                if (config != null && config.enabled && RoundScope != null && RoundScope.RequiresRoundScope
                    && (!RoundScope.HasConfirmedRound || !RoundScope.ValidInputScope(config.round_revision, config.round_id, config.sent_at))) {
                    if (!string.IsNullOrEmpty(config.scene_id) && config.scene_id != _sceneId) _retired.Add(config.scene_id);
                    if (Enabled && now > _validUntil) Close();
                    return;
                }
                bool fresh = config != null && double.IsFinite(config.updated_at) && double.IsFinite(config.valid_until)
                    && now - config.updated_at <= 2 && config.updated_at <= now + 0.25 && now <= config.valid_until;
                if (config != null && config.enabled && !fresh && !string.IsNullOrEmpty(config.scene_id)) _retired.Add(config.scene_id);
                if (config == null || config.robot_id != robotId || config.selection_revision != selectionRevision ||
                    string.IsNullOrEmpty(config.scene_id) || config.seq < 1 || !config.enabled || !fresh) {
                    Close(); return;
                }
                if (_retired.Contains(config.scene_id)) { Close(); return; }
                if (_sceneId != config.scene_id) {
                    Close(); _sceneId = config.scene_id; _seq = -1; _resetSeq = config.target_reset_seq;
                    Enabled = true; ResetTarget(); _resetApplied = _resetSeq;
                }
                if (config.seq <= _seq) return;
                _seq = config.seq; _validUntil = config.valid_until;
                if (config.target_reset_seq > _resetSeq) {
                    _resetSeq = config.target_reset_seq;
                    double eventAge = now - config.target_reset_updated_at;
                    if (double.IsFinite(eventAge) && eventAge >= -0.25 && eventAge <= 2) { ResetTarget(); _resetApplied = _resetSeq; }
                }
            }
            catch (Exception) { Close(); }
            if (Enabled && now > _validUntil) Close();
        }

        public void Close()
        {
            if (Health != null) Health.EndScene();
            if (!string.IsNullOrEmpty(_sceneId)) _retired.Add(_sceneId);
            if (Actor != null && (Enabled || !string.IsNullOrEmpty(_sceneId))) Actor.ReleaseGrip();
            Enabled = false; TargetRoot.SetActive(false); _sceneId = null; _seq = -1;
        }

        void ResetTarget(bool activate = true)
        {
            if (Actor == null) return;
            if (Health != null) Health.EndScene();
            Actor.ReleaseGrip();
            TargetRoot.SetActive(false);
            Quaternion orientation = Quaternion.FromToRotation(Vector3.left, Arena.RedSpawn.forward);
            Vector3 position = Arena.RedSpawn.position;
            position.y -= _restMinYOffset;
            TargetRoot.transform.SetPositionAndRotation(position, orientation);
            TargetRoot.SetActive(true); TargetBody.WakeUp();
            TargetBody.maxAngularVelocity = 100;
            TargetBody.position = position; TargetBody.rotation = orientation;
            TargetBody.linearVelocity = Vector3.zero; TargetBody.angularVelocity = Vector3.zero;
            TargetBody.PublishTransform();
            _lastTargetReset = new TargetResetState { position = TargetBody.position, rotation = TargetBody.rotation,
                linear_velocity_m_s = TargetBody.linearVelocity, angular_velocity_rad_s = TargetBody.angularVelocity };
            _lastTargetReset.complete = Vector3.Distance(_lastTargetReset.position, position) < .0001f
                && Quaternion.Angle(_lastTargetReset.rotation, orientation) < .1f
                && _lastTargetReset.linear_velocity_m_s.sqrMagnitude == 0 && _lastTargetReset.angular_velocity_rad_s.sqrMagnitude == 0;
            if (!activate) TargetRoot.SetActive(false);
        }
        public TargetResetState ResetForRound()
        {
            Close(); ResetTarget(false);
            _lastTargetReset.active = TargetRoot.activeSelf;
            _lastTargetReset.complete &= !_lastTargetReset.active;
            return _lastTargetReset;
        }
        public void UpdatePhysicsStep(RosterRobot robot)
        {
            float omega = 0, speed = 0;
            foreach (var body in robot.Root.GetComponentsInChildren<Rigidbody>(true)) {
                omega = Mathf.Max(omega, body.angularVelocity.magnitude); speed = Mathf.Max(speed, body.linearVelocity.magnitude);
            }
            if (TargetRoot.activeInHierarchy) {
                foreach (var body in TargetRoot.GetComponentsInChildren<Rigidbody>(true)) {
                    omega = Mathf.Max(omega, body.angularVelocity.magnitude); speed = Mathf.Max(speed, body.linearVelocity.magnitude);
                }
                var targetActor = TargetRoot.GetComponent<PhysicsActor>();
                if (targetActor != null && targetActor.Robot != null)
                    for (int slot = 0; slot < 4; slot++)
                        if (targetActor.Robot.IsSpin(slot) && targetActor.Robot.Active(slot) && targetActor.Battery.Powered)
                            omega = Mathf.Max(omega, (float)targetActor.Robot.AppliedTuning.weapon_rpm[slot] * 2 * Mathf.PI / 60);
            }
            for (int slot = 0; slot < 4; slot++)
                if (robot.IsSpin(slot) && robot.Control.Slots[slot].Active && robot.Battery.Powered)
                    omega = Mathf.Max(omega, (float)robot.AppliedTuning.weapon_rpm[slot] * 2 * Mathf.PI / 60);
            MaxMotionRadiansPerSecond = omega;
            float rpm = omega * 60 / (2 * Mathf.PI);
            float step = rpm > 300 || speed > 12 ? .00125f : rpm > 120 || speed > 4 ? .0025f
                : rpm > 60 || speed > 2 ? .005f : .01f;
            Time.fixedDeltaTime = robot.Physics.Battle?.LimitPhysicsStep(step) ?? step;
        }

        public bool FrameCamera(Camera camera, float scale)
        {
            if (Arena == null) return false;
            Arena.FrameCamera(camera, camera.aspect);
            return true;
        }

        public DebugPhysicsSnapshot Snapshot(bool samplePenetration = true, int gripSlot = -1)
        {
            if (samplePenetration && Enabled && Time.realtimeSinceStartup - _penetrationSampleTime > 0.2f) {
                _penetrationSampleTime = Time.realtimeSinceStartup; _maxPenetration = 0;
                foreach (var a in Actor.GetComponentsInChildren<Collider>())
                    foreach (var b in TargetRoot.GetComponentsInChildren<Collider>()) {
                        if (!a.enabled || !b.enabled || !a.bounds.Intersects(b.bounds)) continue;
                        if (UnityEngine.Physics.ComputePenetration(a, a.transform.position, a.transform.rotation,
                            b, b.transform.position, b.transform.rotation, out var direction, out float distance))
                            _maxPenetration = Mathf.Max(_maxPenetration, distance);
                    }
            }
            if (gripSlot < 0 && Actor != null && Actor.Weapons != null) { var firstGrip = Array.Find(Actor.Weapons, w => Actor.IsGripSlot(w.Slot)); if (firstGrip != null) gripSlot = firstGrip.Slot; }
            var result = new DebugPhysicsSnapshot { enabled = Enabled, scene_id = _sceneId ?? "", seq = _seq,
                round_revision = RoundScope != null ? RoundScope.CompletedRevision : 0,
                round_id = RoundScope != null ? RoundScope.CompletedId : "initial",
                target_robot_id = TargetRobotId, target_passive = !BattleView, target_dynamic = true, target_mass_kg = TargetBody.mass,
                target_reset_seq_applied = _resetApplied,
                target_position = TargetRoot.activeInHierarchy ? TargetBody.position : TargetRoot.transform.position,
                target_rotation = TargetRoot.activeInHierarchy ? TargetBody.rotation : TargetRoot.transform.rotation,
                target_velocity = TargetRoot.activeInHierarchy ? TargetBody.linearVelocity : Vector3.zero,
                target_angular_velocity_rad_s = TargetRoot.activeInHierarchy ? TargetBody.angularVelocity : Vector3.zero,
                grip_force_limit_n = Actor != null && gripSlot >= 0 ? Actor.Robot.AppliedTuning.weapon_grip_force_n[gripSlot] : 0,
                grip_requested = Actor != null && gripSlot >= 0 && Actor.GripRequestedFor(gripSlot),
                max_target_penetration_m = Enabled ? _maxPenetration : 0,
                target_health = Health != null ? Health.Snapshot() : null };
            if (!Enabled || Actor == null || gripSlot < 0) return result;
            var gripWeapon = Array.Find(Actor.Weapons, w => w.Slot == gripSlot);
            var jaw = gripWeapon?.Probe;
            var lower = Actor.ChassisProbe;
            if (jaw == null || lower == null) return result;
            bool upperFresh = jaw.FreshTarget, lowerFresh = lower.FreshTarget && lower.LowerJaw;
            result.contact_step_dt_s = upperFresh && lowerFresh && Mathf.Approximately(jaw.TargetStepDuration, lower.TargetStepDuration)
                ? jaw.TargetStepDuration : 0;
            result.jaw_contact_count = upperFresh ? jaw.TargetContacts : 0;
            result.lower_contact_count = lowerFresh ? lower.TargetContacts : 0;
            result.grip_contact_count = result.jaw_contact_count + result.lower_contact_count;
            result.jaw_contact_force_n = upperFresh ? jaw.TargetForce : 0;
            result.lower_contact_force_n = lowerFresh ? lower.TargetForce : 0;
            result.grip_force_actual_n = Mathf.Min(result.jaw_contact_force_n, result.lower_contact_force_n);
            result.jaw_contact_normal = jaw.TargetNormal; result.lower_contact_normal = lower.TargetNormal;
            result.jaw_contact_point = jaw.TargetPoint; result.lower_contact_point = lower.TargetPoint;
            Vector3 separation = jaw.TargetPoint - lower.TargetPoint;
            Vector3 closingAxis = gripWeapon.Grip ? gripWeapon.Connected.rotation * gripWeapon.RestRelativeRotation * Vector3.up : Actor.transform.TransformDirection(Actor.LocalUp).normalized;
            Vector3 forward = gripWeapon.Grip ? gripWeapon.Connected.rotation * gripWeapon.RestRelativeRotation * Vector3.right : Actor.transform.TransformDirection(Actor.LocalForward).normalized;
            Vector3 sideways = Vector3.Cross(closingAxis, forward).normalized;
            Vector3 mouthPoint = lower.TargetPoint - (gripWeapon.Grip ? gripWeapon.Body.position : Actor.Body.position);
            result.is_gripped = result.grip_requested && result.grip_force_limit_n > 0 && upperFresh && lowerFresh
                && result.grip_force_actual_n > 8 && separation.magnitude < 0.55f
                && Vector3.Dot(jaw.TargetNormal, lower.TargetNormal) < -0.25f
                && Vector3.Dot(jaw.TargetNormal, closingAxis) > 0.2f && Vector3.Dot(lower.TargetNormal, closingAxis) < -0.5f
                && Vector3.Dot(separation, closingAxis) > 0.015f
                && Vector3.Dot(mouthPoint, forward) > 0.15f && Vector3.Dot(mouthPoint, forward) < 0.95f
                && Mathf.Abs(Vector3.Dot(mouthPoint, sideways)) < 0.33f;
            return result;
        }

        public static Bounds VisibleBounds(GameObject root)
        {
            bool found = false; Bounds result = new Bounds(root.transform.position, Vector3.zero);
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true)) {
                if (!renderer.enabled || renderer.name.Contains("guide_")) continue;
                if (!found) { result = renderer.bounds; found = true; } else result.Encapsulate(renderer.bounds);
            }
            return result;
        }

#pragma warning disable CS0649
        [Serializable] sealed class SceneCommand {
            public string robot_id, scene_id; public long selection_revision, seq, target_reset_seq;
            public bool enabled; public double updated_at, valid_until, target_reset_updated_at;
            public long round_revision; public string round_id; public double sent_at;
        }
#pragma warning restore CS0649
    }

    [Serializable] public sealed class DebugPhysicsSnapshot {
        public bool enabled, target_passive, target_dynamic, grip_requested, is_gripped;
        public string scene_id, target_robot_id, round_id; public long seq, target_reset_seq_applied, round_revision;
        public float target_mass_kg, grip_force_actual_n, jaw_contact_force_n, lower_contact_force_n;
        public double grip_force_limit_n; public int grip_contact_count, jaw_contact_count, lower_contact_count;
        public float max_target_penetration_m;
        public Vector3 target_position, target_velocity, jaw_contact_normal, lower_contact_normal; public Quaternion target_rotation;
        public Vector3 target_angular_velocity_rad_s;
        public Vector3 jaw_contact_point, lower_contact_point;
        public TargetHealthSnapshot target_health;
        public float contact_step_dt_s;
    }
}
