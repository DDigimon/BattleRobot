using System;
using Unity.Behavior;
using UnityEngine;

namespace DGRobotWar.Actions
{
    // RobotBrain owns this component's clock. Neither BehaviorGraphAgent nor a
    // second AgentBehaviour may race the brain's single command writer.
    [DisallowMultipleComponent]
    public sealed class HybridTactics : MonoBehaviour
    {
        public const string GraphResource = "RobotCombatTactics";
        public RobotBrain Brain { get; private set; }
        public CombatGoapPlanner Planner { get; private set; }
        public string ActiveBranch { get; internal set; } = "Stopped";
        public string TacticalFault { get; private set; }
        public int BehaviorTicks { get; private set; }
        public int RuleTicks { get; private set; }
        BehaviorGraphAgent _agent;
        float _untilPlan;
        bool _initialized;
        bool _lowEnergyStopped;
        bool _postAttack;
        bool _gripReleasePending;
        bool _flankSetupComplete;
        bool _spinFailure;
        bool _spinDisengaged;
        bool _selfRightFailed;

        public void Initialize(RobotBrain brain)
        {
            Shutdown();
            Brain = brain != null ? brain : throw new ArgumentNullException(nameof(brain));
            BehaviorGraph source = brain.Algorithm == CombatAlgorithm.Hybrid ? Resources.Load<BehaviorGraph>(GraphResource) : null;
            if (brain.Algorithm == CombatAlgorithm.Hybrid && source == null) throw new InvalidOperationException(
                "Missing RobotCombatTactics graph. Run Robot Actions/Build tactical graph, " +
                "or DGRobotWar.Actions.Editor.CombatGraphBuilder.Build before building the Player.");
            try {
                if (brain.Algorithm != CombatAlgorithm.Hfsm) Planner = new CombatGoapPlanner(brain);
                if (brain.Algorithm == CombatAlgorithm.Hybrid) {
                    _agent = GetComponent<BehaviorGraphAgent>();
                    if (_agent == null) _agent = gameObject.AddComponent<BehaviorGraphAgent>();
                    _agent.enabled = false;
                    _agent.Graph = source;
                    _agent.Init();
                    if (_agent.Graph == null) throw new InvalidOperationException("Unity Behavior graph initialization failed.");
                    _agent.Graph.Start();
                }
                _initialized = true;
                _untilPlan = 0; _postAttack = false; _lowEnergyStopped = false; _gripReleasePending = false;
                _flankSetupComplete = _spinFailure = _spinDisengaged = _selfRightFailed = false;
                TacticalFault = null;
                BehaviorTicks = RuleTicks = 0;
            } catch { Shutdown(); throw; }
        }

        public void Tick(float deltaTime)
        {
            if (!_initialized) return;
            if (!float.IsFinite(deltaTime) || deltaTime < 0) throw new ArgumentOutOfRangeException(nameof(deltaTime));
            if (_selfRightFailed && Brain.Observation.Upright) {
                _selfRightFailed = false;
                if (!_spinFailure) TacticalFault = null;
            }
            _untilPlan -= deltaTime;
            if (Brain.Algorithm == CombatAlgorithm.Hybrid) {
                BehaviorTicks++;
                _agent.Graph.Tick();
            } else {
                RuleTicks++;
                TickReactiveRules();
            }
        }

        internal void Direct(CombatIntent intent)
        {
            // A setup flank is tried once per attack cycle. Recovery continues
            // with a direct approach rather than returning to the same blocked
            // flank point after its escape manoeuvre.
            if (intent == CombatIntent.Recover) _flankSetupComplete = true;
            if (intent == CombatIntent.SelfRight) {
                if (Brain.Observation.Upright) _selfRightFailed = false;
                if (Brain.Intent == CombatIntent.SelfRight && Brain.IntentComplete && !Brain.Observation.Upright
                    && Brain.IntentElapsed >= Brain.Profile.AttackTimeout) {
                    _selfRightFailed = true;
                    TacticalFault = "Self-right attempt timed out; waiting for recovery or a new AI session.";
                }
                if (_selfRightFailed) intent = CombatIntent.Idle;
            }
            Brain.SetIntent(intent);
            _untilPlan = 0;
        }

