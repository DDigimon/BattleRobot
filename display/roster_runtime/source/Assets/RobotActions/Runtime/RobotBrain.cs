using System;
using UnityEngine;
using UnityHFSM;

namespace DGRobotWar.Actions
{
    [DefaultExecutionOrder(100)]
    [DisallowMultipleComponent]
    public sealed class RobotBrain : MonoBehaviour
    {
        public CombatPort Port;
        public string ProfileId;
        public bool StartOnEnable;
        public CombatAlgorithm Algorithm = CombatAlgorithm.Hybrid;
        // WARS pauses perception and the HFSM clock while Native physics is frozen.
        public bool ManualClock;
        public RobotProfile Profile { get; private set; }
        public CombatObservation Observation { get; private set; } = new CombatObservation();
        public CombatIntent Intent { get; private set; }
        public bool IntentComplete { get; private set; }
        public float IntentElapsed { get; private set; }
        public bool Running { get; private set; }
        public bool Requested { get; private set; }
        public string LastError { get; private set; }
        public string StatePath => machine == null ? "Uninitialized" : machine.GetActiveHierarchyPath();
        public float DistanceToTarget => CombatSteering.Distance(Observation.Position, Observation.TargetPosition);
        public float SurfaceGap => Observation.AttackGap;
        public bool AttackWindow => Observation.HasTarget && Observation.Upright && !Observation.TargetDestroyed
            && SurfaceGap <= Profile.AttackRange
            && Mathf.Abs(CombatSteering.HeadingError(Observation.Forward, Observation.TargetPosition - Observation.Position)) <= Profile.AttackAngleDeg;
        public bool NeedsSpinUp
        {
            get
            {
                int slot = Profile == null ? -1 : Profile.SpinSlot;
                if (slot < 0 || Mathf.Abs(Observation.WeaponTargetRpm[slot]) < 1) return false;
                float threshold = Mathf.Min(Profile.SpinReadyRpm, Mathf.Abs(Observation.WeaponTargetRpm[slot]) * .7f);
                return !Observation.WeaponActive[slot] || Mathf.Abs(Observation.WeaponRpm[slot]) < threshold;
            }
        }
        public bool HazardAhead { get; private set; }
        public bool Stuck { get; private set; }

        StateMachine<string> machine;
        StateMachine<string, CombatIntent, string> actions;
        HybridTactics tactics;
        CombatIntent requestedIntent;
        string session;
        Vector2 lastDrive;
        Vector3 progressOrigin;
        float stepDelta, progressTime, retryTime;
        bool attackAccepted, acquired;
        int flankSide = 1, recoverAttempts;

        void OnEnable() { if (StartOnEnable) StartAI(); }
        void Update() { if (Requested && !ManualClock) Step(Time.deltaTime); }
        void OnDisable() => StopAI();
        void OnApplicationPause(bool paused) { if (paused) StopAI(); }

        public void StartAI()
        {
            if (Requested) return;
            if (Port == null) throw new InvalidOperationException("RobotBrain requires a CombatPort");
            Profile = RobotProfiles.Find(string.IsNullOrEmpty(ProfileId) ? Port.RobotId : ProfileId);
            if (Profile.Id != Port.RobotId) throw new InvalidOperationException("Profile and robot identity do not match");
            LastError = null; session = "actions-" + Guid.NewGuid().ToString("N");
            Intent = requestedIntent = CombatIntent.Idle;
            IntentElapsed = progressTime = retryTime = 0; Stuck = acquired = attackAccepted = false;
            lastDrive = Vector2.zero; recoverAttempts = 0;
            BuildMachine();
            tactics = GetComponent<HybridTactics>();
            if (tactics == null) tactics = gameObject.AddComponent<HybridTactics>();
            try { tactics.Initialize(this); Requested = true; }
            catch { tactics.Shutdown(); Port.Release(); throw; }
        }

