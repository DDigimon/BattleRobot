"""Source-free workshop views of the canonical numbered parts library."""

import copy
from functools import lru_cache
import json
import math
from pathlib import Path
import re


BASE = Path(__file__).resolve().parent
PREFIXES = {"chassis": "C", "wheels": "W", "weapons": "G", "armor": "A", "tires": "T"}
KINDS = {"chassis": "底盘", "wheel": "轮组与轮毂", "tire": "轮胎", "weapon": "武器",
         "accessory": "结构配件"}
CATEGORIES = {"armor": "装甲", "mounts_and_actuation": "安装与传动结构",
              "ground_support": "地面支撑", "fixed_contacts": "固定接触件",
              "hardware_and_enclosures": "壳体与紧固件"}
ACTION_TEXT = {"static": "固定安装，无独立武器动作。",
               "spin": "绑定的武器键按一次启动旋转，再按一次停止。",
               "cycle": "绑定的武器键触发一次完整动作，动作中不排队。",
               "grip": "绑定的武器键按一次夹紧并保持，再按一次松开。"}
EN = {
    "底盘": "Chassis", "轮组与轮毂": "Wheels and rims", "轮胎": "Tire", "武器": "Weapon",
    "结构配件": "Structural accessory", "装甲": "Armor", "安装与传动结构": "Mounting and actuation structure",
    "地面支撑": "Ground support", "固定接触件": "Fixed contact component", "壳体与紧固件": "Enclosures and fasteners",
    "零件": "Part", "旋转武器": "Spinning weapon", "摆动或升降武器": "Swinging or lifting weapon",
    "夹持武器": "Gripping weapon", "底盘组件": "Chassis assembly", "轮组组件": "Wheel assembly",
    "武器组件": "Weapon assembly", "装甲组件": "Armor assembly", "组件": "Assembly",
    "零件待编号": "Part number pending", "组件待编号": "Assembly number pending", "武器待编号": "Weapon number pending",
    "固定安装，无独立武器动作。": "Fixed installation; no independent weapon action.",
    "绑定的武器键按一次启动旋转，再按一次停止。": "Press the assigned weapon key once to start spinning; press again to stop.",
    "绑定的武器键触发一次完整动作，动作中不排队。": "Press the assigned weapon key for one complete action. Further presses are not queued while it is moving.",
    "绑定的武器键按一次夹紧并保持，再按一次松开。": "Press the assigned weapon key once to close and hold; press again to release.",
    "尺寸与重量为 100% 尺寸的仿真参考；实际大小、装甲材质和调参会影响装机性能。": "Dimensions and mass are simulation references at 100% size. Installed size, armor material and tuning affect performance.",
    "兼容编号只表示现有模型的配合关系，安装后仍需检查间隙与动作范围。": "Compatibility numbers describe existing model fits. Check clearances and motion range after installation.",
    "独立结构配件无额外动力；武器动作由绑定的活动部件执行。": "Structural accessories add no independent power. Weapon actions are performed by the assigned moving part.",
    "组件重量为所含零件在 100% 尺寸时的合计，不含电池和机内固定预算。": "Assembly mass is the sum of its parts at 100% size, excluding batteries and the fixed internal mass budget.",
    "组合尺寸随安装布局变化；单件尺寸和必需配件请查看组成编号。": "Assembly dimensions depend on the installation layout. See component numbers for individual dimensions and required parts.",
    "此选项不安装额外装甲；选择后会移除当前额外装甲组件。": "This option installs no additional armor. Selecting it removes the current additional armor assembly.",
    "该武器缺少可执行动作，请检查零件说明。": "This weapon has no executable action. Check its part manual.",
}


def _localize(value, locale):
    if locale != "en":
        return value
    if isinstance(value, dict):
        return {key:_localize(item, locale) for key,item in value.items()}
    if isinstance(value, list):
        return [_localize(item, locale) for item in value]
    return EN.get(value, value) if isinstance(value, str) else value


