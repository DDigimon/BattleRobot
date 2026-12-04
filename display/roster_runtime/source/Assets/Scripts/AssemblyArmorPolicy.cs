using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    [Serializable] public sealed class ArmorMaterialDefinition { public string id, label; public double density_kg_m3, protection_factor; }
    [Serializable] public sealed class ArmorPartDefinition { public string part_id; public double reference_mass_kg; }
    [Serializable] public sealed class ArmorInternalMass { public string family_id; public double mass_kg; }
    [Serializable] public sealed class AssemblyArmorPolicy
    {
        public const string DefaultsSha256 = "5ece002cb6080eb48aea04eac98e0d3150eef75f6fa6a0fafee4a2c69962ab34";
        public int schema_version;
        public string model, catalogue_revision, default_material_id;
        public double reference_density_kg_m3, core_hp, hp_per_reference_armor_kg, max_hp_limit;
        public ArmorMaterialDefinition[] materials;
        public ArmorPartDefinition[] armor_parts;
        public ArmorInternalMass[] internal_mass_budgets;
        Dictionary<string, ArmorMaterialDefinition> _materials;
        HashSet<string> _armor;
        Dictionary<string, double> _internalMass;

        public static AssemblyArmorPolicy Load(string displayDirectory, AssemblyPartsMeta metadata)
        {
            string path = Path.Combine(displayDirectory, "assembly_materials.json");
            if (new FileInfo(path).Length > 65536 || AssemblyRuntimeRegistry.Hash(path) != DefaultsSha256)
                throw new InvalidDataException("Armor material policy digest mismatch");
            var value = JsonUtility.FromJson<AssemblyArmorPolicy>(File.ReadAllText(path));
            if (value == null || value.schema_version != 1 || value.model != "armor_materials_v1"
                || value.catalogue_revision != metadata.catalogue_revision || value.default_material_id != "aluminum_6061"
                || value.reference_density_kg_m3 != 2700 || value.core_hp != 600 || value.hp_per_reference_armor_kg != 20
                || value.max_hp_limit != 25000 || value.materials == null || value.materials.Length != 3
                || value.armor_parts == null || value.armor_parts.Length != 24
                || value.internal_mass_budgets == null || value.internal_mass_budgets.Length != 10)
                throw new InvalidDataException("Invalid armor material policy");
            value._materials = value.materials.ToDictionary(m => m.id, StringComparer.Ordinal);
            foreach (var material in value.materials)
                if (string.IsNullOrEmpty(material.id) || !double.IsFinite(material.density_kg_m3) || material.density_kg_m3 <= 0
                    || !double.IsFinite(material.protection_factor) || material.protection_factor <= 0)
                    throw new InvalidDataException("Invalid armor material properties");
            var parts = metadata.parts.ToDictionary(p => p.part_id, StringComparer.Ordinal);
            value._armor = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in value.armor_parts)
                if (!value._armor.Add(row.part_id) || !parts.TryGetValue(row.part_id, out var part) || part.kind != "accessory"
                    || !double.IsFinite(row.reference_mass_kg) || row.reference_mass_kg <= 0
                    || Math.Abs(row.reference_mass_kg - part.mass_kg) > .000001)
                    throw new InvalidDataException("Armor policy disagrees with trusted part masses");
            value._internalMass = value.internal_mass_budgets.ToDictionary(row => row.family_id, row => row.mass_kg, StringComparer.Ordinal);
            foreach (var pair in value._internalMass)
                if (!metadata.parts.Any(part => part.kind == "chassis" && part.family_id == pair.Key && part.internal_mass_kg == pair.Value)
                    || !double.IsFinite(pair.Value) || pair.Value < 0 || pair.Value > 1000)
                    throw new InvalidDataException("Invalid chassis internal mass budget");
            return value;
        }
        public bool IsArmor(string partId) => _armor.Contains(partId);
        public ArmorMaterialDefinition Material(string id)
        {
            if (id == null || !_materials.TryGetValue(id, out var material)) throw new InvalidDataException("Unknown armor material");
            return material;
        }
        public double InternalMass(string familyId)
        {
            if (!_internalMass.TryGetValue(familyId, out double mass)) throw new InvalidDataException("Unknown chassis internal mass budget");
            return mass;
        }
        public double DensityRatio(AssemblyInstance row) => IsArmor(row.part_id) ? Material(row.armor_material).density_kg_m3 / reference_density_kg_m3 : 1;
        public double MaximumHp(AssemblyDesign design, AssemblyPartMeta[] parts)
        {
            var masses = parts.ToDictionary(p => p.part_id, p => p.mass_kg, StringComparer.Ordinal);
            double armor = design.instances.Where(row => IsArmor(row.part_id)).Sum(row =>
                masses[row.part_id] * Math.Pow(row.scale, 3) * Material(row.armor_material).protection_factor);
            double maximum = Math.Round(core_hp + hp_per_reference_armor_kg * armor, 6, MidpointRounding.ToEven);
            if (!double.IsFinite(maximum) || maximum < core_hp || maximum > max_hp_limit) throw new InvalidDataException("Custom armor HP exceeds its simulation bounds");
            return maximum;
        }
    }
}
