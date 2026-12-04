using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    // Generated from the product catalogue and the unchanged dictionary-shaped
    // battery policy. Arrays avoid a C# field per robot in JsonUtility.
    [Serializable] public sealed class RuntimeRoster
    {
        public int schema_version;
        public string battery_defaults_sha256, tuning_defaults_sha256;
        public RuntimeRosterEntry[] robots;
        static RuntimeRoster _loaded;
        public static RuntimeRoster Load()
        {
            if (_loaded != null) return _loaded;
            var asset = Resources.Load<TextAsset>("runtime_roster");
            var value = asset != null ? JsonUtility.FromJson<RuntimeRoster>(asset.text) : null;
            if (value == null || value.schema_version != 1 || value.robots == null || value.robots.Length < 1
                || value.robots.Any(row => row == null || string.IsNullOrEmpty(row.id) || row.mass == null
                    || row.id.Any(c => !(char.IsLower(c) || char.IsDigit(c) || c == '_'))
                    || !double.IsFinite(row.mass.reference_total_mass_kg) || row.mass.reference_total_mass_kg <= 6
                    || row.mass.reference_battery_mass_kg != 6 || row.modes == null || row.modes.Length != 4
                    || row.modes.Any(mode => mode != "empty" && mode != "cycle" && mode != "toggle")
                    || row.weapon_rpm == null || row.weapon_rpm.Length != 4
                    || row.weapon_rpm.Where((rpm, slot) => !double.IsFinite(rpm) || rpm < 0 || rpm > 600 || (row.modes[slot] != "toggle" && rpm != 0)).Any()
                    || !double.IsFinite(row.drive_speed_m_s) || row.drive_speed_m_s < 0 || row.drive_speed_m_s > 5
                    || !double.IsFinite(row.turn_speed_deg_s) || row.turn_speed_deg_s < 0 || row.turn_speed_deg_s > 360)
                || value.robots.Select(row => row.id).Distinct().Count() != value.robots.Length
                || !value.robots.Any(row => row.id == "chaos2") || value.battery_defaults_sha256 == null
                || value.battery_defaults_sha256.Length != 64 || value.tuning_defaults_sha256 == null || value.tuning_defaults_sha256.Length != 64)
                throw new InvalidDataException("Invalid runtime roster resource");
            foreach (var row in value.robots) { row.default_battery = null; row.weapon_cycle_speed = null; row.weapon_grip_force_n = null; row.max_hp = 1000; }
            return _loaded = value;
        }
        public RuntimeRosterEntry Find(string id) => robots.Single(row => row.id == id);
        public void RegisterCustom(RuntimeRosterEntry entry) {
            if (entry == null || !AssemblyRuntimeRegistry.ValidRobotId(entry.id) || robots.Any(r => r.id == entry.id))
                throw new InvalidDataException("Invalid or duplicate custom runtime model");
            robots = robots.Concat(new[] { entry }).ToArray();
        }
        public void RemoveCustom(string id) { robots = robots.Where(r => r.id != id).ToArray(); }
    }
    [Serializable] public sealed class RuntimeRosterEntry
    {
        public string id;
        public BatteryMass mass;
        public double drive_speed_m_s, turn_speed_deg_s;
        public string[] modes;
        public double[] weapon_rpm, weapon_cycle_speed, weapon_grip_force_n;
        public BatteryValues default_battery;
        public double max_hp;
        [NonSerialized] public bool HasArmorHealth;
    }
}
