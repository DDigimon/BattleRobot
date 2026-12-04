using System;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    [DefaultExecutionOrder(-200)]
    public sealed class PhysicsActor : MonoBehaviour
    {
        public Rigidbody Body;
        public PhysicsWeapon[] Weapons;
        public PhysicsWheel[] Wheels;
        public Vector3 LocalForward = Vector3.left;
        public Vector3 LocalUp = Vector3.up;
        public Transform GhostFlipper;
        public Transform[] ActuatorNodes;
        public LinkageSample[] LinkageSamples;
        public PhysicsContactProbe ChassisProbe;
        [NonSerialized] public RosterRobot Robot;
        [NonSerialized] public PhysicsDebugScene Scene;
        [NonSerialized] public RobotBattery Battery;
        [NonSerialized] public WarsBattleRuntime Battle;
        [NonSerialized] public string BattleSide;
        public bool Grounded;
        public Vector3 DriveForce;
        public float DriveTorque;
        public bool GripRequested;
        float _gripTarget;
        float _driveIntegral, _yawIntegral;

        public bool IsGripSlot(int slot) => (Robot != null && Robot.Id == "razer" && slot == 0)
            || (Weapons != null && Array.Exists(Weapons, w => w.Slot == slot && w.Grip));
        public bool GripMode => Weapons != null && Array.Exists(Weapons, w => IsGripSlot(w.Slot)) && Scene != null && Scene.Enabled;
        public bool GripRequestedFor(int slot) => Robot != null && Robot.Id == "razer" && slot == 0 ? GripRequested
            : Weapons != null && Array.Exists(Weapons, w => w.Slot == slot && w.GripActive);

        void OnEnable()
        {
            GripRequested = false; _gripTarget = 0;
            _driveIntegral = _yawIntegral = 0;
            foreach (var weapon in Weapons) weapon.SpinIntegral = 0;
            foreach (var body in GetComponentsInChildren<Rigidbody>(true)) {
                // maxAngularVelocity is not serialized in the scene. Reapply
                // the reviewed limit after native Rigidbody activation.
                body.maxAngularVelocity = 100;
                body.position = body.transform.position; body.rotation = body.transform.rotation;
                body.linearVelocity = Vector3.zero; body.angularVelocity = Vector3.zero; body.WakeUp();
            }
            var colliders = GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
                for (int j = i + 1; j < colliders.Length; j++) Physics.IgnoreCollision(colliders[i], colliders[j], true);
        }

        void OnDisable() { ReleasePassiveGripBrakes(); GripRequested = false; }
        internal void ReleasePassiveGripBrakes()
        {
            if (Weapons == null) return;
            foreach (var weapon in Weapons) if (weapon.PassiveBrake) {
                weapon.Joint.motor = weapon.UnbrakedMotor;
                weapon.Joint.useMotor = weapon.UnbrakedUseMotor;
                weapon.PassiveBrake = false;
            }
        }
        void UpdatePassiveGripBrakes()
        {
            if (Battery != null && Battery.Powered) { ReleasePassiveGripBrakes(); return; }
            foreach (var weapon in Weapons) if (IsGripSlot(weapon.Slot)) {
                // A finite mechanical brake opposes relative joint velocity
                // without a position target or electrical actuator work. The
                // zero-velocity joint constraint leaves authored limits intact.
                if (!weapon.BrakeInitialized) {
                    weapon.UnbrakedMotor = weapon.Joint.motor;
                    weapon.UnbrakedUseMotor = weapon.Joint.useMotor;
                    weapon.BrakeInitialized = true;
                }
                var brake = weapon.UnbrakedMotor; brake.targetVelocity = 0; brake.freeSpin = false;
                brake.force = Mathf.Max(0, (float)Robot.AppliedTuning.weapon_grip_force_n[weapon.Slot] * weapon.LeverArm);
                weapon.Joint.motor = brake; weapon.Joint.useMotor = true;
                weapon.PassiveBrake = true;
            }
        }
        public void ResetForRound()
        {
            ReleasePassiveGripBrakes();
            enabled = true;
            GripRequested = false; _gripTarget = 0; _driveIntegral = _yawIntegral = 0;
            DriveForce = Vector3.zero; DriveTorque = 0; Grounded = false;
            ChassisProbe.ResetForRound();
            foreach (var weapon in Weapons) {
                weapon.SpinIntegral = weapon.RequestedAngle = weapon.AppliedTorque = weapon.MeasuredRpm = weapon.GripTarget = 0; weapon.GripActive = false;
                if (weapon.Probe != null) weapon.Probe.ResetForRound();
            }
            foreach (var wheel in Wheels) {
                wheel.AppliedTorque = 0;
                if (wheel.Probe != null) wheel.Probe.ResetForRound();
            }
        }
        public void ReleaseGrip() {
            GripRequested = false; _gripTarget = 0;
            if (Weapons == null) return;
            foreach (var weapon in Weapons) if (IsGripSlot(weapon.Slot)) {
                weapon.GripActive = false; weapon.GripTarget = 0;
                if (Robot != null && Robot.Control != null) {
                    var slot = Robot.Control.Slots[weapon.Slot];
                    if (slot != null) { slot.Active = false; slot.Time = 0; slot.DesiredAngle = 0; }
                }
            }
        }
        public bool TriggerGrip(int slot = 0) {
            if (!GripMode || !IsGripSlot(slot)) return false;
            var weapon = Array.Find(Weapons, w => w.Slot == slot);
            if (Robot.Id == "razer" && slot == 0) {
                GripRequested = !GripRequested;
                if (!GripRequested && weapon != null) _gripTarget = MeasuredAngle(weapon);
            } else if (weapon != null) {
                weapon.GripActive = !weapon.GripActive;
                if (!weapon.GripActive) weapon.GripTarget = MeasuredAngle(weapon);
            }
            return true;
        }

        void FixedUpdate()
        {
            if (Robot == null || Body == null) return;
            if (!FiniteState()) { enabled = false; return; }
            UpdatePassiveGripBrakes();
            if (Battle != null && (!Battle.Started || !Battle.CanControl(BattleSide))) {
                DriveForce = Vector3.zero; DriveTorque = 0; _driveIntegral = _yawIntegral = 0;
                foreach (var weapon in Weapons) { weapon.AppliedTorque = 0; weapon.SpinIntegral = 0; }
                return;
            }
            if (Scene != null && Scene.Health != null) Scene.Health.BeforePhysicsStep(this);
            if (Robot.Drive.sqrMagnitude > 0.0001f) {
                Body.WakeUp(); foreach (var wheel in Wheels) wheel.Body.WakeUp();
            }
            ChassisProbe.ClearStep();
            foreach (var weapon in Weapons) if (weapon.Probe != null) weapon.Probe.ClearStep();
            Vector3 forward = Vector3.ProjectOnPlane(transform.TransformDirection(LocalForward), Vector3.up).normalized;
            Grounded = Array.Exists(Wheels, WheelSupported)
                && Vector3.Dot(transform.TransformDirection(LocalUp), Vector3.up) > 0.4f;
            DriveForce = Vector3.zero; DriveTorque = 0;
            if (Grounded) {
                float driveMass = Battery != null && Battery.TotalMass > 0 ? (float)Battery.TotalMass : Body.mass;
                float targetSpeed = Robot.Drive.y * Robot.LinearSpeed;
                float traction = Mathf.Min(1600, 0.8f * driveMass * 9.81f);
                float error = targetSpeed - Vector3.Dot(Body.linearVelocity, forward);
                if (Mathf.Abs(targetSpeed) < 0.0001f) _driveIntegral = 0;
                else {
                    float candidate = Mathf.Clamp(_driveIntegral + error * driveMass * 20f * Time.fixedDeltaTime, -traction, traction);
                    float total = error * driveMass * 10f + candidate;
                    if (Mathf.Abs(total) <= traction || Mathf.Sign(error) != Mathf.Sign(total)) _driveIntegral = candidate;
                }
                float force = Mathf.Clamp(error * driveMass * 10f + _driveIntegral, -traction, traction);
                DriveForce = forward * force;
                float yaw = Robot.Drive.x * Robot.TurnSpeed * Mathf.Deg2Rad;
                float yawError = yaw - Body.angularVelocity.y;
                float yawLimit = 650f * driveMass / 100f;
                float yawGain = 600f * driveMass / 100f;
                if (Mathf.Abs(yaw) < 0.0001f) _yawIntegral = 0;
                else {
                    float candidate = Mathf.Clamp(_yawIntegral + yawError * yawGain * Time.fixedDeltaTime, -yawLimit, yawLimit);
                    float total = yawError * yawGain + candidate;
                    if (Mathf.Abs(total) <= yawLimit || Mathf.Sign(yawError) != Mathf.Sign(total)) _yawIntegral = candidate;
                }
                DriveTorque = Mathf.Clamp(yawError * yawGain + _yawIntegral, -yawLimit, yawLimit);
            } else _driveIntegral = _yawIntegral = 0;
            foreach (var weapon in Weapons) DriveWeapon(weapon);
            // Compute measured motion and candidate torques even when depleted.
            // The one energy decision precedes every active physics force.
            if (Battery == null || !Battery.ConsumeStep(Time.fixedDeltaTime, DriveForce, DriveTorque, Weapons)) {
                DriveForce = Vector3.zero; DriveTorque = 0;
                _driveIntegral = _yawIntegral = 0;
                foreach (var weapon in Weapons) { weapon.AppliedTorque = 0; weapon.SpinIntegral = 0; }
                return;
            }
            Body.AddForce(DriveForce, ForceMode.Force);
            Body.AddTorque(Vector3.up * DriveTorque, ForceMode.Force);
            foreach (var weapon in Weapons) {
                Vector3 axis = weapon.Body.transform.TransformDirection(weapon.Axis).normalized;
                weapon.Body.AddTorque(axis * weapon.AppliedTorque, ForceMode.Force);
                weapon.Connected.AddTorque(-axis * weapon.AppliedTorque, ForceMode.Force);
            }
        }

        void DriveWeapon(PhysicsWeapon weapon)
        {
            Vector3 axis = weapon.Body.transform.TransformDirection(weapon.Axis).normalized;
            float relativeSpeed = Vector3.Dot(weapon.Body.angularVelocity - weapon.Connected.angularVelocity, axis);
            if (!float.IsFinite(relativeSpeed)) return;
            float inertia = AngularInertia(weapon.Body, axis);
            float torque;
            if (weapon.Continuous) {
                var slot = Robot.Control.Slots[weapon.Slot];
                float wanted = slot.Active ? slot.Amplitude * Mathf.Deg2Rad : 0;
                float speedError = wanted - relativeSpeed;
                if (Mathf.Abs(wanted) < 0.0001f) weapon.SpinIntegral = 0;
                else {
                    float candidate = Mathf.Clamp(weapon.SpinIntegral + speedError * inertia * 400f * Time.fixedDeltaTime, -180, 180);
                    float total = speedError * inertia * 40f + candidate;
                    if (Mathf.Abs(total) <= 180 || Mathf.Sign(speedError) != Mathf.Sign(total)) weapon.SpinIntegral = candidate;
                }
                torque = Mathf.Clamp(speedError * inertia * 40f + weapon.SpinIntegral, -180, 180);
                weapon.RequestedAngle = MeasuredAngle(weapon);
            } else {
                float target;
                if (GhostFlipper != null) {
                    target = SignedAngle(GhostFlipper.localRotation, Vector3.up);
                } else if (GripMode && IsGripSlot(weapon.Slot)) {
                    var slot = Robot.Control.Slots[weapon.Slot]; float amplitude = slot.Amplitude;
                    float rate = Mathf.Abs(amplitude) / (slot.Duration * .5f) * slot.CycleSpeed;
                    float prior = Robot.Id == "razer" ? _gripTarget : weapon.GripTarget;
                    target = Mathf.MoveTowards(prior, GripRequestedFor(weapon.Slot) ? amplitude : 0, rate * Time.fixedDeltaTime);
                    if (Robot.Id == "razer") _gripTarget = target; else weapon.GripTarget = target;
                } else {
                    target = Robot.Control != null ? Robot.Control.Slots[weapon.Slot].DesiredAngle : 0;
                }
                weapon.RequestedAngle = target;
                float error = Mathf.DeltaAngle(MeasuredAngle(weapon), target) * Mathf.Deg2Rad;
                float closingLimit = 350, openingLimit = 350;
                float stiffness = 5000, damping = 100;
                if (IsGripSlot(weapon.Slot)) {
                    float force = (float)Robot.AppliedTuning.weapon_grip_force_n[weapon.Slot];
                    closingLimit = force * weapon.LeverArm; openingLimit = 250;
                    stiffness = Mathf.Max(1500, closingLimit * 25f); damping = 2f * Mathf.Sqrt(stiffness * inertia);
                }
                float sign = IsGripSlot(weapon.Slot) && Robot.Control.Slots[weapon.Slot].Amplitude < 0 ? -1 : 1;
                float dt = Time.fixedDeltaTime;
                float gravityTorque = Vector3.Dot(Vector3.Cross(weapon.Body.worldCenterOfMass - weapon.Body.position,
                    weapon.Body.mass * UnityEngine.Physics.gravity), axis);
                float wantedTorque = inertia * (stiffness * error - (damping + stiffness * dt) * relativeSpeed)
                    / (inertia + damping * dt + stiffness * dt * dt) - gravityTorque;
                torque = sign * Mathf.Clamp(sign * wantedTorque, -openingLimit, closingLimit);
            }
            if (!float.IsFinite(torque)) return;
            weapon.AppliedTorque = torque;
            weapon.MeasuredRpm = relativeSpeed * 60f / (2 * Mathf.PI);
        }

        public bool Settling(int slot)
        {
            var weapon = Array.Find(Weapons, w => w.Slot == slot);
            if (weapon == null || weapon.Continuous) return false;
            return Mathf.Abs(Mathf.DeltaAngle(MeasuredAngle(weapon), weapon.RequestedAngle)) > 2f || Mathf.Abs(weapon.MeasuredRpm) > 2f;
        }

        public float[] ActualRpm() {
            var values = new float[4];
            foreach (var weapon in Weapons) values[weapon.Slot] = Vector3.Dot(weapon.Body.angularVelocity - weapon.Connected.angularVelocity,
                weapon.Body.rotation * weapon.Axis) * 60 / (2 * Mathf.PI);
            return values;
        }
        public WeaponPhysicsState[] WeaponPhysics() => Array.ConvertAll(Weapons, weapon => new WeaponPhysicsState {
            slot = weapon.Slot, mass_kg = weapon.Body.mass, axis_world = weapon.Body.rotation * weapon.Axis,
            angular_velocity_rad_s = weapon.Body.angularVelocity, connected_angular_velocity_rad_s = weapon.Connected.angularVelocity,
            inertia_tensor = weapon.Body.inertiaTensor, inertia_tensor_rotation = weapon.Body.inertiaTensorRotation,
            world_center_of_mass = weapon.Body.worldCenterOfMass,
            pivot = weapon.Body.position + weapon.Body.rotation * weapon.Joint.anchor,
            max_angular_velocity_rad_s = weapon.Body.maxAngularVelocity, applied_torque_nm = weapon.AppliedTorque });
        public float[] MotorTorques() { var values = new float[4]; foreach (var w in Weapons) values[w.Slot] = w.AppliedTorque; return values; }
        public float[] ActualAngle() { var values = new float[4]; foreach (var w in Weapons) values[w.Slot] = MeasuredAngle(w); return values; }
        public float[] RequestedAngle() { var values = new float[4]; foreach (var w in Weapons) values[w.Slot] = w.RequestedAngle; return values; }
        public float[] AnchorErrors() { var values = new float[Weapons.Length]; for (int i = 0; i < Weapons.Length; i++) {
            var w = Weapons[i]; values[i] = Vector3.Distance(w.Body.transform.TransformPoint(w.Joint.anchor), w.Connected.transform.TransformPoint(w.Joint.connectedAnchor)); } return values; }
        public GroundPhysicsSnapshot[] GroundDiagnostics() {
            var data = new GroundPhysicsSnapshot[Weapons.Length + 1];
            data[0] = new GroundPhysicsSnapshot { role = "chassis", collider = ChassisProbe.GroundCollider, material = ChassisProbe.GroundMaterial,
                force_n = ChassisProbe.GroundForce, last_contact_time = ChassisProbe.LastGroundContactTime };
            for (int i = 0; i < Weapons.Length; i++) { var p = Weapons[i].Probe;
                data[i + 1] = new GroundPhysicsSnapshot { role = "weapon " + Weapons[i].Slot, collider = p.GroundCollider,
                    material = p.GroundMaterial, force_n = p.GroundForce, last_contact_time = p.LastGroundContactTime }; }
            return data;
        }
        public float[] WheelRpm() { var values = new float[Wheels.Length]; for (int i = 0; i < Wheels.Length; i++)
            values[i] = Vector3.Dot(Wheels[i].Body.angularVelocity - Body.angularVelocity,
                Wheels[i].Body.transform.TransformDirection(Wheels[i].Axis).normalized) * 60 / (2 * Mathf.PI); return values; }
        static bool WheelSupported(PhysicsWheel wheel) => !wheel.RequireWheelSupport
            ? Time.fixedTime - wheel.Probe.LastGroundContactTime < Time.fixedDeltaTime * 2.5f
                || (wheel.Body.IsSleeping() && wheel.Probe.LastGroundContactTime > 0)
            : wheel.SupportColliders != null && wheel.Probe.Supports(wheel.SupportColliders, wheel.Body.IsSleeping(), Time.fixedDeltaTime * 2.5f);
        public float[] WheelRadii() => Array.ConvertAll(Wheels, wheel => wheel.Radius);
        public bool[] WheelSupports() => Array.ConvertAll(Wheels, WheelSupported);
        public bool FiniteState() => enabled && FiniteBody(Body) && Array.TrueForAll(Weapons, weapon => FiniteBody(weapon.Body))
            && Array.TrueForAll(Wheels, wheel => FiniteBody(wheel.Body));
        static bool FiniteBody(Rigidbody body) => float.IsFinite(body.position.x) && float.IsFinite(body.position.y) && float.IsFinite(body.position.z)
            && float.IsFinite(body.linearVelocity.sqrMagnitude) && float.IsFinite(body.angularVelocity.sqrMagnitude);
        public float Heading => Mathf.Repeat(Vector3.SignedAngle(Vector3.left,
            Vector3.ProjectOnPlane(transform.TransformDirection(LocalForward), Vector3.up), Vector3.up), 360);
        public bool[] SettlingSlots() { var values = new bool[4]; for (int i = 0; i < 4; i++) values[i] = Settling(i); return values; }

        void LateUpdate()
        {
            if (GhostFlipper == null || LinkageSamples == null || LinkageSamples.Length == 0) return;
            var weapon = Weapons[0];
            float actualAngle = SignedAngle(Quaternion.Inverse(weapon.RestRelativeRotation)
                * Quaternion.Inverse(weapon.Connected.transform.rotation) * weapon.Body.transform.rotation, weapon.Axis);
            int high = Array.FindIndex(LinkageSamples, sample => sample.Angle >= actualAngle);
            if (high < 0) high = LinkageSamples.Length - 1;
            int low = Mathf.Max(0, high - 1);
            float distance = LinkageSamples[high].Angle - LinkageSamples[low].Angle;
            float t = distance > 0.0001f ? Mathf.Clamp01((actualAngle - LinkageSamples[low].Angle) / distance) : 0;
            for (int i = 0; i < ActuatorNodes.Length; i++) {
                var a = LinkageSamples[low].Poses[i]; var b = LinkageSamples[high].Poses[i];
                ActuatorNodes[i].localPosition = Vector3.Lerp(a.Position, b.Position, t);
                ActuatorNodes[i].localRotation = Quaternion.Slerp(a.Rotation, b.Rotation, t);
                ActuatorNodes[i].localScale = Vector3.Lerp(a.Scale, b.Scale, t);
            }
        }

        public static float SignedAngle(Quaternion rotation, Vector3 axis) => Mathf.DeltaAngle(0,
            2 * Mathf.Atan2(Vector3.Dot(new Vector3(rotation.x, rotation.y, rotation.z), axis), rotation.w) * Mathf.Rad2Deg);
        public static float MeasuredAngle(PhysicsWeapon weapon) => SignedAngle(Quaternion.Inverse(weapon.RestRelativeRotation)
            * Quaternion.Inverse(weapon.Connected.rotation) * weapon.Body.rotation, weapon.Axis);
        static float AngularInertia(Rigidbody body, Vector3 worldAxis) {
            Vector3 local = Quaternion.Inverse(body.rotation * body.inertiaTensorRotation) * worldAxis;
            Vector3 tensor = body.inertiaTensor;
            float inverse = local.x * local.x / Mathf.Max(0.0001f, tensor.x)
                + local.y * local.y / Mathf.Max(0.0001f, tensor.y) + local.z * local.z / Mathf.Max(0.0001f, tensor.z);
            return 1 / Mathf.Max(inverse, 0.0001f);
        }
    }

    [Serializable] public sealed class PhysicsWeapon {
        public Rigidbody Body, Connected; public HingeJoint Joint; public Vector3 Axis; public int Slot; public bool Continuous;
        public bool Grip;
        [NonSerialized] public bool GripActive;
        [NonSerialized] public float GripTarget;
        public float LeverArm = 0.8f; public PhysicsContactProbe Probe;
        public Quaternion RestRelativeRotation;
        [NonSerialized] public float RequestedAngle, AppliedTorque, MeasuredRpm, SpinIntegral;
        [NonSerialized] public bool PassiveBrake, BrakeInitialized, UnbrakedUseMotor;
        [NonSerialized] public JointMotor UnbrakedMotor;
    }
    [Serializable] public sealed class WeaponPhysicsState {
        public int slot; public float mass_kg, max_angular_velocity_rad_s, applied_torque_nm;
        public Vector3 axis_world, angular_velocity_rad_s, connected_angular_velocity_rad_s, inertia_tensor, world_center_of_mass, pivot;
        public Quaternion inertia_tensor_rotation;
    }
    [Serializable] public sealed class PhysicsWheel {
        public Rigidbody Body; public HingeJoint Joint; public Vector3 Axis;
        public float Radius, LeftOffset; public PhysicsContactProbe Probe;
        public Collider[] SupportColliders;
        public bool RequireWheelSupport;
        [NonSerialized] public float AppliedTorque;
    }
    [Serializable] public sealed class LinkageSample { public float Angle; public LinkagePose[] Poses; }
    [Serializable] public sealed class LinkagePose { public Vector3 Position, Scale; public Quaternion Rotation; }
    [Serializable] public sealed class GroundPhysicsSnapshot {
        public string role, collider, material; public Vector3 force_n; public float last_contact_time;
    }
}
