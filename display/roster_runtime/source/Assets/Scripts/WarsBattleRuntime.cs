using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using DGRobotWar.Arena;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // One Native match owns power, physics and checkpoints. Browser leases only
    // pause its clock; they never create a new battery session or a new round.
    public sealed class WarsBattleRuntime : MonoBehaviour
    {
        public const int ActiveLimitSeconds = 180;
        const int MicrosecondsPerSecond = 1_000_000;
        const long ActiveLimitMicroseconds = ActiveLimitSeconds * MicrosecondsPerSecond;
        public RosterRobot[] RedRobots = Array.Empty<RosterRobot>();
        public RosterPlayerBridge Bridge;
        public RosterRobot Blue { get; private set; }
        public RosterRobot Red { get; private set; }
        public bool Running => _phase == "running";
        public bool Paused => _phase == "paused";
        public bool Started => _state != null && _state.started;
        public bool Terminal => _state != null && _state.terminal;
        public bool ManualPaused => Started ? _state.manual_paused : _intent != null && _intent.manual_paused;
        public bool LocksConfiguration => _checkpointFault || (Started && !Terminal);
        public bool Engaged => _bound && (Started || _connectionLive);
        public string MatchId => _intent != null ? _intent.match_id : "";
        public string Algorithm => _intent != null ? _intent.algorithm : "hybrid";
        public bool RoundReady => _rounds != null && _rounds.HasConfirmedRound && _intent != null
            && _intent.round_revision == _rounds.CompletedRevision && _intent.round_id == _rounds.CompletedId;
        public string Phase => _phase;
        RosterPlayerBridge _bridge;
        RoundCoordinator _rounds;
        PhysicsDebugScene _blueView, _redView;
        TargetHealthRuntime _blueHp, _redHp;
        TargetHealthRuntime _legacyBlueHp, _legacyRedHp;
        readonly Dictionary<string, TargetHealthRuntime> _blueArmorHp = new Dictionary<string, TargetHealthRuntime>();
        readonly Dictionary<string, TargetHealthRuntime> _redArmorHp = new Dictionary<string, TargetHealthRuntime>();
        WarsIntent _intent;
        WarsCheckpoint _state;
        WarsConnection _connection;
        WarsAiSnapshot _ai = new WarsAiSnapshot();
        string _directory, _checkpoint, _phase = "ready", _error = "", _lastIntentBody;
        double _nextPublish, _nextSave;
        long _connectionRevision = -1, _connectionSeq = -1;
        string _connectionId = "";
        bool _initialized, _bound, _connectionLive, _roundParticipantsBound, _checkpointFault;
        bool _restorePose, _checkpointHasManualPause;
        bool _bluePitted, _redPitted, _finishedPhysicsFrozen;
        SimulationMode _beforeFinishedPhysics;
        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        public void Initialize(RosterPlayerBridge bridge, string directory, RoundCoordinator rounds)
        {
            Bridge = bridge; _bridge = bridge; _directory = directory; _rounds = rounds;
            _blueArmorHp.Clear(); _redArmorHp.Clear();
            string participantDirectory = Path.Combine(directory, "wars"); Directory.CreateDirectory(participantDirectory);
            _checkpoint = Path.Combine(participantDirectory, "match_checkpoint.json");
            var policy = BatteryPolicy.Load();
            string redDirectory = Path.Combine(participantDirectory, "red");
            string membershipGuard = Path.Combine(participantDirectory, "participant_guard.json");
            bool requireRedCheckpoints = File.Exists(membershipGuard) || File.Exists(_checkpoint)
                || (Directory.Exists(redDirectory) && Directory.GetFiles(redDirectory, "*_battery_state.json").Length > 0);
            if (!File.Exists(membershipGuard)) Write(membershipGuard, new WarsParticipantGuard { version = 1,
                robot_ids = RedRobots.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray() });
            else {
                try {
                    var guard = JsonUtility.FromJson<WarsParticipantGuard>(File.ReadAllText(membershipGuard));
                    if (guard == null || guard.version != 1 || guard.robot_ids == null
                        || (!guard.robot_ids.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(RedRobots.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal))
                        && !AssemblyRuntimeRegistry.GuardExpansion(guard.robot_ids, RedRobots.Select(r => r.Id).ToArray())))
                        throw new InvalidDataException("Invalid WARS participant initialization guard");
                } catch (Exception) { _checkpointFault = true; }
            }
            foreach (var robot in RedRobots) {
                robot.CachePose(); robot.InitializeTuning();
                robot.Physics.Robot = robot; robot.Physics.Battle = this; robot.Physics.BattleSide = "red";
                robot.Battery = new RobotBattery(robot, directory, policy, redDirectory, AssemblyRuntimeRegistry.ValidRobotId(robot.Id) ? AssemblyRuntimeRegistry.RequiresExisting(robot.Id) : requireRedCheckpoints);
                robot.Battery.Rounds = rounds; robot.Physics.Battery = robot.Battery;
                if (robot.Control != null) { robot.Control.PollKeyboard = false; robot.Control.AllowUnfocusedExternalInput = true; }
                if (robot.ChaosInput != null) { robot.ChaosInput.PollKeyboard = false; robot.ChaosInput.AllowUnfocusedExternalInput = true; }
                robot.Root.SetActive(false);
            }
            Write(membershipGuard, new WarsParticipantGuard { version = 1, robot_ids = RedRobots.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray() });
            _blueView = new GameObject("WARS blue contact observer").AddComponent<PhysicsDebugScene>();
            _redView = new GameObject("WARS red contact observer").AddComponent<PhysicsDebugScene>();
            _blueView.transform.SetParent(transform); _redView.transform.SetParent(transform);
            SeedLegacyHealth(directory, participantDirectory);
            _blueHp = _legacyBlueHp = new TargetHealthRuntime(_redView, rounds, participantDirectory, "blue");
            _redHp = _legacyRedHp = new TargetHealthRuntime(_blueView, rounds, participantDirectory, "red");
            _blueView.Health = _redHp; _redView.Health = _blueHp;
            _blueView.RoundScope = _redView.RoundScope = rounds;
            foreach (var robot in bridge.Robots) EnsureArmorHealth("blue", robot);
            foreach (var robot in RedRobots) EnsureArmorHealth("red", robot);
            if (File.Exists(_checkpoint)) {
                try {
                    string saved = File.ReadAllText(_checkpoint);
                    _state = JsonUtility.FromJson<WarsCheckpoint>(saved);
                    if (!ValidCheckpoint(_state)) throw new InvalidDataException("Invalid WARS checkpoint");
                    _checkpointHasManualPause = saved.Contains("\"manual_paused\"");
                    _restorePose = _state.started;
                } catch (Exception) { _checkpointFault = true; _state = new WarsCheckpoint { started = true, terminal = false, end_reason = "checkpoint_error" }; _error = "WARS checkpoint is invalid; restore it before continuing"; _phase = "error"; }
            }
            rounds.CanAdvanceRound = () => !LocksConfiguration;
            foreach (var pit in bridge.Arena.GetComponentsInChildren<BattleBoxPit>(true)) pit.Entered.AddListener(OnPitEntered);
            _initialized = true;
            StartCoroutine(CompleteFixedSteps());
        }
        public bool CustomMembershipReady(string id) {
            var robot = RedRobots.FirstOrDefault(r => r.Id == id);
            if (_checkpointFault || robot == null || robot.Battery == null || !_rounds.HasConfirmedRound) return false;
            try {
                var guard = JsonUtility.FromJson<WarsParticipantGuard>(File.ReadAllText(Path.Combine(_directory, "wars", "participant_guard.json")));
                EnsureArmorHealth("blue", robot); EnsureArmorHealth("red", robot);
                bool healthReady = !RuntimeRoster.Load().Find(id).HasArmorHealth
                    || _blueArmorHp[id].DurableRound(_rounds.CompletedRevision, _rounds.CompletedId, true)
                        && _redArmorHp[id].DurableRound(_rounds.CompletedRevision, _rounds.CompletedId, true);
                return guard != null && guard.robot_ids != null && guard.robot_ids.Contains(id)
                    && robot.Battery.DurableRound(_rounds.CompletedRevision, _rounds.CompletedId, true) && healthReady;
            } catch { return false; }
        }
        public void AppendCustomRed(RosterRobot robot, bool requireExisting)
        {
            if (LocksConfiguration || RedRobots.Any(r => r.Id == robot.Id)) throw new InvalidDataException("Cannot append red actor during a started match");
            string guardPath = Path.Combine(_directory, "wars", "participant_guard.json");
            var guard = JsonUtility.FromJson<WarsParticipantGuard>(File.ReadAllText(guardPath));
            string[] next = RedRobots.Select(r => r.Id).Concat(new[] { robot.Id }).ToArray();
            if (!AssemblyRuntimeRegistry.GuardExpansion(guard.robot_ids, next)) throw new InvalidDataException("Red custom membership is not an authorized append");
            robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot; robot.Physics.Battle = this; robot.Physics.BattleSide = "red";
            robot.Battery = new RobotBattery(robot, _directory, BatteryPolicy.Load(), Path.Combine(_directory, "wars", "red"), requireExisting);
            robot.Battery.Rounds = _rounds; robot.Physics.Battery = robot.Battery;
            if (!robot.Battery.JoinParticipantRound(_rounds.CompletedRevision, _rounds.CompletedId)) throw new InvalidDataException("Red custom checkpoint is not durable");
            robot.Control.PollKeyboard = false; robot.Control.AllowUnfocusedExternalInput = true; robot.Root.SetActive(false);
            Write(guardPath, new WarsParticipantGuard { version = 1, robot_ids = next.OrderBy(id => id, StringComparer.Ordinal).ToArray() });
            RedRobots = RedRobots.Concat(new[] { robot }).ToArray();
            EnsureArmorHealth("blue", robot); EnsureArmorHealth("red", robot);
        }
        void EnsureArmorHealth(string side, RosterRobot robot)
        {
            var entry = RuntimeRoster.Load().Find(robot.Id);
            if (!entry.HasArmorHealth) return;
            var health = side == "blue" ? _blueArmorHp : _redArmorHp;
            if (!health.TryGetValue(robot.Id, out var value)) {
                value = new TargetHealthRuntime(side == "blue" ? _redView : _blueView, _rounds, Path.Combine(_directory, "wars"), side,
                    robot.Id, entry.max_hp, AssemblyRuntimeRegistry.RequiresExisting(robot.Id));
                health.Add(robot.Id, value);
            }
            value.PollRound();
        }
        TargetHealthRuntime HealthFor(string side, RosterRobot robot)
        {
            EnsureArmorHealth(side, robot);
            var health = side == "blue" ? _blueArmorHp : _redArmorHp;
            return health.TryGetValue(robot.Id, out var value) ? value : side == "blue" ? _legacyBlueHp : _legacyRedHp;
        }
        IEnumerable<TargetHealthRuntime> AllHealth() => new[] { _legacyBlueHp, _legacyRedHp }.Concat(_blueArmorHp.Values).Concat(_redArmorHp.Values);
        static bool ValidCheckpoint(WarsCheckpoint s) => s != null && s.version == 1 && Guid.TryParse(s.match_id, out var _)
            && RoundCoordinator.ValidIdentity(s.round_revision, s.round_id) && !string.IsNullOrEmpty(s.blue_robot_id)
            && !string.IsNullOrEmpty(s.red_robot_id) && ValidAlgorithm(s.algorithm) && s.revision >= 0
            && (!s.terminal || s.started) && s.blue_bodies != null && s.red_bodies != null
            && s.active_microseconds >= 0 && s.active_microseconds <= ActiveLimitMicroseconds
            && (s.end_reason != "time_limit" || s.terminal && string.IsNullOrEmpty(s.winner_side) && s.active_microseconds == ActiveLimitMicroseconds);
        static bool ValidAlgorithm(string value) => value == "hybrid" || value == "goap" || value == "hfsm";
        static void SeedLegacyHealth(string directory, string target)
        {
            string destination = Path.Combine(target, "wars_red_health.json"), guardDestination = Path.Combine(target, "wars_red_health_guard.json");
            // Import once, including the guard. An interrupted import fails closed.
            if (File.Exists(destination) || File.Exists(guardDestination)) return;
            string source = Path.Combine(directory, "roster_target_health.json"), guard = Path.Combine(directory, "roster_target_health_guard.json");
            if (File.Exists(source) || File.Exists(guard)) {
                if (File.Exists(guard)) File.Copy(guard, guardDestination, false);
                if (File.Exists(source)) File.Copy(source, destination, false);
            }
        }
        public void Tick(double now)
        {
            if (!_initialized) return;
            try {
                BindRoundParticipants(); ReadIntent(now); ReadConnection(now);
                if (_checkpointFault) throw new InvalidDataException("WARS checkpoint is invalid; restore it before continuing");
                _error = "";
                foreach (var health in AllHealth()) health.PollRound();
                if (_intent != null && RoundReady) {
                    bool shouldBind = _intent.started || _connectionLive;
                    if (shouldBind) BindActors(); else if (_bound && !Started) UnbindActors();
                    if (_intent.started && !Started) StartMatch();
                    if (Started && !Terminal && _bound) {
                        bool valid = _connectionLive && !ManualPaused && _rounds.HasConfirmedRound && _bridge.ActiveRobot == Blue;
                        if (valid) {
                            Blue.Battery.ObserveControl(PowerSession("blue"), true, true);
                            Red.Battery.ObserveControl(PowerSession("red"), true, true);
                            CheckOutcome();
                            if (!Terminal) {
                                SetPhase("running");
                                Time.fixedDeltaTime = LimitPhysicsStep(Time.fixedDeltaTime);
                            }
                        } else {
                            Pause();
                        }
                    }
                    if (Terminal) { SetPhase(string.IsNullOrEmpty(_error) ? "finished" : "error"); SuspendBoth(); }
                } else if (Started && !Terminal) { Pause(); }
                if (Started && _bound && now >= _nextSave) { SaveCheckpoint(); _nextSave = now + .5; }
            } catch (Exception error) {
                PauseForError(error);
            }
            if (now >= _nextPublish) { Publish(now); _nextPublish = now + .05; }
        }
        IEnumerator CompleteFixedSteps()
        {
            var afterPhysics = new WaitForFixedUpdate();
            while (true) {
                yield return afterPhysics;
                if (_bridge.Wars != this || !Running || !Started || Terminal || !_bound) continue;
                try {
                    long elapsed = (long)Math.Round(Time.fixedDeltaTime * (double)MicrosecondsPerSecond);
                    _state.active_microseconds = Math.Min(ActiveLimitMicroseconds, _state.active_microseconds + elapsed);
                    // Collision callbacks have delivered this step for both actors.
                    _redHp.CompletePhysicsStep(Blue.Physics);
                    _blueHp.CompletePhysicsStep(Red.Physics);
                    CheckOutcome();
                    if (Running) Time.fixedDeltaTime = LimitPhysicsStep(Time.fixedDeltaTime);
                } catch (Exception error) {
                    PauseForError(error);
                }
            }
        }
        internal float LimitPhysicsStep(float configured)
        {
            if (!Running || _state == null) return configured;
            double remaining = (ActiveLimitMicroseconds - _state.active_microseconds) / (double)MicrosecondsPerSecond;
            return remaining > 0 ? Math.Min(configured, (float)remaining) : configured;
        }
        void Pause()
        {
            bool wasRunning = Running;
            SetPhase("paused"); SuspendBoth();
            if (wasRunning && _bound) SaveCheckpoint();
        }
        void PauseForError(Exception error)
        {
            _error = error.Message;
            SetPhase("error"); SuspendBoth();
        }
        void BindRoundParticipants()
        {
            if (_roundParticipantsBound || !_rounds.HasConfirmedRound) return;
            foreach (var robot in RedRobots) {
                if (!robot.Battery.JoinParticipantRound(_rounds.CompletedRevision, _rounds.CompletedId))
                    throw new InvalidDataException("Red participant checkpoint is unconfirmed: " + robot.Id);
            }
            _roundParticipantsBound = true;
        }
        void ReadIntent(double now)
        {
            string path = Path.Combine(_directory, "roster_wars.json");
            if (!File.Exists(path)) return;
            string body = File.ReadAllText(path); if (body == _lastIntentBody) return;
            if (body.Length > 16384) throw new InvalidDataException("WARS intent is too large");
            var next = JsonUtility.FromJson<WarsIntent>(body);
            if (next == null || next.version != 1 || next.revision < 0 || !Guid.TryParse(next.match_id, out var _)
                || !ValidAlgorithm(next.algorithm) || !RoundCoordinator.ValidIdentity(next.round_revision, next.round_id)
                || !_bridge.Robots.Any(r => r.Id == next.blue_robot_id) || !RedRobots.Any(r => r.Id == next.red_robot_id)
                || next.selection_revision < 0 || !double.IsFinite(next.updated_at) || next.updated_at <= 0 || next.updated_at > now + .25
                || (next.started && !Guid.TryParse(next.start_id, out var _)) || next.manual_paused && !next.started)
                throw new InvalidDataException("Invalid WARS intent");
            if (_intent != null && next.round_revision == _intent.round_revision && next.round_id == _intent.round_id
                && (next.revision < _intent.revision || (next.revision == _intent.revision && body != _lastIntentBody)))
                throw new InvalidDataException("WARS revision was replayed or changed");
            if (_state != null && _state.started && _state.round_revision == next.round_revision && _state.round_id == next.round_id) {
                if (_state.match_id != next.match_id || _state.blue_robot_id != next.blue_robot_id || _state.red_robot_id != next.red_robot_id
                    || _state.algorithm != next.algorithm || !next.started || _state.start_id != next.start_id)
                    throw new InvalidDataException("A started WARS match cannot be replaced or stopped in its round");
                if (next.revision < _state.revision || next.revision == _state.revision && next.manual_paused != _state.manual_paused)
                    throw new InvalidDataException("WARS pause intent is older than or conflicts with its durable checkpoint");
                if (_state.terminal && next.manual_paused != _state.manual_paused)
                    throw new InvalidDataException("A finished WARS match cannot be paused or resumed");
                if (next.revision != _state.revision || next.manual_paused != _state.manual_paused) {
                    long previousRevision = _state.revision; bool previousPause = _state.manual_paused, previousShape = _checkpointHasManualPause;
                    _state.revision = next.revision; _state.manual_paused = next.manual_paused; _checkpointHasManualPause = true;
                    try { SaveCheckpoint(); }
                    catch { _state.revision = previousRevision; _state.manual_paused = previousPause; _checkpointHasManualPause = previousShape; throw; }
                }
            }
            if (_intent != null && _intent.match_id != next.match_id) {
                _connectionRevision = _connectionSeq = -1; _connectionId = ""; _connection = null; _connectionLive = false;
            }
            if (_intent != null && (_intent.match_id != next.match_id || _intent.red_robot_id != next.red_robot_id || _intent.algorithm != next.algorithm) && _bound)
                UnbindActors();
            _intent = next; _lastIntentBody = body;
            if (_state != null && _state.started && _state.match_id == next.match_id) SetPhase(_state.terminal ? "finished" : "paused");
            if (!_checkpointFault) _error = "";
        }
        void ReadConnection(double now)
        {
            _connectionLive = ConnectionFresh(_connection, now);
            if (_intent == null) { _connectionLive = false; return; }
            string path = Path.Combine(_directory, "roster_wars_connection.json");
            if (!File.Exists(path)) return;
            var c = JsonUtility.FromJson<WarsConnection>(File.ReadAllText(path));
            if (c == null || c.match_id != MatchId || !Guid.TryParse(c.session_id, out var _) || c.revision < 1 || c.seq < 1
                || !double.IsFinite(c.updated_at) || !double.IsFinite(c.sent_at) || !double.IsFinite(c.valid_until)
                || c.updated_at > now + .25 || c.sent_at > now + .25 || c.valid_until > c.updated_at + 2.05) return;
            if (c.revision < _connectionRevision || (c.revision == _connectionRevision && c.session_id != _connectionId)
                || (c.revision == _connectionRevision && c.seq <= _connectionSeq)) return;
            if (c.revision > _connectionRevision || c.session_id != _connectionId) {
                Blue?.SubmitDrive(Vector2.zero); _bridge.ClearBattleInput();
            }
            _connectionRevision = c.revision; _connectionSeq = c.seq; _connectionId = c.session_id; _connection = c;
            _connectionLive = ConnectionFresh(c, now);
        }
        bool ConnectionFresh(WarsConnection c, double now) => c != null && c.match_id == MatchId && c.connected
            && now - c.updated_at <= 2 && now - c.sent_at <= 2 && now <= c.valid_until;
        void BindActors()
        {
            if (_bridge.ActiveRobot == null || _bridge.ActiveRobot.Id != _intent.blue_robot_id || _bridge.SelectionRevision != _intent.selection_revision)
                throw new InvalidDataException("WARS blue selection is not confirmed");
            if (_bound && Blue == _bridge.ActiveRobot && Red.Id == _intent.red_robot_id) return;
            if (_bound) UnbindActors();
            Blue = _bridge.ActiveRobot; Red = RedRobots.First(r => r.Id == _intent.red_robot_id);
            _blueHp = HealthFor("blue", Blue); _redHp = HealthFor("red", Red);
            _blueView.Health = _redHp; _redView.Health = _blueHp;
            _bridge.PhysicsScene.Close(); Blue.SubmitDrive(Vector2.zero); Blue.Battery.SuspendPower(Started ? PowerSession("blue") : "");
            Red.Root.SetActive(false); Red.RestorePose(); ReadRedTuning(Red);
            Red.Physics.enabled = true; Red.Root.SetActive(true); Red.Battery.Selected();
            Blue.Physics.Battle = this; Blue.Physics.BattleSide = "blue";
            _blueView.BindBattle(Blue.Physics, Red, _bridge.Arena); _redView.BindBattle(Red.Physics, Blue, _bridge.Arena);
            _bound = true;
            if (_restorePose && _state != null && _state.match_id == MatchId) {
                RestoreBodies(Blue, _state.blue_bodies); RestoreBodies(Red, _state.red_bodies); _restorePose = false;
                Physics.SyncTransforms();
            }
        }
        void ReadRedTuning(RosterRobot robot)
        {
            try {
                string path = Path.Combine(_directory, robot.Id + "_tuning.json");
                if (!File.Exists(path)) {
                    if (robot.LastTuningBody != null) robot.ApplyTuning(robot.DefaultTuning.Copy(), 0, "default");
                    robot.LastTuningBody = null; robot.TuningError = null; return;
                }
                string body = File.ReadAllText(path);
                var tuning = JsonUtility.FromJson<WarsTuningFile>(body);
                if (tuning == null || tuning.robot_id != robot.Id || tuning.revision < 0 || string.IsNullOrEmpty(tuning.tuning_id))
                    throw new InvalidDataException("Invalid opponent tuning");
                robot.NormalizeLegacyTuning(tuning.values, body);
                robot.ValidateTuning(tuning.values); robot.ApplyTuning(tuning.values.Copy(), tuning.revision, tuning.tuning_id);
                robot.LastTuningBody = body; robot.TuningError = null;
            } catch (Exception error) {
                robot.TuningError = error is InvalidDataException ? error.Message : "Invalid opponent tuning file";
                throw;
            }
        }
        void UnbindActors()
        {
            if (!_bound) return;
            _blueHp.EndScene(); _redHp.EndScene(); Blue.StopForSessionChange(); Red.StopForSessionChange();
            Red.Battery.SuspendPower(Started ? PowerSession("red") : ""); Red.Root.SetActive(false);
            Blue.Physics.Battle = null; _bridge.PhysicsScene.Select(Blue.Physics);
            _bound = false; Time.timeScale = 1;
        }
        void StartMatch()
        {
            if (!_bound || !RoundReady || Started) throw new InvalidDataException("WARS first-start participants are not ready");
            _bridge.ConfirmBattleConfiguration(Blue);
            ReadRedTuning(Red); Red.Battery.PollProfile(true);
            if (!string.IsNullOrEmpty(Red.Battery.Snapshot().error))
                throw new InvalidDataException("WARS red battery: " + Red.Battery.Snapshot().error);
            bool LockedArmorHealth(RosterRobot robot, TargetHealthRuntime health) => RuntimeRoster.Load().Find(robot.Id).HasArmorHealth
                && (!string.IsNullOrEmpty(health.Snapshot().error) || health.Snapshot().hp <= 0);
            if (LockedArmorHealth(Blue, _blueHp) || LockedArmorHealth(Red, _redHp))
                throw new InvalidDataException("WARS participant health is locked or depleted; start a new round");
            if (_state != null && _state.started && (_state.round_revision != _intent.round_revision || _state.round_id != _intent.round_id))
                throw new InvalidDataException("WARS checkpoint requires explicit round reset");
            if (!Blue.Battery.PrepareFirstMatchStart("wars:" + MatchId + ":blue")
                || !Red.Battery.PrepareFirstMatchStart("wars:" + MatchId + ":red"))
                throw new InvalidDataException("WARS first start requires healthy, unpowered batteries and unused power sessions");
            _state = new WarsCheckpoint { version = 1, match_id = MatchId, revision = _intent.revision,
                round_revision = _intent.round_revision, round_id = _intent.round_id, selection_revision = _intent.selection_revision,
                blue_robot_id = Blue.Id, red_robot_id = Red.Id, algorithm = Algorithm, start_id = _intent.start_id,
                started = true, manual_paused = _intent.manual_paused, terminal = false, winner_side = "", end_reason = "", blue_bodies = CaptureBodies(Blue), red_bodies = CaptureBodies(Red) };
            _checkpointHasManualPause = true;
            SetPhase("starting"); SaveCheckpoint(); // durable power latch precedes either startup debit
            _bridge.ClearBattleInput(); Blue.StopForSessionChange(); Red.StopForSessionChange();
        }
        string PowerSession(string side) => "wars:" + (_state != null ? _state.match_id : MatchId) + ":" + side;
        void SetPhase(string phase)
        {
            Time.timeScale = phase == "paused" || phase == "starting" || phase == "finished" || (phase == "error" && Started) ? 0 : 1;
            if (_phase == phase) return;
            if (phase != "running") { _blueHp?.EndScene(); _redHp?.EndScene(); }
            _phase = phase;
            if (phase == "finished" && !_finishedPhysicsFrozen) {
                // A render frame may still have queued fixed steps at the buzzer.
                _beforeFinishedPhysics = Physics.simulationMode;
                Physics.simulationMode = SimulationMode.Script;
                _finishedPhysicsFrozen = true;
            } else if (phase == "ready") RestoreFinishedPhysics();
            if (phase == "paused") { _bridge.ClearBattleInput(); Blue?.SubmitDrive(Vector2.zero); Red?.SubmitDrive(Vector2.zero); }
        }
        void RestoreFinishedPhysics()
        {
            if (!_finishedPhysicsFrozen) return;
            Physics.simulationMode = _beforeFinishedPhysics;
            _finishedPhysicsFrozen = false;
        }
        void OnDestroy() => RestoreFinishedPhysics();
        void SuspendBoth()
        {
            if (Blue != null) { Blue.SubmitDrive(Vector2.zero); Blue.Battery.SuspendPower(Started ? PowerSession("blue") : ""); }
            if (Red != null) { Red.SubmitDrive(Vector2.zero); Red.Battery.SuspendPower(Started ? PowerSession("red") : ""); }
        }
        void CheckOutcome()
        {
            bool timeExpired = _state.active_microseconds == ActiveLimitMicroseconds;
            string blueReason = Failure("blue"), redReason = Failure("red");
            if (!timeExpired && blueReason.Length == 0 && redReason.Length == 0) return;
            // Both observers can still have damage from the deciding interval.
            _blueHp.EndScene(); _redHp.EndScene();
            blueReason = Failure("blue"); redReason = Failure("red");
            if (blueReason.Length > 0 && redReason.Length > 0) Finish("draw", "both_disabled");
            else if (blueReason.Length > 0) Finish("red", "blue_" + blueReason);
            else if (redReason.Length > 0) Finish("blue", "red_" + redReason);
            else if (timeExpired) Finish("", "time_limit");
        }
        string Failure(string side)
        {
            var robot = side == "blue" ? Blue : Red; var hp = side == "blue" ? _blueHp : _redHp;
            if (!string.IsNullOrEmpty(hp.Error) || !string.IsNullOrEmpty(robot.Battery.Error))
                throw new InvalidDataException("WARS " + side + " participant checkpoint requires recovery");
            if (!robot.Physics.FiniteState()) throw new InvalidDataException("WARS " + side + " physics state requires recovery");
            if (hp.Destroyed) return "ko";
            if (!robot.Battery.HasEnergy) return "battery_depleted";
            if ((side == "blue" ? _bluePitted : _redPitted) || robot.Physics.Body.position.y < -1.25f) return "pit";
            return "";
        }
        void OnPitEntered(Rigidbody body)
        {
            if (!Running || !Started || Terminal || body == null) return;
            // A weapon hanging over a pit is not an elimination. The chassis
            // must cross the authored trigger (or fall below the floor).
            if (Blue != null && body == Blue.Physics.Body) _bluePitted = true;
            else if (Red != null && body == Red.Physics.Body) _redPitted = true;
        }
        void Finish(string winner, string reason)
        {
            if (_state == null || _state.terminal) return;
            Blue.StopForSessionChange(); Red.StopForSessionChange(); SuspendBoth(); _bridge.ClearBattleInput();
            _state.terminal = true; _state.winner_side = winner; _state.end_reason = reason;
            try { SaveCheckpoint(); }
            catch { _state.terminal = false; _state.winner_side = ""; _state.end_reason = ""; throw; }
            SetPhase("finished");
        }
        public bool CanControl(string side) => Running && Started && !ManualPaused && !Terminal && _bound && _connectionLive && IsAlive(side)
            && (side == "blue" ? Blue : Red).Battery.Powered;
        public bool IsAlive(string side)
        {
            if (side != "blue" && side != "red") return false;
            var robot = side == "blue" ? Blue : Red; var hp = side == "blue" ? _blueHp : _redHp;
            return robot != null && hp != null && !hp.Destroyed && robot.Battery.HasEnergy && robot.Physics.Body.position.y > -1.25f;
        }
        public bool HasGrip(string side) => _bound && (side == "blue" ? _blueView : _redView).Snapshot(false).is_gripped;
        public bool IsSafe(string side, Vector3 point)
        {
            if (_bridge == null || _bridge.Arena == null || !float.IsFinite(point.x) || !float.IsFinite(point.y) || !float.IsFinite(point.z)) return false;
            var corners = _bridge.Arena.FloorCorners;
            float margin = .45f;
            if (point.x < corners.Min(p => p.x) + margin || point.x > corners.Max(p => p.x) - margin
                || point.z < corners.Min(p => p.z) + margin || point.z > corners.Max(p => p.z) - margin) return false;
            foreach (var pit in _bridge.Arena.GetComponentsInChildren<BattleBoxPit>(true)) {
                var bounds = pit.GetComponent<Collider>().bounds; bounds.Expand(new Vector3(margin * 2, 0, margin * 2));
                if (point.x >= bounds.min.x && point.x <= bounds.max.x && point.z >= bounds.min.z && point.z <= bounds.max.z) return false;
            }
            return true;
        }
        public bool ValidHumanControl(string battle, string connection) => Engaged && CanControl("blue") && battle == MatchId
            && connection == _connectionId && _connection != null && _connection.connected;
        public void SetAiStatus(string algorithm, bool running, string intent, string state, string error)
        { _ai = new WarsAiSnapshot { algorithm = algorithm, running = running, intent = intent ?? "", state = state ?? "", error = error ?? "" }; }
        public bool PrepareExplicitRound(RoundIntent request)
        {
            if (LocksConfiguration) return false;
            if (_bound) UnbindActors();
            foreach (var robot in RedRobots) {
                if (!robot.Battery.ApplyExplicitRound(request.revision, request.round_id)) return false;
                if (!robot.ResetForRound().complete) return false;
            }
            foreach (var health in AllHealth()) if (!health.PrepareExplicitRound(request.revision, request.round_id)) return false;
            _state = null; _intent = null; _lastIntentBody = null; _connection = null; _connectionLive = false; _checkpointHasManualPause = false;
            _connectionRevision = _connectionSeq = -1; _connectionId = ""; _roundParticipantsBound = true;
            _bluePitted = _redPitted = false;
            SetPhase("ready"); _error = "";
            if (File.Exists(_checkpoint)) File.Delete(_checkpoint);
            return DurableRound(request.revision, request.round_id);
        }
        public bool DurableRound(long revision, string id) => AllHealth().All(hp => hp.DurableRound(revision, id))
            && RedRobots.All(r => r.Battery.DurableRound(revision, id));
        public WarsSnapshot Snapshot()
        {
            var i = _intent; return new WarsSnapshot { version = 1, updated_at = Now(), pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                match_id = MatchId, revision = i != null ? i.revision : 0, selection_revision = i != null ? i.selection_revision : _bridge.SelectionRevision,
                round_revision = i != null ? i.round_revision : _rounds.CompletedRevision, round_id = i != null ? i.round_id : _rounds.CompletedId,
                blue_robot_id = i != null ? i.blue_robot_id : _bridge.ActiveRobot?.Id ?? "", red_robot_id = i != null ? i.red_robot_id : "",
                algorithm = Algorithm, phase = _phase, started = Started, paused = Paused, manual_paused = ManualPaused, terminal = Terminal, winner_side = _state?.winner_side ?? "",
                end_reason = _state?.end_reason ?? "", error = _error, manual_stop_allowed = false,
                weapon_damage_scale = WeaponDamageScale.Configured,
                active_seconds = (_state?.active_microseconds ?? 0) / (double)MicrosecondsPerSecond,
                active_limit_seconds = ActiveLimitSeconds, judging_required = Terminal && _state.end_reason == "time_limit",
                participants = new WarsParticipants { blue = Participant("blue", Blue, _blueHp), red = Participant("red", Red, _redHp) } };
        }
        WarsParticipantSnapshot Participant(string side, RosterRobot robot, TargetHealthRuntime health)
        {
            if (robot == null) return null;
            return new WarsParticipantSnapshot { side = side, robot_id = robot.Id, control = side == "blue" ? "human" : "actions_ai",
                hp = health.Snapshot(), battery = robot.Battery.Snapshot(), powered = robot.Battery.Powered,
                tuning_revision = robot.TuningRevision, tuning_id = robot.TuningId, tuning_error = robot.TuningError ?? "",
                applied_tuning = robot.AppliedTuning != null ? robot.AppliedTuning.Copy() : null,
                power_latched = Started && !Terminal, alive = IsAlive(side), position = robot.Physics.Body.position,
                heading_deg = robot.Physics.Heading, ai = side == "red" ? new WarsAiSnapshot {
                    algorithm = Algorithm, running = Running && _ai.running, intent = _ai.intent, state = _ai.state, error = _ai.error } : null };
        }
        void Publish(double now)
        {
            try { Write(Path.Combine(_directory, "roster_wars_runtime.json"), Snapshot()); }
            catch (Exception error) { _error = "WARS telemetry persistence failed: " + error.Message; }
        }
        public void Flush()
        {
            foreach (var health in AllHealth()) health?.EndScene();
            if (Started && _bound) SaveCheckpoint();
            if (RedRobots != null) foreach (var r in RedRobots) r.Battery?.Save(true);
        }
        void SaveCheckpoint()
        {
            if (_state == null) return;
            if (_bound) { _state.blue_bodies = CaptureBodies(Blue); _state.red_bodies = CaptureBodies(Red); }
            _state.updated_at = Now();
            string json = JsonUtility.ToJson(_state);
            if (!_checkpointHasManualPause) json = json.Replace(",\"manual_paused\":false", "");
            WriteText(_checkpoint, json);
            Blue?.Battery.Save(true); Red?.Battery.Save(true);
        }
        static WarsBodyPose[] CaptureBodies(RosterRobot robot) => robot.Root.GetComponentsInChildren<Rigidbody>(true)
            .Select(b => new WarsBodyPose { name = PathOf(robot.Root.transform, b.transform), position = b.position, rotation = b.rotation,
                velocity = b.linearVelocity, angular_velocity = b.angularVelocity }).ToArray();
        static string PathOf(Transform root, Transform node) => node == root ? "" : node.parent == root ? node.name : PathOf(root, node.parent) + "/" + node.name;
        static void RestoreBodies(RosterRobot robot, WarsBodyPose[] saved)
        {
            var bodies = robot.Root.GetComponentsInChildren<Rigidbody>(true);
            if (saved == null || saved.Length != bodies.Length) throw new InvalidDataException("WARS pose checkpoint does not match actor");
            foreach (var b in bodies) {
                var pose = saved.FirstOrDefault(p => p.name == PathOf(robot.Root.transform, b.transform));
                if (pose == null || !Finite(pose.position) || !Finite(pose.velocity) || !Finite(pose.angular_velocity)
                    || !float.IsFinite(pose.rotation.x) || !float.IsFinite(pose.rotation.y) || !float.IsFinite(pose.rotation.z) || !float.IsFinite(pose.rotation.w)
                    || Quaternion.Dot(pose.rotation, pose.rotation) < .99f || Quaternion.Dot(pose.rotation, pose.rotation) > 1.01f)
                    throw new InvalidDataException("Invalid WARS body pose");
                b.position = pose.position; b.rotation = pose.rotation; b.linearVelocity = pose.velocity; b.angularVelocity = pose.angular_velocity; b.PublishTransform();
            }
        }
        static bool Finite(Vector3 p) => float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z);
        static void Write<T>(string path, T value)
            => WriteText(path, JsonUtility.ToJson(value));
        static void WriteText(string path, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json); string temporary = path + ".native.tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
    }
    [Serializable] public sealed class WarsParticipantGuard { public int version; public string[] robot_ids; }
    [Serializable] public sealed class WarsIntent {
        public int version; public long revision, selection_revision, round_revision; public string match_id, blue_robot_id, red_robot_id, algorithm, round_id, start_id;
        public bool started, manual_paused; public double updated_at;
    }
    [Serializable] public sealed class WarsConnection {
        public string match_id, session_id; public long revision, seq; public bool connected; public double updated_at, sent_at, valid_until;
    }
    [Serializable] public sealed class WarsCheckpoint {
        public int version = 1; public string match_id, blue_robot_id, red_robot_id, algorithm, round_id, start_id, winner_side, end_reason;
        public long revision, selection_revision, round_revision, active_microseconds; public bool started, terminal, manual_paused; public double updated_at;
        public WarsBodyPose[] blue_bodies, red_bodies;
    }
    [Serializable] public sealed class WarsBodyPose { public string name; public Vector3 position, velocity, angular_velocity; public Quaternion rotation; }
    [Serializable] public sealed class WarsSnapshot {
        public double weapon_damage_scale;
        public int version, pid, active_limit_seconds; public double updated_at, active_seconds; public string match_id, round_id, blue_robot_id, red_robot_id, algorithm, phase, winner_side, end_reason, error;
        public long revision, selection_revision, round_revision; public bool started, paused, terminal, manual_paused, manual_stop_allowed, judging_required; public WarsParticipants participants;
    }
    [Serializable] public sealed class WarsParticipants { public WarsParticipantSnapshot blue, red; }
    [Serializable] public sealed class WarsParticipantSnapshot {
        public string side, robot_id, control, tuning_id, tuning_error; public long tuning_revision; public TuningValues applied_tuning; public TargetHealthSnapshot hp; public BatterySnapshot battery; public bool powered, power_latched, alive;
        public Vector3 position; public float heading_deg; public WarsAiSnapshot ai;
    }
    [Serializable] public sealed class WarsAiSnapshot { public string algorithm = "hybrid", intent = "", state = "", error = ""; public bool running; }
    [Serializable] sealed class WarsTuningFile { public string robot_id, tuning_id; public long revision; public TuningValues values; }
}
