#if UNITY_EDITOR
using UnityEngine;

namespace DGRobotWar.Actions.Tests
{
    // Deterministic command/sensor fixture. This is deliberately not a damage or
    // rigidbody simulation; physical tuning is validated in the actual arena.
    public sealed class ScenarioCombatPort : CombatPort
    {
        public string Id = "chaos2";
        public CombatObservation State = new CombatObservation();
        public Vector2 LastDrive;
        public int[] TriggerCounts = new int[4];
        public int Releases, HazardDriveViolations;
        public bool PermitOwnership = true, FreezePosition;
        public bool HazardEverywhere;
        public RobotProfile Profile;
        readonly float[] cycles = new float[4];
        bool acquired;
        public override string RobotId => Id;
        public void Configure(string id)
        {
            Id = id; Profile = RobotProfiles.Find(id);
            State = new CombatObservation {
                Forward = Vector3.forward, TargetForward = Vector3.back,
                TargetPosition = new Vector3(0, 0, 3), HasTarget = true,
                Grounded = true, Upright = true, ControlAllowed = true, RoundReady = true,
                SelfRadius = .4f, TargetRadius = .4f, EnergyFraction = 1, AttackGap = 2.2f
            };
            if (Profile.SpinSlot >= 0) State.WeaponTargetRpm[Profile.SpinSlot] = Profile.SpinReadyRpm / .6f;
        }
        public override CombatObservation Read() {
            State.AttackGap = CombatSteering.Distance(State.Position, State.TargetPosition) - .8f;
            return State;
        }
        public override bool TryAcquire(string sessionId) => acquired = PermitOwnership;
        public override void Release() { acquired = false; LastDrive = Vector2.zero; State.HasGrip = false;
            for (int slot = 0; slot < 4; slot++) State.WeaponActive[slot] = false;
            Releases++;
        }
        public override void Drive(Vector2 command)
        {
            LastDrive = acquired ? command : Vector2.zero;
            if (HazardEverywhere && Mathf.Abs(LastDrive.y) > .001f) HazardDriveViolations++;
        }
        public override bool Trigger(int slot)
        {
            if (!acquired || !State.ControlAllowed || State.WeaponBusy[slot]) return false;
            TriggerCounts[slot]++;
            if (slot == Profile.SpinSlot) State.WeaponActive[slot] = !State.WeaponActive[slot];
            else if (Profile.Archetype == RobotArchetype.Crusher) {
                State.WeaponActive[slot] = !State.WeaponActive[slot];
                State.HasGrip = State.WeaponActive[slot];
            } else { State.WeaponBusy[slot] = State.WeaponActive[slot] = true; cycles[slot] = Id == "chaos2" ? 3.958333f : 1.35f; }
            return true;
        }
        public override bool IsSafe(Vector3 worldPosition) => !HazardEverywhere
            && Mathf.Abs(worldPosition.x) < 5.5f && Mathf.Abs(worldPosition.z) < 5.5f;
        public void Advance(float dt)
        {
            for (int slot = 0; slot < 4; slot++) {
                if (slot == Profile.SpinSlot) State.WeaponRpm[slot] = Mathf.MoveTowards(State.WeaponRpm[slot],
                    State.WeaponActive[slot] ? State.WeaponTargetRpm[slot] : 0, 800 * dt);
                else if (cycles[slot] > 0) {
                    cycles[slot] -= dt;
                    if (cycles[slot] <= 0) State.WeaponActive[slot] = State.WeaponBusy[slot] = false;
                }
            }
            State.AngularVelocity = Vector3.up * LastDrive.x * Mathf.PI / 2;
            State.Forward = Quaternion.AngleAxis(LastDrive.x * 90 * dt, Vector3.up) * State.Forward;
            State.Velocity = FreezePosition ? Vector3.zero : State.Forward * LastDrive.y * 1.2f;
            State.Position += State.Velocity * dt;
        }
    }
}

#endif
