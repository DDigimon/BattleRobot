using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // Used only by the isolated --llm-duel Player. WARS continues to own
    // batteries, freezes, round resets, collisions, and match outcomes.
    sealed class WarsExternalRedControl
    {
        const double CommandTtl = .5;
        const int MaxCommandBytes = 4096;
        readonly string _commandPath, _statusPath;
        readonly HashSet<string> _retired = new HashSet<string>();
        readonly long[] _consumed = new long[4];
        RosterRobot _robot;
        string _match = "", _round = "", _connection = "", _session = "", _error = "", _lastBody;
        long _roundRevision = -1, _selectionRevision = -1, _seq;
        double _sessionStartedAt, _lastSentAt, _nextStatus;
        Command _packet, _accepted;

        public WarsExternalRedControl(string directory)
        {
            _commandPath = Path.Combine(directory, "llm_red_control.json");
            _statusPath = Path.Combine(directory, "llm_red_status.json");
        }

        public void Tick(RosterRobot robot, string match, string round, long roundRevision, long selectionRevision,
            string connection, double connectionStartedAt, bool ready, bool canControl, string phase, double now)
        {
            if (_robot != robot || _match != match || _round != round || _roundRevision != roundRevision
                || _selectionRevision != selectionRevision) {
                _robot?.SubmitDrive(Vector2.zero);
                _robot = robot; _match = match; _round = round;
                _roundRevision = roundRevision; _selectionRevision = selectionRevision;
                RetireSession();
                _retired.Clear(); Array.Clear(_consumed, 0, _consumed.Length);
                _sessionStartedAt = 0; _nextStatus = 0;
            }
            if (_connection != connection) {
                RetireSession();
                _connection = connection;
                _nextStatus = 0;
            }

            _error = "";
            bool allowed = ready && canControl && robot != null && robot.Battery.AllowsInput
                && !string.IsNullOrEmpty(connection);
            bool fresh = false;
            if (allowed) {
                try {
                    var packet = ReadCommand();
                    if (packet != null && ValidContext(packet) && Fresh(packet.sent_at, now)
                        && packet.sent_at >= connectionStartedAt) {
                        fresh = Accept(packet, now);
                    }
                } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException
                    || error is ArgumentException || error is InvalidDataException) {
                    _error = error.Message;
                }
            } else {
                RetireSession();
            }

            // Keep a paused match's weapon settings and cycle progress intact,
            // as the native WARS pause does for Blue. With no fresh command the
            // drive is neutral and no weapon edge can be dispatched.
            robot?.SubmitDrive(fresh ? new Vector2(_accepted.turn, _accepted.forward) : Vector2.zero);
            if (now >= _nextStatus) {
                _nextStatus = now + .05;
                Publish(ready, allowed, fresh, phase, now);
            }
        }

        void RetireSession()
        {
            if (!string.IsNullOrEmpty(_session)) _retired.Add(_session);
            _session = ""; _seq = 0; _lastSentAt = 0; _accepted = null;
        }

        Command ReadCommand()
        {
            try {
                using (var input = new FileStream(_commandPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete)) {
                    if (input.Length <= 0 || input.Length > MaxCommandBytes)
                        throw new InvalidDataException("Red command is empty or oversized");
                    using (var text = new StreamReader(input)) {
                        var body = text.ReadToEnd();
                        if (body == _lastBody) return _packet;
                        _lastBody = null; _packet = null;
                        var parsed = new Command();
                        JsonUtility.FromJsonOverwrite(body, parsed);
                        _lastBody = body; _packet = parsed;
                        return parsed;
                    }
                }
            } catch (FileNotFoundException) {
                return null;
            }
        }

        static bool Fresh(double sent, double now) => double.IsFinite(sent) && sent > 0
            && now - sent >= -.25 && now - sent <= CommandTtl;

        bool ValidContext(Command packet) => packet.match_id == _match && packet.round_id == _round
            && packet.round_revision == _roundRevision && packet.selection_revision == _selectionRevision
            && packet.robot_id == _robot.Id && Guid.TryParseExact(packet.session_id, "D", out var id)
            && id.ToString("D") == packet.session_id
            && packet.seq > 0 && float.IsFinite(packet.forward) && Mathf.Abs(packet.forward) <= 1
            && float.IsFinite(packet.turn) && Mathf.Abs(packet.turn) <= 1
            && packet.weapon_seq != null && packet.weapon_seq.Length == 4;

        bool Accept(Command packet, double now)
        {
            if (packet.session_id != _session) {
                if (packet.seq != 1 || packet.forward != 0 || packet.turn != 0 || packet.sent_at <= _sessionStartedAt
                    || _retired.Contains(packet.session_id) || Array.Exists(packet.weapon_seq, value => value != 0))
                    return false;
                RetireSession();
                _session = packet.session_id; _sessionStartedAt = packet.sent_at;
                _seq = packet.seq; _lastSentAt = packet.sent_at; _accepted = packet;
                _nextStatus = 0;
                return true;
            }
            if (packet.seq == _seq) return object.ReferenceEquals(packet, _accepted);
            if (packet.seq < _seq || packet.sent_at < _lastSentAt) return false;
            for (int slot = 0; slot < _consumed.Length; slot++) {
                long step = packet.weapon_seq[slot] - _consumed[slot];
                if (packet.weapon_seq[slot] < 0 || step < 0 || step > 1 || (step == 1 && !Installed(slot)))
                    return false;
            }

            // If the old packet expired during an outage, adopt the newest
            // cumulative counters without firing edges that could be stale.
            bool continuous = Fresh(_lastSentAt, now);
            for (int slot = 0; slot < _consumed.Length; slot++) {
                if (packet.weapon_seq[slot] == _consumed[slot]) continue;
                _consumed[slot] = packet.weapon_seq[slot];
                if (!continuous || !_robot.Battery.CanTrigger || _robot.Busy(slot) || !_robot.Trigger(slot)) continue;
                _robot.Counts[slot]++;
                _robot.Started[slot] = Time.realtimeSinceStartupAsDouble;
            }
            _seq = packet.seq; _lastSentAt = packet.sent_at; _accepted = packet;
            return true;
        }

        bool Installed(int slot) => _robot.IsSpin(slot) || _robot.IsCycle(slot) || _robot.Physics.IsGripSlot(slot);

        void Publish(bool ready, bool allowed, bool fresh, string phase, double now)
        {
            var status = new Status {
                version = 1, side = "red", external_agent = true, robot_id = _robot?.Id ?? "",
                match_id = _match, round_id = _round, round_revision = _roundRevision, selection_revision = _selectionRevision,
                session_id = _session, seq = _seq, command_seq = _seq, updated_at = now, phase = phase,
                ready = ready, can_control = allowed, powered = _robot != null && _robot.Battery.Powered,
                command_fresh = fresh, error = _error, forward = fresh ? _accepted.forward : 0,
                turn = fresh ? _accepted.turn : 0, weapon_event_consumed = _consumed,
                weapon_active = new bool[4], weapon_busy = new bool[4], weapon_installed = new bool[4],
                weapon_settling = _robot != null ? _robot.Physics.SettlingSlots() : new bool[4],
                weapon_rpm = _robot != null ? _robot.Physics.ActualRpm() : new float[4],
                weapon_cycle_count_by_slot = _robot != null ? _robot.Counts : new long[4],
            };
            if (_robot != null) {
                for (int i = 0; i < 4; i++) {
                    status.weapon_active[i] = _robot.Active(i); status.weapon_busy[i] = _robot.Busy(i);
                    status.weapon_installed[i] = Installed(i);
                }
            }
            string temporary = _statusPath + ".native.tmp";
            File.WriteAllText(temporary, JsonUtility.ToJson(status));
            if (File.Exists(_statusPath)) File.Replace(temporary, _statusPath, null);
            else File.Move(temporary, _statusPath);
        }

        [Serializable] sealed class Command
        {
            public string robot_id, match_id, round_id, session_id;
            public long round_revision = -1, selection_revision = -1, seq = -1;
            public double sent_at = double.NaN;
            public float forward = float.NaN, turn = float.NaN;
            public long[] weapon_seq;
        }

        [Serializable] sealed class Status
        {
            public int version;
            public string side, robot_id, match_id, round_id, session_id, phase, error;
            public long round_revision, selection_revision, seq, command_seq;
            public double updated_at;
            public bool external_agent, ready, can_control, powered, command_fresh;
            public float forward, turn;
            public bool[] weapon_active, weapon_busy, weapon_installed, weapon_settling;
            public float[] weapon_rpm;
            public long[] weapon_event_consumed, weapon_cycle_count_by_slot;
        }
    }
}
