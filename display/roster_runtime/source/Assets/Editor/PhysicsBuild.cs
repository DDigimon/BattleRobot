using System;
using System.Collections.Generic;
using System.Linq;
using DGRobotWar.Chaos2;
using DGRobotWar.RosterPreview;
using UnityEditor;
using UnityEngine;

public static class PhysicsBuild
{
    public static void Configure(RosterPlayerBridge bridge)
    {
        var material = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>("Assets/Scenes/RobotContact.physicMaterial");
        if (material == null) {
            material = new PhysicsMaterial("Simulation contact defaults");
            AssetDatabase.CreateAsset(material, "Assets/Scenes/RobotContact.physicMaterial");
        }
        material.staticFriction = 0.8f; material.dynamicFriction = 0.65f;
        material.frictionCombine = PhysicsMaterialCombine.Average; material.bounciness = 0;
        var rolling = ContactMaterial("RollingResistance", 0.18f, 0.12f, PhysicsMaterialCombine.Minimum);
        var groundMaterial = ContactMaterial("FloorContact", 0.8f, 0.65f, PhysicsMaterialCombine.Average);
        var smoothJaw = ContactMaterial("SmoothScoop", 0.06f, 0.04f, PhysicsMaterialCombine.Minimum);
        var upperGrip = ContactMaterial("WeaponGrip", 0.95f, 0.85f, PhysicsMaterialCombine.Maximum);
        if (bridge.Arena == null) throw new InvalidOperationException("The authored arena must be built before robot physics");
        foreach (var collider in bridge.Arena.GetComponentsInChildren<Collider>(true)) {
            collider.gameObject.layer = 9;
            // Preserve the authored kinematic roller contact material; static
            // floor, walls, pit lining and bed use the same reviewed floor law.
            if (!collider.isTrigger && collider.attachedRigidbody == null)
                collider.sharedMaterial = groundMaterial;
        }
        var scene = bridge.gameObject.AddComponent<PhysicsDebugScene>(); bridge.PhysicsScene = scene;
        scene.Arena = bridge.Arena;
        foreach (var robot in bridge.Robots) {
            robot.Root.SetActive(true);
            foreach (var instance in robot.Root.GetComponentsInChildren<Transform>(true)
                .Where(t => PrefabUtility.IsAnyPrefabInstanceRoot(t.gameObject)).Select(t => t.gameObject).ToArray())
                if (PrefabUtility.IsAnyPrefabInstanceRoot(instance))
                    PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var actor = robot.Root.AddComponent<PhysicsActor>(); robot.Physics = actor;
            actor.Robot = robot;
            actor.Body = ConfigureBody(robot.Root, 100);
            actor.LocalForward = robot.Control != null ? robot.Control.LocalForward : robot.ChaosDrive.ModelForwardAxis;
            actor.LocalUp = actor.transform.InverseTransformDirection(Vector3.up);
            actor.ChassisProbe = robot.Root.AddComponent<PhysicsContactProbe>(); actor.ChassisProbe.Actor = actor;
            var weapons = new List<PhysicsWeapon>();
            if (robot.Control != null) {
                robot.Control.PreviewDrive = false; robot.Control.ApplyActionTransforms = false;
                for (int slot = 0; slot < 4; slot++) {
                    var action = robot.Control.Slots[slot];
                    if (action == null || action.Node == null) continue;
                    weapons.Add(CreateWeapon(action.Node, action.LocalAxis, slot, action.Continuous, actor));
                }
            } else {
                robot.ChaosDrive.enabled = false;
                SetupChaosGhost(robot, actor);
                weapons.Add(CreateWeapon(robot.Nodes.First(t => t.name == "Flipper_Pivot"), Vector3.up, 0, false, actor));
            }
            actor.Weapons = weapons.ToArray();
            var wheels = new List<PhysicsWheel>();
            if (robot.Control != null) {
                foreach (var wheel in robot.Control.Wheels)
                    wheels.Add(CreateWheel(wheel.Node, wheel.LocalAxle, wheel.Radius, actor));
            } else {
                foreach (var node in new[] { robot.ChaosDrive.LeftWheel, robot.ChaosDrive.RightWheel })
                    wheels.Add(CreateWheel(node, robot.ChaosDrive.WheelRotationAxis, robot.ChaosDrive.MotorProfile.WheelRadius, actor));
            }
            actor.Wheels = wheels.ToArray();
            AddColliders(robot.Root, material, skipActuator: true, rolling, smoothJaw, upperGrip);
            foreach (var node in robot.Root.GetComponentsInChildren<Transform>(true)) node.gameObject.layer = 10;
            Bounds bounds = PhysicsDebugScene.VisibleBounds(robot.Root);
            actor.Body.centerOfMass = actor.transform.InverseTransformPoint(new Vector3(bounds.center.x, 0.14f, bounds.center.z));
            robot.Root.SetActive(false);
            Debug.Log("PHYSICS_ROBOT " + robot.Id + " colliders=" + robot.Root.GetComponentsInChildren<Collider>(true).Length + " joints=" + weapons.Count);
        }
        var targetModel = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/RosterModels/pussycat/pussycat.fbx"));
        var target = new GameObject("Passive Pussycat physics target");
        targetModel.transform.SetParent(target.transform, true);
        foreach (var animator in target.GetComponentsInChildren<Animator>()) UnityEngine.Object.DestroyImmediate(animator);
        scene.TargetRoot = target; scene.TargetBody = ConfigureBody(target, 20);
        AddColliders(target, material, false);
        foreach (var node in target.GetComponentsInChildren<Transform>(true)) node.gameObject.layer = 11;
        target.SetActive(false);
        EditorUtility.SetDirty(material);
    }