@lru_cache(maxsize=1)
def _inventory():
    catalogue = json.loads((BASE/"assembly_catalogue.json").read_text())
    runtime = json.loads((BASE/"assembly_runtime_catalogue.json").read_text())
    parts = catalogue.get("parts", {})
    if (catalogue.get("part_namespace") != "numbered_v1"
            or runtime["catalogue_revision"] != catalogue["catalogue_revision"]
            or not parts or any(not re.fullmatch(r"P-[0-9]{4}", identity) or part.get("id") != identity
                                for identity, part in parts.items())):
        raise ValueError("Numbered parts inventory is out of date")
    mapping = dict(parts={identity:identity for identity in parts}, options={})
    for category, prefix in PREFIXES.items():
        options = catalogue.get("options", {}).get(category, [])
        identities = [row["id"] for row in options]
        if (len(set(identities)) != len(identities)
                or any(not re.fullmatch(prefix+r"-[0-9]{3}", identity) for identity in identities)):
            raise ValueError("Invalid stable component numbers")
        mapping["options"][category] = {identity:identity for identity in identities}
    return mapping, catalogue, {part["part_id"]:part for part in runtime["parts"]}


def part_code(identity):
    return _inventory()[0]["parts"].get(identity)


def _codes(identities, mapping):
    return sorted({mapping[identity] for identity in identities if identity in mapping})


def _action(motion, mapping, slot=None):
    kind = motion.get("kind", "static")
    if slot is not None:
        kind = "grip" if slot.get("grip") else "spin" if slot.get("mode") == "toggle" else "cycle"
    if kind not in ACTION_TEXT:
        kind = "static"
    action = dict(kind=kind, mode="toggle" if kind == "spin" else "cycle" if kind in {"cycle", "grip"} else "empty",
                  description=ACTION_TEXT[kind], required_codes=_codes(motion.get("required_fixed_part_ids", []), mapping))
    for field in ("default_rpm", "duration_s", "default_grip_force_n", "amplitude_deg"):
        value = motion.get(field, 0)
        action[field] = value if type(value) in (int, float) and math.isfinite(value) else 0
    if slot is not None:
        action["mode"] = slot["mode"]
        if "default_rpm" in slot:
            action["default_rpm"] = slot["default_rpm"]
        if slot.get("duration_s") is not None:
            action["duration_s"] = slot["duration_s"]
    return action


def _part_manual(identity, part, mapping, runtime):
    code = mapping.get(identity)
    metadata = runtime.get(identity, {})
    motion = metadata.get("motion", {})
    dimensions = part.get("geometry", {}).get("local_bounds_m", {}).get("size")
    if dimensions is None:
        dimensions = part.get("geometry", {}).get("bounds_m", {}).get("size")
    action = _action(motion, mapping)
    kind = CATEGORIES.get(part.get("category"), KINDS.get(part.get("kind"), "零件"))
    if part.get("kind") == "weapon":
        kind = {"spin": "旋转武器", "cycle": "摆动或升降武器", "grip": "夹持武器"}.get(action["kind"], "武器")
    compatible = list(part.get("compatible_tire_part_ids", [])) + list(part.get("compatible_rim_part_ids", []))
    notes = ["尺寸与重量为 100% 尺寸的仿真参考；实际大小、装甲材质和调参会影响装机性能。",
             "兼容编号只表示现有模型的配合关系，安装后仍需检查间隙与动作范围。"]
    if part.get("kind") == "accessory":
        notes.append("独立结构配件无额外动力；武器动作由绑定的活动部件执行。")
    return dict(title=code or "零件待编号", kind=kind, dimensions_m=copy.deepcopy(dimensions), mass_kg=part["mass_kg"],
                compatible_codes=_codes(compatible, mapping), overlap_codes=_codes(part.get("included_in", []), mapping),
                action=action, notes=notes)


def _pick(value, fields):
    return {key:copy.deepcopy(value[key]) for key in fields if key in value}


