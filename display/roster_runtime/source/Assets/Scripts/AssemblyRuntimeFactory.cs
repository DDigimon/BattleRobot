using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using DGRobotWar.Roster;
using DGRobotWar.Actions;
using UnityEngine;
using UnityEngine.Rendering;

namespace DGRobotWar.RosterPreview
{
    [Serializable] public sealed class AssemblyPartsMeta { public int schema_version; public string part_namespace, catalogue_revision, parts_revision, geometry_file, geometry_sha256; public AssemblyPartMeta[] parts; public RobotProfile fallback_ai_profile; }
    [Serializable] public sealed class AssemblyPartMeta { public string part_id, family_id, kind, contact_role; public double mass_kg, internal_mass_kg; public float[] bounds_min, bounds_max; public AssemblyWheelMeta wheel; public AssemblyMotion motion; public AssemblyDamageRule damage_rule; public RobotProfile ai_profile; }
    [Serializable] public sealed class AssemblyDamageRule { public string kind; public double hp_per_joule, hp_per_n_s; }
    [Serializable] public sealed class AssemblyWheelMeta { public bool enabled, driven; public float[] axis, pivot; public float radius_m; }
    [Serializable] public sealed class AssemblyMotion { public string kind, mode; public float[] axis, pivot; public float amplitude_deg, duration_s, default_rpm, default_grip_force_n, lever_arm_m, spin_sign; public bool continuous; public string[] required_fixed_part_ids; }
    [Serializable] public sealed class AssemblyGeometry { public int schema_version; public string part_namespace, catalogue_revision, parts_revision; public AssemblyMaterial[] materials; public AssemblyMesh[] meshes; public AssemblyPartGeometry[] parts; }
    [Serializable] public sealed class AssemblyMaterial { public string id; public float[] color; public float metallic, roughness; public bool double_sided; }
    [Serializable] public sealed class AssemblyMesh { public string id; public float[] vertices, normals; public int[] triangles; }
    [Serializable] public sealed class AssemblyPartGeometry { public string part_id; public AssemblyNode[] nodes; }
    [Serializable] public sealed class AssemblyNode { public string name; public int parent_index; public float[] position, rotation, scale; public AssemblyPrimitive[] primitives; }
    [Serializable] public sealed class AssemblyPrimitive { public string mesh_id, material_id; public bool collision_enabled; }
    [Serializable] public sealed class AssemblyArtifact { public int schema_version; public string robot_id, design_id, catalogue_revision, parts_revision; public long design_revision; public AssemblyDesign design; public RuntimeRosterEntry runtime_entry; public BatteryValues default_battery; }
    [Serializable] public sealed class AssemblyDesign { public int schema_version; public string catalogue_revision, name; public AssemblyInstance[] instances; public AssemblyBinding[] weapon_bindings; public AssemblyDesignBattery battery; }
    [Serializable] public sealed class AssemblyDesignBattery { public int count; public double voltage_v = double.NaN, capacity_ah = double.NaN, mass_kg = double.NaN; }
    [Serializable] public sealed class AssemblyInstance { public string instance_id, part_id, parent_instance_id, mount_id, armor_material; public float[] position_m, rotation_deg; public double scale; }
    [Serializable] public sealed class AssemblyBinding { public int slot; public string instance_id; }

