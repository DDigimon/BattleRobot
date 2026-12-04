using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DGRobotWar.RosterPreview;
using UnityEngine;

// Build-time checks against the updated author's actual FBX rest and closure.
public static class Razer45Validation
{
    public static void VerifyScene(RosterPlayerBridge bridge)
    {
        string batteryDefaults = "Assets/Resources/battery_defaults.json";
        if (Hash(batteryDefaults) != RobotBattery.DefaultsSha256)
            throw new InvalidOperationException("Shared battery defaults differ from the reviewed product policy");
        BatteryPolicy.Load();
        var robot = bridge.Robots.Single(r => r.Id == "razer");
        var weapon = robot.Physics.Weapons.Single(w => w.Slot == 0);
        var visible = robot.Control.Slots[0].Node;
        var cap = visible.GetComponentsInChildren<MeshRenderer>(true).Single(r => r.name == "Bright beak cap");
        Quaternion rest = weapon.Body.transform.rotation;
        float raiseFromOriginal = Quaternion.Angle(Quaternion.Euler(-90, 0, 0), rest);
        float openHeight = cap.bounds.min.y;
        float amplitude = robot.Control.Slots[0].Amplitude;
        weapon.Body.transform.rotation = weapon.Connected.transform.rotation * weapon.RestRelativeRotation
            * Quaternion.AngleAxis(amplitude, weapon.Axis);
        float closedHeight = cap.bounds.min.y;
        float closedAngle = PhysicsActor.SignedAngle(Quaternion.Inverse(weapon.RestRelativeRotation)
            * Quaternion.Inverse(weapon.Connected.transform.rotation) * weapon.Body.transform.rotation, weapon.Axis);
        weapon.Body.transform.rotation = rest;
        Rigidbody visibleBody = null;
        for (Transform parent = visible; parent != null && visibleBody == null; parent = parent.parent)
            visibleBody = parent.GetComponent<Rigidbody>();
        bool sameBody = visibleBody == weapon.Body;
        float restAngle = PhysicsActor.SignedAngle(Quaternion.Inverse(weapon.RestRelativeRotation)
            * Quaternion.Inverse(weapon.Connected.transform.rotation) * rest, weapon.Axis);
        bool validLimits = weapon.Joint.useLimits && weapon.Joint.limits.min <= 0 && weapon.Joint.limits.max >= amplitude;
        string model = "Assets/RosterModels/razer/razer.fbx";
        string controls = "Assets/RosterModels/razer/roster_controls.json";
        var report = new Report {
            unity_version = Application.unityVersion,
            fbx_sha256 = Hash(model), controls_sha256 = Hash(controls),
            authored_raise_from_original_deg = raiseFromOriginal,
            relative_open_angle_deg = 0, relative_closed_angle_deg = closedAngle,
            runtime_amplitude_deg = amplitude, open_cap_min_y = openHeight, closed_cap_min_y = closedHeight,
            hinge_min_deg = weapon.Joint.limits.min, hinge_max_deg = weapon.Joint.limits.max,
            visible_mesh_uses_physical_body = sameBody, world_rest_rotation = rest,
            relative_rest_angle_deg = restAngle, visible_body_name = visibleBody != null ? visibleBody.name : "missing",
            weapon_body_name = weapon.Body.name,
        };
        report.passed = Application.unityVersion == "6000.3.29f1"
            && report.fbx_sha256 == "d33517034d40ecffff02076a37ecdf653ff53c85dadb333e4455add4f9eaece5"
            && report.controls_sha256 == "176c405766c71248fc343ea264806c64a0989a0ceed8b7c772d7b334ab274027"
            && Mathf.Abs(raiseFromOriginal - 63) < .1f && Mathf.Abs(amplitude - 72) < .01f
            && Mathf.Abs(closedAngle - 72) < .1f && openHeight > 1 && closedHeight < .4f
            && Mathf.Abs(restAngle) < .01f && openHeight - closedHeight > .7f && sameBody && validLimits;
        string work = Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
        File.WriteAllText(Path.Combine(work, "razer45-import-verification.json"), JsonUtility.ToJson(report, true));
        if (!report.passed) throw new InvalidOperationException("Razer 45-degree physical import validation failed: " + JsonUtility.ToJson(report));
        Debug.Log("RAZER45_IMPORT_VERIFIED " + JsonUtility.ToJson(report));
    }

    static string Hash(string path) {
        using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(File.ReadAllBytes(path)).Select(b => b.ToString("x2")));
    }
    [Serializable] sealed class Report {
        public bool passed, visible_mesh_uses_physical_body;
        public string unity_version, fbx_sha256, controls_sha256, visible_body_name, weapon_body_name;
        public float authored_raise_from_original_deg, relative_open_angle_deg, relative_closed_angle_deg;
        public float runtime_amplitude_deg, open_cap_min_y, closed_cap_min_y, hinge_min_deg, hinge_max_deg;
        public float relative_rest_angle_deg;
        public Quaternion world_rest_rotation;
    }
}