def _public_catalogue(catalogue):
    """Explicit browser contract: numeric geometry and neutral references only."""
    view = _pick(catalogue, ("schema_version", "catalogue_revision", "part_namespace", "units"))
    view["coordinates"] = _pick(catalogue.get("coordinates", {}), ("forward", "up", "left", "rotation_order", "rotation_unit"))
    view["defaults"] = _pick(catalogue.get("defaults", {}), ("chassis", "wheels", "weapon", "armor"))
    battery = catalogue.get("battery", {})
    view["battery"] = _pick(battery, ("simulated", "startup_energy_wh", "mass_basis", "geometry_part_id"))
    view["battery"]["defaults"] = _pick(battery.get("defaults", {}), ("voltage_v", "capacity_ah", "mass_kg"))
    view["battery"]["limits"] = {key:_pick(value, ("min", "max", "step", "unit"))
                                for key,value in battery.get("limits", {}).items() if key in {"voltage_v", "capacity_ah", "mass_kg"}}
    view["parts"] = {}
    for identity, part in catalogue["parts"].items():
        public = _pick(part, ("id", "family_id", "kind", "category", "subcategory", "asset_id", "asset_url", "sha256",
            "mass_kg", "mass_basis", "mass_accounting", "included_in", "geometry_variant", "selectable_as_primary_chassis",
            "derived_from", "rim_part_id", "default_tire_part_id", "compatible_tire_part_ids", "compatible_rim_part_ids", "reference_quantity",
            "default_position_m", "default_rotation_deg"))
        geometry = part.get("geometry", {})
        public["geometry"] = _pick(geometry, ("root_node_indices", "exclude_node_indices", "excluded_scene_root_indices",
            "mesh_node_count", "vertex_count", "mesh_node_indices"))
        for field in ("bounds_m", "local_bounds_m"):
            if field in geometry:
                public["geometry"][field] = _pick(geometry[field], ("min", "max", "size", "center"))
        public["assembly_frame"] = _pick(part.get("assembly_frame", {}), ("world_matrix_gltf_row_major", "world_instances_gltf_row_major"))
        view["parts"][identity] = public
    view["options"] = {}
    for category, options in catalogue.get("options", {}).items():
        view["options"][category] = []
        for option in options:
            public = _pick(option, ("id", "family_id", "root_key", "weapon_key", "weapon_keys", "chassis_world_matrix_gltf_row_major",
                "internal_mass_kg", "part_id", "compatible_rim_part_ids", "dimensions_m", "mass_kg", "mass_basis", "tire_replacement"))
            public["instances"] = [_pick(row, ("key", "part_id", "parent_key", "position_m", "rotation_deg", "mount_id"))
                                   for row in option.get("instances", [])]
            view["options"][category].append(public)
    view["family_profiles"] = {identity:{key:value for key,value in profile.items() if type(value) in (int,float)}
                               for identity, profile in catalogue.get("family_profiles", {}).items()}
    if "armor_policy" in catalogue:
        policy = catalogue["armor_policy"]
        view["armor_policy"] = _pick(policy, ("schema_version", "model", "catalogue_revision", "default_material_id",
            "reference_density_kg_m3", "core_hp", "hp_per_reference_armor_kg", "max_hp_limit"))
        view["armor_policy"]["materials"] = [_pick(row, ("id", "label", "density_kg_m3", "protection_factor")) for row in policy["materials"]]
        view["armor_policy"]["armor_parts"] = [_pick(row, ("part_id", "reference_mass_kg")) for row in policy["armor_parts"]]
    return view


