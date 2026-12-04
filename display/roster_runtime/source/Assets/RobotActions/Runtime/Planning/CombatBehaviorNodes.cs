using System;
using Unity.Behavior;
using Unity.Properties;
using UnityEngine;

namespace DGRobotWar.Actions
{
    public enum CombatBranch { Halt, Inverted, Hazard, Recovery, LowEnergy, Grip, Plan }

    [Serializable, GeneratePropertyBag]
    [NodeDescription(name: "Combat reactive priority", description: "Rechecks halt, recovery and tactical branches every tick.",
        category: "Robot Actions", id: "51df57ecf23c4b89b4c9d2e668a10844")]
    public partial class CombatPriorityNode : Composite
    {
        [NonSerialized] int _active = -1;
        protected override Status OnStart() { _active = -1; return Status.Running; }

        protected override Status OnUpdate()
        {
            HybridTactics tactics = GameObject.GetComponent<HybridTactics>();
            if (tactics == null || tactics.Brain == null) return Status.Failure;
            int next = -1;
            for (int index = 0; index < Children.Count; index++) {
                if (Children[index] is CombatBranchNode branch && branch.Eligible(tactics.Brain)) {
                    next = index; break;
                }
            }
            if (next != _active) {
                if (_active >= 0) EndNode(Children[_active]);
                _active = next;
                if (_active >= 0) StartNode(Children[_active]);
            }
            return Status.Running;
        }
    }

    [Serializable, GeneratePropertyBag]
    [NodeDescription(name: "Combat branch", description: "Applies a direct priority or invokes the GOAP resolver.",
        category: "Robot Actions", id: "c81b6806b88c4fb99a7ae7f2ca2e85eb")]
    public partial class CombatBranchNode : Unity.Behavior.Action
    {
        [SerializeField] public CombatBranch Branch;

        public bool Eligible(RobotBrain brain)
        {
            CombatObservation observation = brain.Observation;
            switch (Branch) {
                case CombatBranch.Halt: return !brain.Running || observation == null || !observation.ControlAllowed
                    || !observation.RoundReady || !observation.HasTarget || observation.TargetDestroyed;
                case CombatBranch.Inverted: return !observation.Upright;
                case CombatBranch.Hazard: return brain.HazardAhead;
                case CombatBranch.Recovery: return brain.Stuck;
                case CombatBranch.LowEnergy: return observation.EnergyFraction <= brain.Profile.LowEnergyFraction;
                case CombatBranch.Grip: return brain.Profile.Archetype == RobotArchetype.Crusher && observation.HasGrip;
                default: return true;
            }
        }

        protected override Status OnStart() => Apply();
        protected override Status OnUpdate() => Apply();

        Status Apply()
        {
            HybridTactics tactics = GameObject.GetComponent<HybridTactics>();
            if (tactics == null || tactics.Brain == null) return Status.Failure;
            tactics.ActiveBranch = Branch.ToString();
            switch (Branch) {
                case CombatBranch.Halt: tactics.Direct(CombatIntent.Idle); break;
                case CombatBranch.Inverted:
                    tactics.Direct(tactics.Brain.Profile.CanSelfRight ? CombatIntent.SelfRight : CombatIntent.Idle); break;
                case CombatBranch.Hazard: tactics.Direct(CombatIntent.EvadeHazard); break;
                case CombatBranch.Recovery: tactics.Direct(CombatIntent.Recover); break;
                case CombatBranch.LowEnergy: tactics.LowEnergy(); break;
                case CombatBranch.Grip: tactics.Grip(); break;
                default: tactics.Plan(); break;
            }
            return Status.Running;
        }
    }
}