        internal void LowEnergy()
        {
            if (_lowEnergyStopped) { Direct(CombatIntent.Idle); return; }
            if (Brain.Intent == CombatIntent.Retreat && Brain.IntentComplete) {
                _lowEnergyStopped = true; Direct(CombatIntent.Idle); return;
            }
            Direct(CombatIntent.Retreat);
        }

        internal void Grip()
        {
            if (_gripReleasePending) {
                Direct(CombatIntent.ReleaseGrip);
                return;
            }
            if (Brain.Intent == CombatIntent.Hold && Brain.IntentElapsed >= Brain.Profile.HoldSeconds) {
                _gripReleasePending = true;
                Direct(CombatIntent.ReleaseGrip);
            } else Direct(CombatIntent.Hold);
        }

        internal void Plan()
        {
            if (Brain.Intent == CombatIntent.Flank && Brain.IntentComplete)
                _flankSetupComplete = true;
            if (Brain.Intent == CombatIntent.SpinUp && Brain.IntentComplete && Brain.NeedsSpinUp
                && Brain.IntentElapsed >= Brain.Profile.AttackTimeout) {
                _spinFailure = true;
                TacticalFault = "Weapon failed to reach operating RPM; disengaging until a new AI session.";
            }
            if (_spinFailure) {
                if (Brain.Intent == CombatIntent.Retreat && Brain.IntentComplete) _spinDisengaged = true;
                Direct(_spinDisengaged ? CombatIntent.Idle : CombatIntent.Retreat);
                return;
            }
            if (_gripReleasePending) {
                _gripReleasePending = false;
                _postAttack = true;
            }
            if (_postAttack) {
                if (Brain.Intent == CombatIntent.Retreat && Brain.IntentComplete) {
                    _postAttack = false; _untilPlan = 0; _flankSetupComplete = false;
                } else { Direct(CombatIntent.Retreat); return; }
            }
            if (Brain.Intent == CombatIntent.Attack && Brain.IntentComplete) {
                _postAttack = true;
                Direct(CombatIntent.Retreat);
                return;
            }
            if (_untilPlan > 0 && !Brain.IntentComplete) return;
            _untilPlan = Mathf.Max(.02f, Brain.Profile.ReactionSeconds);
            if (Brain.Algorithm == CombatAlgorithm.Hfsm) {
                // Deterministic rules select a real UnityHFSM execution state.
                // This mode creates neither a Behavior graph nor a GOAP planner.
                CombatIntent next = Brain.NeedsSpinUp ? CombatIntent.SpinUp
                    : Brain.AttackWindow ? CombatIntent.Attack
                    : !_flankSetupComplete && Brain.Profile.FlankBias >= .55f ? CombatIntent.Flank
                    : CombatIntent.Approach;
                Brain.SetIntent(next);
            } else Brain.SetIntent(Planner.Resolve(!_flankSetupComplete));
        }

        void TickReactiveRules()
        {
            CombatObservation observation = Brain.Observation;
            if (!Brain.Running || !observation.ControlAllowed || !observation.RoundReady
                || !observation.HasTarget || observation.TargetDestroyed) {
                ActiveBranch = "Halt"; Direct(CombatIntent.Idle);
            } else if (!observation.Upright) {
                ActiveBranch = "Inverted"; Direct(Brain.Profile.CanSelfRight ? CombatIntent.SelfRight : CombatIntent.Idle);
            } else if (Brain.HazardAhead) {
                ActiveBranch = "Hazard"; Direct(CombatIntent.EvadeHazard);
            } else if (Brain.Stuck) {
                ActiveBranch = "Recovery"; Direct(CombatIntent.Recover);
            } else if (observation.EnergyFraction <= Brain.Profile.LowEnergyFraction) {
                ActiveBranch = "LowEnergy"; LowEnergy();
            } else if (Brain.Profile.Archetype == RobotArchetype.Crusher && observation.HasGrip) {
                ActiveBranch = "Grip"; Grip();
            } else {
                ActiveBranch = Brain.Algorithm == CombatAlgorithm.Hfsm ? "HfsmRules" : "GoapPlan";
                Plan();
            }
        }

        public void Shutdown()
        {
            _initialized = false;
            if (_agent != null) {
                _agent.End();
                _agent.Graph = null;
                _agent.enabled = false;
            }
            Planner?.Dispose();
            Planner = null;
            ActiveBranch = "Stopped";
        }

        void OnDestroy() => Shutdown();
    }
}