        public void StopAI()
        {
            Requested = Running = false;
            if (tactics != null) tactics.Shutdown();
            if (Port != null && acquired) { Port.Drive(Vector2.zero); Port.Release(); }
            acquired = false; lastDrive = Vector2.zero;
            requestedIntent = CombatIntent.Idle;
            if (machine != null) machine.OnLogic();
        }

        // Public for deterministic scenario tests as well as normal Update.
        public void Step(float deltaSeconds)
        {
            if (!Requested) return;
            if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0) { if (acquired) Port.Drive(Vector2.zero); return; }
            stepDelta = Mathf.Min(deltaSeconds, .1f);
            try
            {
                if (!Port.TryAcquire(session)) { StopAI(); return; }
                acquired = true;
                Observation = Port.Read();
                if (Observation == null || !Observation.Finite) throw new InvalidOperationException("Invalid combat observation");
                Running = Observation.RoundReady && Observation.ControlAllowed;
                if (!Running) { requestedIntent = CombatIntent.Idle; machine.OnLogic(); Port.Drive(Vector2.zero); return; }
                Vector3 ahead = CombatSteering.Ahead(Observation, new Vector2(lastDrive.x, lastDrive.y == 0 ? 1 : lastDrive.y),
                    Observation.SelfRadius + .25f + Observation.Velocity.magnitude * .3f);
                HazardAhead = !Port.IsSafe(ahead);
                TrackProgress();
                IntentElapsed += stepDelta; retryTime -= stepDelta;
                tactics.Tick(stepDelta);
                machine.OnLogic();
            }
            catch (Exception error)
            {
                LastError = error.Message;
                Debug.LogError("Robot AI stopped: " + LastError, this);
                StopAI();
            }
        }

        public void SetIntent(CombatIntent intent)
        {
            if (!Enum.IsDefined(typeof(CombatIntent), intent)) throw new ArgumentOutOfRangeException(nameof(intent));
            requestedIntent = intent;
        }

        void BuildMachine()
        {
            machine = new StateMachine<string>();
            actions = new StateMachine<string, CombatIntent, string>();
            foreach (CombatIntent item in Enum.GetValues(typeof(CombatIntent)))
            {
                CombatIntent captured = item;
                actions.AddState(item, new State<CombatIntent>(onEnter: _ => Enter(captured), onLogic: _ => Execute(captured)));
                actions.AddTransitionFromAny(new Transition<CombatIntent>(default, captured,
                    _ => actions.ActiveStateName != captured && requestedIntent == captured));
            }
            actions.SetStartState(CombatIntent.Idle);
            machine.AddState("Inactive", new State<string>(onEnter: _ => { Intent = CombatIntent.Idle; IntentComplete = true; }));
            machine.AddState("Active", actions);
            machine.AddTransition(new Transition<string>("Inactive", "Active", _ => Running));
            machine.AddTransition(new Transition<string>("Active", "Inactive", _ => !Running));
            machine.SetStartState("Inactive"); machine.Init();
        }

        void Enter(CombatIntent next)
        {
            Intent = next; IntentElapsed = 0; IntentComplete = attackAccepted = false; retryTime = 0;
            if (next == CombatIntent.Recover) { recoverAttempts++; flankSide = (recoverAttempts & 1) == 0 ? 1 : -1; }
            if (next == CombatIntent.Flank) flankSide = Vector3.Cross(Observation.Forward, Observation.TargetPosition - Observation.Position).y >= 0 ? 1 : -1;
        }

