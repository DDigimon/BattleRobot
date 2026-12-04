using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // The backend owns only the explicit intent. Native alone owns progress,
    // per-robot energy checkpoints, and the final complete-roster acknowledgement.
    public sealed class RoundCoordinator
    {
        RosterRobot[] _robots;
        string[] _robotIds;
        static readonly string[] LegacyNineIds = { "chaos2", "behemoth", "huge", "hypno_disc", "minotaur", "pussycat", "razer", "sawblaze", "tombstone" };
        readonly string _intentPath, _ackPath, _journalPath, _historyPath;
        RoundAck _ack;
        RoundProgress _journal;
        readonly List<string> _seenIds = new List<string>();
        long _startupFence;
        string _startupId = "initial";
        double _nextPoll;
        bool _historyUntrusted;
        public Func<RoundIntent, RoundResetReceipt> ResetForNewRound;
        public Func<RoundIntent, bool> RoundCheckpointsDurable;
        public Func<bool> CanAdvanceRound;
        public bool Ready { get; private set; }
        public string Error { get; private set; } = "";
        public long ObservedRevision { get; private set; }
        public string ObservedId { get; private set; } = "initial";
        public bool RequiresRoundScope { get; private set; }
        public double IntentUpdatedAt { get; private set; }
        public bool HasConfirmedRound => Ready && _ack != null && ExactMembership(_ack.robot_count, _ack.robot_ids)
            && _ack.round_revision == ObservedRevision && _ack.round_id == ObservedId && (!RequiresRoundScope || ResetProof(_ack));
        public long CompletedRevision => _ack != null ? _ack.round_revision : 0;
        public string CompletedId => _ack != null ? _ack.round_id : "initial";
        public RoundResetReceipt LastResetReceipt => _ack != null ? _ack.reset_receipt : null;

        public RoundCoordinator(RosterRobot[] robots, string directory, bool initializeImmediately = true)
        {
            _robots = robots;
            _robotIds = robots.Select(robot => robot.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            _intentPath = Path.Combine(directory, "roster_round.json");
            _ackPath = Path.Combine(directory, "roster_round_ack.json");
            _journalPath = Path.Combine(directory, "roster_round_progress.json");
            _historyPath = Path.Combine(directory, "roster_round_history.json");
            foreach (var robot in robots) robot.Battery.Rounds = this;
            if (initializeImmediately) Initialize();
        }
        public static bool ValidIdentity(long revision, string id) => revision == 0 ? id == "initial" : revision > 0 && Guid.TryParse(id, out var _);
        static double UtcNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        RoundIntent ReadIntent()
        {
            if (!File.Exists(_intentPath)) return new RoundIntent { revision = 0, round_id = "initial" };
            string body = File.ReadAllText(_intentPath);
            if (body.Length > 16384) throw new InvalidDataException("Round request too large");
            var value = JsonUtility.FromJson<RoundIntent>(body);
            if (value == null || !ValidIdentity(value.revision, value.round_id) || value.revision < 1
                || !double.IsFinite(value.updated_at) || value.updated_at <= 0
                || value.selection_revision < 0 || value.battery_revision < 0
                || (value.physics_reset_required ? value.reset_version != 1 : value.reset_version != 0)
                || (value.previous_round_ids != null && (value.previous_round_ids.Length > 256
                    || value.previous_round_ids.Any(id => !Guid.TryParse(id, out var _)) || value.previous_round_ids.Contains(value.round_id)))
                || !_robots.Any(robot => robot.Id == value.robot_id))
                throw new InvalidDataException("Invalid round request");
            return value;
        }
        RoundAck ReadAck()
        {
            try {
                var value = JsonUtility.FromJson<RoundAck>(File.ReadAllText(_ackPath));
                return value != null && ValidIdentity(value.round_revision, value.round_id) && ValidAckMembership(value)
                    && double.IsFinite(value.updated_at) && value.updated_at > 0 ? value : null;
            } catch (Exception) { return null; }
        }
        RoundProgress ReadJournal()
        {
            try {
                var value = JsonUtility.FromJson<RoundProgress>(File.ReadAllText(_journalPath));
                return value != null && ValidIdentity(value.round_revision, value.round_id) && value.round_revision > 0
                    && (value.phase == "applying" || value.phase == "checkpoints_complete")
                    && ExactMembership(value.robot_count, value.robot_ids) && value.accepted_after_revision >= 0
                    && value.accepted_after_revision < value.round_revision
                    && double.IsFinite(value.updated_at) && value.updated_at > 0 ? value : null;
            } catch (Exception) { return null; }
        }
        bool ExactMembership(int count, string[] ids) => ids != null && count == _robotIds.Length
            && ids.Length == count && ids.Distinct(StringComparer.Ordinal).Count() == count
            && ids.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(_robotIds);
        bool ValidAckMembership(RoundAck ack)
        {
            if (ack.robot_ids == null) return ack.robot_count == LegacyNineIds.Length
                && LegacyNineIds.All(id => _robotIds.Contains(id));
            if (ExactMembership(ack.robot_count, ack.robot_ids)) return true;
            if (ack.robot_count == ack.robot_ids.Length && AssemblyRuntimeRegistry.TrustedPrevious(ack.robot_ids)
                && ack.robot_ids.All(_robotIds.Contains)) return true;
            // Only this actually deployed predecessor is a trusted expansion
            // source. An arbitrary damaged subset cannot mark old robots new.
            return ack.robot_count == LegacyNineIds.Length && ack.robot_ids.Length == LegacyNineIds.Length
                && ack.robot_ids.Distinct(StringComparer.Ordinal).Count() == LegacyNineIds.Length
                && LegacyNineIds.All(id => ack.robot_ids.Contains(id) && _robotIds.Contains(id));
        }
        string[] AckMembers(RoundAck ack) => ack.robot_ids ?? LegacyNineIds;
        bool ResetProof(RoundAck ack) => ack.reset_version == 1 && ack.physics_reset_complete && ack.target_reset_complete
            && ack.reset_robot_ids != null && ack.reset_robot_ids.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(AckMembers(ack).OrderBy(id => id, StringComparer.Ordinal));
        bool ReceiptValid(RoundResetReceipt receipt, RoundIntent request) => receipt != null && receipt.version == 1
            && receipt.round_revision == request.revision && receipt.round_id == request.round_id
            && receipt.physics_reset_complete && receipt.target_reset_complete
            && ExactMembership(receipt.robot_ids == null ? 0 : receipt.robot_ids.Length, receipt.robot_ids);
        static bool Match(RoundAck ack, RoundIntent intent) => ack != null && ack.round_revision == intent.revision && ack.round_id == intent.round_id;
        static bool Match(RoundProgress journal, RoundIntent intent) => journal != null && journal.round_revision == intent.revision && journal.round_id == intent.round_id;
        void Observe(RoundIntent value) {
            ObservedRevision = value.revision; ObservedId = value.round_id;
            RequiresRoundScope = value.physics_reset_required; IntentUpdatedAt = value.updated_at;
        }
        public bool ValidInputScope(long revision, string id, double sentAt) => !RequiresRoundScope
            || (revision == ObservedRevision && id == ObservedId && double.IsFinite(sentAt)
                && sentAt >= IntentUpdatedAt && sentAt <= UtcNow() + .25);
        void Remember(string id) {
            if (!Guid.TryParse(id, out var _) || _seenIds.Contains(id)) return;
            _seenIds.Add(id); if (_seenIds.Count > 256) _seenIds.RemoveAt(0);
        }
        void ReadHistory()
        {
            if (!File.Exists(_historyPath)) return;
            var history = JsonUtility.FromJson<RoundHistory>(File.ReadAllText(_historyPath));
            if (history == null || history.schema != 1 || history.observed_round_ids == null
                || history.observed_round_ids.Length > 256 || history.observed_round_ids.Any(id => !Guid.TryParse(id, out var _)))
                throw new InvalidDataException("Invalid native round history");
            foreach (string id in history.observed_round_ids) Remember(id);
        }
        void SaveHistory() => Write(_historyPath, new RoundHistory { schema = 1, observed_round_ids = _seenIds.ToArray() });
        public void Initialize()
        {
            try {
                var request = ReadIntent(); Observe(request);
                _startupFence = Math.Max(request.revision, _robots.Max(robot => robot.Battery.RoundRevision));
                _startupId = request.round_id;
                _ack = ReadAck(); _journal = ReadJournal();
                try { ReadHistory(); } catch (Exception) { _historyUntrusted = true; }
                foreach (string id in _ack != null && _ack.accepted_round_ids != null ? _ack.accepted_round_ids : Array.Empty<string>()) Remember(id);
                foreach (string id in _journal != null && _journal.accepted_round_ids != null ? _journal.accepted_round_ids : Array.Empty<string>()) Remember(id);
                if (_ack != null) Remember(_ack.round_id);
                if (_journal != null) Remember(_journal.round_id);
                foreach (string id in request.previous_round_ids ?? Array.Empty<string>()) Remember(id);
                Remember(request.round_id);
                if (_historyUntrusted && (_ack == null || _ack.accepted_round_ids == null)
                    && (_journal == null || _journal.accepted_round_ids == null) && request.previous_round_ids == null)
                    throw new InvalidDataException("Native round history is unconfirmed; a newer explicit request with transaction history is required");
                SaveHistory();
                _historyUntrusted = false;
                if (_ack != null) _startupFence = Math.Max(_startupFence, _ack.round_revision);
                if (Match(_ack, request) && (!request.physics_reset_required || ResetProof(_ack))) { AcceptCompleted(request); return; }
                if (request.revision == 0 && !File.Exists(_ackPath) && !File.Exists(_journalPath)
                    && _robots.All(robot => robot.Battery.RoundRevision == 0 && robot.Battery.RoundId == "initial")) {
                    // Legacy migration creates an ACK only; it never adds energy.
                    foreach (var robot in _robots) if (!robot.Battery.ConfirmInitialMembership() || !robot.Battery.DurableRound(0, "initial", true))
                        throw new InvalidDataException("Legacy battery checkpoint is not durable");
                    WriteAck(request); return;
                }
                if (Match(_journal, request) && (_ack == null || _ack.round_revision < request.revision)) {
                    if (_journal.phase == "applying") { Process(request, true); return; }
                    // The complete marker precedes ACK. Rebuild a lost ACK only
                    // from all intact checkpoints, never by refilling a bad one.
                    if (_robots.All(robot => robot.Battery.RoundRevision == request.revision && robot.Battery.RoundId == request.round_id
                        && robot.Battery.DurableRound(request.revision, request.round_id))
                        && (!request.physics_reset_required || ReceiptValid(_journal.reset_receipt, request))
                        && (RoundCheckpointsDurable == null || RoundCheckpointsDurable(request))) {
                        WriteAck(request, _journal.reset_receipt); return;
                    }
                }
                Fail("Round state is unconfirmed; explicitly start a new round after revision " + _startupFence);
            } catch (Exception exception) { Fail("Round initialization error: " + exception.Message); }
        }
        void AcceptCompleted(RoundIntent request)
        {
            bool migrating = !ExactMembership(_ack.robot_count, _ack.robot_ids);
            var previousMembers = AckMembers(_ack);
            foreach (var robot in _robots) {
                if (migrating) {
                    if (!robot.Battery.AdoptRosterMembership(request.revision, request.round_id, previousMembers.Contains(robot.Id)))
                        throw new InvalidDataException("Cannot migrate completed round membership for " + robot.Id);
                } else robot.Battery.FenceCompletedRound(request.revision, request.round_id, true);
                if (!robot.Battery.DurableRound(request.revision, request.round_id, true))
                    throw new InvalidDataException("Completed round has an unreadable battery checkpoint");
            }
            if (migrating) {
                var added = _robots.Where(r => !previousMembers.Contains(r.Id)).Select(r => r.ResetForRound()).ToArray();
                if (added.Any(r => !r.complete)) throw new InvalidDataException("New membership physical initialization failed");
                WriteAck(request, ExtendReceipt(_ack.reset_receipt, added));
            } else { Ready = true; Error = ""; }
        }
        RoundResetReceipt ExtendReceipt(RoundResetReceipt previous, RobotResetState[] added)
        {
            if (previous == null) return null;
            var receipt = JsonUtility.FromJson<RoundResetReceipt>(JsonUtility.ToJson(previous));
            receipt.robot_ids = _robotIds; receipt.robots = (receipt.robots ?? Array.Empty<RobotResetState>()).Concat(added).ToArray();
            receipt.physics_reset_complete &= added.All(r => r.complete); return receipt;
        }
        public bool Contains(string id) => _robotIds.Contains(id);
        public bool AppendMembers(RosterRobot[] added)
        {
            if (added == null || added.Length == 0) return true;
            if (!HasConfirmedRound || (CanAdvanceRound != null && !CanAdvanceRound()) || added.Any(r => Contains(r.Id))
                || added.Select(r => r.Id).Distinct().Count() != added.Length) return false;
            var oldRobots = _robots; var oldIds = _robotIds;
            try {
                var intent = ReadIntent(); if (!Match(_ack, intent)) return false;
                if (_robots.Any(r => !r.Battery.DurableRound(CompletedRevision, CompletedId, true))) return false;
                foreach (var robot in added) { robot.Battery.Rounds = this; if (!robot.Battery.JoinParticipantRound(CompletedRevision, CompletedId)) return false; }
                var proofs = added.Select(r => r.ResetForRound()).ToArray(); if (proofs.Any(r => !r.complete)) return false;
                _robots = _robots.Concat(added).ToArray(); _robotIds = _robots.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                WriteAck(intent, ExtendReceipt(_ack.reset_receipt, proofs)); return true;
            } catch (Exception error) { _robots = oldRobots; _robotIds = oldIds; Error = "Custom membership: " + error.Message; return false; }
        }
        void Process(RoundIntent request, bool resuming)
        {
            Ready = false; Error = "";
            foreach (var robot in _robots) robot.StopForSessionChange();
            if (!resuming) {
                Remember(request.round_id);
                SaveHistory(); // Keep UUID deduplication independent of ACK/progress recovery.
                _journal = new RoundProgress { round_revision = request.revision, round_id = request.round_id,
                    accepted_after_revision = Math.Max(_startupFence, _ack != null ? _ack.round_revision : 0),
                    phase = "applying", robot_count = _robots.Length, robot_ids = _robotIds,
                    updated_at = UtcNow(), accepted_round_ids = _seenIds.ToArray() };
                Write(_journalPath, _journal); // Authorization is durable before any Wh is changed.
            }
            foreach (var robot in _robots) {
                if (!robot.Battery.ApplyExplicitRound(request.revision, request.round_id)
                    || !robot.Battery.DurableRound(request.revision, request.round_id))
                    throw new InvalidDataException("Round checkpoint failed for " + robot.Id);
            }
            if (ResetForNewRound == null) throw new InvalidOperationException("New round physics reset handler is unavailable");
            var receipt = ResetForNewRound(request);
            if (!ReceiptValid(receipt, request) || (RoundCheckpointsDurable != null && !RoundCheckpointsDurable(request)))
                throw new InvalidDataException("New round physics or health reset is incomplete");
            _journal.reset_receipt = receipt;
            _journal.phase = "checkpoints_complete"; _journal.updated_at = UtcNow();
            Write(_journalPath, _journal); // A stale completed journal can never refill a bad checkpoint.
            WriteAck(request, receipt);
        }
        void WriteAck(RoundIntent request, RoundResetReceipt receipt = null)
        {
            var ack = new RoundAck { round_revision = request.revision, round_id = request.round_id,
                robot_count = _robots.Length, robot_ids = _robotIds,
                updated_at = UtcNow(), accepted_round_ids = _seenIds.ToArray(),
                reset_version = receipt != null ? 1 : 0, physics_reset_complete = receipt != null && receipt.physics_reset_complete,
                target_reset_complete = receipt != null && receipt.target_reset_complete,
                reset_robot_ids = receipt != null ? receipt.robot_ids : null, reset_receipt = receipt };
            Write(_ackPath, ack); _ack = ack; Ready = true; Error = "";
        }
        public void Poll()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < _nextPoll) return; _nextPoll = now + .1;
            try {
                var request = ReadIntent();
                if (CanAdvanceRound != null && !CanAdvanceRound() && !Match(_ack, request)) {
                    Error = "A started WARS match cannot be reset"; return;
                }
                Observe(request);
                if (_historyUntrusted) {
                    if (request.revision <= _startupFence || request.previous_round_ids == null) {
                        Fail("Native round history is unconfirmed; explicitly start a newer round"); return;
                    }
                    foreach (string id in request.previous_round_ids) Remember(id);
                    SaveHistory(); _historyUntrusted = false;
                }
                foreach (string id in request.previous_round_ids ?? Array.Empty<string>()) Remember(id);
                if (Match(_ack, request)) {
                    if (request.physics_reset_required && !ResetProof(_ack)) { Fail("New round physics reset proof is unconfirmed"); return; }
                    if (!Ready) AcceptCompleted(request); return;
                }
                if (_ack != null && (request.revision <= _ack.round_revision || request.round_id == _ack.round_id)) {
                    Fail("Round identity was replayed or moved backwards"); return;
                }
                if (Match(_journal, request)) {
                    if (_journal.phase == "applying") { Process(request, true); return; }
                    Fail("Completed round checkpoints are unconfirmed; explicitly start a newer round"); return;
                }
                if (request.revision <= _startupFence || request.round_id == _startupId) {
                    Fail("Round request predates native confirmation; explicitly start a newer round"); return;
                }
                if (_seenIds.Contains(request.round_id)) { Fail("Round UUID was already observed; start a new round with a new ID"); return; }
                Process(request, false);
            } catch (Exception exception) { Fail("Round transaction error: " + exception.Message); }
        }
        void Fail(string message)
        {
            Ready = false; Error = message;
            foreach (var robot in _robots) robot.StopForSessionChange();
        }
        static void Write<T>(string path, T value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(value));
            string temporary = path + ".native.tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
    }
    [Serializable] public sealed class RoundIntent {
        public long revision = -1, selection_revision = -1, battery_revision = -1;
        public string round_id, robot_id; public double updated_at;
        public string[] previous_round_ids;
        public int reset_version; public bool physics_reset_required;
    }
    [Serializable] public sealed class RoundHistory {
        public int schema; public string[] observed_round_ids;
    }
    [Serializable] public sealed class RoundAck {
        public long round_revision = -1; public string round_id; public double updated_at; public int robot_count;
        public string[] accepted_round_ids, robot_ids;
        public int reset_version; public bool physics_reset_complete, target_reset_complete;
        public string[] reset_robot_ids; public RoundResetReceipt reset_receipt;
    }
    [Serializable] public sealed class RoundProgress {
        public long round_revision = -1, accepted_after_revision = -1;
        public string round_id, phase; public double updated_at; public int robot_count;
        public string[] accepted_round_ids, robot_ids;
        public RoundResetReceipt reset_receipt;
    }
    [Serializable] public sealed class RoundResetReceipt {
        public int version; public long round_revision; public string round_id; public double completed_at;
        public string[] robot_ids; public RobotResetState[] robots; public TargetResetState target;
        public bool physics_reset_complete, target_reset_complete;
    }
    [Serializable] public sealed class RobotResetState {
        public string robot_id; public bool complete; public int rigidbody_count;
        public Vector3 body_position; public Quaternion body_rotation;
        public float max_position_error_m, max_rotation_error_deg, max_linear_speed_m_s, max_angular_speed_rad_s;
        public float[] weapon_actual_angle_deg; public bool[] weapon_active;
    }
    [Serializable] public sealed class TargetResetState {
        public bool complete, active; public Vector3 position; public Quaternion rotation;
        public Vector3 linear_velocity_m_s, angular_velocity_rad_s;
    }
}