def present_catalogue(catalogue, locale="zh"):
    """Return a detached, source-free view of the canonical numbered library."""
    codes, _, runtime = _inventory()
    view = _public_catalogue(catalogue)
    mapping = codes["parts"]
    for identity, part in view["parts"].items():
        part["display_code"] = mapping.get(identity)
        part["label"] = mapping.get(identity) or "零件待编号"
        part["manual"] = _part_manual(identity, part, mapping, runtime)
    for category, options in view["options"].items():
        for option in options:
            code = codes["options"].get(category, {}).get(option["id"])
            identities = [row["part_id"] for row in option.get("instances", [])]
            if option.get("part_id") is not None:
                identities = [option["part_id"]]
            option["display_code"] = code
            option["label"] = code or "组件待编号"
            option["part_codes"] = _codes(identities, mapping)
            parts = [view["parts"][identity] for identity in identities if identity in view["parts"]]
            actions = [dict(part_code=mapping[identity], **view["parts"][identity]["manual"]["action"])
                       for identity in dict.fromkeys(identities) if identity in mapping and identity in view["parts"]
                       and view["parts"][identity]["manual"]["action"]["kind"] != "static"]
            option["manual"] = dict(title=code or "组件待编号", kind={"chassis":"底盘组件", "wheels":"轮组组件",
                "weapons":"武器组件", "armor":"装甲组件", "tires":"轮胎"}.get(category, "组件"),
                dimensions_m=parts[0]["manual"]["dimensions_m"] if len(parts) == 1 else None,
                mass_kg=round(sum(part["mass_kg"] for part in parts), 6), part_codes=option["part_codes"],
                compatible_codes=sorted({code for part in parts for code in part["manual"]["compatible_codes"]}),
                action=copy.deepcopy(actions[0]) if actions else _action({}, mapping), actions=actions,
                notes=["组件重量为所含零件在 100% 尺寸时的合计，不含电池和机内固定预算。",
                       "组合尺寸随安装布局变化；单件尺寸和必需配件请查看组成编号。"])
            if category == "armor" and not parts:
                option["manual"]["notes"].insert(0, "此选项不安装额外装甲；选择后会移除当前额外装甲组件。")
    if locale == "en":
        for part in view["parts"].values():
            part["manual"] = _localize(part["manual"], locale)
        for options in view["options"].values():
            for option in options:
                option["manual"] = _localize(option["manual"], locale)
    return view


def present_robot(robot, design, locale="zh"):
    """Expose custom weapon numbers from the actual saved bindings."""
    result = copy.deepcopy(robot)
    codes, catalogue, runtime = _inventory()
    rows = {row["instance_id"]:row for row in design["instances"]}
    bindings = {binding["slot"]:binding["instance_id"] for binding in design["weapon_bindings"]}
    result["weapon_slots"] = [_pick(slot, ("slot", "key", "mode", "duration_s", "installed", "grip", "damage_kind",
        "default_rpm", "default_grip_force_n", "hp_per_joule", "hp_per_n_s")) for slot in result.get("weapon_slots", [])]
    for slot in result["weapon_slots"]:
        if not slot.get("installed"):
            slot["label"] = "Not equipped" if locale == "en" else "未装备"
            continue
        row = rows.get(bindings.get(slot["slot"]))
        identity = row["part_id"] if row else None
        slot["label"] = codes["parts"].get(identity) or "武器待编号"
        slot["display_code"] = codes["parts"].get(identity)
        if identity in catalogue["parts"]:
            manual = _part_manual(identity, catalogue["parts"][identity], codes["parts"], runtime)
            manual["action"] = _action(runtime.get(identity, {}).get("motion", {}), codes["parts"], slot)
            slot["manual"] = manual
        if locale == "en":
            slot["label"] = _localize(slot["label"], locale)
            if "manual" in slot:
                slot["manual"] = _localize(slot["manual"], locale)
    return result


def manual_document(catalogue, locale="zh"):
    view = present_catalogue(catalogue, locale)
    return dict(schema_version=1,
                parts=[part["manual"] for part in sorted(view["parts"].values(), key=lambda row:row["display_code"] or "")],
                options={category:[row["manual"] for row in sorted(options, key=lambda row:row["display_code"] or "")]
                         for category, options in view.get("options", {}).items()})


def present_error(message, locale="zh"):
    if message.startswith("该武器缺少可执行动作："):
        return _localize("该武器缺少可执行动作，请检查零件说明。", locale)
    mapping = _inventory()[0]
    identifiers = dict(mapping["parts"])
    for options in mapping["options"].values():
        identifiers.update(options)
    for identity in sorted(identifiers, key=len, reverse=True):
        message = message.replace(identity, identifiers[identity])
    return message


