using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DGRobotWar.Chaos2;
using DGRobotWar.Roster;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace DGRobotWar.RosterPreview
{
    [DefaultExecutionOrder(-100)]
    public sealed class RosterPlayerBridge : MonoBehaviour
    {
        public RosterRobot[] Robots;
        public Camera CaptureCamera;
        public PhysicsDebugScene PhysicsScene;
        public ArenaRuntime Arena;
        public WarsBattleRuntime Wars;
        public RosterRobot ActiveRobot => _active;
        public long SelectionRevision => _revision;
        public RoundCoordinator Rounds => _rounds;
        public void ClearBattleInput() {
            _command = null; _session = null; _fresh = false; _lastCommandSeq = -1;
            Array.Clear(_consumed, 0, _consumed.Length);
        }
        RosterRobot _active;
        long _revision;
        DateTime _selectionTime;
        string _directory, _session, _lastError;
        int _pid, _width = 1280, _height = 800, _quality = 85, _framesInWindow;
        long _sequence, _lastCommandSeq = -1;
        long[] _consumed = new long[4];
        double _fps = 30, _nextFrame, _fpsStart, _measuredFps, _captureStarted, _weaponStarted, _quitAfter, _nextSettingsCheck;
        DateTime _settingsTime;
        double _nextTuningCheck;
        bool _quitting, _fresh;
        RoundCoordinator _rounds;
        AssemblyRuntimeRegistry _custom;
        Control _command;
        RenderTexture _target;
        Texture2D _pixels;
        byte[] _rawPixels;
        Task<EncodedFrame> _encoding;
        FrameStatus _capturedStatus, _lastStatus;


        void Start()
        {
            string[] args = Environment.GetCommandLineArgs();
            InitializeForData(Argument(args, "--roster-data-dir") ?? Argument(args, "--preview-data-dir"));
        }
        public void InitializeForData(string directory)
        {
            string[] args = Environment.GetCommandLineArgs();
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory)) {
                Debug.LogError("Roster requires --roster-data-dir /absolute/path/to/display/data");
                enabled = false; return;
            }
            try { _ = WeaponDamageScale.Configured; }
            catch (Exception error) when (error is ArgumentException || error is InvalidDataException) {
                Debug.LogError(error.Message);
                enabled = false;
                Application.Quit(2);
                return;
            }
            _directory = Path.GetFullPath(directory); Directory.CreateDirectory(_directory);
            _pid = Process.GetCurrentProcess().Id;
            _fps = Math.Max(1, Math.Min(30, Number(args, "--preview-fps", 30)));
            _width = Mathf.Clamp((int)Number(args, "--preview-width", 1280), 320, 1920);
            _height = Mathf.Clamp((int)Number(args, "--preview-height", 800), 200, 1200);
            _quality = Mathf.Clamp((int)Number(args, "--preview-jpeg-quality", 85), 25, 95);
            _quitAfter = Number(args, "--roster-quit-after", 0);
            PhysicsScene.Initialize(_directory);
            Wars = Wars != null ? Wars : GetComponent<WarsBattleRuntime>();
            _custom = new AssemblyRuntimeRegistry(this, _directory);
            try { _custom.LoadStartup(); } catch (Exception error) { Debug.LogWarning("Custom startup registry rejected: " + error.Message); }
            foreach (var robot in Robots) InitializeActor(robot, AssemblyRuntimeRegistry.RequiresExisting(robot.Id));
            _rounds = new RoundCoordinator(Robots, _directory, false);
            PhysicsScene.Health = new TargetHealthRuntime(PhysicsScene, _rounds, _directory);
            PhysicsScene.RoundScope = _rounds;
            Wars = Wars != null ? Wars : GetComponent<WarsBattleRuntime>();
            if (Wars != null) Wars.Initialize(this, _directory, _rounds);
            _rounds.ResetForNewRound = ResetForRound;
            _rounds.RoundCheckpointsDurable = request => PhysicsScene.Health.DurableRound(request.revision, request.round_id)
                && (Wars == null || Wars.DurableRound(request.revision, request.round_id));
            SelectRobot("chaos2", 0);
            ReadSelection();
            ReadTuning(); // Reapply the saved balance before a persisted WARS power latch locks edits.
            _rounds.Initialize();
            PhysicsScene.Health.PollRound();
            _custom.CompleteStartup();
            CaptureCamera.enabled = false;
            Application.runInBackground = true; QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60; _fpsStart = Time.realtimeSinceStartupAsDouble;
            SaveStatus(NewStatus("starting", "Roster actual Unity camera starting"));
        }

        public void InitializeActor(RosterRobot robot, bool requireExisting = false)
        {
            robot.CachePose(); robot.InitializeTuning(); robot.Physics.Robot = robot; robot.Physics.Scene = PhysicsScene;
            robot.Battery = new RobotBattery(robot, _directory, BatteryPolicy.Load(), null, requireExisting); robot.Physics.Battery = robot.Battery;
            if (_rounds != null) robot.Battery.Rounds = _rounds;
            if (robot.Control != null) { robot.Control.PollKeyboard = false; robot.Control.AllowUnfocusedExternalInput = true; }
            if (robot.ChaosInput != null) { robot.ChaosInput.PollKeyboard = false; robot.ChaosInput.AllowUnfocusedExternalInput = true; }
            robot.Root.SetActive(false);
        }
        static string Argument(string[] args, string key) {
            for (int i = 0; i < args.Length; i++) {
                if (args[i] == key && i + 1 < args.Length) return args[i + 1];
                if (args[i].StartsWith(key + "=", StringComparison.Ordinal)) return args[i].Substring(key.Length + 1);
            }
            return null;
        }
        static double Number(string[] args, string key, double fallback) =>
            double.TryParse(Argument(args, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                && double.IsFinite(value) ? value : fallback;
        static double UtcNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        static bool Fresh(Control command, double now) => command != null && !command.stopped &&
            double.IsFinite(command.updated_at) && double.IsFinite(command.valid_until) &&
            command.updated_at <= now + 0.25 && now - command.updated_at <= 0.5 && now <= command.valid_until;

        void Update()
        {
            if (_directory == null || _quitting) return;
            try {
                ReadSelection();
                if (Wars == null || !Wars.LocksConfiguration) { ReadTuning(); _active.Battery.PollProfile(); }
                _rounds.Poll(); PhysicsScene.Health.PollRound();
                if (Wars != null) Wars.Tick(UtcNow());
                if (Wars == null || !Wars.Engaged) PhysicsScene.Poll(_active.Id, _revision);
                ReadControl();
            }
            catch (Exception error) {
                _command = null;
                if (_lastError != error.Message) Debug.LogWarning("Roster input rejected: " + error.Message);
                _lastError = error.Message;
            }
            _fresh = Fresh(_command, UtcNow());
            if (Wars == null || !Wars.Engaged)
                _active.Battery.ObserveControl(_session, _fresh, _command != null && _command.forward == 0 && _command.turn == 0);
            _active.SubmitDrive(_fresh && _active.Battery.AllowsInput && (Wars == null || !Wars.Engaged || Wars.CanControl("blue")) ? new Vector2(_command.turn, _command.forward) : Vector2.zero);
            if (Wars == null || !Wars.Engaged) {
                if (!_fresh) _active.StopContinuous();
                else if (!_active.Battery.AllowsInput) _active.StopForSessionChange();
            }
            (_active.Physics.Scene ?? PhysicsScene).UpdatePhysicsStep(_active);
            _custom?.Poll(!_fresh && !_active.Battery.Powered && (Wars == null || !Wars.LocksConfiguration));
            if (_quitAfter > 0 && Time.realtimeSinceStartupAsDouble >= _quitAfter) Application.Quit();
        }

        void ReadControl()
        {
            string path = Path.Combine(_directory, _active.Id + "_control.json");
            if (!File.Exists(path)) { _command = null; return; }
            Control command = JsonUtility.FromJson<Control>(File.ReadAllText(path));
            // Compare the immutable snapshot with a clock sampled after the read.
            // Prefix I/O/GC must not make a newly arrived heartbeat look future-dated.
            double now = UtcNow();
            if (command == null || string.IsNullOrEmpty(command.session_id) || command.seq < 1 ||
                !float.IsFinite(command.forward) || !float.IsFinite(command.turn) ||
                Math.Abs(command.forward) > 1 || Math.Abs(command.turn) > 1 ||
                command.weapon_seq == null || command.weapon_seq.Length != 4 ||
                command.weapon_updated_at == null || command.weapon_updated_at.Length != 4)
                throw new InvalidDataException("Invalid roster command schema");
            for (int i = 0; i < 4; i++) if (command.weapon_seq[i] < 0)
                throw new InvalidDataException("Negative weapon event sequence");
            if (command.robot_id != _active.Id || command.selection_revision != _revision) {
                Array.Copy(command.weapon_seq, _consumed, 4);
                _command = null; return;
            }
            if (!command.stopped && !_rounds.ValidInputScope(command.round_revision, command.round_id, command.sent_at)) {
                _command = null; return;
            }
            if (Wars != null && Wars.Engaged) {
                if (!Wars.ValidHumanControl(command.battle_id, command.battle_connection_id)) { _command = null; return; }
            } else _active.Battery.ObserveControl(command.session_id, Fresh(command, now), command.forward == 0 && command.turn == 0);
            if (command.session_id != _session) {
                // The intermediate backend stop file can be overwritten by a
                // new neutral handshake before this reader polls. Ownership
                // changes must clear the old action targets themselves.
                if (Wars == null || !Wars.Engaged) _active.StopForSessionChange();
                else _active.SubmitDrive(Vector2.zero);
                _session = command.session_id; _lastCommandSeq = command.seq;
                Array.Copy(command.weapon_seq, _consumed, 4); // no old-event replay
                _command = command; return;
            }
            if (command.seq <= _lastCommandSeq) return;
            _lastCommandSeq = command.seq;
            bool fresh = Fresh(command, now);
            for (int i = 0; i < 4; i++) {
                if (command.weapon_seq[i] < _consumed[i])
                    throw new InvalidDataException("Weapon sequence moved backwards");
                if (command.weapon_seq[i] == _consumed[i]) continue;
                _consumed[i] = command.weapon_seq[i]; // busy/stale events are consumed, never queued
                double age = now - command.weapon_updated_at[i];
                if (fresh && _active.Battery.CanTrigger && double.IsFinite(age) && age >= -0.25 && age <= 0.5
                    && (!_rounds.RequiresRoundScope || command.weapon_updated_at[i] >= _rounds.IntentUpdatedAt) && _active.Trigger(i)) {
                    _active.Counts[i]++; _active.Started[i] = Time.realtimeSinceStartupAsDouble;
                }
            }
            _command = command;
        }

        void LateUpdate()
        {
            if (_directory == null || _quitting) return;
            try {
                double now = Time.realtimeSinceStartupAsDouble;
                if (!_active.Physics.FiniteState()) throw new InvalidOperationException("Non-finite rigidbody state; reset robot selection required");
                PublishEncodedFrame(now);
                if (_encoding == null) ReadCaptureSettings(now);
                Arena.FrameCamera(CaptureCamera, _width / (float)_height);
                if (_encoding != null || now + 0.0005 < _nextFrame) return;
                _nextFrame += 1 / _fps;
                if (_nextFrame <= now - 1 / _fps || _nextFrame > now + 1 / _fps) _nextFrame = now + 1 / _fps;
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                    throw new InvalidOperationException("A graphics display is required; do not use -nographics");
                BeginCapture(NewStatus("running", "Unity Rigidbody simulation · compound collision proxies and adjustable simulation defaults"));
            }
            catch (Exception error) {
                if (error.Message.StartsWith("Non-finite rigidbody")) { PhysicsScene.Close(); _active.Physics.enabled = false; }
                if (_lastError != error.Message) Debug.LogException(error);
                _lastError = error.Message; SaveStatus(NewStatus("error", error.Message));
            }
        }

        void ReadCaptureSettings(double now)
        {
            if (now < _nextSettingsCheck) return;
            _nextSettingsCheck = now + 1;
            string path = Path.Combine(_directory, "roster_preview_config.json");
            if (!File.Exists(path)) return;
            DateTime modified = File.GetLastWriteTimeUtc(path);
            if (modified == _settingsTime) return;
            CaptureSettings config = JsonUtility.FromJson<CaptureSettings>(File.ReadAllText(path));
            if (config == null) return;
            _settingsTime = modified;
            int width = config.width > 0 ? Mathf.Clamp(config.width, 320, 1920) : _width;
            int height = config.height > 0 ? Mathf.Clamp(config.height, 200, 1200) : _height;
            if (config.fps > 0 && double.IsFinite(config.fps)) _fps = Math.Max(1, Math.Min(30, config.fps));
            if (config.jpeg_quality > 0) _quality = Mathf.Clamp(config.jpeg_quality, 25, 95);
            if (width != _width || height != _height) {
                if (_target) { _target.Release(); Destroy(_target); _target = null; }
                if (_pixels) { Destroy(_pixels); _pixels = null; }
                _rawPixels = null; _width = width; _height = height;
            }
            _nextFrame = 0;
        }

        void BeginCapture(FrameStatus status)
        {
            if (_target == null) {
                _target = new RenderTexture(_width, _height, 24, RenderTextureFormat.ARGB32); _target.Create();
                _pixels = new Texture2D(_width, _height, TextureFormat.RGB24, false);
                _rawPixels = new byte[_width * _height * 3];
            }
            _captureStarted = Time.realtimeSinceStartupAsDouble;
            var timer = Stopwatch.StartNew();
            RenderTexture active = RenderTexture.active, target = CaptureCamera.targetTexture;
            try {
                CaptureCamera.targetTexture = _target; CaptureCamera.Render(); RenderTexture.active = _target;
                _pixels.ReadPixels(new Rect(0, 0, _width, _height), 0, 0, false);
                _pixels.GetRawTextureData<byte>().CopyTo(_rawPixels);
            }
            finally { CaptureCamera.targetTexture = target; RenderTexture.active = active; }
            status.readback_ms = timer.Elapsed.TotalMilliseconds; _capturedStatus = status;
            byte[] pixels = _rawPixels; var format = _pixels.graphicsFormat;
            uint width = (uint)_width, height = (uint)_height; int quality = _quality;
            // Single flight: this shared pixel buffer is never overwritten until
            // the only background encode finishes. No camera/frame backlog.
            _encoding = Task.Run(() => {
                var clock = Stopwatch.StartNew();
                byte[] bytes = ImageConversion.EncodeArrayToJPG(pixels, format, width, height, 0, quality);
                return new EncodedFrame { bytes = bytes, milliseconds = clock.Elapsed.TotalMilliseconds };
            });
        }

        void PublishEncodedFrame(double now)
        {
            if (_encoding == null || !_encoding.IsCompleted) return;
            var job = _encoding; _encoding = null;
            EncodedFrame frame = job.GetAwaiter().GetResult();
            if (frame.bytes == null || frame.bytes.Length == 0) throw new InvalidDataException("JPEG encoder returned no frame");
            if (_capturedStatus.robot_id != _active.Id || _capturedStatus.selection_revision != _revision
                || _capturedStatus.round_revision != _rounds.ObservedRevision || _capturedStatus.round_id != _rounds.ObservedId) {
                _capturedStatus = null; return; // never relabel an old in-flight camera frame
            }
            AtomicWrite(_capturedStatus.robot_id + ".jpg", frame.bytes); _sequence++; _framesInWindow++;
            if (now - _fpsStart >= 1) { _measuredFps = _framesInWindow / (now - _fpsStart); _framesInWindow = 0; _fpsStart = now; }
            _capturedStatus.sequence = _sequence; _capturedStatus.capture_fps = _measuredFps;
            _capturedStatus.encode_ms = frame.milliseconds;
            _capturedStatus.capture_latency_ms = (now - _captureStarted) * 1000;
            _capturedStatus.jpeg_bytes = frame.bytes.Length; SaveStatus(_capturedStatus); _capturedStatus = null;
        }

        FrameStatus NewStatus(string state, string message)
        {
            var nodes = new NodePose[_active.Nodes.Length];
            for (int i = 0; i < nodes.Length; i++) nodes[i] = new NodePose {
                name = _active.Nodes[i].name, local_position = _active.Nodes[i].localPosition,
                local_rotation = _active.Nodes[i].localRotation, local_scale = _active.Nodes[i].localScale,
                world_position = _active.Nodes[i].position, world_rotation = _active.Nodes[i].rotation };
            bool[] busy = new bool[4], active = new bool[4];
            float[] progress = new float[4], baseDuration = new float[4], effectiveDuration = new float[4]; long total = 0;
            for (int i = 0; i < 4; i++) {
                busy[i] = _active.Busy(i); active[i] = _active.Active(i); total += _active.Counts[i];
                progress[i] = _active.Progress(i);
                baseDuration[i] = _active.BaseDuration(i);
                effectiveDuration[i] = baseDuration[i] > 0 ? baseDuration[i] / (float)_active.AppliedTuning.weapon_cycle_speed[i] : 0;
            }
            return new FrameStatus {
                state = state, status = state, mode = "unity_camera", running = state == "running", robot_id = _active.Id, selection_revision = _revision, message = message,
                source = "Unity " + Application.platform + " · " + Environment.MachineName + " · PID " + _pid,
                platform = Application.platform.ToString(), unity_version = Application.unityVersion,
                pid = _pid, updated_at = UtcNow(), width = _width, height = _height, jpeg_quality = _quality,
                sequence = _sequence, simulation_seconds = Time.timeAsDouble, time = Time.timeAsDouble,
                capture_target_fps = _fps, capture_fps = _measuredFps, capture_pipeline = "single-flight worker JPEG",
                forward = _active.Drive.y, turn = _active.Drive.x,
                world_x = _active.Root.transform.position.x, world_z = _active.Root.transform.position.z,
                position_x = _active.Root.transform.position.x, position_z = _active.Root.transform.position.z, heading_deg = _active.Physics.Heading,
                command_fresh = _fresh, session_id = _session, command_seq = _lastCommandSeq,
                command_age_seconds = _command == null ? -1 : Math.Max(0, UtcNow() - _command.updated_at),
                weapon_busy = busy, weapon_active = active, weapon_seq = (long[])_consumed.Clone(),
                weapon_event_consumed = (long[])_consumed.Clone(), weapon_cycle_count = total,
                weapon_cycle_count_by_slot = (long[])_active.Counts.Clone(), weapon_progress_by_slot = progress, weapon_progress = progress[0],
                weapon_base_duration_s = baseDuration, weapon_effective_cycle_duration_s = effectiveDuration,
                tuning_revision = _active.TuningRevision, tuning_id = _active.TuningId,
                applied_tuning = _active.AppliedTuning.Copy(), tuning_error = _active.TuningError,
                motor_profile = new MotorStatus { maximum_linear_speed_m_s = _active.LinearSpeed, maximum_turn_speed_deg_s = _active.TurnSpeed },
                visual_demo = false, collision_simulation = true, keyboard_polling = false,
                physics_mode = "unity_rigidbody", simulation_defaults = true,
                body_mass_kg = _active.Physics.Body.mass, physics_fixed_dt_s = Time.fixedDeltaTime,
                physics_max_motion_rad_s = PhysicsScene.MaxMotionRadiansPerSecond,
                body_linear_velocity_m_s = _active.Physics.Body.linearVelocity,
                body_position = _active.Physics.Body.position, body_rotation = _active.Physics.Body.rotation,
                body_angular_velocity_rad_s = _active.Physics.Body.angularVelocity,
                body_speed_m_s = _active.Physics.Body.linearVelocity.magnitude, body_grounded = _active.Physics.Grounded,
                wheel_radius_m = _active.Physics.WheelRadii(), wheel_ground_supported = _active.Physics.WheelSupports(),
                drive_force_n = _active.Physics.DriveForce, drive_torque_nm = _active.Physics.DriveTorque,
                weapon_measured_rpm = _active.Physics.ActualRpm(), weapon_actual_angle_deg = _active.Physics.ActualAngle(),
                weapon_motor_torque_nm = _active.Physics.MotorTorques(),
                weapon_physics = _active.Physics.WeaponPhysics(),
                joint_anchor_error_m = _active.Physics.AnchorErrors(), ground_contacts = _active.Physics.GroundDiagnostics(),
                physics_error = state == "error" ? message : "", drive_physics_model = "finite chassis traction with compound rolling-resistance proxies",
                weapon_requested_angle_deg = _active.Physics.RequestedAngle(), weapon_settling = _active.Physics.SettlingSlots(),
                debug_scene = PhysicsScene.Snapshot(),
                arena = Arena.Snapshot(CaptureCamera),
                battery = _active.Battery.Snapshot(), wars = Wars != null ? Wars.Snapshot() : null,
                round_error = _rounds != null ? _rounds.Error : "", round_revision = _rounds != null ? _rounds.ObservedRevision : 0,
                round_id = _rounds != null ? _rounds.ObservedId : "initial",
                round_reset = _rounds != null ? _rounds.LastResetReceipt : null,
                external_input_allowed_unfocused = true, application_focused = Application.isFocused,
                mechanism_nodes = nodes, graphics_device = SystemInfo.graphicsDeviceType.ToString(),
                registered_roster_count = Robots.Length, active_robot_count = Array.FindAll(Robots, r => r.Root.activeInHierarchy).Length,
                camera_count = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length
            };
        }
        void SaveStatus(FrameStatus status) {
            byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(status));
            AtomicWrite(status.robot_id + ".json", body); AtomicWrite("roster_runtime.json", body); _lastStatus = status;
        }

        void ReadSelection()
        {
            string path = Path.Combine(_directory, "roster_selection.json");
            if (!File.Exists(path)) return;
            DateTime modified = File.GetLastWriteTimeUtc(path);
            if (modified == _selectionTime) return;
            Selection selected = JsonUtility.FromJson<Selection>(File.ReadAllText(path));
            if (selected == null || selected.revision < 0 || Array.Find(Robots, r => r.Id == selected.robot_id) == null)
                throw new InvalidDataException("Invalid roster selection");
            if (Wars != null && Wars.LocksConfiguration && Wars.MatchId.Length > 0) return;
            _selectionTime = modified;
            if (selected.revision < _revision || (selected.revision == _revision && selected.robot_id != _active.Id)) return;
            if (selected.revision != _revision || selected.robot_id != _active.Id) SelectRobot(selected.robot_id, selected.revision);
        }

        void SelectRobot(string id, long revision)
        {
            PhysicsScene.Close();
            if (_active != null) {
                _active.Battery.Save(true);
                _active.SubmitDrive(Vector2.zero); _active.StopContinuous();
                _active.Root.SetActive(false); _active.RestorePose();
                var old = NewStatus("inactive", "Robot selection changed; previous controls and actions cleared");
                AtomicWrite(_active.Id + ".json", Encoding.UTF8.GetBytes(JsonUtility.ToJson(old)));
            }
            _active = Array.Find(Robots, r => r.Id == id);
            _revision = revision; _command = null; _session = null; _lastCommandSeq = -1;
            _fresh = false; Array.Clear(_consumed, 0, 4);
            _nextTuningCheck = 0;
            _active.RestorePose(); _active.Physics.enabled = true; _active.Root.SetActive(true); _nextFrame = 0;
            _active.Battery.Selected();
            PhysicsScene.Select(_active.Physics);
            SaveStatus(NewStatus("starting", "Switching actual Unity camera to " + id));
        }

        void ReadTuning(bool force = false)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (_active == null || (!force && now < _nextTuningCheck)) return;
            _nextTuningCheck = now + 0.1;
            try {
                string path = Path.Combine(_directory, _active.Id + "_tuning.json");
                if (!File.Exists(path)) {
                    if (_active.LastTuningBody != null) {
                        _active.ApplyTuning(_active.DefaultTuning.Copy(), 0, "default");
                        _active.LastTuningBody = null;
                    }
                    _active.TuningError = null;
                    return;
                }
                string body = File.ReadAllText(path);
                if (body == _active.LastTuningBody) { _active.TuningError = null; return; }
                if (body.Length > 16384) throw new InvalidDataException("Tuning file too large");
                var config = new TuningFile();
                JsonUtility.FromJsonOverwrite(body, config);
                if (config.robot_id != _active.Id || config.revision < 0 ||
                    !double.IsFinite(config.updated_at) || config.updated_at <= 0 ||
                    string.IsNullOrWhiteSpace(config.tuning_id) || config.tuning_id.Length > 128)
                    throw new InvalidDataException("Invalid tuning metadata");
                _active.NormalizeLegacyTuning(config.values, body);
                _active.ValidateTuning(config.values);
                _active.ApplyTuning(config.values.Copy(), config.revision, config.tuning_id);
                _active.LastTuningBody = body;
                _active.TuningError = null;
            }
            catch (Exception error) {
                _active.TuningError = error is InvalidDataException ? error.Message : "Invalid tuning file";
            }
        }

        public void ConfirmBattleConfiguration(RosterRobot robot)
        {
            if (robot == null || robot != _active) throw new InvalidDataException("WARS blue configuration does not match the selected robot");
            // Start is a transaction boundary, not a normal polling frame. A
            // just-saved profile must be applied before the durable edit lock.
            ReadTuning(true);
            if (!string.IsNullOrEmpty(robot.TuningError)) throw new InvalidDataException("WARS blue tuning: " + robot.TuningError);
            robot.Battery.PollProfile(true);
            string batteryError = robot.Battery.Snapshot().error;
            if (!string.IsNullOrEmpty(batteryError)) throw new InvalidDataException("WARS blue battery: " + batteryError);
        }

        void AtomicWrite(string name, byte[] bytes) {
            string path = Path.Combine(_directory, name), temporary = path + ".player." + _pid + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        void OnApplicationQuit() {
            _quitting = true; if (_active != null) _active.SubmitDrive(Vector2.zero);
            foreach (var robot in Robots) if (robot.Battery != null) robot.Battery.Save(true);
            if (PhysicsScene.Health != null) PhysicsScene.Health.EndScene();
            if (Wars != null) Wars.Flush();
            if (_directory != null) SaveStatus(NewStatus("stopped", "Roster Player exited"));
        }
        void OnDisable() { if (_active != null) _active.SubmitDrive(Vector2.zero); }
        void OnDestroy() {
            if (_target) { _target.Release(); Destroy(_target); }
            if (_pixels) Destroy(_pixels);
        }
        sealed class EncodedFrame { public byte[] bytes; public double milliseconds; }
        RoundResetReceipt ResetForRound(RoundIntent request)
        {
            if (!PhysicsScene.Health.PrepareExplicitRound(request.revision, request.round_id))
                throw new InvalidDataException("New round target health is not durable");
            if (Wars != null && !Wars.PrepareExplicitRound(request))
                throw new InvalidDataException("New round WARS participant checkpoints are not durable");
            PhysicsScene.Close();
            var receipt = new RoundResetReceipt { version = 1, round_revision = request.revision, round_id = request.round_id,
                robot_ids = Array.ConvertAll(Robots, robot => robot.Id), robots = Array.ConvertAll(Robots, robot => robot.ResetForRound()) };
            receipt.target = PhysicsScene.ResetForRound();
            Physics.SyncTransforms();
            receipt.physics_reset_complete = Array.TrueForAll(receipt.robots, robot => robot.complete);
            receipt.target_reset_complete = receipt.target.complete;
            receipt.completed_at = UtcNow();
            _command = null; _session = null; _fresh = false; _lastCommandSeq = -1;
            Array.Clear(_consumed, 0, _consumed.Length);
            return receipt;
        }
#pragma warning disable CS0649
        [Serializable] sealed class CaptureSettings { public double fps; public int width, height, jpeg_quality; }
        [Serializable] sealed class Control {
            public bool stopped;
            public float forward, turn; public long[] weapon_seq; public double[] weapon_updated_at;
            public double updated_at, valid_until; public string session_id, robot_id, battle_id, battle_connection_id; public long seq, selection_revision;
            public long round_revision; public string round_id; public double sent_at;
        }
#pragma warning restore CS0649
        [Serializable] sealed class Selection { public string robot_id; public long revision; public double updated_at; }
        [Serializable] sealed class TuningFile {
            public string robot_id, tuning_id; public long revision = -1;
            public double updated_at = double.NaN; public TuningValues values = new TuningValues();
        }
        [Serializable] sealed class MotorStatus { public float maximum_linear_speed_m_s, maximum_turn_speed_deg_s; }
        [Serializable] sealed class NodePose { public string name; public Vector3 local_position, local_scale, world_position; public Quaternion local_rotation, world_rotation; }
        [Serializable] sealed class FrameStatus {
            public string state, status, mode, source, message, platform, unity_version, robot_id, session_id, capture_pipeline, graphics_device;
            public int pid, width, height, jpeg_quality, jpeg_bytes; public long sequence, command_seq, weapon_cycle_count, selection_revision;
            public long tuning_revision; public string tuning_id, tuning_error; public TuningValues applied_tuning;
            public string physics_mode; public bool simulation_defaults, body_grounded;
            public string physics_error, drive_physics_model; public Quaternion body_rotation; public Vector3 body_position;
            public float[] joint_anchor_error_m; public GroundPhysicsSnapshot[] ground_contacts;
            public float body_mass_kg, body_speed_m_s, drive_torque_nm, physics_fixed_dt_s;
            public float physics_max_motion_rad_s;
            public Vector3 body_linear_velocity_m_s, body_angular_velocity_rad_s, drive_force_n;
            public float[] weapon_measured_rpm, weapon_actual_angle_deg, weapon_requested_angle_deg; public bool[] weapon_settling;
            public float[] weapon_motor_torque_nm;
            public WeaponPhysicsState[] weapon_physics;
            public float[] wheel_radius_m; public bool[] wheel_ground_supported;
            public DebugPhysicsSnapshot debug_scene;
            public ArenaSnapshot arena;
            public BatterySnapshot battery;
            public WarsSnapshot wars;
            public string round_error, round_id; public long round_revision;
            public RoundResetReceipt round_reset;
            public long[] weapon_seq, weapon_event_consumed, weapon_cycle_count_by_slot; public bool[] weapon_busy, weapon_active;
            public float[] weapon_progress_by_slot; public int registered_roster_count, active_robot_count, camera_count;
            public float[] weapon_base_duration_s, weapon_effective_cycle_duration_s;
            public bool running, command_fresh, visual_demo, collision_simulation, keyboard_polling, external_input_allowed_unfocused, application_focused;
            public double updated_at, simulation_seconds, time, capture_target_fps, capture_fps, readback_ms, encode_ms, capture_latency_ms, command_age_seconds;
            public float forward, turn, world_x, world_z, position_x, position_z, heading_deg, weapon_progress;
            public MotorStatus motor_profile; public NodePose[] mechanism_nodes;
        }
    }
    [Serializable]
    public sealed class RosterRobot
    {
        public string Id;
        public GameObject Root;
        public RosterController Control;
        public RobotKeyboardController ChaosInput;
        public Chaos2FlipperPlayer ChaosWeapon;
        public Chaos2VisualDrive ChaosDrive;
        public PhysicsActor Physics;
        [NonSerialized] public RobotBattery Battery;
        public Transform[] Nodes;
        public float CameraScale = 1, TargetHeight = 0.25f;
        [NonSerialized] public long[] Counts = new long[4];
        [NonSerialized] public double[] Started = new double[4];
        [NonSerialized] public TuningValues DefaultTuning, AppliedTuning;
        [NonSerialized] public long TuningRevision;
        [NonSerialized] public string TuningId = "default", TuningError, LastTuningBody;
        double[] _spinSign = new double[4];
        Transform[] _all; Vector3[] _positions, _scales; Quaternion[] _rotations;
        Rigidbody[] _bodies; Vector3[] _bodyPositions; Quaternion[] _bodyRotations;
        public void CachePose() {
            _all = Root.GetComponentsInChildren<Transform>(true);
            _positions = new Vector3[_all.Length]; _scales = new Vector3[_all.Length]; _rotations = new Quaternion[_all.Length];
            for (int i = 0; i < _all.Length; i++) { _positions[i] = _all[i].localPosition; _scales[i] = _all[i].localScale; _rotations[i] = _all[i].localRotation; }
            _bodies = Root.GetComponentsInChildren<Rigidbody>(true);
            _bodyPositions = Array.ConvertAll(_bodies, body => body.transform.position);
            _bodyRotations = Array.ConvertAll(_bodies, body => body.transform.rotation);
        }
        public void RestorePose() {
            if (Physics != null) Physics.ReleasePassiveGripBrakes();
            if (_all == null) return;
            for (int i = 0; i < _all.Length; i++) { _all[i].localPosition = _positions[i]; _all[i].localScale = _scales[i]; _all[i].localRotation = _rotations[i]; }
        }
        public RobotResetState ResetForRound()
        {
            bool wasActive = Root.activeSelf;
            StopForSessionChange(); RestorePose();
            if (!wasActive) Root.SetActive(true);
            StopForSessionChange();
            Array.Clear(Counts, 0, Counts.Length); Array.Clear(Started, 0, Started.Length);
            Physics.ResetForRound();
            for (int i = 0; i < _bodies.Length; i++) {
                var body = _bodies[i];
                body.position = _bodyPositions[i]; body.rotation = _bodyRotations[i];
                body.linearVelocity = Vector3.zero; body.angularVelocity = Vector3.zero;
                body.PublishTransform(); body.WakeUp();
            }
            var result = new RobotResetState { robot_id = Id, rigidbody_count = _bodies.Length,
                body_position = Physics.Body.position, body_rotation = Physics.Body.rotation,
                weapon_actual_angle_deg = Physics.ActualAngle(), weapon_active = new bool[4] };
            for (int i = 0; i < _bodies.Length; i++) {
                result.max_position_error_m = Mathf.Max(result.max_position_error_m, Vector3.Distance(_bodies[i].position, _bodyPositions[i]));
                result.max_rotation_error_deg = Mathf.Max(result.max_rotation_error_deg, Quaternion.Angle(_bodies[i].rotation, _bodyRotations[i]));
                result.max_linear_speed_m_s = Mathf.Max(result.max_linear_speed_m_s, _bodies[i].linearVelocity.magnitude);
                result.max_angular_speed_rad_s = Mathf.Max(result.max_angular_speed_rad_s, _bodies[i].angularVelocity.magnitude);
            }
            for (int slot = 0; slot < 4; slot++) result.weapon_active[slot] = Active(slot);
            result.complete = result.max_position_error_m < .0001f && result.max_rotation_error_deg < .1f
                && result.max_linear_speed_m_s == 0 && result.max_angular_speed_rad_s == 0
                && Array.TrueForAll(result.weapon_active, active => !active);
            if (!wasActive) Root.SetActive(false);
            return result;
        }
        public Vector2 Drive => Control != null ? Control.DriveCommand : ChaosInput.DriveCommand;
        public float LinearSpeed => Control != null ? Control.MaximumLinearSpeed : ChaosDrive.MotorProfile.MaximumLinearSpeed;
        public float TurnSpeed => Control != null ? Control.MaximumTurnSpeed : ChaosDrive.MotorProfile.MaximumTurnSpeed;
        public void SubmitDrive(Vector2 command) { if (Control != null) Control.SubmitDrive(command); else if (ChaosInput != null) ChaosInput.SubmitDrive(command); }
        public bool Trigger(int slot) => Physics != null && Physics.GripMode && Physics.IsGripSlot(slot) ? Physics.TriggerGrip(slot)
            : Control != null ? Control.TriggerSlot(slot) : ChaosInput.TriggerWeapon(slot);
        public bool Busy(int slot) => Physics != null && Physics.GripMode && Physics.IsGripSlot(slot) ? false
            : (Control != null ? Control.Slots[slot] != null && !Control.Slots[slot].Continuous && Control.Slots[slot].Active : slot == 0 && ChaosWeapon.IsBusy)
                || (Physics != null && Physics.Settling(slot));
        public bool Active(int slot) => Physics != null && Physics.GripMode && Physics.IsGripSlot(slot) ? Physics.GripRequestedFor(slot)
            : (Control != null ? Control.Slots[slot] != null && Control.Slots[slot].Active : slot == 0 && ChaosWeapon.IsBusy) || Busy(slot);
        public float Duration(int slot) => Control != null ? Control.Slots[slot] != null ? Control.Slots[slot].Duration : 1 : ChaosWeapon.Clip.length;
        public bool IsSpin(int slot) => Control != null && Control.Slots[slot] != null && Control.Slots[slot].Node != null && Control.Slots[slot].Continuous;
        public bool IsCycle(int slot) => Control != null
            ? Control.Slots[slot] != null && Control.Slots[slot].Node != null && !Control.Slots[slot].Continuous
            : slot == 0;
        public float BaseDuration(int slot) => IsCycle(slot) ? Duration(slot) : 0;
        public float Progress(int slot) => !Busy(slot) ? 0 : Control != null
            ? Mathf.Clamp01(Control.Slots[slot].Time / Control.Slots[slot].Duration) : ChaosWeapon.NormalizedProgress;
        public TuningValues CreateDefaultTuning() {
            // API settings retain the canonical resource doubles. Reading a
            // float physical-controller speed back into this object would turn
            // 1.2 into 1.2000000476837158 and fail exact settings confirmation.
            var row = RuntimeRoster.Load().Find(Id);
            var defaults = new TuningValues { drive_speed_m_s = row.drive_speed_m_s, turn_speed_deg_s = row.turn_speed_deg_s,
                weapon_rpm = new double[4], weapon_cycle_speed = row.weapon_cycle_speed != null ? (double[])row.weapon_cycle_speed.Clone() : new[] { 1d, 1d, 1d, 1d },
                weapon_grip_force_n = row.weapon_grip_force_n != null ? (double[])row.weapon_grip_force_n.Clone() : new[] { Id == "razer" ? 1000d : 0d, 0d, 0d, 0d } };
            for (int i = 0; i < 4; i++) if (IsSpin(i)) defaults.weapon_rpm[i] = row.weapon_rpm[i];
            return defaults;
        }
        public void InitializeTuning() {
            if (ChaosDrive != null) ChaosDrive.MotorProfile = UnityEngine.Object.Instantiate(ChaosDrive.MotorProfile);
            var defaults = CreateDefaultTuning();
            for (int i = 0; i < 4; i++) if (IsSpin(i)) {
                double original = Control.Slots[i].Amplitude;
                _spinSign[i] = original < 0 ? -1 : 1;
            }
            DefaultTuning = defaults; ApplyTuning(defaults.Copy(), 0, "default");
        }
        // Old saved profiles predate adjustable grip force. Normalize only the
        // absent field in the parsed object; the user's original JSON and all
        // already-saved parameter values remain untouched. An explicit null is
        // invalid and must still reach the normal validator unchanged.
        public void NormalizeLegacyTuning(TuningValues values, string originalJson) {
            if (values != null && values.weapon_grip_force_n == null
                && originalJson != null && !originalJson.Contains("\"weapon_grip_force_n\""))
                values.weapon_grip_force_n = (double[])DefaultTuning.weapon_grip_force_n.Clone();
        }
        public void ValidateTuning(TuningValues values) {
            if (values == null || !InRange(values.drive_speed_m_s, 0, 5) || !InRange(values.turn_speed_deg_s, 0, 360) ||
                values.weapon_rpm == null || values.weapon_rpm.Length != 4 ||
                values.weapon_cycle_speed == null || values.weapon_cycle_speed.Length != 4 ||
                values.weapon_grip_force_n == null || values.weapon_grip_force_n.Length != 4)
                throw new InvalidDataException("Invalid tuning values");
            for (int i = 0; i < 4; i++) {
                double rpm = values.weapon_rpm[i], speed = values.weapon_cycle_speed[i];
                if (!InRange(rpm, 0, 600) || (!IsSpin(i) && rpm != 0) ||
                    !InRange(speed, 0.25, 4) || (!IsCycle(i) && speed != 1) ||
                    !InRange(values.weapon_grip_force_n[i], 0, 5000) || ((Physics == null || !Physics.IsGripSlot(i)) && values.weapon_grip_force_n[i] != 0))
                    throw new InvalidDataException("Invalid tuning slot " + i);
            }
        }
        static bool InRange(double value, double minimum, double maximum) => double.IsFinite(value) && value >= minimum && value <= maximum;
        public void ApplyTuning(TuningValues values, long revision, string tuningId) {
            if (Control != null) {
                Control.MaximumLinearSpeed = (float)values.drive_speed_m_s;
                Control.MaximumTurnSpeed = (float)values.turn_speed_deg_s;
                for (int i = 0; i < 4; i++) {
                    if (IsSpin(i)) Control.Slots[i].Amplitude = (float)(_spinSign[i] * values.weapon_rpm[i] * 6d);
                    if (IsCycle(i)) Control.Slots[i].CycleSpeed = (float)values.weapon_cycle_speed[i];
                }
            } else {
                ChaosDrive.MotorProfile.MaximumLinearSpeed = (float)values.drive_speed_m_s;
                ChaosDrive.MotorProfile.MaximumTurnSpeed = (float)values.turn_speed_deg_s;
                ChaosWeapon.PlaybackSpeed = (float)values.weapon_cycle_speed[0];
            }
            AppliedTuning = values; TuningRevision = revision; TuningId = tuningId;
        }
        public void StopContinuous() {
            if (Physics != null) Physics.ReleaseGrip();
            if (Control == null) return;
            foreach (var slot in Control.Slots) if (slot != null && slot.Continuous) slot.Active = false;
        }
        public void StopForSessionChange() {
            SubmitDrive(Vector2.zero);
            StopContinuous();
            if (Control != null) {
                foreach (var slot in Control.Slots) {
                    if (slot == null) continue;
                    slot.Active = false; slot.Time = 0; slot.DesiredAngle = 0;
                }
            } else if (ChaosWeapon != null) {
                // This player drives the hidden complete-clip target. The
                // visible flipper/body still returns through its physical PD.
                ChaosWeapon.CancelForExternalSession();
            }
        }
    }

    [Serializable]
    public sealed class TuningValues
    {
        public double drive_speed_m_s = double.NaN, turn_speed_deg_s = double.NaN;
        public double[] weapon_rpm, weapon_cycle_speed, weapon_grip_force_n;
        public TuningValues Copy() => new TuningValues { drive_speed_m_s = drive_speed_m_s,
            turn_speed_deg_s = turn_speed_deg_s, weapon_rpm = (double[])weapon_rpm.Clone(),
            weapon_cycle_speed = (double[])weapon_cycle_speed.Clone(), weapon_grip_force_n = (double[])weapon_grip_force_n.Clone() };
    }

}
