using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using DGRobotWar.RosterPreview;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class WeaponDamageScaleValidation
{
    const string Option = "--weapon-damage-scale";
    const double ExpectedEnvironmentScale = 0.01;

    [Serializable] sealed class EnvironmentDamageSettings { public double weapon_damage_scale = 0; }

    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        int index = Array.FindIndex(args, arg => arg == Option || arg.StartsWith(Option + "=", StringComparison.Ordinal));
        var asset = Resources.Load<TextAsset>("damage_defaults");
        Check(asset != null, "The packaged environment damage policy is missing.");
        double environmentScale = JsonUtility.FromJson<EnvironmentDamageSettings>(asset.text).weapon_damage_scale;
        Check(environmentScale == ExpectedEnvironmentScale, "The packaged environment must default to 0.01 weapon HP damage.");
        VerifyArguments(environmentScale);

        double expected = environmentScale;
        if (index >= 0) {
            string raw = args[index] == Option ? args[index + 1] : args[index].Substring(Option.Length + 1);
            expected = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        Check(DamagePolicy.WeaponDamageScale == expected, "The effective damage policy does not match the environment or explicit override.");

        string directory = Path.Combine(Path.GetTempPath(), "dg-weapon-damage-scale-" + Guid.NewGuid().ToString("N"));
        string customId = "custom_" + Guid.NewGuid().ToString("N") + "_v1";
        var customDamage = (Dictionary<string, DamageRule[]>)typeof(AssemblyRuntimeRegistry)
            .GetField("Damage", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        try {
            EditorSceneManager.OpenScene("Assets/Scenes/RosterArena.unity");
            var bridge = UnityEngine.Object.FindFirstObjectByType<RosterPlayerBridge>();
            bridge.InitializeForData(directory);
            Check(bridge.Rounds.HasConfirmedRound, "The disposable roster round did not initialize.");
            Check(bridge.Wars.Snapshot().weapon_damage_scale == expected, "The WARS snapshot reports the wrong scale.");

            DamagePolicy policy = DamagePolicy.Load();
            var factory = policy.weapons.Where(rule => rule.kind != "none").ToArray();
            string[] kinds = { "spin", "swing", "grip" };
            Check(kinds.All(kind => factory.Any(rule => rule.kind == kind)), "An active weapon kind is missing from the test.");
            var custom = kinds.Select((kind, slot) => new DamageRule { robot_id = customId, slot = slot, kind = kind,
                hp_per_joule = kind == "grip" ? 0 : 0.75 + slot, hp_per_n_s = kind == "grip" ? 0.4 : 0 }).ToArray();
            customDamage.Add(customId, custom);

            var stage = typeof(TargetHealthRuntime).GetMethod("Stage", BindingFlags.Instance | BindingFlags.NonPublic);
            var blue = new TargetHealthRuntime(bridge.PhysicsScene, bridge.Rounds, directory, "blue");
            var red = new TargetHealthRuntime(bridge.PhysicsScene, bridge.Rounds, directory, "red", customId, 1800);
            blue.PollRound();
            red.PollRound();
            Check(blue.Snapshot().hp == 1000 && red.Snapshot().hp == 1800, "Initial target HP changed with the damage scale.");
            foreach (var rule in factory) VerifyHit(stage, blue, rule, expected);
            foreach (var rule in custom) VerifyHit(stage, red, policy.Find(customId, rule.slot), expected);

            double remaining = blue.Snapshot().hp;
            DamageRule spinner = factory.First(rule => rule.kind == "spin");
            double excessDamage = 2 * remaining / expected;
            stage.Invoke(blue, new object[] { spinner, excessDamage, excessDamage / spinner.hp_per_joule, 30d, 5d, 1200d });
            blue.EndScene();
            Check(blue.Snapshot().hp == 0 && blue.Snapshot().last_hit.damage_hp == remaining,
                "A scaled fatal hit did not cap its debit at remaining HP.");

            var reloaded = new TargetHealthRuntime(bridge.PhysicsScene, bridge.Rounds, directory, "red", customId, 1800);
            reloaded.PollRound();
            var saved = red.Snapshot();
            var restored = reloaded.Snapshot();
            Check(string.IsNullOrEmpty(restored.error) && Math.Abs(saved.hp - restored.hp) < 1e-10
                && saved.hit_seq == restored.hit_seq,
                FormattableString.Invariant($"Custom HP checkpoint reload: {saved.hp:R}/{saved.hit_seq} became {restored.hp:R}/{restored.hit_seq}, {restored.error}"));
            Debug.Log(FormattableString.Invariant($"Weapon damage scale {expected}: {factory.Length} factory and {custom.Length} custom authored-rate contacts passed."));
        } finally {
            customDamage.Remove(customId);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    // Exercise real Native Stage / commit / checkpoint with known contact inputs.
    static void VerifyHit(MethodInfo stage, TargetHealthRuntime target, DamageRule rule, double expected)
    {
        const double force = 450, stepSeconds = 0.02, measuredRpm = 1200;
        double energy = rule.kind == "grip" ? 0 : 36;
        double tipSpeed = rule.kind == "grip" ? 0 : 5;
        double nominal = rule.kind == "grip" ? force * rule.hp_per_n_s * stepSeconds : energy * rule.hp_per_joule;
        var before = target.Snapshot();
        stage.Invoke(target, new object[] { rule, nominal, energy, force, tipSpeed, measuredRpm });
        target.EndScene();
        var after = target.Snapshot();
        var hit = after.last_hit;
        Check(after.hit_seq == before.hit_seq + 1 && Math.Abs(hit.damage_hp - nominal * expected) < 1e-10
            && Math.Abs(before.hp - after.hp - hit.damage_hp) < 1e-10,
            "Incorrect HP debit for " + rule.robot_id + "/" + rule.kind);
        Check(hit.weapon_slot == rule.slot && hit.weapon_kind == rule.kind && hit.source_robot_id == rule.robot_id
            && hit.contact_energy_j == energy && hit.contact_force_n == force
            && hit.relative_tip_speed_m_s == tipSpeed && hit.actual_rpm == measuredRpm,
            "Measured contact telemetry changed for " + rule.robot_id + "/" + rule.kind);
    }

    static void VerifyArguments(double environmentScale)
    {
        var parse = typeof(TargetHealthRuntime).Assembly.GetType("DGRobotWar.RosterPreview.WeaponDamageScale")
            .GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic);
        double Parse(params string[] args) => (double)parse.Invoke(null, new object[] { args, environmentScale });
        Check(Parse() == environmentScale && Parse("--roster-data-dir", "/tmp/fixture") == environmentScale
            && Parse(Option, "1") == 1.0 && Parse(Option, "0.01") == 0.01 && Parse(Option + "=0.5") == 0.5,
            "Damage scaling arguments did not preserve the environment default or honor an explicit override.");
        foreach (var invalid in new[] { new[] { Option }, new[] { Option, "0" }, new[] { Option, "-0.01" },
            new[] { Option, "1.01" }, new[] { Option, "NaN" }, new[] { Option, "Infinity" },
            new[] { Option, "0.01", Option + "=0.01" } }) {
            try { Parse(invalid); }
            catch (TargetInvocationException exception) when (exception.InnerException is ArgumentException) { continue; }
            throw new InvalidOperationException("Malformed scaling argument was accepted: " + string.Join(" ", invalid));
        }
    }

    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