def manual_markdown(catalogue, locale="zh"):
    """Deterministic user handout: labels/references contain numbers only."""
    if locale == "en":
        return _english_markdown(manual_document(catalogue, locale))
    document = manual_document(catalogue)
    lines = ["# 零件编号与使用说明", "", "编号固定分配；已有编号不重排。组件引用和兼容提示仅使用编号。",
             "重量、尺寸及动作参数为仿真参考；装配后仍需检查配合、间隙与运动范围。", "",
             "P 为单件；C 为底盘组件，W 为轮组，G 为武器组件，A 为装甲组件，T 为轮胎选项。", "", "## 单件", ""]
    def append(manual):
        lines.extend(["### "+manual["title"], "", "功能："+manual["kind"]+"。", "参考重量："+f'{manual["mass_kg"]:g}'+" kg。"])
        if manual["dimensions_m"] is not None:
            lines.append("参考尺寸："+" × ".join(f"{n:g}" for n in manual["dimensions_m"])+" m。")
        if manual.get("part_codes"):
            lines.append("组成："+"、".join(manual["part_codes"])+"。")
        for field, label in (("compatible_codes", "兼容编号"), ("overlap_codes", "包含此几何的编号")):
            if manual.get(field):
                lines.append(label+"："+"、".join(manual[field])+"。")
        actions = manual.get("actions") or [manual["action"]]
        for action in actions:
            text = (action.get("part_code", "")+"：" if action.get("part_code") else "动作：")+action["description"]
            if action["kind"] == "spin":
                text += f' 默认 {action["default_rpm"]:g} RPM。'
            elif action["kind"] in {"cycle", "grip"}:
                text += f' 参考周期 {action["duration_s"]:g} s，摆角 {action["amplitude_deg"]:g}°。'
                if action["kind"] == "grip":
                    text += f' 默认夹力 {action["default_grip_force_n"]:g} N。'
            if action["required_codes"]:
                text += " 必需固定件："+"、".join(action["required_codes"])+"。"
            lines.append(text)
        lines.extend(manual["notes"]+[""])
    for manual in document["parts"]:
        append(manual)
    lines.extend(["## 组件与轮胎选项", ""])
    for options in document["options"].values():
        for manual in options:
            append(manual)
    return "\n".join(lines)


def _english_markdown(document):
    lines = ["# Part numbers and operating manual", "",
             "Numbers are permanently assigned; existing numbers are never reordered. Assembly and compatibility references use numbers only.",
             "Mass, dimensions and action parameters are simulation references. Check fit, clearances and motion range after assembly.", "",
             "P: individual part; C: chassis assembly; W: wheel assembly; G: weapon assembly; A: armor assembly; T: tire option.", "", "## Individual parts", ""]
    def append(manual):
        lines.extend(["### "+manual["title"], "", "Function: "+manual["kind"]+".", f'Reference mass: {manual["mass_kg"]:g} kg.'])
        if manual["dimensions_m"] is not None:
            lines.append("Reference dimensions: "+" × ".join(f"{n:g}" for n in manual["dimensions_m"])+" m.")
        for field,label in (("part_codes", "Components"), ("compatible_codes", "Compatible numbers"), ("overlap_codes", "Numbers containing this geometry")):
            if manual.get(field):
                lines.append(label+": "+", ".join(manual[field])+".")
        for action in manual.get("actions") or [manual["action"]]:
            text = (action.get("part_code", "")+": " if action.get("part_code") else "Operation: ")+action["description"]
            if action["kind"] == "spin":
                text += f' Default speed: {action["default_rpm"]:g} RPM.'
            elif action["kind"] in {"cycle", "grip"}:
                text += f' Reference cycle: {action["duration_s"]:g} s; excursion: {action["amplitude_deg"]:g}°.'
                if action["kind"] == "grip":
                    text += f' Default grip force: {action["default_grip_force_n"]:g} N.'
            if action["required_codes"]:
                text += " Required fixed components: "+", ".join(action["required_codes"])+"."
            lines.append(text)
        lines.extend(manual["notes"]+[""])
    for manual in document["parts"]:
        append(manual)
    lines.extend(["## Assemblies and tire options", ""])
    for options in document["options"].values():
        for manual in options:
            append(manual)
    return "\n".join(lines)
