using System;
using System.IO;
using System.Text;
using System.Linq;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // Native is the only writer of energy checkpoints. All power is an explicitly
    // uncalibrated game estimate; command files cannot provide remaining energy.
    public sealed class RobotBattery
    {
        public static string DefaultsSha256 => RuntimeRoster.Load().battery_defaults_sha256;
        public readonly RosterRobot Robot;
        readonly string _root, _statePath, _profilePath;
        readonly BatteryPolicy _policy;
        BatteryProfile _profile;
        double _remaining, _lastSave, _nextPoll;
        string _error = "", _lastStart = "", _currentSession = "", _armedSession = "", _blockedSession = "", _lastBody;
        bool _needsNeutral, _operating, _checkpointFault;
        bool _unconfirmedInitialization, _roundAuthorized;
        long _roundRevision;
        string _roundId = "initial";
        public RoundCoordinator Rounds;
        public long RoundRevision => _roundRevision;
        public string RoundId => _roundId;
        double _idlePower, _drivePower;
        readonly double[] _weaponPower = new double[4];
        public double TotalMass { get; private set; }
        internal string Error => _error;
        public bool HasEnergy => (Rounds == null || Rounds.Ready) && string.IsNullOrEmpty(_error) && _remaining > 0.000000001;
        public bool Powered => HasEnergy && _operating;
        public bool AllowsInput => Powered;
        public bool CanStart => HasEnergy && _remaining >= _policy.startup_energy_wh;

        public RobotBattery(RosterRobot robot, string directory, BatteryPolicy policy, string stateDirectory = null, bool requireExistingCheckpoint = false)
        {
            Robot = robot; _root = directory; _policy = policy;
            _profilePath = Path.Combine(directory, robot.Id + "_battery.json");
            Directory.CreateDirectory(stateDirectory ?? directory);
            _statePath = Path.Combine(stateDirectory ?? directory, robot.Id + "_battery_state.json");
            _profile = DefaultProfile();
            BatteryProfile desired = null;
            try { desired = ReadProfile(); } catch (Exception) { _error = "Invalid battery profile"; }
            if (File.Exists(_statePath)) {
                try {
                    string body = File.ReadAllText(_statePath);
                    var state = new BatteryCheckpoint(); JsonUtility.FromJsonOverwrite(body, state);
                    if (state.robot_id != robot.Id || state.config_revision < 0 || string.IsNullOrEmpty(state.battery_id)
                        || state.last_start_session == null || state.error == null || !body.Contains("\"last_start_session\"") || !body.Contains("\"error\""))
                        throw new InvalidDataException("Invalid battery checkpoint metadata");
                    Validate(state.values);
                    if (!double.IsFinite(state.remaining_wh) || state.remaining_wh < 0 || state.remaining_wh > state.values.voltage_v * state.values.capacity_ah + .000001)
                        throw new InvalidDataException("Invalid remaining energy");
                    _profile = new BatteryProfile { robot_id = robot.Id, revision = state.config_revision, battery_id = state.battery_id, values = state.values };
                    _remaining = state.remaining_wh; _lastStart = state.last_start_session; _error = state.error;
                    if (!RoundCoordinator.ValidIdentity(state.round_revision, state.round_id)
                        || body.Contains("\"round_revision\"") != body.Contains("\"round_id\""))
                        throw new InvalidDataException("Invalid checkpoint round identity");
                    _roundRevision = state.round_revision; _roundId = state.round_id;
                    _unconfirmedInitialization = state.unconfirmed_initialization;
                    _checkpointFault = state.checkpoint_fault || (!string.IsNullOrEmpty(_error)
                        && !_error.StartsWith("Invalid battery configuration")
                        && !_error.StartsWith("Battery configuration")
                        && !_error.StartsWith("Battery values changed"));
                    _blockedSession = state.blocked_session_id ?? ""; _needsNeutral = state.requires_neutral;
                } catch (Exception) {
                    _profile = desired ?? DefaultProfile(); _remaining = 0;
                    _checkpointFault = true;
                    _error = "Battery state locked: invalid checkpoint";
                }
                if (desired != null) ApplyProfile(desired, true);
            } else if (requireExistingCheckpoint) {
                _profile = desired ?? DefaultProfile(); _remaining = 0; _checkpointFault = true;
                _error = "Battery state locked: participant checkpoint is missing";
            } else {
                _unconfirmedInitialization = true;
                _profile = desired ?? DefaultProfile();
                // First creation grants only the reviewed initial energy. A
                // preconfigured larger capacity cannot create extra charge.
                double initialEnergy = _policy.defaults.voltage_v * _policy.defaults.capacity_ah;
                _remaining = string.IsNullOrEmpty(_error) ? Math.Min(initialEnergy, Capacity) : 0;
            }
            if (desired == null && File.Exists(_profilePath) && !_checkpointFault) _error = "Invalid battery configuration";
            ApplyMass(); Save(true);
        }

        double Capacity => _profile.values.voltage_v * _profile.values.capacity_ah;
        BatteryProfile DefaultProfile() => new BatteryProfile { robot_id = Robot.Id, revision = 0, battery_id = "default", values = (RuntimeRoster.Load().Find(Robot.Id).default_battery ?? _policy.defaults).Copy() };
        BatteryProfile ReadProfile()
        {
            if (!File.Exists(_profilePath)) { _lastBody = null; return DefaultProfile(); }
            string body = File.ReadAllText(_profilePath);
            if (body.Length > 16384) throw new InvalidDataException("Battery profile too large");
            var profile = new BatteryProfile(); JsonUtility.FromJsonOverwrite(body, profile);
            if (profile.robot_id != Robot.Id || profile.revision < 1 || !Guid.TryParse(profile.battery_id, out var _) ||
                !double.IsFinite(profile.updated_at) || profile.updated_at <= 0)
                throw new InvalidDataException("Invalid battery profile metadata");
            Validate(profile.values); _lastBody = body; return profile;
        }
        void Validate(BatteryValues values)
        {
            if (values == null || !Range(values.voltage_v, _policy.limits.voltage_v) ||
                !Range(values.capacity_ah, _policy.limits.capacity_ah) || !Range(values.mass_kg, _policy.limits.mass_kg))
                throw new InvalidDataException("Invalid battery values");
        }
        static bool Range(double value, BatteryLimit limit) => double.IsFinite(value) && value >= limit.min && value <= limit.max;
        static bool SameValues(BatteryValues a, BatteryValues b) => a.voltage_v == b.voltage_v && a.capacity_ah == b.capacity_ah && a.mass_kg == b.mass_kg;
        void ApplyProfile(BatteryProfile next, bool loading = false)
        {
            if (next.revision == _profile.revision && next.battery_id == _profile.battery_id) {
                if (!SameValues(next.values, _profile.values)) Fault("Battery values changed without a configuration transaction");
                return;
            }
            if (next.revision <= _profile.revision || next.battery_id == _profile.battery_id) {
                Fault("Battery configuration moved backwards or reused its transaction ID"); return;
            }
            _blockedSession = !string.IsNullOrEmpty(_currentSession) ? _currentSession : _lastStart;
            _needsNeutral = true; _armedSession = ""; _operating = false;
            Robot.StopForSessionChange();
            _profile = next;
            // A configuration transaction never supplies charge. Increasing
            // capacity/voltage/mass cannot increase absolute remaining Wh.
            _remaining = Math.Min(_remaining, Capacity);
            if (!_checkpointFault) _error = "";
            ApplyMass(); ClearPower(); Save(true);
        }
        public void PollProfile(bool force = false)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (!force && now < _nextPoll) return; _nextPoll = now + .1;
            try {
                string body = File.Exists(_profilePath) ? File.ReadAllText(_profilePath) : null;
                if (body == _lastBody) return;
                var next = ReadProfile(); ApplyProfile(next);
            } catch (Exception) { Fault("Invalid battery configuration"); }
        }
        void ApplyMass()
        {
            BatteryMass reference = RuntimeRoster.Load().Find(Robot.Id).mass;
            var bodies = Robot.Root.GetComponentsInChildren<Rigidbody>(true);
            double target = reference.reference_total_mass_kg - reference.reference_battery_mass_kg + _profile.values.mass_kg;
            double children = bodies.Where(body => body != Robot.Physics.Body).Sum(body => (double)body.mass);
            if (!double.IsFinite(target) || target - children <= .1) { Fault("Invalid battery mass distribution"); return; }
            Robot.Physics.Body.mass = (float)(target - children);
            Robot.Physics.Body.ResetInertiaTensor();
            TotalMass = bodies.Sum(body => (double)body.mass);
        }
        public void ObserveControl(string session, bool fresh, bool neutral)
        {
            _currentSession = session ?? "";
            bool wasOperating = _operating; _operating = false;
            if (fresh && HasEnergy) {
                bool barrier = _needsNeutral && (_currentSession == _blockedSession || !neutral || string.IsNullOrEmpty(_currentSession));
                if (!barrier) {
                    if (_lastStart != _currentSession) {
                        if (CanStart) {
                            _remaining -= _policy.startup_energy_wh; _lastStart = _currentSession;
                            _needsNeutral = false; _armedSession = _currentSession;
                            Save(true); // Debit and session fence become durable before active power is allowed.
                        }
                    } else { _armedSession = _currentSession; _needsNeutral = false; }
                    _operating = HasEnergy && _armedSession == _currentSession && !string.IsNullOrEmpty(_currentSession);
                }
            }
            if (wasOperating && !_operating) Save(true);
        }
        // Called only by the Native first-start transaction after it force-loads
        // the approved profile. Ready must not poison a future match session.
        // Retire only a preview fence for a session which has NEVER started;
        // retain the neutral handshake and never credit energy or rearm a used key.
        internal bool PrepareFirstMatchStart(string session)
        {
            string[] parts = (session ?? "").Split(':');
            if (parts.Length != 3 || parts[0] != "wars" || !Guid.TryParse(parts[1], out var _)
                || (parts[2] != "blue" && parts[2] != "red") || _checkpointFault || _operating
                || !CanStart || _lastStart == session) return false;
            if (_needsNeutral && _blockedSession == session) {
                _blockedSession = ""; _currentSession = ""; _armedSession = "";
                _needsNeutral = true; ClearPower(); return Save(true);
            }
            return true;
        }
        public bool CanTrigger => AllowsInput;
        public void SuspendPower(string session) { ObserveControl(session, false, true); ClearPower(); }
        public void Selected() { _nextPoll = 0; PollProfile(); Save(true); }
        public bool Save(bool force = false)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (!force && now - _lastSave < 1) return true;
            try {
                var state = new BatteryCheckpoint { robot_id = Robot.Id, config_revision = _profile.revision,
                    battery_id = _profile.battery_id, remaining_wh = _remaining, last_start_session = _lastStart,
                    error = _error, values = _profile.values.Copy(), blocked_session_id = _blockedSession,
                    requires_neutral = _needsNeutral, checkpoint_fault = _checkpointFault,
                    unconfirmed_initialization = _unconfirmedInitialization,
                    round_revision = _roundRevision, round_id = _roundId,
                    updated_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d };
                byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(state));
                string temporary = _statePath + ".native.tmp";
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                }
                if (File.Exists(_statePath)) File.Replace(temporary, _statePath, null); else File.Move(temporary, _statePath);
                _lastSave = now; return true;
            } catch (Exception) { _checkpointFault = true; _remaining = 0; _error = "Battery state locked: checkpoint persistence failed"; _operating = false; return false; }
        }
        public bool ApplyExplicitRound(long revision, string id)
        {
            if (_roundRevision == revision && _roundId == id)
                return string.IsNullOrEmpty(_error) && Save(true);
            if (revision <= _roundRevision) return false;
            try {
                // Refresh every robot's current configuration, including inactive
                // robots whose file changed before a selection was observed.
                var next = ReadProfile();
                bool same = next.revision == _profile.revision && next.battery_id == _profile.battery_id && SameValues(next.values, _profile.values);
                bool newer = next.revision > _profile.revision && next.battery_id != _profile.battery_id;
                if (!same && !newer) throw new InvalidDataException("Invalid current configuration");
                if (newer) ApplyProfile(next);
                _blockedSession = !string.IsNullOrEmpty(_currentSession) ? _currentSession : _lastStart;
                _needsNeutral = true; _armedSession = ""; _operating = false;
                Robot.StopForSessionChange();
                _remaining = Capacity; // The only refill path: one explicit new-round transaction.
                _checkpointFault = false; _error = "";
                _roundRevision = revision; _roundId = id;
                _roundAuthorized = true; _unconfirmedInitialization = false;
                ClearPower(); return Save(true);
            } catch (Exception) { Fault("Invalid battery configuration for the requested round"); return false; }
        }
        public bool DurableRound(long revision, string id, bool allowError = false)
        {
            try {
                var state = JsonUtility.FromJson<BatteryCheckpoint>(File.ReadAllText(_statePath));
                return state != null && state.robot_id == Robot.Id && state.round_revision == revision && state.round_id == id
                    && double.IsFinite(state.remaining_wh) && state.remaining_wh >= 0
                    && (allowError || string.IsNullOrEmpty(state.error));
            } catch (Exception) { return false; }
        }
        public void FenceCompletedRound(long revision, string id, bool requireExistingCheckpoint = false)
        {
            // A completed global ACK is authoritative. An older/corrupt local
            // checkpoint cannot replay that already completed refill.
            if (_roundRevision == revision && _roundId == id
                && (!requireExistingCheckpoint || !_unconfirmedInitialization || _roundAuthorized)) return;
            _remaining = 0; _checkpointFault = true; _operating = false; _armedSession = "";
            _error = "Battery state locked: checkpoint does not match the completed round";
            _roundRevision = revision; _roundId = id;
            _unconfirmedInitialization = false;
            Robot.StopForSessionChange(); ClearPower(); Save(true);
        }
        public bool AdoptRosterMembership(long revision, string id, bool existingMember)
        {
            if (existingMember) FenceCompletedRound(revision, id, true);
            else {
                // Adding a model to a completed round changes membership only.
                // Preserve its first-initialized or already persisted energy.
                if ((_roundRevision != 0 || _roundId != "initial") && (_roundRevision != revision || _roundId != id)) return false;
                _roundRevision = revision; _roundId = id; _roundAuthorized = true; _unconfirmedInitialization = false;
                _blockedSession = !string.IsNullOrEmpty(_currentSession) ? _currentSession : _lastStart;
                _needsNeutral = true; _armedSession = ""; _operating = false;
                Robot.StopForSessionChange(); ClearPower();
            }
            return Save(true) && DurableRound(revision, id, true);
        }
        public bool JoinParticipantRound(long revision, string id)
        {
            if (_unconfirmedInitialization && _roundRevision == 0 && _roundId == "initial")
                return AdoptRosterMembership(revision, id, false);
            FenceCompletedRound(revision, id, true);
            return DurableRound(revision, id, true);
        }
        public bool ConfirmInitialMembership()
        {
            _unconfirmedInitialization = false;
            return Save(true);
        }
        void Fault(string message) {
            if (!_checkpointFault) {
                _error = message;
                if (!message.StartsWith("Invalid battery configuration") && !message.StartsWith("Battery configuration") && !message.StartsWith("Battery values changed"))
                    _checkpointFault = true;
            }
            _operating = false; Robot.StopForSessionChange(); ClearPower(); Save(true);
        }
        void ClearPower() { _idlePower = _drivePower = 0; Array.Clear(_weaponPower, 0, 4); }
        public bool ConsumeStep(float dt, Vector3 driveForce, float yawTorque, PhysicsWeapon[] weapons)
        {
            ClearPower();
            // Unpowered bodies may settle under gravity and passive contacts,
            // but no candidate motor force is authorized or electrically billed.
            if (!Powered) return false;
            _idlePower = Powered ? 8 : 0;
            var body = Robot.Physics.Body;
            double mechanicalDrive = Math.Max(0, Vector3.Dot(driveForce, body.linearVelocity)) + Math.Max(0, yawTorque * body.angularVelocity.y);
            double linearTarget = Powered ? Robot.Drive.y * Robot.LinearSpeed : 0;
            double turnTarget = Powered ? Robot.Drive.x * Robot.TurnSpeed / 90d : 0;
            double rolling = TotalMass * 9.81 * .02 * Math.Abs(linearTarget);
            _drivePower = Math.Max(mechanicalDrive / .75, rolling) + 40 * Math.Pow(driveForce.magnitude / 800d, 2)
                + 25 * Math.Pow(yawTorque / 650d, 2) + 60 * linearTarget * linearTarget + 20 * turnTarget * turnTarget;
            foreach (var weapon in weapons) {
                Vector3 axis = weapon.Body.transform.TransformDirection(weapon.Axis).normalized;
                double omega = Vector3.Dot(weapon.Body.angularVelocity - weapon.Connected.angularVelocity, axis);
                double torque = weapon.AppliedTorque;
                bool razer = Robot.Physics.IsGripSlot(weapon.Slot);
                double loss = (razer ? 80 : 30) * Math.Pow(torque / (razer ? 800d : 180d), 2);
                double command = 0;
                if (Powered && weapon.Continuous && Robot.Control.Slots[weapon.Slot].Active)
                    command += 10 * Math.Pow(Robot.AppliedTuning.weapon_rpm[weapon.Slot] / 100, 2);
                if (Powered && !weapon.Continuous) {
                    bool movingCycle = Robot.Control != null ? Robot.Control.Slots[weapon.Slot].Active : Robot.ChaosWeapon.IsBusy;
                    if (razer && Robot.Physics.GripMode)
                        movingCycle = Math.Abs(weapon.RequestedAngle - PhysicsActor.MeasuredAngle(weapon)) > .5 || Math.Abs(omega) > .05;
                    if (movingCycle) command += 20 * Math.Pow(Robot.AppliedTuning.weapon_cycle_speed[weapon.Slot], 2);
                    if (razer && (Robot.Physics.GripRequestedFor(weapon.Slot) || (Robot.Control.Slots[weapon.Slot].Active && weapon.RequestedAngle > PhysicsActor.MeasuredAngle(weapon))))
                        command += 10 * Math.Pow(Robot.AppliedTuning.weapon_grip_force_n[weapon.Slot] / 1000, 2);
                }
                _weaponPower[weapon.Slot] += Math.Max(0, torque * omega) / .65 + loss + command;
            }
            double power = _idlePower + _drivePower + _weaponPower.Sum();
            if (!double.IsFinite(power) || power < 0) { Fault("Invalid electrical power estimate"); return false; }
            double used = power * dt / 3600d;
            if (used >= _remaining) {
                _remaining = 0; _blockedSession = _currentSession; _needsNeutral = true;
                _operating = false; _armedSession = ""; ClearPower(); Robot.StopForSessionChange(); Save(true); return false;
            }
            _remaining -= used; Save(); return HasEnergy;
        }
        public BatterySnapshot Snapshot()
        {
            double power = _idlePower + _drivePower + _weaponPower.Sum();
            return new BatterySnapshot { model = _policy.model, simulated = true, config_revision = _profile.revision,
                battery_id = _profile.battery_id, voltage_v = _profile.values.voltage_v, capacity_ah = _profile.values.capacity_ah,
                battery_mass_kg = _profile.values.mass_kg, total_mass_kg = TotalMass, capacity_wh = Capacity,
                remaining_wh = _remaining, percent = Capacity > 0 ? 100 * _remaining / Capacity : 0, power_w = power,
                idle_power_w = _idlePower, drive_power_w = _drivePower, weapon_power_w = (double[])_weaponPower.Clone(),
                startup_energy_wh = _policy.startup_energy_wh, estimated_seconds_remaining = Powered && power > .000001 ? _remaining * 3600 / power : -1,
                powered = Powered, can_start = CanStart, depleted = _remaining <= .000000001, error = _error,
                round_revision = _roundRevision, round_id = _roundId };
        }
    }

    [Serializable] public sealed class BatteryValues {
        public double voltage_v = double.NaN, capacity_ah = double.NaN, mass_kg = double.NaN;
        public BatteryValues Copy() => new BatteryValues { voltage_v = voltage_v, capacity_ah = capacity_ah, mass_kg = mass_kg };
    }
    [Serializable] public sealed class BatteryProfile {
        public string robot_id, battery_id; public long revision = -1; public double updated_at = double.NaN;
        public BatteryValues values = new BatteryValues();
    }
    [Serializable] public sealed class BatteryCheckpoint {
        public string robot_id, battery_id, last_start_session, error, blocked_session_id;
        public long config_revision = -1, round_revision; public string round_id = "initial";
        public double remaining_wh = double.NaN, updated_at;
        public bool requires_neutral, checkpoint_fault, unconfirmed_initialization; public BatteryValues values = new BatteryValues();
    }
    [Serializable] public sealed class BatterySnapshot {
        public string model, battery_id, error; public bool simulated, powered, can_start, depleted;
        public long config_revision, round_revision; public string round_id;
        public double voltage_v, capacity_ah, battery_mass_kg, total_mass_kg, capacity_wh, remaining_wh, percent;
        public double power_w, idle_power_w, drive_power_w, startup_energy_wh, estimated_seconds_remaining;
        public double[] weapon_power_w;
    }
    [Serializable] public sealed class BatteryLimit { public double min, max; }
    [Serializable] public sealed class BatteryLimits { public BatteryLimit voltage_v, capacity_ah, mass_kg; }
    [Serializable] public sealed class BatteryMass { public double reference_total_mass_kg, reference_battery_mass_kg; }
    [Serializable] public sealed class BatteryPolicy {
        public int schema_version; public string model; public double startup_energy_wh;
        public BatteryValues defaults; public BatteryLimits limits;
        public static BatteryPolicy Load() {
            var text = Resources.Load<TextAsset>("battery_defaults");
            if (text == null) throw new InvalidDataException("Missing battery defaults");
            var policy = JsonUtility.FromJson<BatteryPolicy>(text.text);
            if (policy == null || policy.schema_version != 1 || policy.model != "estimated_electrical_v1" || policy.startup_energy_wh != .25)
                throw new InvalidDataException("Invalid battery defaults");
            return policy;
        }
    }
}
