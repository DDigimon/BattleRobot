using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DGRobotWar.Actions;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

[InitializeOnLoad]
public static class WarsPauseValidation
{
    const string Pending = "DG.WarsPauseValidation.Pending";
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    [Serializable] sealed class Selection { public string robot_id; public long revision; public double updated_at; }
    [Serializable] sealed class Report {
        public bool passed; public int checks; public string error, unity_version, data_directory;
        public float travel_before_pause_m, travel_after_resume_m, spinner_rpm_before_pause;
        public double blue_wh_paused, red_wh_paused, blue_wh_after_restart, red_wh_after_restart;
        public long paused_revision, resumed_revision;
        public string scope = "Actual authored blue/red Rigidbody and spinner motion in PlayMode; real Native start/pause/reconnect/resume and checkpoint writes. Active clock, body momentum, weapon phase, HP, Wh and AI freeze. Cold reload, timed cutoff and terminal control fence. Disposable data only.";
    }
    static Report _report;
    static string _repository, _data;
    static RosterPlayerBridge _bridge;
    static WarsBattleRuntime _wars;
    static WarsActionsDriver _driver;
    static WarsIntent _intent;
    static WarsConnection _connection;
    static int _stage;
    static bool _running;
    static double _stageAt, _deadline, _blueHp, _redHp, _simulationAt;
    static double _resumeBlueWh, _resumeRedWh;
    static double _pausedActive, _finishBlueWh;
    static Vector3 _start, _pausedPosition, _pausedVelocity, _pausedOmega;
    static Quaternion _pausedRotation;
    static float _weaponTime;
    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    static void Check(bool value, string reason) { _report.checks++; if (!value) throw new InvalidOperationException(reason); }
    static void Write<T>(string name, T value) => AssemblyRuntimeRegistry.Write(Path.Combine(_data, name), value);
    static WarsCheckpoint Checkpoint() => JsonUtility.FromJson<WarsCheckpoint>(File.ReadAllText(Path.Combine(_data, "wars", "match_checkpoint.json")));
    static void Intent(bool paused) { _intent.revision++; _intent.manual_paused = paused; _intent.updated_at = Now(); Write("roster_wars.json", _intent); }
    static void Connection(bool live, bool replace = false) {
        if (replace) { _connection.revision++; _connection.session_id = Guid.NewGuid().ToString(); _connection.seq = 0; }
        _connection.seq++; _connection.connected = live; _connection.updated_at = _connection.sent_at = Now(); _connection.valid_until = Now() + 1.8;
        Write("roster_wars_connection.json", _connection);
    }
    static WarsPauseValidation() {
        EditorApplication.playModeStateChanged += value => { if (value == PlayModeStateChange.EnteredPlayMode && SessionState.GetBool(Pending, false)) Begin(); };
        if (EditorApplication.isPlaying && SessionState.GetBool(Pending, false)) EditorApplication.delayCall += Begin;
    }
    public static void Run() {
        SessionState.SetBool(Pending, true);
        EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
        var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>(); bridge.enabled = false;
        bridge.GetComponent<WarsActionsDriver>().enabled = false;
        EditorApplication.EnterPlaymode();
    }
    static void Begin() {
        if (_running) return; _running = true;
        _repository = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        _data = Path.Combine(_repository, "verification", "wars-pause-native-test-" + Guid.NewGuid().ToString("N"), "data");
        _report = new Report { unity_version = Application.unityVersion, data_directory = _data };
        try {
            _bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
            _bridge.InitializeForData(_data); _wars = _bridge.Wars;
            VerifyLegacyCheckpointShape();
            Write("roster_selection.json", new Selection { robot_id = "hypno_disc", revision = 1, updated_at = Now() });
            typeof(RosterPlayerBridge).GetMethod("Update", Private).Invoke(_bridge, null);
            _intent = new WarsIntent { version = 1, revision = 1, selection_revision = 1, round_revision = 0, round_id = "initial",
                match_id = Guid.NewGuid().ToString(), blue_robot_id = "hypno_disc", red_robot_id = "hypno_disc", algorithm = "hybrid", updated_at = Now() };
            _connection = new WarsConnection { match_id = _intent.match_id, session_id = Guid.NewGuid().ToString(), revision = 1 };
            Write("roster_wars.json", _intent); Connection(true); _wars.Tick(Now());
            Check(_wars.Phase == "ready" && !_wars.Started, "Legacy missing/false manual pause must retain normal Ready behavior");
            Check(_wars.Snapshot().active_seconds == 0 && _wars.Snapshot().active_limit_seconds == 180, "Ready reports an empty 180-second clock");
            _intent.started = true; _intent.start_id = Guid.NewGuid().ToString(); Intent(false); _wars.Tick(Now());
            Check(_wars.Running && _wars.Started && !_wars.ManualPaused, "A new match must start normally through actual Native intent");
            Check(_wars.Blue.Battery.Snapshot().remaining_wh == 119.75 && _wars.Red.Battery.Snapshot().remaining_wh == 119.75, "Start must debit exactly once per side");
            Check(_wars.Blue.Trigger(0), "The actual authored spinner must accept its initial Q");
            _driver = _bridge.GetComponent<WarsActionsDriver>(); _driver.enabled = true;
            _start = _wars.Blue.Physics.Body.position; _stageAt = EditorApplication.timeSinceStartup; _deadline = _stageAt + 35;
            EditorApplication.update += Tick;
        } catch (Exception error) { Finish(error); }
    }
    static void Tick() {
        try {
            double clock = EditorApplication.timeSinceStartup;
            if (clock > _deadline) throw new TimeoutException("Native manual pause validation did not finish");
            Connection(_stage != 4); _wars.Tick(Now());
            if (_stage == 0) {
                _wars.Blue.SubmitDrive(Vector2.up);
                if (clock - _stageAt < .7) return;
                _report.travel_before_pause_m = Vector3.Distance(_start, _wars.Blue.Physics.Body.position);
                _report.spinner_rpm_before_pause = Mathf.Abs(_wars.Blue.Physics.ActualRpm()[0]);
                Check(_report.travel_before_pause_m > .05f && _report.spinner_rpm_before_pause > 1, "Real drive and spinning weapon motion must exist before freezing");
                Intent(true); _wars.Tick(Now());
                var value = _wars.Snapshot(); _report.paused_revision = value.revision;
                _pausedActive = value.active_seconds;
                Check(_pausedActive > 0 && _pausedActive < 180, "Active time advances with actual drive and physics");
                Check(value.manual_paused && value.paused && value.started && !value.terminal && !value.manual_stop_allowed, "Manual pause must retain its started/power latch and expose its own flag");
                Check(Time.timeScale == 0 && !_wars.CanControl("blue") && !_wars.CanControl("red"), "Manual pause must freeze the world and revoke both control authorities");
                Check(!value.participants.blue.powered && !value.participants.red.powered, "Both batteries must be electrically suspended");
                var durable = Checkpoint();
                Check(durable.manual_paused && durable.revision == value.revision && durable.start_id == _intent.start_id, "The pause flag/revision must be durable before ACK, without changing start identity");
                Check(durable.active_microseconds == (long)Math.Round(_pausedActive * 1_000_000), "The pause checkpoint preserves the exact active clock");
                _report.blue_wh_paused = value.participants.blue.battery.remaining_wh; _report.red_wh_paused = value.participants.red.battery.remaining_wh;
                _blueHp = value.participants.blue.hp.hp; _redHp = value.participants.red.hp.hp;
                _pausedPosition = _wars.Blue.Physics.Body.position; _pausedRotation = _wars.Blue.Physics.Body.rotation;
                _pausedVelocity = _wars.Blue.Physics.Body.linearVelocity; _pausedOmega = _wars.Blue.Physics.Weapons[0].Body.angularVelocity;
                _weaponTime = _wars.Blue.Control.Slots[0].Time; _simulationAt = Time.timeAsDouble;
                _stage = 1; _stageAt = clock; return;
            }
            if (_stage == 1) {
                if (clock - _stageAt < .35) return;
                CheckFrozen();
                Check(_wars.Blue.Active(0) && _wars.Blue.Control.Slots[0].Time == _weaponTime, "Pause must preserve the armed weapon and cycle clock");
                Check(!_wars.Snapshot().participants.red.ai.running, "The actual AI driver must stop stepping while paused");
                Connection(false); _wars.Tick(Now()); Connection(true, true); _wars.Tick(Now());
                Check(_wars.ManualPaused && _wars.Paused && !_wars.Running, "A new browser presence session must not clear manual pause");
                _stage = 2; _stageAt = clock; return;
            }
            if (_stage == 2) {
                if (clock - _stageAt < .2) return;
                CheckFrozen();
                string participantGuard = AssemblyRuntimeRegistry.Hash(Path.Combine(_data, "wars", "participant_guard.json"));
                ColdRestart();
                Check(AssemblyRuntimeRegistry.Hash(Path.Combine(_data, "wars", "participant_guard.json")) == participantGuard,
                    "Native reload must leave the protected participant guard byte-exact");
                _report.blue_wh_after_restart = _wars.Blue.Battery.Snapshot().remaining_wh; _report.red_wh_after_restart = _wars.Red.Battery.Snapshot().remaining_wh;
                Check(_wars.ManualPaused && _wars.Paused && _wars.Started && Time.timeScale == 0, "A fresh Native runtime must recover durable manual pause despite live presence");
                Check(_wars.Snapshot().active_seconds == _pausedActive, "Cold reload restores active time without charging downtime");
                Check(Math.Abs(_report.blue_wh_after_restart - _report.blue_wh_paused) < 1e-12
                    && Math.Abs(_report.red_wh_after_restart - _report.red_wh_paused) < 1e-12, "Cold JSON reload must preserve both Wh balances within double roundoff, without a startup debit or refill");
                _resumeBlueWh = _report.blue_wh_after_restart; _resumeRedWh = _report.red_wh_after_restart;
                var correct = JsonUtility.ToJson(_intent);
                _intent.revision--; _intent.manual_paused = false; Write("roster_wars.json", _intent);
                typeof(WarsBattleRuntime).GetField("_intent", Private).SetValue(_wars, null); typeof(WarsBattleRuntime).GetField("_lastIntentBody", Private).SetValue(_wars, null);
                _wars.Tick(Now()); Check(_wars.ManualPaused && !_wars.Running && _wars.Snapshot().error.Length > 0, "An older disk intent must not undo checkpoint pause after restart");
                _intent = JsonUtility.FromJson<WarsIntent>(correct); _intent.manual_paused = false; Write("roster_wars.json", _intent); _wars.Tick(Now());
                Check(_wars.ManualPaused && !_wars.Running && _wars.Snapshot().error.Length > 0, "A same-revision conflicting pause flag must fail closed");
                _intent = JsonUtility.FromJson<WarsIntent>(correct); Write("roster_wars.json", _intent); _wars.Tick(Now());
                Check(_wars.Paused && _wars.ManualPaused && _wars.Snapshot().error == "", "Restoring the accepted pause intent must recover without a refill");
                Connection(false); Intent(false); _wars.Tick(Now());
                Check(!_wars.ManualPaused && _wars.Paused && !_wars.Running, "Explicit resume must not override an absent browser connection");
                Check(!Checkpoint().manual_paused && Checkpoint().revision == _intent.revision, "Explicit resume must be durably recorded before ACK");
                _stage = 4; _stageAt = clock; return;
            }
            if (_stage == 4) {
                Check(_wars.Blue.Battery.Snapshot().remaining_wh == _resumeBlueWh && _wars.Red.Battery.Snapshot().remaining_wh == _resumeRedWh, "Disconnected explicit resume must spend no energy");
                Check(_wars.Snapshot().active_seconds == _pausedActive, "A missing connection cannot advance the active clock");
                Connection(true, true); _wars.Tick(Now());
                Check(_wars.Running && !_wars.ManualPaused && _wars.CanControl("blue") && _wars.CanControl("red"), "Presence may resume only after the manual flag was explicitly cleared");
                Check(_wars.Blue.Battery.Snapshot().remaining_wh == _resumeBlueWh && _wars.Red.Battery.Snapshot().remaining_wh == _resumeRedWh, "Resume must not pay either startup debit again");
                _report.resumed_revision = _wars.Snapshot().revision;
                Check(_wars.Blue.Trigger(0), "The restored actor must accept its explicit new Q");
                _start = _wars.Blue.Physics.Body.position; _stage = 5; _stageAt = clock; return;
            }
            if (_stage == 5) {
                _wars.Blue.SubmitDrive(Vector2.up);
                if (clock - _stageAt < .35) return;
                _report.travel_after_resume_m = Vector3.Distance(_start, _wars.Blue.Physics.Body.position);
                Check(_report.travel_after_resume_m > .02f && _wars.Blue.Battery.Snapshot().remaining_wh < _report.blue_wh_paused, "Explicit resume must restore actual paid physical movement");
                Connection(false); _wars.Tick(Now());
                Check(_wars.Paused && !_wars.ManualPaused && Time.timeScale == 0, "Automatic presence pause must remain independent of manual pause");
                Connection(true, true); _wars.Tick(Now()); Check(_wars.Running && !_wars.ManualPaused, "Ordinary presence reconnect must retain its old automatic-resume semantics");
                Intent(true); _wars.Tick(Now());
                var state = (WarsCheckpoint)typeof(WarsBattleRuntime).GetField("_state", Private).GetValue(_wars);
                state.active_microseconds = 179_998_750;
                Time.fixedDeltaTime = .01f;
                _finishBlueWh = _wars.Blue.Battery.Snapshot().remaining_wh;
                Intent(false); _wars.Tick(Now());
                Check(_wars.Running && Math.Abs(Time.fixedDeltaTime - .00125f) < .0000001f,
                    $"Only the 1.25 ms left on the clock may be simulated (phase {_wars.Phase}, step {Time.fixedDeltaTime:R})");
                _stage = 6; return;
            }
            if (_stage == 6) {
                if (!_wars.Terminal) return;
                var final = _wars.Snapshot();
                Check(final.phase == "finished" && final.end_reason == "time_limit" && final.judging_required && final.winner_side == "",
                    "Expiry must demand judging without assigning a winner from HP or energy");
                Check(final.active_seconds == 180 && Checkpoint().active_microseconds == 180_000_000, "The terminal active clock must be exactly and durably 180 seconds");
                Check(_wars.Blue.Battery.Snapshot().remaining_wh < _finishBlueWh, "The last permitted physics step must complete before adjudication");
                Check(Time.timeScale == 0 && Physics.simulationMode == SimulationMode.Script && !_wars.CanControl("blue") && !_wars.CanControl("red"),
                    "The timed result fences control and further physics on both sides");
                _finishBlueWh = _wars.Blue.Battery.Snapshot().remaining_wh;
                _pausedPosition = _wars.Blue.Physics.Body.position;
                Intent(true); _wars.Tick(Now());
                Check(_wars.Terminal && !_wars.Running && _wars.Snapshot().error.Length > 0 && !Checkpoint().manual_paused,
                    "A newer intent cannot alter the terminal match's durable pause state");
                _stage = 7; _stageAt = clock; return;
            }
            if (_stage == 7) {
                if (clock - _stageAt < .25) return;
                Check(_wars.Blue.Physics.Body.position == _pausedPosition && _wars.Blue.Battery.Snapshot().remaining_wh == _finishBlueWh
                    && _wars.Snapshot().active_seconds == 180, "Wall time and late writes cannot alter the finished bout's pose, energy or clock");
                _report.passed = true; Finish(null);
            }
        } catch (Exception error) { Finish(error); }
    }
    static void CheckFrozen() {
        var value = _wars.Snapshot();
        Check(Time.timeAsDouble == _simulationAt && _wars.Blue.Physics.Body.position == _pausedPosition
            && _wars.Blue.Physics.Body.rotation == _pausedRotation, "Paused simulation time and actual body pose must remain unchanged");
        Check(_wars.Blue.Physics.Body.linearVelocity == _pausedVelocity && _wars.Blue.Physics.Weapons[0].Body.angularVelocity == _pausedOmega, "Pause must retain body/spinner momentum for continuation");
        Check(value.participants.blue.battery.remaining_wh == _report.blue_wh_paused && value.participants.red.battery.remaining_wh == _report.red_wh_paused
            && value.participants.blue.battery.power_w == 0 && value.participants.red.battery.power_w == 0, "Both paused Wh balances must remain exact and power must be zero");
        Check(value.participants.blue.hp.hp == _blueHp && value.participants.red.hp.hp == _redHp, "Pausing/reconnecting must not reset either HP balance");
        Check(value.active_seconds == _pausedActive, "Paused or reconnecting simulation cannot consume active time");
    }
    static void ColdRestart() {
        _wars.Flush(); _driver.enabled = false;
        var root = new GameObject("Disposable cold Native WARS restart"); var runtime = root.AddComponent<WarsBattleRuntime>();
        runtime.RedRobots = _wars.RedRobots; runtime.Initialize(_bridge, _data, _bridge.Rounds);
        _bridge.Wars = _wars = runtime; Connection(true, true); _wars.Tick(Now());
        _driver = root.AddComponent<WarsActionsDriver>(); _driver.Runtime = _wars;
    }
    static void VerifyLegacyCheckpointShape() {
        var root = new GameObject("Disposable legacy pause serialization"); var runtime = root.AddComponent<WarsBattleRuntime>();
        string path = Path.Combine(_data, "legacy-checkpoint-shape.json");
        var state = new WarsCheckpoint { match_id = Guid.NewGuid().ToString(), started = true, revision = 2,
            round_revision = 0, round_id = "initial", blue_bodies = Array.Empty<WarsBodyPose>(), red_bodies = Array.Empty<WarsBodyPose>() };
        typeof(WarsBattleRuntime).GetField("_state", Private).SetValue(runtime, state);
        typeof(WarsBattleRuntime).GetField("_checkpoint", Private).SetValue(runtime, path);
        var save = typeof(WarsBattleRuntime).GetMethod("SaveCheckpoint", Private); save.Invoke(runtime, null);
        string old = File.ReadAllText(path);
        Check(!old.Contains("\"manual_paused\"") && JsonUtility.FromJson<WarsCheckpoint>(old).revision == 2,
            "Normal legacy checkpoint writes must omit the default pause field and retain its revision");
        typeof(WarsBattleRuntime).GetField("_checkpointHasManualPause", Private).SetValue(runtime, true); save.Invoke(runtime, null);
        Check(File.ReadAllText(path).Contains("\"manual_paused\":false"), "A genuinely upgraded checkpoint must persist an explicit false pause state");
        UnityEngine.Object.Destroy(root);
    }
    static void Finish(Exception error) {
        EditorApplication.update -= Tick; SessionState.SetBool(Pending, false);
        if (error != null) { _report.passed = false; _report.error = error.ToString(); }
        File.WriteAllText(Path.Combine(_repository, "verification", "wars-pause-native-validation.json"), JsonUtility.ToJson(_report, true) + "\n");
        if (_report.passed) Debug.Log("WARS_MANUAL_PAUSE_VALIDATED " + JsonUtility.ToJson(_report)); else Debug.LogError("WARS_MANUAL_PAUSE_FAILED " + JsonUtility.ToJson(_report));
        Time.timeScale = 1; EditorApplication.Exit(_report.passed ? 0 : 1);
    }
}