        void Execute(CombatIntent intent)
        {
            if (!Running) return;
            Vector2 command = Vector2.zero;
            switch (intent)
            {
                case CombatIntent.Idle:
                    StopSpinners(); ReleaseGrip(); IntentComplete = true; break;
                case CombatIntent.Approach:
                    command = ApproachCommand();
                    IntentComplete = AttackWindow; break;
                case CombatIntent.Flank:
                    Vector3 flank = CombatSteering.FlankPoint(Observation, Profile, flankSide);
                    if (!Port.IsSafe(flank)) flank = CombatSteering.FlankPoint(Observation, Profile, -flankSide);
                    command = CombatSteering.Seek(Observation, flank, Profile);
                    IntentComplete = CombatSteering.Distance(Observation.Position, flank) < .3f || AttackWindow || IntentElapsed >= 3;
                    if (AttackWindow) command = Vector2.zero;
                    break;
                case CombatIntent.SpinUp:
                    if (Profile.SpinSlot >= 0 && Mathf.Abs(Observation.WeaponTargetRpm[Profile.SpinSlot]) >= 1)
                        EnsureSpin(Profile.SpinSlot, true);
                    IntentComplete = !NeedsSpinUp || IntentElapsed >= Profile.AttackTimeout;
                    break;
                case CombatIntent.Attack:
                    command = Attack(); break;
                case CombatIntent.Retreat:
                    ReleaseGrip();
                    command = new Vector2(0, -.65f * Profile.MaxThrottle);
                    IntentComplete = IntentElapsed >= Profile.RetreatSeconds; break;
                case CombatIntent.Recover:
                    ReleaseGrip();
                    command = IntentElapsed < Profile.RecoverSeconds * .55f
                        ? new Vector2(0, -.65f) : new Vector2(flankSide * .8f, 0);
                    IntentComplete = IntentElapsed >= Profile.RecoverSeconds;
                    if (IntentComplete) { Stuck = false; progressOrigin = Observation.Position; progressTime = 0; }
                    break;
                case CombatIntent.EvadeHazard:
                    // Search a safe direction; never blindly reverse off another edge.
                    command = SafeEscape(); IntentComplete = !HazardAhead && IntentElapsed >= .3f; break;
                case CombatIntent.Hold:
                    IntentComplete = !Observation.HasGrip || IntentElapsed >= Profile.HoldSeconds;
                    break;
                case CombatIntent.ReleaseGrip:
                    ReleaseGrip(); IntentComplete = !Observation.WeaponActive[0]; break;
                case CombatIntent.SelfRight:
                    if (Profile.CanSelfRight && !Observation.Upright) Pulse(Profile.AttackSlot);
                    IntentComplete = Observation.Upright || !Profile.CanSelfRight || IntentElapsed >= Profile.AttackTimeout;
                    break;
            }
            ApplySafeDrive(command);
        }

        Vector2 Attack()
        {
            if (!Observation.HasTarget || Observation.TargetDestroyed) { IntentComplete = true; return Vector2.zero; }
            if (Profile.SpinSlot >= 0) EnsureSpin(Profile.SpinSlot, Mathf.Abs(Observation.WeaponTargetRpm[Profile.SpinSlot]) >= 1);
            bool spinnerOnly = Profile.SpinSlot == Profile.AttackSlot;
            if (spinnerOnly)
            {
                IntentComplete = IntentElapsed >= .7f || SurfaceGap > Profile.AttackRange + .4f;
                return NeedsSpinUp ? Vector2.zero : CombatSteering.Seek(Observation, CombatSteering.Intercept(Observation, Profile), Profile);
            }
            if (!attackAccepted && AttackWindow && !Observation.WeaponBusy[Profile.AttackSlot])
            {
                if (Profile.Archetype == RobotArchetype.Crusher)
                    attackAccepted = Observation.WeaponActive[0] || Pulse(0);
                else attackAccepted = Pulse(Profile.AttackSlot);
            }
            if (Profile.Archetype == RobotArchetype.Crusher)
                IntentComplete = Observation.HasGrip || (attackAccepted && IntentElapsed >= 1.25f);
            else IntentComplete = attackAccepted && !Observation.WeaponBusy[Profile.AttackSlot] && IntentElapsed >= .2f;
            if (IntentElapsed >= Profile.AttackTimeout) IntentComplete = true;
            // Front lifters need to enter under the opponent rather than stop
            // outside their approximate trigger envelope. Creep is still sent
            // through finite traction and the same arena safety checks.
            bool frontContact = Profile.Archetype == RobotArchetype.Flipper || Profile.Archetype == RobotArchetype.Lifter;
            if ((AttackWindow || attackAccepted) && frontContact && SurfaceGap > -.03f && !IntentComplete) {
                Vector2 creep = ApproachCommand();
                if (Mathf.Abs(CombatSteering.HeadingError(Observation.Forward,
                    Observation.TargetPosition - Observation.Position)) <= Profile.AttackAngleDeg)
                    creep.y = .18f * Profile.MaxThrottle;
                return creep;
            }
            return AttackWindow || attackAccepted ? Vector2.zero : ApproachCommand();
        }

