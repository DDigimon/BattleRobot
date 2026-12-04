using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // HP is a game estimate. This observer never changes forces, mass, poses or
    // electrical power. Contact work is consumed before the next probe clear.
    public sealed class TargetHealthRuntime
    {
        const long MaxSafeInteger = 9007199254740991;
        readonly PhysicsDebugScene _scene;
        readonly RoundCoordinator _rounds;
        readonly string _statePath, _guardPath;
        readonly string _subjectRobot, _participant;
        readonly double _maximumHp;
        readonly bool _requireExistingCheckpoint;
        bool Scoped => !string.IsNullOrEmpty(_subjectRobot);
        DamagePolicy _policy;
        string _policyError = "";
        HealthCheckpoint _state;
        bool _initialized;
        readonly Dictionary<PhysicsWeapon, WeaponSample> _samples = new Dictionary<PhysicsWeapon, WeaponSample>();
        readonly Dictionary<PhysicsWeapon, ContactWork> _work = new Dictionary<PhysicsWeapon, ContactWork>();
        readonly HashSet<long> _pairs = new HashSet<long>();
        double _pendingDamage, _nextCommit;
        TargetLastHit _pendingHit;
        public TargetHealthRuntime(PhysicsDebugScene scene, RoundCoordinator rounds, string directory, string participant = null,
            string subjectRobot = null, double maximumHp = 1000, bool requireExistingCheckpoint = false)
        {
            _scene = scene; _rounds = rounds;
            _subjectRobot = subjectRobot; _participant = participant; _maximumHp = maximumHp; _requireExistingCheckpoint = requireExistingCheckpoint;
            if (!double.IsFinite(maximumHp) || (Scoped ? maximumHp < 600 || maximumHp > 25000
                || !AssemblyRuntimeRegistry.ValidRobotId(subjectRobot) || (participant != "blue" && participant != "red") : maximumHp != 1000))
                throw new InvalidDataException("Invalid participant health profile");
            Directory.CreateDirectory(directory);
            _statePath = Scoped ? Path.Combine(directory, "health", participant, subjectRobot + ".json")
                : Path.Combine(directory, participant == null ? "roster_target_health.json" : "wars_" + participant + "_health.json");
            _guardPath = Scoped ? Path.Combine(directory, "health", participant, subjectRobot + ".guard.json")
                : Path.Combine(directory, participant == null ? "roster_target_health_guard.json" : "wars_" + participant + "_health_guard.json");
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath));
            try { _policy = DamagePolicy.Load(); }
            catch (Exception) { _policyError = "Invalid target damage policy"; }
        }
        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        internal string Error => _state != null ? _state.error : "Target health awaiting confirmed round";
        internal bool Destroyed => (_state?.hp ?? 0) == 0;
        bool Healthy => _state != null && _state.hp > 0 && string.IsNullOrEmpty(_state.error)
            && string.IsNullOrEmpty(_policyError) && _rounds.HasConfirmedRound
            && _state.round_revision == _rounds.CompletedRevision && _state.round_id == _rounds.CompletedId;
        bool SameRound(long revision, string id) => _state != null && _state.round_revision == revision && _state.round_id == id;
        public void PollRound()
        {
            if (!_rounds.HasConfirmedRound) return;
            ObserveAuthorizedRound(_rounds.CompletedRevision, _rounds.CompletedId);
        }
        public bool PrepareExplicitRound(long revision, string id)
        {
            // Only the durably accepted coordinator transaction calls this
            // authorization path, before its all-checkpoint ACK is published.
            ObserveAuthorizedRound(revision, id, true);
            return DurableRound(revision, id);
        }
        public bool DurableRound(long revision, string id, bool allowError = false)
        {
            try {
                var saved = ReadState(); var guard = ReadGuard();
                return saved.round_revision == revision && saved.round_id == id && (allowError || string.IsNullOrEmpty(saved.error))
                    && guard.round_revision == revision && guard.round_id == id;
            } catch (Exception) { return false; }
        }
        void ObserveAuthorizedRound(long revision, string id, bool explicitAuthorization = false)
        {
            if (!_initialized) {
                _initialized = true;
                bool stateExists = File.Exists(_statePath), guardExists = File.Exists(_guardPath);
                HealthGuard guard = null; HealthCheckpoint saved = null;
                try { guard = ReadGuard(); } catch (Exception) { }
                try { saved = ReadState(); } catch (Exception) { }
                if (!stateExists && !guardExists && (!_requireExistingCheckpoint
                    || explicitAuthorization && revision > _rounds.CompletedRevision && id != _rounds.CompletedId)) { Grant(revision, id); return; }
                if (guard != null && revision > guard.round_revision && id != guard.round_id) { Grant(revision, id); return; }
                if (guard != null && saved != null && guard.round_revision == revision && guard.round_id == id
                    && saved.round_revision == revision && saved.round_id == id) {
                    _state = saved;
                    if (!string.IsNullOrEmpty(_policyError)) Lock(revision, id, _policyError);
                    return;
                }
                Lock(revision, id, "Target health locked: invalid or unconfirmed checkpoint"); return;
            }
            if (SameRound(revision, id)) return;
            if (_state != null && revision > _state.round_revision && id != _state.round_id) Grant(revision, id);
            else Lock(revision, id, "Target health locked: round identity moved backwards");
        }
        HealthGuard ReadGuard()
        {
            string body = File.ReadAllText(_guardPath);
            var value = new HealthGuard(); JsonUtility.FromJsonOverwrite(body, value);
            if (body.Length > 4096 || value == null || value.schema_version != (Scoped ? 2 : 1)
                || !body.Contains("\"round_revision\"") || !body.Contains("\"round_id\"")
                || value.round_revision > MaxSafeInteger || !RoundCoordinator.ValidIdentity(value.round_revision, value.round_id))
                throw new InvalidDataException("Invalid health guard");
            if (Scoped && (value.subject_robot_id != _subjectRobot || value.participant_side != _participant || value.max_hp != _maximumHp))
                throw new InvalidDataException("Participant health guard belongs to another profile");
            return value;
        }
        HealthCheckpoint ReadState()
        {
            string body = File.ReadAllText(_statePath);
            var value = new HealthCheckpoint(); JsonUtility.FromJsonOverwrite(body, value);
            if (body.Length > 16384 || value == null || value.schema_version != (Scoped ? 2 : 1) || value.model != DamagePolicy.Model
                || value.version != 1 || value.max_hp != _maximumHp || value.error == null
                || (Scoped && (value.subject_robot_id != _subjectRobot || value.participant_side != _participant))
                || !double.IsFinite(value.updated_at) || value.updated_at <= 0 || value.updated_at > Now() + .25
                || value.round_revision > MaxSafeInteger
                || !RoundCoordinator.ValidIdentity(value.round_revision, value.round_id)
                || !double.IsFinite(value.hp) || value.hp < 0 || value.hp > _maximumHp || value.hit_seq < 0 || value.hit_seq > MaxSafeInteger
                || (!string.IsNullOrEmpty(value.error) && value.hp != 0)
                || !ValidHit(value.last_hit, value.hit_seq)) throw new InvalidDataException("Invalid health checkpoint");
            return value;
        }
        bool ValidHit(TargetLastHit hit, long seq)
        {
            if (hit == null || hit.hit_seq != seq || !double.IsFinite(hit.damage_hp) || !double.IsFinite(hit.updated_at)
                || !double.IsFinite(hit.contact_energy_j) || !double.IsFinite(hit.contact_force_n)
                || !double.IsFinite(hit.relative_tip_speed_m_s) || !double.IsFinite(hit.actual_rpm)) return false;
            if (seq == 0) return hit.source_robot_id == "" && hit.weapon_slot == -1 && hit.weapon_kind == "none"
                && hit.damage_hp == 0 && hit.updated_at == 0 && hit.contact_energy_j == 0 && hit.contact_force_n == 0
                && hit.relative_tip_speed_m_s == 0 && hit.actual_rpm == 0;
            var rule = _policy != null ? _policy.Find(hit.source_robot_id, hit.weapon_slot) : null;
            return rule != null && rule.kind != "none" && hit.weapon_kind == rule.kind && hit.damage_hp > 0 && hit.damage_hp <= _maximumHp
                && hit.contact_energy_j >= 0 && hit.contact_force_n >= 0 && hit.relative_tip_speed_m_s >= 0
                && hit.actual_rpm >= 0 && hit.updated_at > 0 && hit.updated_at <= Now() + .25
                && (rule.kind == "grip" ? hit.contact_force_n > 0 : hit.contact_energy_j > 0 && hit.relative_tip_speed_m_s > 0);
        }
        HealthCheckpoint Fresh(long revision, string id, double hp, string error = "") => new HealthCheckpoint {
            schema_version = Scoped ? 2 : 1, model = DamagePolicy.Model, version = 1, max_hp = _maximumHp, hp = hp, subject_robot_id = _subjectRobot, participant_side = _participant,
            round_revision = revision, round_id = id, error = error, hit_seq = 0,
            last_hit = new TargetLastHit(), updated_at = Now() };
        void Grant(long revision, string id)
        {
            DiscardContacts();
            if (!string.IsNullOrEmpty(_policyError)) { Lock(revision, id, _policyError); return; }
            try {
                // Consume the initialization/explicit-round authorization before
                // publishing full HP. A crash here fails closed, never regrants.
                Write(_guardPath, Guard(revision, id));
                var next = Fresh(revision, id, _maximumHp); Write(_statePath, next); _state = next;
            } catch (Exception) { Lock(revision, id, "Target health locked: checkpoint persistence failed"); }
        }
        void Lock(long revision, string id, string error)
        {
            DiscardContacts(); _state = Fresh(revision, id, 0, error);
            try {
                Write(_guardPath, Guard(revision, id));
                Write(_statePath, _state);
            } catch (Exception) { }
        }
        HealthGuard Guard(long revision, string id) => new HealthGuard { schema_version = Scoped ? 2 : 1,
            round_revision = revision, round_id = id, subject_robot_id = _subjectRobot, participant_side = _participant, max_hp = Scoped ? _maximumHp : 0 };
        static void Write<T>(string path, T value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(value));
            string temporary = path + ".native.tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        public void BeforePhysicsStep(PhysicsActor actor)
        {
            PollRound();
            if (actor.Battle == null) CompletePhysicsStep(actor);
            bool observing = Healthy && _scene.Enabled && _scene.Actor == actor;
            foreach (var weapon in actor.Weapons) {
                if (!_samples.TryGetValue(weapon, out var sample)) _samples[weapon] = sample = new WeaponSample();
                sample.actor = actor; sample.rule = _policy != null ? _policy.Find(actor.Robot.Id, weapon.Slot) : null;
                Vector3 axis = (weapon.Body.rotation * weapon.Axis).normalized;
                double omega = Vector3.Dot(weapon.Body.angularVelocity - weapon.Connected.angularVelocity, axis);
                sample.omega = axis * (float)omega;
                sample.pivot = weapon.Body.position + weapon.Body.rotation * weapon.Joint.anchor;
                sample.kineticEnergy = .5 * Inertia(weapon.Body, axis, sample.pivot) * omega * omega;
                sample.rpm = Math.Abs(omega) * 60 / (2 * Math.PI);
                if (Math.Abs(omega) < .05) sample.spinQualified = false;
                bool active = actor.Robot.Control != null && actor.Robot.Control.Slots[weapon.Slot] != null
                    && actor.Robot.Control.Slots[weapon.Slot].Active;
                if (sample.rule != null && sample.rule.kind == "spin" && active && actor.Battery.Powered
                    && weapon.AppliedTorque * omega > .00001) sample.spinQualified = true;
                sample.eligible = observing && sample.rule != null && (sample.rule.kind == "spin" ? sample.spinQualified
                    : sample.rule.kind == "swing" && active && actor.Battery.Powered);
            }
        }
        internal void CompletePhysicsStep(PhysicsActor actor)
        {
            bool observing = Healthy && _scene.Enabled && _scene.Actor == actor;
            if (observing) {
                foreach (var pair in _work) {
                    var sample = _samples[pair.Key]; var work = pair.Value;
                    if (!sample.eligible) continue;
                    double energy = Math.Min(work.energy, sample.kineticEnergy);
                    if (energy > 0) Stage(sample.rule, energy * sample.rule.hp_per_joule, energy,
                        work.impulse / Math.Max(.000001, work.stepDuration), work.tipSpeed, sample.rpm);
                }
                foreach (var weapon in actor.Weapons) if (actor.IsGripSlot(weapon.Slot) && actor.Battery.Powered && actor.GripRequestedFor(weapon.Slot)) {
                    var grip = _scene.Snapshot(false, weapon.Slot); var rule = _policy.Find(actor.Robot.Id, weapon.Slot);
                    double force = Math.Min(grip.grip_force_actual_n, grip.grip_force_limit_n);
                    if (rule != null && rule.kind == "grip" && grip.is_gripped && force > 0 && grip.contact_step_dt_s > 0)
                        Stage(rule, force * rule.hp_per_n_s * grip.contact_step_dt_s, 0, force, 0, Math.Abs(weapon.MeasuredRpm));
                }
                if (Time.realtimeSinceStartupAsDouble >= _nextCommit || _pendingDamage >= _state.hp) Commit();
            }
            _work.Clear(); _pairs.Clear();
        }
        public void RecordContact(PhysicsActor actor, int slot, Collision collision)
        {
            if (!Healthy || !_scene.Enabled || actor != _scene.Actor || !_scene.IsTargetBody(collision.rigidbody)) return;
            if (actor.Battle != null && !actor.Battle.Running) return;
            var weapon = Array.Find(actor.Weapons, item => item.Slot == slot);
            if (weapon == null || !_samples.TryGetValue(weapon, out var sample) || !sample.eligible) return;
            if (!_work.TryGetValue(weapon, out var work)) _work[weapon] = work = new ContactWork { stepDuration = Time.fixedDeltaTime };
            var callbackPairs = new HashSet<long>();
            foreach (var contact in collision.contacts) {
                if (contact.thisCollider.attachedRigidbody != weapon.Body || !_scene.IsTargetBody(contact.otherCollider.attachedRigidbody)) continue;
                int first = contact.thisCollider.GetInstanceID(), second = contact.otherCollider.GetInstanceID();
                long key = ((long)Math.Min(first, second) << 32) ^ (uint)Math.Max(first, second);
                if (_pairs.Contains(key) && !callbackPairs.Contains(key)) continue;
                _pairs.Add(key); callbackPairs.Add(key);
                Vector3 impulse = contact.impulse; double magnitude = impulse.magnitude;
                Vector3 velocity = Vector3.Cross(sample.omega, contact.point - sample.pivot);
                if (magnitude < _policy.min_contact_impulse_ns || velocity.magnitude < _policy.min_joint_tip_speed_m_s) continue;
                Vector3 normal = contact.normal.normalized;
                double normalSpeed = Math.Max(0, -Vector3.Dot(velocity, normal));
                Vector3 tangentImpulse = impulse - normal * Vector3.Dot(impulse, normal);
                Vector3 tangentVelocity = velocity - normal * Vector3.Dot(velocity, normal);
                double energy = Math.Abs(Vector3.Dot(impulse, normal)) * normalSpeed
                    + _policy.tangential_work_factor * Math.Abs(Vector3.Dot(tangentImpulse, tangentVelocity));
                if (!double.IsFinite(energy) || energy <= 0) continue;
                work.energy += energy; work.impulse += magnitude; work.tipSpeed = Math.Max(work.tipSpeed, velocity.magnitude);
            }
        }
        static double Inertia(Rigidbody body, Vector3 axis, Vector3 pivot)
        {
            Vector3 local = Quaternion.Inverse(body.rotation * body.inertiaTensorRotation) * axis;
            Vector3 tensor = body.inertiaTensor;
            // Rotational energy uses a^T I a, rather than the effective
            // inverse-inertia response used by the unchanged actuator servo.
            double atCenter = local.x * local.x * tensor.x + local.y * local.y * tensor.y + local.z * local.z * tensor.z;
            Vector3 offset = body.worldCenterOfMass - pivot;
            return atCenter + body.mass * Vector3.Cross(axis, offset).sqrMagnitude;
        }
        void Stage(DamageRule rule, double damage, double energy, double force, double speed, double rpm)
        {
            if (!Healthy || !double.IsFinite(damage) || damage <= 0) return;
            damage *= WeaponDamageScale.Configured;
            if (damage <= 0) return;
            _pendingDamage += damage;
            if (_pendingHit == null) _pendingHit = new TargetLastHit { source_robot_id = rule.robot_id, weapon_slot = rule.slot, weapon_kind = rule.kind };
            _pendingHit.contact_energy_j += energy; _pendingHit.contact_force_n = Math.Max(_pendingHit.contact_force_n, force);
            _pendingHit.relative_tip_speed_m_s = Math.Max(_pendingHit.relative_tip_speed_m_s, speed);
            _pendingHit.actual_rpm = Math.Max(_pendingHit.actual_rpm, rpm);
        }
        void Commit()
        {
            if (_pendingDamage <= 0 || _pendingHit == null || !Healthy) return;
            if (_state.hit_seq >= MaxSafeInteger) { Lock(_state.round_revision, _state.round_id, "Target health locked: hit sequence exhausted"); return; }
            double debit = Math.Min(_state.hp, _pendingDamage);
            var next = Fresh(_state.round_revision, _state.round_id, Math.Max(0, _state.hp - debit));
            next.hit_seq = _state.hit_seq + 1; next.last_hit = _pendingHit;
            next.last_hit.hit_seq = next.hit_seq; next.last_hit.damage_hp = debit; next.last_hit.updated_at = Now();
            try { Write(_statePath, next); _state = next; }
            catch (Exception) { Lock(_state.round_revision, _state.round_id, "Target health locked: checkpoint persistence failed"); }
            _pendingDamage = 0; _pendingHit = null; _nextCommit = Time.realtimeSinceStartupAsDouble + .1;
        }
        void DiscardContacts()
        {
            _work.Clear(); _pairs.Clear(); _samples.Clear(); _pendingDamage = 0; _pendingHit = null;
        }
        public void EndScene()
        {
            Commit(); _work.Clear(); _pairs.Clear(); _pendingDamage = 0; _pendingHit = null;
        }
        public TargetHealthSnapshot Snapshot()
        {
            var value = _state ?? Fresh(_rounds.CompletedRevision, _rounds.CompletedId, 0, "Target health awaiting confirmed round");
            return new TargetHealthSnapshot { model = DamagePolicy.Model, version = 1, simulated = true,
                round_revision = value.round_revision, round_id = value.round_id, max_hp = _maximumHp, hp = value.hp,
                percent = Math.Max(0, Math.Min(100, 100 * (value.hp / _maximumHp))), destroyed = value.hp == 0, error = value.error, hit_seq = value.hit_seq,
                updated_at = Now(), last_hit = value.last_hit };
        }
        sealed class WeaponSample {
            public PhysicsActor actor; public DamageRule rule; public Vector3 omega, pivot;
            public double kineticEnergy, rpm; public bool eligible, spinQualified;
        }
        sealed class ContactWork { public double energy, impulse, tipSpeed, stepDuration; }
    }
    [Serializable] public sealed class HealthGuard {
        public int schema_version; public long round_revision = -1; public string round_id, subject_robot_id, participant_side; public double max_hp;
    }
    [Serializable] public sealed class HealthCheckpoint {
        public int schema_version, version; public string model, round_id, error, subject_robot_id, participant_side;
        public long round_revision = -1, hit_seq = -1; public double hp = double.NaN, max_hp = double.NaN, updated_at;
        public TargetLastHit last_hit;
    }
    [Serializable] public sealed class TargetHealthSnapshot {
        public string model, round_id, error; public int version; public bool simulated, destroyed;
        public long round_revision, hit_seq; public double hp, max_hp, percent, updated_at; public TargetLastHit last_hit;
    }
    [Serializable] public sealed class TargetLastHit {
        public long hit_seq; public string source_robot_id = "", weapon_kind = "none"; public int weapon_slot = -1;
        public double damage_hp, updated_at, contact_energy_j, contact_force_n, relative_tip_speed_m_s, actual_rpm;
    }
    [Serializable] public sealed class DamageRule {
        public string robot_id, kind; public int slot; public double hp_per_joule, hp_per_n_s;
    }
    [Serializable] public sealed class DamagePolicy {
        public const string Model = "estimated_weapon_damage_v1";
        public const string DefaultsSha256 = "c94d45603b6cc43fac6f4c2389cf9a079dfc8e04ab2e53b48808d0bb8e9cf0d7";
        public static double WeaponDamageScale => DGRobotWar.RosterPreview.WeaponDamageScale.Configured;
        public int schema_version; public string model, damage_model; public bool simulated, cap_to_joint_kinetic_energy;
        public double weapon_damage_scale, max_hp, min_contact_impulse_ns, min_joint_tip_speed_m_s, tangential_work_factor; public DamageRule[] weapons;
        public DamageRule Find(string id, int slot) => weapons.FirstOrDefault(rule => rule.robot_id == id && rule.slot == slot) ?? AssemblyRuntimeRegistry.FindDamage(id, slot);
        public static DamagePolicy Load()
        {
            var asset = Resources.Load<TextAsset>("damage_defaults");
            string hash;
            using (var sha = SHA256.Create()) hash = asset == null ? "" : string.Concat(sha.ComputeHash(asset.bytes).Select(value => value.ToString("x2")));
            var policy = asset != null ? JsonUtility.FromJson<DamagePolicy>(asset.text) : null;
            if (hash != DefaultsSha256 || policy == null || policy.schema_version != 1 || policy.model != Model || !policy.simulated
                || policy.damage_model != "contact_energy_v1" || policy.max_hp != 1000 || !policy.cap_to_joint_kinetic_energy
                || !double.IsFinite(policy.weapon_damage_scale) || policy.weapon_damage_scale <= 0 || policy.weapon_damage_scale > 1
                || policy.min_contact_impulse_ns != .01 || policy.min_joint_tip_speed_m_s != .05 || policy.tangential_work_factor != .35
                || policy.weapons == null || policy.weapons.GroupBy(row => row.robot_id + ":" + row.slot).Any(group => group.Count() != 1))
                throw new InvalidDataException("Invalid damage policy");
            foreach (var row in RuntimeRoster.Load().robots) for (int slot = 0; slot < 4; slot++) {
                var rule = policy.Find(row.id, slot);
                if (row.modes[slot] == "empty") { if (rule != null) throw new InvalidDataException("Damage on an empty slot"); continue; }
                if (rule == null || !new[] { "none", "spin", "swing", "grip" }.Contains(rule.kind)
                    || !double.IsFinite(rule.hp_per_joule) || !double.IsFinite(rule.hp_per_n_s) || rule.hp_per_joule < 0 || rule.hp_per_n_s < 0)
                    throw new InvalidDataException("Invalid weapon damage rule");
            }
            return policy;
        }
    }
}