    static PhysicsMaterial ContactMaterial(string name, float stationary, float moving, PhysicsMaterialCombine combine)
    {
        string path = "Assets/Scenes/" + name + ".physicMaterial";
        var material = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(path);
        if (material == null) { material = new PhysicsMaterial(name); AssetDatabase.CreateAsset(material, path); }
        material.staticFriction = stationary; material.dynamicFriction = moving; material.frictionCombine = combine;
        material.bounciness = 0; EditorUtility.SetDirty(material); AssetDatabase.SaveAssetIfDirty(material); return material;
    }

    static Rigidbody ConfigureBody(GameObject node, float mass)
    {
        var body = node.AddComponent<Rigidbody>(); body.mass = mass;
        body.linearDamping = 0.12f; body.angularDamping = 0.2f;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        body.solverIterations = 24; body.solverVelocityIterations = 12;
        body.maxAngularVelocity = 100; body.maxDepenetrationVelocity = 3;
        return body;
    }

    static PhysicsWeapon CreateWeapon(Transform node, Vector3 axis, int slot, bool continuous, PhysicsActor actor)
    {
        var connected = node.parent.GetComponentInParent<Rigidbody>();
        var frame = UnitPhysicsFrame(node, actor, "Weapon body " + slot);
        var body = ConfigureBody(frame, continuous ? 4 : 6);
        var hinge = frame.AddComponent<HingeJoint>();
        hinge.connectedBody = connected; hinge.autoConfigureConnectedAnchor = false;
        hinge.anchor = Vector3.zero; hinge.connectedAnchor = connected.transform.InverseTransformPoint(node.position);
        hinge.axis = axis; hinge.enableCollision = false; hinge.enablePreprocessing = true;
        if (!continuous) {
            hinge.useLimits = true;
            var limits = hinge.limits; limits.min = -100; limits.max = 100; limits.contactDistance = 1;
            if (actor.Robot.Id == "razer") {
                // A physical open stop prevents a zero-closing-force return
                // from passing over centre and falling beyond the authored rest.
                limits.min = 0; limits.max = actor.Robot.Control.Slots[slot].Amplitude;
                limits.contactDistance = .2f;
            }
            hinge.limits = limits;
        }
        var probe = frame.AddComponent<PhysicsContactProbe>(); probe.Actor = actor; probe.Weapon = true; probe.Slot = slot;
        return new PhysicsWeapon { Body = body, Connected = connected, Joint = hinge, Axis = axis,
            Slot = slot, Continuous = continuous, Probe = probe, LeverArm = actor.Robot != null && actor.Robot.Id == "razer" ? 0.8f : 0.6f,
            // Editor-created Rigidbody pose caches can lag a newly authored FBX
            // rest transform. Serialize the actual hierarchy's rest reference.
            RestRelativeRotation = Quaternion.Inverse(connected.transform.rotation) * frame.transform.rotation };
    }