    public sealed class AssemblyRuntimeFactory
    {
        public readonly AssemblyPartsMeta Meta;
        readonly Dictionary<string, AssemblyPartMeta> _parts;
        readonly Dictionary<string, AssemblyPartGeometry> _geometry;
        readonly Dictionary<string, Mesh> _meshes = new Dictionary<string, Mesh>();
        readonly Dictionary<string, Material> _materials = new Dictionary<string, Material>();
        readonly PhysicsMaterial _contact, _rolling, _grip, _smooth;
        readonly string _displayDirectory;
        AssemblyArmorPolicy _armorPolicy;
        AssemblyArmorPolicy ArmorPolicy => _armorPolicy ?? (_armorPolicy = AssemblyArmorPolicy.Load(_displayDirectory, Meta));
        public AssemblyRuntimeFactory(string displayDirectory)
        {
            _displayDirectory = displayDirectory;
            string metaPath = Path.Combine(displayDirectory, "assembly_runtime_catalogue.json");
            Meta = JsonUtility.FromJson<AssemblyPartsMeta>(File.ReadAllText(metaPath));
            if (Meta == null || Meta.schema_version != 1 || Meta.part_namespace != "numbered_v1" || Meta.parts == null || Meta.parts.Length < 1
                || Meta.geometry_file != "assembly_parts_runtime.json" || !AssemblyRuntimeRegistry.Digest(Meta.parts_revision)) throw new InvalidDataException("Invalid assembly runtime metadata");
            string geometryPath = Path.Combine(displayDirectory, Meta.geometry_file);
            if (AssemblyRuntimeRegistry.Hash(geometryPath) != Meta.geometry_sha256) throw new InvalidDataException("Assembly geometry digest mismatch");
            var geometry = JsonUtility.FromJson<AssemblyGeometry>(File.ReadAllText(geometryPath));
            if (geometry == null || geometry.schema_version != 1 || geometry.part_namespace != Meta.part_namespace || geometry.parts_revision != Meta.parts_revision || geometry.catalogue_revision != Meta.catalogue_revision)
                throw new InvalidDataException("Assembly geometry revision mismatch");
            _parts = Meta.parts.ToDictionary(p => p.part_id, StringComparer.Ordinal); _geometry = geometry.parts.ToDictionary(p => p.part_id, StringComparer.Ordinal);
            if (!_parts.Keys.OrderBy(id => id).SequenceEqual(_geometry.Keys.OrderBy(id => id))) throw new InvalidDataException("Assembly geometry part membership mismatch");
            foreach (var part in Meta.parts) {
                if (!Regex.IsMatch(part.part_id ?? "", "^P-[0-9]{4}$") || !Regex.IsMatch(part.family_id ?? "", "^C-[0-9]{3}$")
                    || !new[] { "chassis", "wheel", "tire", "weapon", "accessory" }.Contains(part.kind)
                    || !double.IsFinite(part.mass_kg) || part.mass_kg <= 0 || !double.IsFinite(part.internal_mass_kg)
                    || part.internal_mass_kg < 0 || part.internal_mass_kg > 1000 || part.kind != "chassis" && part.internal_mass_kg != 0
                    || !new[] { "", "scoop", "lower_jaw" }.Contains(part.contact_role ?? ""))
                    throw new InvalidDataException("Invalid numbered part capability");
                RobotProfiles.Validate(part.ai_profile);
                if (part.ai_profile.Id != part.family_id) throw new InvalidDataException("Part AI capability belongs to another family");
                ValidateDamageRule(part.damage_rule);
                if (part.motion == null || !new[] { "static", "spin", "cycle", "grip" }.Contains(part.motion.kind)
                    || part.kind != "weapon" && part.damage_rule.kind != "none"
                    || part.motion.kind == "spin" && part.damage_rule.kind != "spin"
                    || part.motion.kind == "grip" && part.damage_rule.kind != "grip"
                    || part.motion.kind == "static" && part.damage_rule.kind != "none"
                    || part.motion.kind == "cycle" && part.damage_rule.kind != "none" && part.damage_rule.kind != "swing")
                    throw new InvalidDataException("Numbered part motion and damage channels disagree");
            }
            RobotProfiles.Validate(Meta.fallback_ai_profile);
            if (!Meta.parts.Any(part => part.kind == "chassis" && part.family_id == Meta.fallback_ai_profile.Id))
                throw new InvalidDataException("Fallback AI capability has no chassis family");
            foreach (var material in geometry.materials) {
                if (material.color == null || material.color.Length != 4) throw new InvalidDataException("Invalid assembly material");
                var m = new Material(Shader.Find("Standard")) { name = "Assembly " + material.id, enableInstancing = true };
                m.color = new Color(material.color[0], material.color[1], material.color[2], material.color[3]);
                m.SetFloat("_Metallic", material.metallic); m.SetFloat("_Glossiness", 1 - material.roughness);
                if (material.double_sided) m.SetInt("_Cull", (int)CullMode.Off);
                _materials.Add(material.id, m);
            }
            foreach (var source in geometry.meshes) {
                if (source.vertices == null || source.vertices.Length % 3 != 0 || source.triangles == null || source.triangles.Length % 3 != 0
                    || source.vertices.Length > 3000000 || source.vertices.Any(v => !float.IsFinite(v))) throw new InvalidDataException("Invalid assembly mesh");
                var vertices = new Vector3[source.vertices.Length / 3];
                for (int i = 0; i < vertices.Length; i++) vertices[i] = Position(source.vertices, i * 3);
                int[] triangles = (int[])source.triangles.Clone();
                for (int i = 0; i < triangles.Length; i += 3) { int swap = triangles[i]; triangles[i] = triangles[i + 2]; triangles[i + 2] = swap; }
                if (triangles.Any(v => v < 0 || v >= vertices.Length)) throw new InvalidDataException("Invalid assembly triangle index");
                var mesh = new Mesh { name = "Assembly " + source.id, indexFormat = vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                mesh.vertices = vertices; mesh.triangles = triangles;
                if (source.normals != null && source.normals.Length == source.vertices.Length) {
                    var normals = new Vector3[vertices.Length]; for (int i = 0; i < normals.Length; i++) normals[i] = Position(source.normals, i * 3); mesh.normals = normals;
                } else mesh.RecalculateNormals();
                mesh.RecalculateBounds(); _meshes.Add(source.id, mesh);
            }
            _contact = Contact("Assembly chassis", .8f, .65f); _rolling = Contact("Assembly rolling", .18f, .12f); _grip = Contact("Assembly weapon", .95f, .85f); _smooth = Contact("Assembly scoop/jaw", .06f, .04f);
            _rolling.frictionCombine = _smooth.frictionCombine = PhysicsMaterialCombine.Minimum; _grip.frictionCombine = PhysicsMaterialCombine.Maximum;
        }
        static PhysicsMaterial Contact(string name, float a, float b) => new PhysicsMaterial(name) { staticFriction = a, dynamicFriction = b, frictionCombine = PhysicsMaterialCombine.Average, bounciness = 0 };
        static void ValidateDamageRule(AssemblyDamageRule rule) {
            if (rule == null || !new[] { "none", "spin", "swing", "grip" }.Contains(rule.kind)
                || !double.IsFinite(rule.hp_per_joule) || !double.IsFinite(rule.hp_per_n_s)
                || (rule.kind == "none" ? rule.hp_per_joule != 0 || rule.hp_per_n_s != 0
                    : rule.kind == "grip" ? rule.hp_per_joule != 0 || rule.hp_per_n_s <= 0
                    : rule.hp_per_joule <= 0 || rule.hp_per_n_s != 0))
                throw new InvalidDataException("Invalid numbered part damage capability");
        }
        public static Vector3 Position(float[] a, int start = 0) {
            if (a == null || a.Length < start + 3 || !float.IsFinite(a[start]) || !float.IsFinite(a[start + 1]) || !float.IsFinite(a[start + 2])) throw new InvalidDataException("Invalid assembly vector");
            return new Vector3(a[start], a[start + 1], -a[start + 2]);
        }
        public static Quaternion Rotation(float[] q) {
            if (q == null || q.Length != 4 || q.Any(v => !float.IsFinite(v))) throw new InvalidDataException("Invalid assembly quaternion");
            var rotation = new Quaternion(-q[0], -q[1], q[2], q[3]);
            if (Mathf.Abs(Quaternion.Dot(rotation, rotation) - 1) > .001f) throw new InvalidDataException("Non-unit assembly quaternion"); return rotation;
        }
        public static Quaternion RecipeRotation(float[] e) {
            if (e == null || e.Length != 3 || e.Any(v => !float.IsFinite(v) || Mathf.Abs(v) > 360)) throw new InvalidDataException("Invalid assembly Euler XYZ");
            Quaternion q = Quaternion.AngleAxis(e[0], Vector3.right) * Quaternion.AngleAxis(e[1], Vector3.up) * Quaternion.AngleAxis(e[2], Vector3.forward);
            return new Quaternion(-q.x, -q.y, q.z, q.w);
        }
        Dictionary<string, double> EffectiveScales(AssemblyDesign design, Dictionary<string, AssemblyInstance> instances)
        {
            if (design.schema_version < 1 || design.schema_version > 4) throw new InvalidDataException("Unsupported custom recipe schema");
            var scales = new Dictionary<string, double>();
            double Local(AssemblyInstance row) {
                if (design.schema_version == 1) {
                    // Immutable v1 recipes predate scaling. An absent field
                    // deserializes as0; reserialized legacy recipes may use1.
                    if (row.scale != 0 && row.scale != 1) throw new InvalidDataException("Legacy assembly scale must be1");
                    return 1;
                }
                if (!double.IsFinite(row.scale) || row.scale < .5 || row.scale > 2) throw new InvalidDataException("Assembly scale must be between0.5 and2");
                return row.scale;
            }
            foreach (var row in design.instances) {
                double scale = Local(row); var current = row;
                var visited = new HashSet<string> { row.instance_id };
                while (!string.IsNullOrEmpty(current.parent_instance_id)) {
                    if (!instances.TryGetValue(current.parent_instance_id, out current) || !visited.Add(current.instance_id)) throw new InvalidDataException("Invalid scaled assembly hierarchy");
                    if (design.schema_version == 2) scale *= Local(current);
                    else Local(current);
                }
                if (!double.IsFinite(scale) || scale < .5 || scale > 2) throw new InvalidDataException("Effective assembly scale must be between0.5 and2");
                string kind = _parts[row.part_id].kind;
                if (design.schema_version == 2 && kind != "weapon" && kind != "accessory" && (Local(row) != 1 || scale != 1)) throw new InvalidDataException("Only weapon and armor parts can be resized in a v2 recipe");
                scales.Add(row.instance_id, scale);
            }
            return scales;
        }
        double PartMass(AssemblyInstance row, Dictionary<string, double> scales, bool materials) => _parts[row.part_id].mass_kg * Math.Pow(scales[row.instance_id], 3)
            * (materials ? ArmorPolicy.DensityRatio(row) : 1);
        public DamageRule[] Validate(AssemblyArtifact artifact)
        {
            if (artifact == null || artifact.schema_version != 1 || !AssemblyRuntimeRegistry.ValidRobotId(artifact.robot_id)
                || artifact.runtime_entry == null || artifact.runtime_entry.id != artifact.robot_id || artifact.design == null
                || artifact.catalogue_revision != Meta.catalogue_revision || artifact.parts_revision != Meta.parts_revision || artifact.design.catalogue_revision != Meta.catalogue_revision)
                throw new InvalidDataException("Invalid custom publication identity/revisions");
            var design = artifact.design; var entry = artifact.runtime_entry;
            if (design.instances == null || design.instances.Length < 1 || design.instances.Length > 128 || design.weapon_bindings == null || design.weapon_bindings.Length > 4)
                throw new InvalidDataException("Invalid custom recipe size");
            var instances = design.instances.ToDictionary(i => i.instance_id, StringComparer.Ordinal);
            if (instances.Count != design.instances.Length || design.instances.Count(i => string.IsNullOrEmpty(i.parent_instance_id)) != 1) throw new InvalidDataException("Custom recipe requires one root");
            foreach (var instance in design.instances) {
                if (!_parts.ContainsKey(instance.part_id) || !_geometry.ContainsKey(instance.part_id)) throw new InvalidDataException("Unknown assembly part");
                var visited = new HashSet<string>(); var current = instance;
                while (current != null) { if (!visited.Add(current.instance_id)) throw new InvalidDataException("Assembly parent cycle");
                    if (string.IsNullOrEmpty(current.parent_instance_id)) break;
                    if (!instances.TryGetValue(current.parent_instance_id, out current)) throw new InvalidDataException("Missing assembly parent"); }
                if (Position(instance.position_m).sqrMagnitude > 75.001f) throw new InvalidDataException("Assembly mount exceeds5m axes"); RecipeRotation(instance.rotation_deg);
            }
            var scales = EffectiveScales(design, instances);
            if (design.schema_version >= 3) foreach (var row in design.instances.Where(i => _parts[i.part_id].kind == "tire")) {
                if (string.IsNullOrEmpty(row.parent_instance_id) || !instances.TryGetValue(row.parent_instance_id, out var rim)
                    || _parts[rim.part_id].kind != "wheel" || row.scale != rim.scale)
                    throw new InvalidDataException("A resized tire must match its parent wheel size");
            }
            foreach (var row in design.instances) {
                if (design.schema_version == 4 && ArmorPolicy.IsArmor(row.part_id)) ArmorPolicy.Material(row.armor_material);
                else if (!string.IsNullOrEmpty(row.armor_material)) throw new InvalidDataException("Material overrides are limited to v4 armor parts");
            }
            if (_parts[design.instances.Single(i => string.IsNullOrEmpty(i.parent_instance_id)).part_id].kind != "chassis") throw new InvalidDataException("Custom root is not a chassis");
            if (!design.instances.Any(i => _parts[i.part_id].wheel != null && _parts[i.part_id].wheel.enabled)) throw new InvalidDataException("Custom robot requires drive wheels");
            if (entry.mass == null || artifact.default_battery == null || !double.IsFinite(entry.mass.reference_total_mass_kg) || entry.mass.reference_total_mass_kg <= 0 || entry.mass.reference_total_mass_kg > 1000
                || entry.mass.reference_battery_mass_kg != artifact.default_battery.mass_kg
                || entry.mass.reference_total_mass_kg + .00001 < design.instances.Sum(i => PartMass(i, scales, design.schema_version == 4)) + artifact.default_battery.mass_kg)
                throw new InvalidDataException("Invalid custom mass accounting");
            if (entry.modes == null || entry.modes.Length != 4 || entry.weapon_rpm == null || entry.weapon_rpm.Length != 4
                || entry.weapon_cycle_speed == null || entry.weapon_cycle_speed.Length != 4 || entry.weapon_grip_force_n == null || entry.weapon_grip_force_n.Length != 4
                || !double.IsFinite(entry.drive_speed_m_s) || entry.drive_speed_m_s < 0 || entry.drive_speed_m_s > 5
                || !double.IsFinite(entry.turn_speed_deg_s) || entry.turn_speed_deg_s < 0 || entry.turn_speed_deg_s > 360) throw new InvalidDataException("Invalid custom drive/weapon defaults");
            if (!double.IsFinite(artifact.default_battery.voltage_v) || artifact.default_battery.voltage_v < 6 || artifact.default_battery.voltage_v > 72
                || !double.IsFinite(artifact.default_battery.capacity_ah) || artifact.default_battery.capacity_ah < .1 || artifact.default_battery.capacity_ah > 50
                || !double.IsFinite(artifact.default_battery.mass_kg) || artifact.default_battery.mass_kg < .1 || artifact.default_battery.mass_kg > 30)
                throw new InvalidDataException("Invalid custom battery defaults");
            if (design.battery == null) throw new InvalidDataException("Missing custom battery recipe");
            if (design.schema_version >= 2) {
                int count = design.battery.count;
                if (count < 1 || count > 5 || artifact.default_battery.voltage_v != 24
                    || artifact.default_battery.capacity_ah != 5 * count || artifact.default_battery.mass_kg != 6 * count)
                    throw new InvalidDataException("Custom battery pack count/defaults disagree");
            } else if (design.battery.voltage_v != artifact.default_battery.voltage_v
                || design.battery.capacity_ah != artifact.default_battery.capacity_ah || design.battery.mass_kg != artifact.default_battery.mass_kg)
                throw new InvalidDataException("Legacy custom battery defaults disagree");
            if (design.schema_version == 4) {
                double maximum = ArmorPolicy.MaximumHp(design, Meta.parts);
                var root = design.instances.Single(i => string.IsNullOrEmpty(i.parent_instance_id));
                double mass = Math.Round(design.instances.Sum(i => PartMass(i, scales, true)) + artifact.default_battery.mass_kg
                    + ArmorPolicy.InternalMass(_parts[root.part_id].family_id), 6, MidpointRounding.ToEven);
                if (ArmorPolicy.InternalMass(_parts[root.part_id].family_id) != _parts[root.part_id].internal_mass_kg)
                    throw new InvalidDataException("Chassis internal mass capability disagrees with its family policy");
                if (!double.IsFinite(entry.max_hp) || Math.Abs(entry.max_hp - maximum) > .0000005
                    || Math.Abs(entry.mass.reference_total_mass_kg - mass) > .0000005)
                    throw new InvalidDataException("Custom material mass or armor HP disagrees with trusted policy");
                entry.HasArmorHealth = true;
            } else {
                if (entry.max_hp != 0 && entry.max_hp != 1000) throw new InvalidDataException("Legacy custom maximum HP must stay1000");
                entry.max_hp = 1000; entry.HasArmorHealth = false;
            }
            for (int i = 0; i < 4; i++) if (!double.IsFinite(entry.weapon_rpm[i]) || entry.weapon_rpm[i] < 0 || entry.weapon_rpm[i] > 600
                || (entry.modes[i] != "toggle" && entry.weapon_rpm[i] != 0) || !double.IsFinite(entry.weapon_cycle_speed[i])
                || entry.weapon_cycle_speed[i] < .25 || entry.weapon_cycle_speed[i] > 4 || !double.IsFinite(entry.weapon_grip_force_n[i])
                || entry.weapon_grip_force_n[i] < 0 || entry.weapon_grip_force_n[i] > 5000) throw new InvalidDataException("Invalid custom weapon defaults");
            entry.default_battery = artifact.default_battery.Copy();
            var rules = new List<DamageRule>(); var slots = new HashSet<int>(); var bound = new HashSet<string>();
            foreach (var binding in design.weapon_bindings) {
                if (binding.slot < 0 || binding.slot > 3 || !slots.Add(binding.slot) || !bound.Add(binding.instance_id) || !instances.TryGetValue(binding.instance_id, out var instance)) throw new InvalidDataException("Invalid custom weapon binding");
                var part = _parts[instance.part_id]; var motion = part.motion;
                if (part.kind != "weapon" || motion == null || motion.kind == "static" || (!motion.continuous && motion.duration_s <= 0) || Position(motion.axis).sqrMagnitude < .9f) throw new InvalidDataException("Unsupported custom weapon motion");
                if (motion.required_fixed_part_ids != null && motion.required_fixed_part_ids.Any(id => !design.instances.Any(i => i.part_id == id))) throw new InvalidDataException("Weapon requires its fixed opposing jaw/support");
                if (entry.modes[binding.slot] != (motion.continuous ? "toggle" : "cycle")) throw new InvalidDataException("Custom slot mode disagrees with trusted part motion");
                var original = part.damage_rule;
                ValidateDamageRule(original);
                rules.Add(new DamageRule { robot_id = artifact.robot_id, slot = binding.slot, kind = original.kind, hp_per_joule = original.hp_per_joule, hp_per_n_s = original.hp_per_n_s });
            }
            for (int slot = 0; slot < 4; slot++) if (!slots.Contains(slot) && entry.modes[slot] != "empty") throw new InvalidDataException("Custom default points to an unbound weapon");
            return rules.ToArray();
        }
        public RobotProfile Profile(AssemblyArtifact artifact) {
            var binding = artifact.design.weapon_bindings.OrderBy(b => {
                var m = _parts[artifact.design.instances.Single(i => i.instance_id == b.instance_id).part_id].motion;
                return m.kind == "grip" ? 0 : m.continuous ? 2 : 1;
            }).ThenBy(b => b.slot).FirstOrDefault();
            var part = binding == null ? null : _parts[artifact.design.instances.Single(i => i.instance_id == binding.instance_id).part_id];
            var profile = JsonUtility.FromJson<RobotProfile>(JsonUtility.ToJson(part != null ? part.ai_profile : Meta.fallback_ai_profile));
            profile.Id = artifact.robot_id; profile.AttackSlot = binding != null ? binding.slot : 0; profile.SpinSlot = -1;
            foreach (var b in artifact.design.weapon_bindings) if (_parts[artifact.design.instances.Single(i => i.instance_id == b.instance_id).part_id].motion.continuous) { profile.SpinSlot = b.slot; break; }
            return profile;
        }
        public RosterRobot Build(AssemblyArtifact artifact, Transform spawn, int layer)
        {
            var root = new GameObject("Assembly " + artifact.robot_id + (layer == 11 ? " red" : " blue")); root.SetActive(false);
            try {
                var control = root.AddComponent<RosterController>(); control.PollKeyboard = false; control.AllowUnfocusedExternalInput = true; control.PreviewDrive = control.ApplyActionTransforms = false;
                var actor = root.AddComponent<PhysicsActor>(); actor.LocalForward = Vector3.right; actor.LocalUp = Vector3.up;
                actor.Body = Body(root, (float)artifact.runtime_entry.mass.reference_total_mass_kg);
                actor.ChassisProbe = root.AddComponent<PhysicsContactProbe>(); actor.ChassisProbe.Actor = actor;
                var robot = new RosterRobot { Id = artifact.robot_id, Root = root, Control = control, Physics = actor, Nodes = Array.Empty<Transform>() }; actor.Robot = robot;
                var instances = artifact.design.instances.ToDictionary(i => i.instance_id); var scales = EffectiveScales(artifact.design, instances);
                var objects = new Dictionary<string, GameObject>(); var pending = instances.Values.ToList();
                var partFilters = new Dictionary<string, List<MeshFilter>>(); var partColliders = new Dictionary<string, List<Collider>>();
                while (pending.Count > 0) {
                    int progress = 0;
                    foreach (var instance in pending.ToArray()) {
                        if (!string.IsNullOrEmpty(instance.parent_instance_id) && !objects.ContainsKey(instance.parent_instance_id)) continue;
                        var part = new GameObject(instance.instance_id); part.transform.SetParent(string.IsNullOrEmpty(instance.parent_instance_id) ? root.transform : objects[instance.parent_instance_id].transform, false);
                        part.transform.localPosition = Position(instance.position_m); part.transform.localRotation = RecipeRotation(instance.rotation_deg);
                        double localScale = artifact.design.schema_version >= 3
                            ? scales[instance.instance_id] / (string.IsNullOrEmpty(instance.parent_instance_id) ? 1 : scales[instance.parent_instance_id])
                            : artifact.design.schema_version == 2 ? instance.scale : 1;
                        part.transform.localScale = Vector3.one * (float)localScale; objects.Add(instance.instance_id, part);
                        partFilters.Add(instance.instance_id, new List<MeshFilter>()); partColliders.Add(instance.instance_id, new List<Collider>());
                        var nodes = new List<Transform>();
                        foreach (var source in _geometry[instance.part_id].nodes) {
                            if (source.parent_index >= nodes.Count || source.parent_index < -1) throw new InvalidDataException("Invalid geometry hierarchy");
                            var node = new GameObject(_parts[instance.part_id].contact_role == "lower_jaw" ? "lower_jaw" : source.name);
                            node.transform.SetParent(source.parent_index < 0 ? part.transform : nodes[source.parent_index], false);
                            node.transform.localPosition = Position(source.position); node.transform.localRotation = Rotation(source.rotation);
                            if (source.scale == null || source.scale.Length != 3 || source.scale.Any(v => !float.IsFinite(v) || v <= 0)) throw new InvalidDataException("Invalid geometry scale");
                            node.transform.localScale = new Vector3(source.scale[0], source.scale[1], source.scale[2]); nodes.Add(node.transform);
                            foreach (var primitive in source.primitives ?? Array.Empty<AssemblyPrimitive>()) {
                                var visual = new GameObject("mesh " + primitive.mesh_id); visual.transform.SetParent(node.transform, false);
                                var mesh = _meshes[primitive.mesh_id]; var filter = visual.AddComponent<MeshFilter>(); filter.sharedMesh = mesh;
                                partFilters[instance.instance_id].Add(filter); visual.AddComponent<MeshRenderer>().sharedMaterial = _materials[primitive.material_id];
                                Vector3 size = mesh.bounds.size;
                                if (primitive.collision_enabled && Mathf.Min(size.x, size.y, size.z) >= .006f && size.x * size.y * size.z >= .000005f) {
                                    var collider = visual.AddComponent<MeshCollider>(); collider.sharedMesh = mesh; collider.convex = true; collider.contactOffset = .003f;
                                    partColliders[instance.instance_id].Add(collider);
                                    var partMeta = _parts[instance.part_id];
                                    bool scoop = partMeta.contact_role == "scoop";
                                    collider.sharedMaterial = partMeta.contact_role == "lower_jaw" || (partMeta.kind == "weapon" && scoop) ? _smooth : partMeta.kind == "weapon" ? _grip : _rolling;
                                }
                            }
                        }
                        pending.Remove(instance); progress++;
                    }
                    if (progress == 0) throw new InvalidDataException("Assembly hierarchy cannot be resolved");
                }
                var weapons = new List<PhysicsWeapon>(); var bindings = artifact.design.weapon_bindings.ToDictionary(b => b.instance_id);
                foreach (var instance in artifact.design.instances.OrderBy(i => Depth(i, instances))) if (bindings.TryGetValue(instance.instance_id, out var binding)) {
                    var motion = _parts[instance.part_id].motion; Transform visual = objects[instance.instance_id].transform;
                    var connected = visual.parent.GetComponentInParent<Rigidbody>(true);
                    var frame = new GameObject("Assembly weapon slot " + binding.slot); frame.transform.SetParent(connected.transform, false);
                    frame.transform.SetPositionAndRotation(visual.TransformPoint(Position(motion.pivot)), visual.rotation); visual.SetParent(frame.transform, true);
                    float mass = (float)artifact.design.instances.Where(i => Owner(i, instances, bindings) == instance.instance_id).Sum(i => PartMass(i, scales, artifact.design.schema_version == 4));
                    var body = Body(frame, mass); Vector3 axis = -Position(motion.axis).normalized;
                    var hinge = frame.AddComponent<HingeJoint>(); hinge.connectedBody = connected; hinge.autoConfigureConnectedAnchor = false;
                    hinge.axis = axis; hinge.anchor = Vector3.zero; hinge.connectedAnchor = connected.transform.InverseTransformPoint(frame.transform.position); hinge.enableCollision = false;
                    if (!motion.continuous) { hinge.useLimits = true; var limits = hinge.limits; limits.min = Mathf.Min(0, motion.amplitude_deg); limits.max = Mathf.Max(0, motion.amplitude_deg); limits.contactDistance = .2f; hinge.limits = limits; }
                    var probe = frame.AddComponent<PhysicsContactProbe>(); probe.Actor = actor; probe.Weapon = true; probe.Slot = binding.slot;
                    var weapon = new PhysicsWeapon { Body = body, Connected = connected, Joint = hinge, Axis = axis, Slot = binding.slot, Continuous = motion.continuous,
                        Grip = motion.kind == "grip", LeverArm = (motion.lever_arm_m > 0 ? motion.lever_arm_m : .6f) * (float)scales[instance.instance_id], Probe = probe,
                        RestRelativeRotation = Quaternion.Inverse(connected.transform.rotation) * frame.transform.rotation };
                    weapons.Add(weapon);
                    control.Slots[binding.slot] = new RosterController.ActionSlot { Node = frame.transform, Label = instance.part_id, LocalAxis = axis, Continuous = motion.continuous,
                        Amplitude = motion.continuous ? Mathf.Max(.01f, motion.default_rpm) * 6 * (motion.spin_sign < 0 ? -1 : 1) : motion.amplitude_deg, Duration = motion.duration_s > 0 ? motion.duration_s : 1.35f, CycleSpeed = 1 };
                }
                actor.Weapons = weapons.ToArray(); var wheels = new List<PhysicsWheel>();
                foreach (var instance in artifact.design.instances) {
                    var wheel = _parts[instance.part_id].wheel; if (wheel == null || !wheel.enabled) continue;
                    var node = objects[instance.instance_id].transform; var body = node.GetComponentInParent<Rigidbody>(true); var probe = body.GetComponent<PhysicsContactProbe>();
                    var tires = artifact.design.instances.Where(i => _parts[i.part_id].kind == "tire" && objects[i.instance_id].transform.IsChildOf(node)).ToArray();
                    var tireRoots = tires.Select(i => objects[i.instance_id]).ToArray();
                    var filters = artifact.design.schema_version >= 3
                        ? (tires.Length > 0 ? tires.SelectMany(i => partFilters[i.instance_id]) : partFilters[instance.instance_id]).ToArray()
                        : tireRoots.Length > 0 ? tireRoots.SelectMany(t => t.GetComponentsInChildren<MeshFilter>(true)).ToArray() : node.GetComponentsInChildren<MeshFilter>(true);
                    Vector3 axle = -Position(wheel.axis).normalized, pivot = node.TransformPoint(wheel.pivot != null ? Position(wheel.pivot) : Vector3.zero);
                    Vector3 axleWorld = node.TransformDirection(axle).normalized;
                    float radius = 0;
                    foreach (var filter in filters) foreach (Vector3 vertex in filter.sharedMesh.vertices) {
                        Vector3 world = filter.transform.TransformPoint(vertex) - pivot;
                        radius = Mathf.Max(radius, Vector3.ProjectOnPlane(world, axleWorld).magnitude);
                    }
                    if (!float.IsFinite(radius) || radius <= .001f) throw new InvalidDataException("Invalid assembled tire radius");
                    wheels.Add(new PhysicsWheel { Body = body, Axis = body.transform.InverseTransformDirection(node.TransformDirection(axle)).normalized, Radius = radius,
                        LeftOffset = Vector3.Dot(Vector3.Cross(Vector3.up, node.position - actor.Body.position), actor.LocalForward), Probe = probe,
                        RequireWheelSupport = artifact.design.schema_version >= 3,
                        SupportColliders = artifact.design.schema_version >= 3
                            ? (tires.Length > 0 ? tires.SelectMany(i => partColliders[i.instance_id]) : partColliders[instance.instance_id]).ToArray()
                            : null });
                    if (artifact.design.schema_version >= 3 && wheels[wheels.Count - 1].SupportColliders.Length == 0)
                        throw new InvalidDataException("A resized drive wheel requires a physical support collider");
                }
                actor.Wheels = wheels.ToArray(); robot.Nodes = weapons.Select(w => w.Body.transform).ToArray();
                if (root.GetComponentsInChildren<Collider>(true).Length < 1 || root.GetComponentsInChildren<Collider>(true).Length > 1024) throw new InvalidDataException("Assembly collision budget invalid");
                foreach (var t in root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
                Quaternion orientation = Quaternion.FromToRotation(Vector3.right, spawn.forward); root.transform.rotation = orientation;
                Bounds bounds = PhysicsDebugScene.VisibleBounds(root); root.transform.position += new Vector3(spawn.position.x - root.transform.position.x, spawn.position.y - bounds.min.y, spawn.position.z - root.transform.position.z);
                foreach (var body in root.GetComponentsInChildren<Rigidbody>(true)) { body.position = body.transform.position; body.rotation = body.transform.rotation; body.linearVelocity = body.angularVelocity = Vector3.zero; }
                return robot;
            } catch { if (Application.isPlaying) UnityEngine.Object.Destroy(root); else UnityEngine.Object.DestroyImmediate(root); throw; }
        }
        static Rigidbody Body(GameObject target, float mass) {
            if (!float.IsFinite(mass) || mass <= .01f) throw new InvalidDataException("Invalid assembly rigidbody mass");
            var body = target.AddComponent<Rigidbody>(); body.mass = mass; body.linearDamping = .12f; body.angularDamping = .2f;
            body.interpolation = RigidbodyInterpolation.Interpolate; body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative; body.solverIterations = 24; body.solverVelocityIterations = 12; body.maxAngularVelocity = 100; body.maxDepenetrationVelocity = 3; return body;
        }
        static int Depth(AssemblyInstance row, Dictionary<string, AssemblyInstance> rows) => string.IsNullOrEmpty(row.parent_instance_id) ? 0 : 1 + Depth(rows[row.parent_instance_id], rows);
        static string Owner(AssemblyInstance row, Dictionary<string, AssemblyInstance> rows, Dictionary<string, AssemblyBinding> bindings) {
            if (bindings.ContainsKey(row.instance_id)) return row.instance_id; return string.IsNullOrEmpty(row.parent_instance_id) ? "" : Owner(rows[row.parent_instance_id], rows, bindings);
        }
    }
}
