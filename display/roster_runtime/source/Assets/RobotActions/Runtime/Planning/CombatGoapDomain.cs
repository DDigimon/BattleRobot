using System;
using System.Collections.Generic;
using System.Linq;
using CrashKonijn.Agent.Core;
using CrashKonijn.Agent.Runtime;
using CrashKonijn.Goap.Core;
using CrashKonijn.Goap.Runtime;
using CrashKonijn.Goap.Resolver;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace DGRobotWar.Actions
{
    // The domain and sensor values belong to this game. Graph search and native
    // job execution are provided by the pinned CrashKonijn GOAP package.
    public sealed class CombatGoal : GoalBase { }

    public sealed class CombatActionData : IActionData
    {
        public ITarget Target { get; set; }
    }

    public sealed class CombatGoapAction : GoapActionBase<CombatActionData>
    {
        public CombatIntent Intent { get; private set; }

        public CombatGoapAction Configure(CombatIntent intent, ICondition[] conditions, IEffect[] effects, float cost)
        {
            Intent = intent;
            SetConfig(new ActionConfig {
                Name = intent.ToString(), ClassType = GetType().AssemblyQualifiedName,
                Conditions = conditions, Effects = effects, BaseCost = cost,
                RequiresTarget = false, ValidateTarget = false,
                ValidateConditions = true, Properties = new EmptyActionProperties()
            });
            return this;
        }

        // Supports use with an AgentBehaviour as well as our explicitly ticked
        // planner. The shared action never stores per-agent mutable state.
        public override IActionRunState Perform(IMonoAgent agent, CombatActionData data, IActionContext context)
        {
            RobotBrain brain = agent.Transform.GetComponent<RobotBrain>();
            if (brain == null || !brain.Running) return ActionRunState.Stop;
            brain.SetIntent(Intent);
            return brain.IntentComplete ? ActionRunState.Completed : ActionRunState.Continue;
        }
    }

    public sealed class CombatGoapPlanner : IDisposable
    {
        readonly RobotBrain _brain;
        readonly CombatGoal _goal;
        readonly CombatGoapAction[] _actions;
        readonly GraphResolver _resolver;
        readonly IConditionBuilder _conditionBuilder;
        readonly IExecutableBuilder _executableBuilder;
        readonly IEnabledBuilder _enabledBuilder;
        readonly IPositionBuilder _positionBuilder;
        readonly ICostBuilder _costBuilder;
        readonly Dictionary<string, bool> _facts = new Dictionary<string, bool>();
        bool _disposed;

        public int ResolveCount { get; private set; }
        public string[] LastPlan { get; private set; } = Array.Empty<string>();

        public CombatGoapPlanner(RobotBrain brain)
        {
            _brain = brain;
            var target = new WorldKey("TargetAvailable");
            var window = new WorldKey("AttackWindow");
            var spin = new WorldKey("WeaponReady");
            var struck = new WorldKey("AttackPerformed");
            ICondition Need(IWorldKey key) => new ValueCondition(key, Comparison.GreaterThanOrEqual, 1);
            IEffect Gain(IWorldKey key) => new Effect { WorldKey = key, Increase = true };
            _goal = new CombatGoal();
            _goal.SetConfig(new GoalConfig(typeof(CombatGoal)) {
                BaseCost = 1, Conditions = new List<ICondition> { Need(struck) }
            });
            _actions = new[] {
                new CombatGoapAction().Configure(CombatIntent.Attack,
                    new[] { Need(target), Need(window), Need(spin) }, new[] { Gain(struck) }, 1),
                new CombatGoapAction().Configure(CombatIntent.Approach,
                    new[] { Need(target) }, new[] { Gain(window) }, 2),
                new CombatGoapAction().Configure(CombatIntent.Flank,
                    new[] { Need(target) }, new[] { Gain(window) }, 3),
                new CombatGoapAction().Configure(CombatIntent.SpinUp,
                    new[] { Need(target) }, new[] { Gain(spin) }, 1)
            };
            var nodes = new IConnectable[] { _goal }.Concat(_actions).ToArray();
            _resolver = new GraphResolver(nodes, new KeyResolver());
            _conditionBuilder = _resolver.GetConditionBuilder();
            _executableBuilder = _resolver.GetExecutableBuilder();
            _enabledBuilder = _resolver.GetEnabledBuilder();
            _positionBuilder = _resolver.GetPositionBuilder();
            _costBuilder = _resolver.GetCostBuilder();
        }

        public CombatIntent Resolve(bool allowFlank = true)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CombatGoapPlanner));
            CombatObservation observation = _brain.Observation;
            _facts["TargetAvailable"] = observation.HasTarget && !observation.TargetDestroyed;
            _facts["AttackWindow"] = _brain.AttackWindow;
            _facts["WeaponReady"] = !_brain.NeedsSpinUp;
            // A completed attack is an event consumed by the action executor,
            // never a fabricated target HP or a persistent "already won" fact.
            _facts["AttackPerformed"] = false;
            _conditionBuilder.Clear();
            _executableBuilder.Clear();
            _enabledBuilder.Clear();
            _positionBuilder.Clear();
            _costBuilder.Clear();
            foreach (var node in new IConnectable[] { _goal }.Concat(_actions)) {
                foreach (ICondition condition in node.Conditions)
                    _conditionBuilder.SetConditionMet(condition, _facts[condition.WorldKey.Name]);
                _positionBuilder.SetPosition(node, observation.Position);
            }
            foreach (CombatGoapAction action in _actions) {
                bool executable = action.Conditions.All(condition => _facts[condition.WorldKey.Name]);
                _executableBuilder.SetExecutable(action, executable);
                bool enabled = (action.Intent != CombatIntent.SpinUp || _brain.Profile.SpinSlot >= 0)
                    && (action.Intent != CombatIntent.Flank || allowFlank);
                _enabledBuilder.SetEnabled(action, enabled);
                float cost = action.Config.BaseCost;
                // Alternatives produce the same positioning fact. The GOAP
                // resolver chooses their cost, including machine personality.
                if (action.Intent == CombatIntent.Approach)
                    cost += Mathf.Clamp01(_brain.Profile.FlankBias) * 3;
                if (action.Intent == CombatIntent.Flank)
                    cost += (1 - Mathf.Clamp01(_brain.Profile.FlankBias)) * 3;
                _costBuilder.SetCost(action, cost);
            }
            ResolveCount++;
            // Complete() owns/disposes all TempJob arrays, including error-free
            // empty results, as specified by CrashKonijn ResolveHandle.
            JobResult result = _resolver.StartResolve(new RunData {
                StartIndex = new NativeArray<int>(new[] { _resolver.GetIndex(_goal) }, Allocator.TempJob),
                AgentPosition = observation.Position,
                IsEnabled = new NativeArray<bool>(_enabledBuilder.Build(), Allocator.TempJob),
                IsExecutable = new NativeArray<bool>(_executableBuilder.Build(), Allocator.TempJob),
                ConditionsMet = new NativeArray<bool>(_conditionBuilder.Build(), Allocator.TempJob),
                Positions = new NativeArray<float3>(_positionBuilder.Build(), Allocator.TempJob),
                Costs = new NativeArray<float>(_costBuilder.Build(), Allocator.TempJob),
                DistanceMultiplier = 0
            }).Complete();
            LastPlan = result.Actions.OfType<CombatGoapAction>().Select(action => action.Intent.ToString()).ToArray();
            return result.Actions.FirstOrDefault() is CombatGoapAction next ? next.Intent : CombatIntent.Idle;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _resolver.Dispose();
        }
    }
}
