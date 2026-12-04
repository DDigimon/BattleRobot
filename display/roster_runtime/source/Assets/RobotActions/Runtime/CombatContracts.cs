using System;
using UnityEngine;

namespace DGRobotWar.Actions
{
    public enum CombatIntent { Idle, Approach, Flank, SpinUp, Attack, Retreat, Recover, Hold, ReleaseGrip, SelfRight, EvadeHazard }
    public enum RobotArchetype { Flipper, Lifter, VerticalSpinner, HorizontalSpinner, Crusher, HammerSaw, Hammer }

    [Serializable]
    public sealed class RobotProfile
    {
        public string Id;
        public RobotArchetype Archetype;
        public int SpinSlot = -1, AttackSlot;
        // AttackRange is the additional gap between conservative body footprints, in metres.
        public float AttackRange = .15f, AttackAngleDeg = 18, ReactionSeconds = .15f;
        public float SpinReadyRpm = 200, HoldSeconds = 2, RetreatSeconds = .65f;
        public float FlankBias = .6f, LowEnergyFraction = .12f, StuckSeconds = 1.5f;
        public bool CanSelfRight;
        public float LeadSeconds = .2f, TurnGain = 2, MaxThrottle = 1;
        public float RecoverSeconds = 1.2f, AttackTimeout = 6, WeaponRetrySeconds = .25f;
    }

    [Serializable]
    public sealed class CombatObservation
    {
        public Vector3 Position, Forward = Vector3.forward, Velocity, AngularVelocity;
        public Vector3 TargetPosition, TargetForward = Vector3.back, TargetVelocity;
        public float SelfRadius = .5f, TargetRadius = .5f, EnergyFraction = 1;
        // Directional support gap for attack alignment; safety radii are not weapon reach.
        public float AttackGap;
        public bool HasTarget, Grounded, Upright, TargetDestroyed, HasGrip, ControlAllowed, RoundReady;
        public bool[] WeaponActive = new bool[4], WeaponBusy = new bool[4];
        public float[] WeaponRpm = new float[4], WeaponTargetRpm = new float[4];

        public bool Finite => Valid(Position) && Valid(Forward) && Forward.sqrMagnitude > .0001f
            && Valid(Velocity) && Valid(AngularVelocity) && (!HasTarget || (Valid(TargetPosition) && Valid(TargetForward) && Valid(TargetVelocity) && float.IsFinite(AttackGap)))
            && float.IsFinite(SelfRadius) && SelfRadius > 0 && float.IsFinite(TargetRadius) && TargetRadius > 0
            && float.IsFinite(EnergyFraction) && EnergyFraction >= 0 && EnergyFraction <= 1
            && WeaponActive != null && WeaponActive.Length == 4 && WeaponBusy != null && WeaponBusy.Length == 4
            && WeaponRpm != null && WeaponRpm.Length == 4 && Array.TrueForAll(WeaponRpm, float.IsFinite)
            && WeaponTargetRpm != null && WeaponTargetRpm.Length == 4 && Array.TrueForAll(WeaponTargetRpm, float.IsFinite);
        static bool Valid(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    }

    // An adapter is the only owner of the existing drive/weapon path. It must
    // preserve battery, round, damage and human-input arbitration rules.
    public abstract class CombatPort : MonoBehaviour
    {
        public abstract string RobotId { get; }
        public abstract CombatObservation Read();
        public abstract bool TryAcquire(string sessionId);
        public abstract void Release();
        public abstract void Drive(Vector2 command);
        public abstract bool Trigger(int slot);
        public abstract bool IsSafe(Vector3 worldPosition);
    }

    public static class RobotProfiles
    {
        [Serializable] sealed class Catalogue { public int schema_version; public RobotProfile[] robots; }
        static RobotProfile[] cached;
        static readonly System.Collections.Generic.Dictionary<string, RobotProfile> custom = new System.Collections.Generic.Dictionary<string, RobotProfile>();
        public static void RegisterCustom(RobotProfile profile) { Validate(profile); custom[profile.Id] = profile; }
        public static void RemoveCustom(string id) { custom.Remove(id); }
        public static RobotProfile[] All
        {
            get
            {
                if (cached != null) return cached;
                TextAsset resource = Resources.Load<TextAsset>("robot_actions_profiles");
                if (resource == null) throw new InvalidOperationException("Missing robot_actions_profiles resource");
                var catalogue = JsonUtility.FromJson<Catalogue>(resource.text);
                if (catalogue == null || catalogue.schema_version != 1 || catalogue.robots == null)
                    throw new InvalidOperationException("Invalid robot actions profile catalogue");
                var ids = new System.Collections.Generic.HashSet<string>();
                foreach (RobotProfile profile in catalogue.robots)
                {
                    Validate(profile);
                    if (!ids.Add(profile.Id)) throw new InvalidOperationException("Duplicate robot profile: " + profile.Id);
                }
                return cached = catalogue.robots;
            }
        }
        public static RobotProfile Find(string id)
        {
            if (custom.TryGetValue(id, out var registered)) return registered;
            foreach (var profile in All) if (profile.Id == id) return profile;
            throw new ArgumentException("No combat profile for robot: " + id);
        }
        public static void Validate(RobotProfile p)
        {
            if (p == null || string.IsNullOrEmpty(p.Id) || !Enum.IsDefined(typeof(RobotArchetype), p.Archetype)
                || p.SpinSlot < -1 || p.SpinSlot > 3 || p.AttackSlot < 0 || p.AttackSlot > 3
                || !Positive(p.AttackRange) || !Positive(p.AttackAngleDeg) || p.AttackAngleDeg > 90
                || !Positive(p.ReactionSeconds) || !Positive(p.RetreatSeconds) || !Positive(p.StuckSeconds)
                || !Positive(p.HoldSeconds) || !Positive(p.RecoverSeconds) || !Positive(p.AttackTimeout)
                || !Positive(p.WeaponRetrySeconds) || !Positive(p.TurnGain)
                || !float.IsFinite(p.SpinReadyRpm) || p.SpinReadyRpm < 0 || !float.IsFinite(p.LeadSeconds) || p.LeadSeconds < 0
                || !float.IsFinite(p.MaxThrottle) || p.MaxThrottle <= 0 || p.MaxThrottle > 1
                || !float.IsFinite(p.LowEnergyFraction) || p.LowEnergyFraction < 0 || p.LowEnergyFraction > 1
                || !float.IsFinite(p.FlankBias) || p.FlankBias < 0 || p.FlankBias > 1)
                throw new ArgumentException("Invalid robot combat profile: " + (p == null ? "null" : p.Id));
        }
        static bool Positive(float value) => float.IsFinite(value) && value > 0;
    }
}