        Vector2 ApproachCommand()
        {
            Vector2 command = CombatSteering.Seek(Observation, CombatSteering.Intercept(Observation, Profile), Profile);
            if (SurfaceGap <= Profile.AttackRange) command.y = 0;
            return command;
        }

        bool Pulse(int slot)
        {
            if (retryTime > 0 || !Observation.ControlAllowed) return false;
            retryTime = Profile.WeaponRetrySeconds;
            return Port.Trigger(slot);
        }
        void EnsureSpin(int slot, bool enabled)
        {
            if (slot >= 0 && Observation.WeaponActive[slot] != enabled) Pulse(slot);
        }
        void StopSpinners() { if (Profile.SpinSlot >= 0) EnsureSpin(Profile.SpinSlot, false); }
        void ReleaseGrip() { if (Profile.Archetype == RobotArchetype.Crusher && Observation.WeaponActive[0]) Pulse(0); }

        Vector2 SafeEscape()
        {
            float radius = Observation.SelfRadius + .4f;
            Vector3 forward = CombatSteering.Planar(Observation.Forward).normalized;
            if (Port.IsSafe(Observation.Position - forward * radius)) return new Vector2(0, -.5f);
            Vector3 left = Quaternion.AngleAxis(-65, Vector3.up) * forward;
            Vector3 right = Quaternion.AngleAxis(65, Vector3.up) * forward;
            bool leftSafe = Port.IsSafe(Observation.Position + left * radius);
            bool rightSafe = Port.IsSafe(Observation.Position + right * radius);
            return new Vector2(leftSafe ? -.75f : rightSafe ? .75f : 0, 0);
        }
        void ApplySafeDrive(Vector2 command)
        {
            if (!Observation.Grounded || !Observation.Upright || !Observation.HasTarget || Observation.TargetDestroyed)
                command = Vector2.zero;
            if (Mathf.Abs(command.y) > .001f)
            {
                float lookahead = Observation.SelfRadius + .2f + Observation.Velocity.magnitude * .35f;
                Vector3 immediate = Observation.Position + CombatSteering.Planar(Observation.Forward).normalized * Mathf.Sign(command.y) * lookahead;
                if (!Port.IsSafe(immediate) || !Port.IsSafe(CombatSteering.Ahead(Observation, command, lookahead))) command.y = 0;
            }
            lastDrive = new Vector2(Mathf.Clamp(command.x, -1, 1), Mathf.Clamp(command.y, -1, 1));
            Port.Drive(lastDrive);
        }
        void TrackProgress()
        {
            if (lastDrive.y == 0 || !Observation.Grounded || Intent == CombatIntent.Hold)
            { progressTime = 0; progressOrigin = Observation.Position; return; }
            progressTime += stepDelta;
            if (CombatSteering.Distance(Observation.Position, progressOrigin) >= .12f)
            { progressTime = 0; progressOrigin = Observation.Position; Stuck = false; }
            else if (progressTime >= Profile.StuckSeconds) Stuck = true;
        }
    }
}