    static PhysicsWheel CreateWheel(Transform node, Vector3 axis, float radius, PhysicsActor actor)
    {
        Vector3 forward = actor.transform.TransformDirection(actor.LocalForward).normalized;
        return new PhysicsWheel { Body = actor.Body, Axis = axis, Radius = radius,
            LeftOffset = Vector3.Dot(Vector3.Cross(Vector3.up, node.position - actor.Body.position), forward), Probe = actor.ChassisProbe };
    }

    static GameObject UnitPhysicsFrame(Transform visual, PhysicsActor actor, string name)
    {
        var frame = new GameObject(name);
        frame.transform.SetParent(actor.transform, false);
        frame.transform.SetPositionAndRotation(visual.position, visual.rotation);
        frame.transform.localScale = Vector3.one;
        visual.SetParent(frame.transform, true);
        return frame;
    }

    static void AddColliders(GameObject root, PhysicsMaterial material, bool skipActuator, PhysicsMaterial rolling = null,
        PhysicsMaterial smoothJaw = null, PhysicsMaterial upperGrip = null)
    {
        foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>(true)) {
            if (!renderer.enabled || renderer.name.Contains("guide_")) continue;
            if (skipActuator && renderer.transform.GetComponentsInParent<Transform>().Any(t => t.name.Contains("FlipActuator"))) continue;
            var size = renderer.bounds.size;
            if (Mathf.Min(size.x, size.y, size.z) < 0.006f || size.x * size.y * size.z < 0.000005f) continue;
            var filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) continue;
            var collider = renderer.gameObject.AddComponent<MeshCollider>(); collider.sharedMesh = filter.sharedMesh;
            var probe = renderer.GetComponentInParent<PhysicsContactProbe>();
            PhysicsMaterial contact = material;
            if (rolling != null) {
                var actor = root.GetComponent<PhysicsActor>();
                bool lower = renderer.GetComponentsInParent<Transform>().Any(t => t.name == "lower_jaw");
                if (lower || (probe != null && probe.Weapon && (actor.Robot.Id == "chaos2" || actor.Robot.Id == "behemoth"))) contact = smoothJaw;
                else contact = probe != null && probe.Weapon ? upperGrip : rolling;
            }
            collider.convex = true; collider.sharedMaterial = contact;
            collider.contactOffset = 0.003f;
        }
    }

    static void SetupChaosGhost(RosterRobot robot, PhysicsActor actor)
    {
        var original = robot.ChaosWeapon;
        GameObject actualModel = original.TargetAnimator.gameObject;
        var ghost = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Chaos2Model/chaos2.fbx"));
        ghost.name = "Chaos2 complete animation target (not rendered)";
        ghost.transform.SetParent(robot.Root.transform, false);
        ghost.transform.localPosition = actualModel.transform.localPosition;
        ghost.transform.localRotation = actualModel.transform.localRotation; ghost.transform.localScale = actualModel.transform.localScale;
        foreach (var renderer in ghost.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
        var animator = ghost.GetComponent<Animator>(); if (animator == null) animator = ghost.AddComponent<Animator>();
        animator.runtimeAnimatorController = null; animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        var player = ghost.AddComponent<Chaos2FlipperPlayer>(); player.TargetAnimator = animator; player.Clip = original.Clip;
        original.enabled = false; original.TargetAnimator.enabled = false;
        robot.ChaosWeapon = player; robot.ChaosInput.Weapons[0] = player;
        actor.GhostFlipper = ghost.GetComponentsInChildren<Transform>().First(t => t.name == "Flipper_Pivot");
        actor.ActuatorNodes = robot.Nodes.Where(t => t.name != "Flipper_Pivot").ToArray();
        var samples = new List<LinkageSample>();
        for (int i = 0; i < 96; i++) {
            player.Clip.SampleAnimation(ghost, player.Clip.length * i / 95f);
            samples.Add(new LinkageSample { Angle = PhysicsActor.SignedAngle(actor.GhostFlipper.localRotation, Vector3.up),
                Poses = actor.ActuatorNodes.Select(t => {
                    var source = ghost.GetComponentsInChildren<Transform>().First(n => n.name == t.name);
                    return new LinkagePose { Position = source.localPosition, Rotation = source.localRotation, Scale = source.localScale };
                }).ToArray() });
        }
        actor.LinkageSamples = samples.OrderBy(sample => sample.Angle).ToArray();
        player.Clip.SampleAnimation(ghost, 0);
    }
}
