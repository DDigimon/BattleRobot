(() => {
  "use strict";
  const tr = (text) => window.DGI18n?.t(text) ?? text;
  const STORAGE_KEY = "dg-assembly-workspace:v1";
  const PART_NAMESPACE = "numbered_v1";
  const STEPS = [
    [tr("底盘"), tr("选择底盘"), tr("从现有底盘开始，确定机器人的基础。")],
    [tr("轮组 / 驱动"), tr("选择轮组"), tr("使用完整的真实轮组，也可以更换对应轮胎。")],
    [tr("武器"), tr("配置武器"), tr("选择 Q 主武器；W 可作为第二个武器槽。")],
    [tr("电池"), tr("选择电池数量"), tr("采用统一规格的仿真电池，只需选择安装几块。")],
    [
      tr("装甲 / 配重"),
      tr("调整装甲与布局"),
      tr("选择装甲材质与尺寸，实时比较重量和最大 HP。"),
    ],
    [tr("检查 / 保存"), tr("检查你的设计"), tr("核对零件、重量与配置，为设计命名并保存。")],
  ];
  const clone = (value) => JSON.parse(JSON.stringify(value));
  const uid = () => crypto.randomUUID();
  const finite = (value) => typeof value === "number" && Number.isFinite(value);
  const stable = (value) =>
    JSON.stringify(value, (_, item) =>
      item && typeof item === "object" && !Array.isArray(item)
        ? Object.keys(item)
            .sort()
            .reduce((out, key) => {
              out[key] = item[key];
              return out;
            }, {})
        : item,
    );
  const format = (value, digits = 2) =>
    finite(value) ? Number(value.toFixed(digits)).toString() : "—";
  const partOf = (catalogue, id) => catalogue?.parts?.[id];
  const optionsOf = (catalogue, group) => catalogue?.options?.[group] || [];
  const DISPLAY_CODE = /^(?:P-\d{4}|[CWGAT]-\d{3})$/;
  // Protocol IDs stay unchanged; every user-facing part name comes from this view.
  function displayName(item) {
    const code = item?.display_code || item?.label;
    return typeof code === "string" && DISPLAY_CODE.test(code)
      ? code : tr("零件待载入");
  }
  function optionMatches(option, query, catalogue) {
    const codes = [displayName(option), ...(option.part_codes || []),
      ...(option.instances || []).map((row) => displayName(partOf(catalogue, row.part_id)))];
    return codes.some((code) => DISPLAY_CODE.test(code) && code.toLowerCase().includes(query.trim().toLowerCase()));
  }
  function displayMessage(value, catalogue) {
    let text = String(value ?? "");
    const parts = Object.values(catalogue?.parts || {}),
      options = Object.values(catalogue?.options || {}).flat(),
      replacements = [...parts, ...options].flatMap((item) =>
        [item.id].filter(Boolean).map((id) => [id, displayName(item)]));
    for (const [id, code] of replacements.sort((a, b) => b[0].length - a[0].length))
      text = text.split(id).join(code);
    // Loader errors may contain authoring paths or source model names.
    if (/(?:https?:\/\/|\/assembly-assets\/|\.glb\b|asset_path)/i.test(text))
      return tr("零件处理未完成，请检查装配配置或重试加载。");
    return tr(text);
  }
  const groupParts = (draft, group) => draft.groups[group] || [];
  const rootInstance = (recipe, catalogue) =>
    recipe.instances.find(
      (item) =>
        item.parent_instance_id === null &&
        partOf(catalogue, item.part_id)?.kind === "chassis",
    );
  const BATTERY_UNIT = Object.freeze({ voltage_v: 24, capacity_ah: 5, mass_kg: 6 });
  const armorPolicy = (catalogue) => catalogue?.armor_policy;
  const armorPart = (catalogue, id) => armorPolicy(catalogue)?.armor_parts?.find((row) => row.part_id === id);
  const armorMaterial = (catalogue, id) => armorPolicy(catalogue)?.materials?.find((row) => row.id === id);
  function partMass(recipe, row, catalogue) {
    const mass = partOf(catalogue, row?.part_id)?.mass_kg, scale = effectiveScale(recipe, row);
    if (!finite(mass) || !finite(scale)) return null;
    if (recipe.schema_version === 4 && armorPart(catalogue, row.part_id)) {
      const material = armorMaterial(catalogue, row.armor_material), policy = armorPolicy(catalogue);
      return material && finite(material.density_kg_m3) && finite(policy.reference_density_kg_m3)
        ? mass * scale ** 3 * material.density_kg_m3 / policy.reference_density_kg_m3 : null;
    }
    return mass * scale ** 3;
  }
  function assignDefaultMaterial(row, catalogue) {
    if (armorPart(catalogue, row.part_id)) row.armor_material = armorPolicy(catalogue).default_material_id;
    return row;
  }
  function setArmorMaterial(draft, ids, materialID, catalogue) {
    if (!armorMaterial(catalogue, materialID)) return false;
    const selected = new Set(ids);
    if (!draft.recipe.instances.some((row) => selected.has(row.instance_id) && armorPart(catalogue, row.part_id))) return false;
    upgradeRecipe(draft, catalogue);
    for (const row of draft.recipe.instances)
      if (selected.has(row.instance_id) && armorPart(catalogue, row.part_id)) row.armor_material = materialID;
    return true;
  }
  function batteryValues(recipe) {
    if ([2, 3, 4].includes(recipe?.schema_version)) {
      const count = recipe.battery?.count;
      return Number.isInteger(count) && count >= 1 && count <= 5
        ? { voltage_v: 24, capacity_ah: 5 * count, mass_kg: 6 * count }
        : { voltage_v: null, capacity_ah: null, mass_kg: null };
    }
    return recipe?.battery || {};
  }
  function legacyBatteryCount(battery) {
    const count = battery?.capacity_ah / BATTERY_UNIT.capacity_ah;
    return Number.isInteger(count) && count >= 1 && count <= 5 &&
      battery.voltage_v === BATTERY_UNIT.voltage_v &&
      Math.abs(battery.mass_kg - BATTERY_UNIT.mass_kg * count) < 1e-9
      ? count : 1;
  }
  function upgradeRecipe(draft, catalogue) {
    if (draft.recipe.schema_version === 4) return false;
    if (!armorPolicy(catalogue)) throw Error(tr("装甲材质配置尚未载入，请刷新零件目录。"));
    const before = clone(draft.recipe),
      scales = new Map(before.instances.map((row) => [row.instance_id, effectiveScale(before, row)])),
      count = before.schema_version === 1 ? legacyBatteryCount(before.battery) : before.battery.count;
    draft.legacy_recipe_backup ||= before;
    draft.recipe.schema_version = 4;
    draft.recipe.battery = { count };
    for (const row of draft.recipe.instances) {
      row.scale = scales.get(row.instance_id);
      assignDefaultMaterial(row, catalogue);
    }
    draft.legacy_battery_notice =
      before.schema_version === 1 && stable(before.battery) !== stable(batteryValues(draft.recipe))
        ? tr("此设计已升级：旧电池自定义参数改为 1 块默认电池；原保存版本保持不变。")
        : tr("已升级装甲材质与 HP 计算；原保存版本保持不变。");
    return true;
  }
  function effectiveScale(recipe, row) {
    if ([3, 4].includes(recipe.schema_version)) return finite(row?.scale) ? row.scale : null;
    const byID = new Map(recipe.instances.map((item) => [item.instance_id, item]));
    const seen = new Set();
    let scale = 1;
    while (row) {
      if (seen.has(row.instance_id)) return null;
      seen.add(row.instance_id);
      const value = recipe.schema_version === 2 ? row.scale : 1;
      if (!finite(value)) return null;
      scale *= value;
      row = row.parent_instance_id === null ? null : byID.get(row.parent_instance_id);
    }
    return scale;
  }
  function sizeGroupMembers(draft, group) {
    const owned = groupParts(draft, group);
    if (owned.length || !["weaponQ", "weaponW"].includes(group)) return owned;
    const binding = draft.recipe.weapon_bindings.find((row) => row.slot === (group === "weaponQ" ? 0 : 1));
    if (!binding) return [];
    const ids = new Set([binding.instance_id]);
    for (let pass = 0; pass < draft.recipe.instances.length; pass++)
      for (const row of draft.recipe.instances)
        if (ids.has(row.parent_instance_id)) ids.add(row.instance_id);
    return [...ids];
  }
  function groupScale(draft, group) {
    const ids = new Set(sizeGroupMembers(draft, group));
    const root = draft.recipe.instances.find((row) => ids.has(row.instance_id) && !ids.has(row.parent_instance_id));
    return [2, 3, 4].includes(draft.recipe.schema_version) ? effectiveScale(draft.recipe, root) ?? 1 : 1;
  }
  function resizeGroup(draft, group, scale, catalogue = null) {
    if (!finite(scale) || scale < 0.5 || scale > 2) return false;
    upgradeRecipe(draft, catalogue);
    const ids = new Set(sizeGroupMembers(draft, group));
    for (const row of draft.recipe.instances)
      if (ids.has(row.instance_id)) row.scale = scale;
    for (const row of draft.recipe.instances)
      if (partOf(catalogue, row.part_id)?.kind === "tire" && ids.has(row.parent_instance_id)) row.scale = scale;
    return true;
  }
  function emptyDraft(catalogue) {
    return {
      design_id: uid(),
      revision: 0,
      dirty: true,
      step: 0,
      groups: {},
      choices: {},
      selected_instance: null,
      assembly_confirmed: false,
      updated_at: Date.now(),
      recipe: {
        schema_version: 4,
        catalogue_revision: catalogue.catalogue_revision,
        name: "未命名机器人",
        instances: [],
        weapon_bindings: [],
        battery: { count: 1 },
      },
    };
  }
  function removeInstances(draft, ids, cascade = false) {
    const removed = new Set(ids),
      before = new Map(
        draft.recipe.instances.map((item) => [item.instance_id, item]),
      );
    if (cascade)
      for (let pass = 0; pass < before.size; pass++)
        for (const item of before.values())
          if (removed.has(item.parent_instance_id))
            removed.add(item.instance_id);
    draft.recipe.instances = draft.recipe.instances.filter(
      (item) => !removed.has(item.instance_id),
    );
    for (const item of draft.recipe.instances) {
      let parent = item.parent_instance_id;
      while (parent !== null && removed.has(parent))
        parent = before.get(parent)?.parent_instance_id ?? null;
      item.parent_instance_id = parent;
    }
    draft.recipe.weapon_bindings = draft.recipe.weapon_bindings.filter(
      (item) => !removed.has(item.instance_id),
    );
    for (const key of Object.keys(draft.groups)) {
      if (draft.groups[key].some((id) => removed.has(id)))
        delete draft.choices[key];
      draft.groups[key] = draft.groups[key].filter((id) => !removed.has(id));
      if (!draft.groups[key].length) delete draft.groups[key];
    }
    if (removed.has(draft.selected_instance))
      draft.selected_instance = draft.recipe.instances[0]?.instance_id || null;
    draft.assembly_confirmed = false;
    return removed;
  }
  function removeGroup(draft, group) {
    const shared = new Set(
      Object.entries(draft.groups)
        .filter(([key]) => key !== group)
        .flatMap(([, ids]) => ids),
    );
    const removed = new Set(
      groupParts(draft, group).filter((id) => !shared.has(id)),
    );
    delete draft.groups[group];
    delete draft.choices[group];
    return removeInstances(draft, removed);
  }
  function applyOption(draft, catalogue, group, option) {
    upgradeRecipe(draft, catalogue);
    const slot = group === "weaponQ" ? 0 : group === "weaponW" ? 1 : null;
    const keys = [
      ...new Set(
        [option.weapon_key, ...(option.weapon_keys || [])].filter(Boolean),
      ),
    ];
    if (group === "weaponW" && draft.choices.weaponQ === option.id) {
      const second = option.instances.find((item) => item.key === keys[1]),
        existing =
          second &&
          draft.recipe.instances.find(
            (item) =>
              groupParts(draft, "weaponQ").includes(item.instance_id) &&
              item.part_id === second.part_id,
          );
      if (existing) {
        removeGroup(draft, "weaponW");
        draft.recipe.weapon_bindings = draft.recipe.weapon_bindings.filter(
          (item) =>
            item.slot !== 1 && item.instance_id !== existing.instance_id,
        );
        draft.recipe.weapon_bindings.push({
          slot: 1,
          instance_id: existing.instance_id,
        });
        draft.selected_instance = existing.instance_id;
      }
      return draft;
    }
    const oldRoot = rootInstance(draft.recipe, catalogue)?.instance_id;
    removeGroup(draft, group);
    const mapping = new Map(
      (option.instances || []).map((item) => [item.key, uid()]),
    );
    const chassis = rootInstance(draft.recipe, catalogue)?.instance_id || null;
    const added = (option.instances || []).map((item) => assignDefaultMaterial({
      instance_id: mapping.get(item.key),
      part_id: item.part_id,
      parent_instance_id: item.parent_key
        ? mapping.get(item.parent_key)
        : group === "chassis"
          ? null
          : chassis,
      position_m: clone(item.position_m || [0, 0, 0]),
      rotation_deg: clone(item.rotation_deg || [0, 0, 0]),
      mount_id: item.mount_id || null,
      scale: 1,
    }, catalogue));
    draft.recipe.instances.push(...added);
    draft.groups[group] = added.map((item) => item.instance_id);
    draft.choices[group] = option.id;
    if (group === "chassis") {
      const nextRoot =
        mapping.get(option.root_key) ||
        added.find(
          (item) => partOf(catalogue, item.part_id)?.kind === "chassis",
        )?.instance_id;
      for (const item of draft.recipe.instances)
        if (
          !draft.groups.chassis.includes(item.instance_id) &&
          (item.parent_instance_id === oldRoot ||
            item.parent_instance_id === null)
        )
          item.parent_instance_id = nextRoot;
    }
    if (slot !== null) {
      draft.recipe.weapon_bindings = draft.recipe.weapon_bindings.filter(
        (item) => item.slot !== slot,
      );
      for (const [index, key] of (keys.length
        ? keys
        : [option.root_key]
      ).entries()) {
        const weapon = mapping.get(key),
          nextSlot =
            index === 0
              ? slot
              : [slot + 1, slot + 2, slot + 3].find(
                  (candidate) =>
                    candidate < 4 &&
                    !draft.recipe.weapon_bindings.some(
                      (item) => item.slot === candidate,
                    ),
                );
        if (weapon && nextSlot !== undefined)
          draft.recipe.weapon_bindings.push({
            slot: nextSlot,
            instance_id: weapon,
          });
      }
    }
    draft.selected_instance =
      mapping.get(option.root_key) || added[0]?.instance_id || null;
    return draft;
  }
  function defaultDraft(catalogue) {
    return emptyDraft(catalogue);
  }
  // Only used to recognize the previous release's automatically seeded draft.
  // New designs never call this initializer.
  function legacySeedDraft(catalogue) {
    const draft = emptyDraft(catalogue),
      defaults = catalogue.defaults || {};
    for (const [group, category, preferred] of [
      ["chassis", "chassis", defaults.chassis],
      ["wheels", "wheels", defaults.wheels],
      ["weaponQ", "weapons", defaults.weapon],
    ]) {
      const option =
        optionsOf(catalogue, category).find((item) => item.id === preferred) ||
        optionsOf(catalogue, category)[0];
      if (option) applyOption(draft, catalogue, group, option);
    }
    draft.selected_instance =
      rootInstance(draft.recipe, catalogue)?.instance_id || null;
    draft.recipe.schema_version = 1;
    draft.recipe.battery = clone(catalogue.battery?.defaults || BATTERY_UNIT);
    for (const row of draft.recipe.instances) {
      delete row.scale;
      delete row.armor_material;
    }
    return draft;
  }
  function normalizedRecipe(recipe) {
    const ids = new Map(
      recipe.instances.map((item, i) => [item.instance_id, "instance_" + i]),
    );
    return {
      ...clone(recipe),
      instances: recipe.instances.map((item) => ({
        ...clone(item),
        instance_id: ids.get(item.instance_id),
        parent_instance_id:
          item.parent_instance_id === null
            ? null
            : ids.get(item.parent_instance_id) || item.parent_instance_id,
      })),
      weapon_bindings: recipe.weapon_bindings
        .map((binding) => ({
          slot: binding.slot,
          instance_id: ids.get(binding.instance_id) || binding.instance_id,
        }))
        .sort((a, b) => a.slot - b.slot),
    };
  }
  function isLegacySeed(draft, catalogue) {
    if (
      draft.revision !== 0 ||
      draft.dirty !== true ||
      draft.step !== 0 ||
      draft.pending ||
      draft.assembly_confirmed !== undefined ||
      draft.recipe.name !== "未命名机器人" ||
      draft.selected_instance !==
        rootInstance(draft.recipe, catalogue)?.instance_id
    )
      return false;
    const seed = legacySeedDraft(catalogue);
    return (
      stable(draft.choices) === stable(seed.choices) &&
      stable(Object.keys(draft.groups).sort()) ===
        stable(Object.keys(seed.groups).sort()) &&
      stable(normalizedRecipe(draft.recipe)) ===
        stable(normalizedRecipe(seed.recipe))
    );
  }
  function migrateLegacyDraft(draft, catalogue) {
    if (!isLegacySeed(draft, catalogue)) return false;
    const backup = clone(draft),
      empty = emptyDraft(catalogue);
    draft.recipe = empty.recipe;
    draft.groups = {};
    draft.choices = {};
    draft.selected_instance = null;
    draft.assembly_confirmed = false;
    draft.step = 0;
    draft.legacy_seed_backup = backup;
    draft.updated_at = Date.now();
    return true;
  }
  function optionIsSelected(draft, group, option) {
    if (draft.choices[group] === option.id && groupParts(draft, group).length)
      return true;
    return (
      group === "weaponW" &&
      draft.choices.weaponQ === option.id &&
      draft.recipe.weapon_bindings.some(
        (binding) =>
          binding.slot === 1 &&
          groupParts(draft, "weaponQ").includes(binding.instance_id),
      )
    );
  }
  function toggleOption(draft, catalogue, group, option) {
    if (!optionIsSelected(draft, group, option))
      return applyOption(draft, catalogue, group, option);
    if (groupParts(draft, group).length) removeGroup(draft, group);
    else {
      const binding = draft.recipe.weapon_bindings.find(
        (item) => item.slot === (group === "weaponW" ? 1 : 0),
      );
      if (binding) removeInstances(draft, [binding.instance_id], true);
    }
    return draft;
  }
  function inferDraft(envelope, catalogue) {
    const draft = {
      design_id: envelope.design_id,
      revision: envelope.revision,
      dirty: false,
      step: 5,
      groups: {},
      choices: {},
      selected_instance: null,
      assembly_confirmed: true,
      updated_at: Date.now(),
      recipe: clone(envelope.design),
    };
    const assigned = new Set(),
      recipe = draft.recipe,
      root = rootInstance(recipe, catalogue);
    function match(group, category, predicate) {
      const matchesPart = (instance, template) => {
        if (instance.part_id === template.part_id) return true;
        const part = partOf(catalogue, instance.part_id);
        return category === "wheels" && part?.geometry_variant === "rim_only" && part.derived_from === template.part_id;
      };
      const option = optionsOf(catalogue, category).find(
        (item) => {
          if (!predicate(item)) return false;
          const used = new Set(assigned);
          return item.instances.every((part) => {
            const instance = recipe.instances.find((instance) => matchesPart(instance, part) && !used.has(instance.instance_id));
            if (!instance) return false;
            used.add(instance.instance_id);
            return true;
          });
        },
      );
      if (!option) return;
      const ids = [];
      for (const part of option.instances) {
        const instance = recipe.instances.find(
          (instance) =>
              matchesPart(instance, part) &&
            !assigned.has(instance.instance_id),
        );
        if (instance) {
          assigned.add(instance.instance_id);
          ids.push(instance.instance_id);
        }
      }
      if (category === "wheels") {
        const wheels = new Set(ids.filter((id) => partOf(catalogue,
          recipe.instances.find((row) => row.instance_id === id)?.part_id)?.kind === "wheel"));
        for (const row of recipe.instances)
          if (partOf(catalogue, row.part_id)?.kind === "tire" && wheels.has(row.parent_instance_id)) {
            assigned.add(row.instance_id);
            ids.push(row.instance_id);
          }
      }
      draft.groups[group] = ids;
      draft.choices[group] = option.id;
    }
    if (root)
      match("chassis", "chassis", (option) =>
        option.instances.some((item) => item.part_id === root.part_id),
      );
    match("wheels", "wheels", () => true);
    for (const [group, slot] of [
      ["weaponQ", 0],
      ["weaponW", 1],
    ]) {
      const binding = recipe.weapon_bindings.find((item) => item.slot === slot),
        bound = recipe.instances.find(
          (item) => item.instance_id === binding?.instance_id,
        );
      if (bound)
        match(group, "weapons", (option) =>
          option.instances.some(
            (item) =>
              item.part_id === bound.part_id &&
              item.key ===
                (option.weapon_key ||
                  option.weapon_keys?.[0] ||
                  option.root_key),
          ),
        );
    }
    const remaining = recipe.instances.filter(
      (item) => !assigned.has(item.instance_id),
    );
    if (remaining.length)
      for (const item of remaining) {
        if (accessoryParts(catalogue).some((part) => part.id === item.part_id))
          draft.groups["accessory:" + item.instance_id] = [item.instance_id];
        else (draft.groups["armor:restored"] ||= []).push(item.instance_id);
      }
    draft.selected_instance =
      root?.instance_id || recipe.instances[0]?.instance_id || null;
    return draft;
  }
  function recipeIssues(recipe, catalogue) {
    const errors = [],
      warnings = [],
      instances = recipe.instances || [],
      ids = new Set(instances.map((item) => item.instance_id));
    if (recipe.catalogue_revision !== catalogue.catalogue_revision)
      errors.push(tr("零件目录已更新，请核对并更新此草稿的目录版本。"));
    if (!rootInstance(recipe, catalogue)) errors.push(tr("请选择一个底盘。"));
    for (const item of instances) {
      if (!partOf(catalogue, item.part_id))
        errors.push(tr("零件待载入：所选零件已不在当前目录中。"));
      if (recipe.schema_version === 4) {
        const eligible = armorPart(catalogue, item.part_id);
        if (eligible && !armorMaterial(catalogue, item.armor_material))
          errors.push(tr("请选择有效的装甲材质。"));
        if (!eligible && Object.prototype.hasOwnProperty.call(item, "armor_material"))
          errors.push(tr("只有装甲零件可以选择装甲材质。"));
      }
      if (item.parent_instance_id !== null && !ids.has(item.parent_instance_id))
        errors.push(tr("有零件缺少安装父级，请重新选择或移除该零件。"));
      if (
        !Array.isArray(item.position_m) ||
        item.position_m.length !== 3 ||
        !item.position_m.every((n) => finite(n) && Math.abs(n) <= 5)
      )
        errors.push(tr("零件位置需要在 −5 至 5 米内。"));
      if (
        !Array.isArray(item.rotation_deg) ||
        item.rotation_deg.length !== 3 ||
        !item.rotation_deg.every((n) => finite(n) && Math.abs(n) <= 360)
      )
        errors.push(tr("零件方向需要在 −360 至 360 度内。"));
      if ([2, 3, 4].includes(recipe.schema_version)) {
        const scale = effectiveScale(recipe, item), kind = partOf(catalogue, item.part_id)?.kind;
        if (!finite(item.scale) || item.scale < 0.5 || item.scale > 2 ||
          !finite(scale) || scale < 0.5 || scale > 2 ||
          (recipe.schema_version === 2 && !["weapon", "accessory"].includes(kind) && (item.scale !== 1 || scale !== 1)))
          errors.push(tr("零件实际尺寸需在 50%–200% 内。"));
        if ([3, 4].includes(recipe.schema_version) && kind === "tire") {
          const parent = instances.find((row) => row.instance_id === item.parent_instance_id);
          if (!parent || partOf(catalogue, parent.part_id)?.kind !== "wheel" || parent.scale !== item.scale)
            errors.push(tr("轮胎尺寸需要与轮毂一致，请重新选择适配轮胎。"));
        }
      }
    }
    if (ids.size !== instances.length)
      errors.push(tr("存在重复零件实例，请恢复或另存设计。"));
    const wheelCount = instances.filter(
      (item) => partOf(catalogue, item.part_id)?.kind === "wheel",
    ).length;
    if (wheelCount < 2) warnings.push(tr("当前不足两个驱动轮，请检查轮组配置。"));
    if (recipe.schema_version === 4) {
      const policy = armorPolicy(catalogue), hp = totals(recipe, catalogue).max_hp;
      if (!policy || !finite(hp) || hp <= 0 || hp > policy.max_hp_limit)
        errors.push(tr("装甲配置无效或最大 HP 超出仿真上限。"));
    }
    if ([2, 3, 4].includes(recipe.schema_version)) {
      if (!recipe.battery || stable(Object.keys(recipe.battery)) !== stable(["count"]) ||
        !Number.isInteger(recipe.battery?.count) || recipe.battery.count < 1 || recipe.battery.count > 5)
        errors.push(tr("请选择 1–5 块默认规格电池。"));
    } else {
      const limits = catalogue.battery?.limits || {
        voltage_v: { min: 6, max: 72 }, capacity_ah: { min: 0.1, max: 50 }, mass_kg: { min: 0.1, max: 30 },
      };
      for (const [key, label] of [["voltage_v", tr("电压")], ["capacity_ah", tr("容量")], ["mass_kg", tr("电池重量")]]) {
        const n = recipe.battery?.[key], bounds = limits[key];
        if (!finite(n) || n < bounds.min || n > bounds.max)
          errors.push(label + tr("需为 ") + bounds.min + "–" + bounds.max + tr("。 "));
      }
    }
    if (
      typeof recipe.name !== "string" ||
      !recipe.name.trim() ||
      recipe.name.length > 60
    )
      errors.push(tr("请填写 1–60 个字符的设计名称。"));
    const slots = new Set();
    for (const binding of recipe.weapon_bindings || []) {
      if (
        !Number.isInteger(binding.slot) ||
        binding.slot < 0 ||
        binding.slot > 3 ||
        slots.has(binding.slot) ||
        !ids.has(binding.instance_id)
      )
        errors.push(tr("武器键位需要绑定已装配零件，每个槽只能绑定一次。"));
      slots.add(binding.slot);
    }
    if (!recipe.weapon_bindings?.length)
      warnings.push(tr("当前没有主动武器，设计以推进与接触零件为主。"));
    if (
      new Set(
        instances
          .map((item) => partOf(catalogue, item.part_id)?.family_id)
          .filter(Boolean),
      ).size > 1
    )
      warnings.push(tr("混合零件请检查接口与间隙。"));
    return { errors: [...new Set(errors)], warnings: [...new Set(warnings)] };
  }
  function totals(recipe, catalogue) {
    const masses = (recipe.instances || []).map((item) => partMass(recipe, item, catalogue));
    const chassis = partOf(catalogue, rootInstance(recipe, catalogue)?.part_id),
      option = optionsOf(catalogue, "chassis").find((option) =>
        option.instances.some((item) => item.part_id === chassis?.id),
      ),
      internal =
        option?.internal_mass_kg ??
        catalogue.family_profiles?.[chassis?.family_id]
          ?.other_unmodeled_internal_mass_kg ??
        0,
      battery = batteryValues(recipe),
      armor = recipe.instances.filter((row) => armorPart(catalogue, row.part_id)),
      armorMasses = armor.map((row) => partMass(recipe, row, catalogue)),
      policy = armorPolicy(catalogue),
      referenceArmor = armor.map((row) => {
        const part = armorPart(catalogue, row.part_id), material = armorMaterial(catalogue, row.armor_material), scale = effectiveScale(recipe, row);
        return part && material && finite(scale) ? part.reference_mass_kg * scale ** 3 * material.protection_factor : null;
      }),
      baseHP = recipe.schema_version === 4 ? policy?.core_hp : 1000,
      armorHP = recipe.schema_version === 4
        ? policy && referenceArmor.every(finite) ? Number((policy.hp_per_reference_armor_kg * referenceArmor.reduce((a, b) => a + b, 0)).toFixed(6)) : null
        : 0;
    return {
      parts_mass_kg: masses.every(finite)
        ? masses.reduce((a, b) => a + b, 0)
        : null,
      internal_mass_kg: internal,
      armor_mass_kg: armorMasses.every(finite) ? armorMasses.reduce((a, b) => a + b, 0) : null,
      base_hp: finite(baseHP) ? baseHP : null,
      armor_hp: armorHP,
      max_hp: finite(baseHP) && finite(armorHP) ? Number((baseHP + armorHP).toFixed(6)) : null,
      total_mass_kg:
        masses.every(finite) && finite(battery.mass_kg)
          ? masses.reduce((a, b) => a + b, battery.mass_kg + internal)
          : null,
      capacity_wh:
        finite(battery.voltage_v) && finite(battery.capacity_ah)
          ? battery.voltage_v * battery.capacity_ah
          : null,
    };
  }
  function accessoryParts(catalogue) {
    return Object.values(catalogue.parts)
      .filter(
        (part) =>
          part.kind === "accessory" ||
          [
            "hardware_and_enclosures",
            "mounts_and_actuation",
            "ground_support",
            "fixed_contacts",
          ].includes(part.category),
      )
      .sort((a, b) => displayName(a).localeCompare(displayName(b)));
  }
  function addAccessory(draft, catalogue, partID) {
    const part = accessoryParts(catalogue).find((item) => item.id === partID),
      chassis = rootInstance(draft.recipe, catalogue);
    if (!part) return null;
    upgradeRecipe(draft, catalogue);
    const instance = assignDefaultMaterial({
      instance_id: uid(),
      part_id: part.id,
      parent_instance_id: chassis?.instance_id || null,
      position_m: clone(part.default_position_m || [0, 0, 0]),
      rotation_deg: clone(part.default_rotation_deg || [0, 0, 0]),
      mount_id: null,
      scale: 1,
    }, catalogue);
    draft.recipe.instances.push(instance);
    draft.groups["accessory:" + instance.instance_id] = [instance.instance_id];
    draft.selected_instance = instance.instance_id;
    return instance;
  }
  function toggleAccessory(draft, catalogue, partID) {
    const existing = draft.recipe.instances.filter(
      (item) =>
        item.part_id === partID &&
        Object.entries(draft.groups).some(
          ([key, ids]) =>
            key.startsWith("accessory:") && ids.includes(item.instance_id),
        ),
    );
    if (existing.length) {
      removeInstances(
        draft,
        existing.map((item) => item.instance_id),
        true,
      );
      return null;
    }
    draft.assembly_confirmed = false;
    return addAccessory(draft, catalogue, partID);
  }
  function assemblyPrerequisites(recipe, catalogue, { allowIncomplete = false } = {}) {
    const errors = recipeIssues(recipe, catalogue).errors.filter(
      (text) => text !== tr("请填写 1–60 个字符的设计名称。"),
    );
    const chassis = recipe.instances.filter(
      (item) =>
        item.parent_instance_id === null &&
        partOf(catalogue, item.part_id)?.kind === "chassis",
    );
    if (chassis.length !== 1 && !errors.includes(tr("请选择一个底盘。")))
      errors.push(tr("请保留一个主底盘后继续拼装。"));
    if (
      recipe.instances.filter(
        (item) => partOf(catalogue, item.part_id)?.kind === "wheel",
      ).length < 2 && !allowIncomplete
    )
      errors.push(tr("保存设计前，请先选择至少两个轮子或一套轮组。"));
    return [...new Set(errors)];
  }
  function validateAssemblyResult(before, after, catalogue, options = {}) {
    if (
      !after ||
      stable(Object.keys(before).sort()) !==
        stable(Object.keys(after).sort()) ||
      before.schema_version !== after.schema_version ||
      before.catalogue_revision !== after.catalogue_revision ||
      before.name !== after.name ||
      stable(before.battery) !== stable(after.battery) ||
      stable(before.weapon_bindings) !== stable(after.weapon_bindings) ||
      !Array.isArray(after.instances) ||
      before.instances.length !== after.instances.length
    )
      throw Error(tr("拼装结果改变了设计配置，原草稿已保留。"));
    const ids = new Map(
      before.instances.map((item) => [item.instance_id, { part_id: item.part_id, scale: item.scale, armor_material: item.armor_material }]),
    );
    if (
      new Set(after.instances.map((item) => item.instance_id)).size !==
        ids.size ||
      !after.instances.every(
        (item) => ids.get(item.instance_id)?.part_id === item.part_id && ids.get(item.instance_id)?.scale === item.scale && ids.get(item.instance_id)?.armor_material === item.armor_material,
      )
    )
      throw Error(tr("拼装结果改变了已选零件，原草稿已保留。"));
    const errors = assemblyPrerequisites(after, catalogue, options);
    if (errors.length) throw Error(errors[0]);
    return after;
  }
  function numberedRecipe(recipe) {
    return Array.isArray(recipe?.instances) && recipe.instances.every((row) => /^P-\d{4}$/.test(row?.part_id || ""));
  }
  function makeWorkspace(raw) {
    if (
      !raw ||
      raw.part_namespace !== PART_NAMESPACE ||
      raw.schema_version !== 1 ||
      !raw.drafts ||
      typeof raw.drafts !== "object"
    )
      return { schema_version: 1, part_namespace: PART_NAMESPACE, active_id: null, drafts: {} };
    const drafts = Object.fromEntries(
      Object.entries(raw.drafts)
        .filter(
          ([id, draft]) =>
            draft &&
            draft.design_id === id &&
            [1, 2, 3, 4].includes(draft.recipe?.schema_version) &&
            numberedRecipe(draft.recipe) &&
            (!draft.pending || numberedRecipe(draft.pending.body?.design)) &&
            (!draft.legacy_recipe_backup || numberedRecipe(draft.legacy_recipe_backup)) &&
            Object.values(draft.choices || {}).every((value) => /^[CWGAT]-\d{3}$/.test(value)) &&
            Array.isArray(draft.recipe.weapon_bindings),
        )
        .map(([id, draft]) => [
          id,
          {
            ...draft,
            groups: draft.groups || {},
            choices: draft.choices || {},
          },
        ]),
    );
    return { schema_version: 1, part_namespace: PART_NAMESPACE, active_id: raw.active_id, drafts };
  }
  // Pure helpers also keep catalogue/recipe rules testable without a renderer.
  window.DGAssembly = {
    defaultDraft,
    legacySeedDraft,
    isLegacySeed,
    migrateLegacyDraft,
    applyOption,
    toggleOption,
    removeGroup,
    removeInstances,
    inferDraft,
    recipeIssues,
    totals,
    accessoryParts,
    addAccessory,
    toggleAccessory,
    assemblyPrerequisites,
    validateAssemblyResult,
    makeWorkspace,
    batteryValues,
    upgradeRecipe,
    effectiveScale,
    groupScale,
    resizeGroup,
    sizeGroupMembers,
    partMass,
    armorPart,
    armorMaterial,
    setArmorMaterial,
    displayName,
    displayMessage,
    optionMatches,
  };
  const el = (id) => document.getElementById(id),
    dialog = el("assembly-dialog");
  if (!dialog || document.body.dataset.page !== "setting") return;
  let workspace, loadedDataGeneration = 0;
  try {
    const saved = JSON.parse(localStorage.getItem(STORAGE_KEY));
    if (saved && saved.part_namespace !== PART_NAMESPACE) localStorage.removeItem(STORAGE_KEY);
    loadedDataGeneration = saved?.part_namespace === PART_NAMESPACE ? saved.data_generation ?? 0 : 0;
    workspace = makeWorkspace(saved);
  } catch (_) {
    workspace = makeWorkspace(null);
  }
  let catalogue = null,
    catalogueLoading = null,
    libraryLoading = null,
    libraryLoaded = false,
    savedDesigns = new Map(),
    saving = false,
    assembling = false,
    publishing = false,
    publicationTimers = new Map(),
    publicationChecks = new Map(),
    pendingDrive = null,
    leaving = false,
    viewerWaiters = [],
    confirmationErrors = [],
    search = "",
    weaponSlot = 0,
    accessoryPartID = "",
    status = tr("从空白设计开始，选择零件时自动拼装。"),
    statusKind = "",
    persistenceError = "",
    viewer = null,
    viewerCreating = null,
    viewerJob = null,
    viewerPending = null,
    previewToken = 0,
    previewTimer = null,
    autoAssemblyToken = 0,
    autoAssemblyTimer = null,
    autoAssemblyPending = false,
    previewBounds = null,
    previewCenterOfMass = null,
    serverValidation = null;
  function assemblyBusy() {
    return saving || assembling || publishing || window.DGFactoryReset?.blocked === true;
  }
  function current() {
    return workspace.drafts[workspace.active_id] || null;
  }
  function recordAssembly(event, target, data) {
    window.DGActivity?.record?.(event, target, {
      design_id: current()?.design_id,
      ...data,
    });
  }
  function activityGroup(group) {
    return group?.startsWith("armor:") ? "armor" : group?.startsWith("accessory:") ? "accessory" : group;
  }
  function setText(id, value) {
    const node = el(id);
    if (node) node.textContent = displayMessage(value, catalogue);
  }
  function node(tag, className, text) {
    const item = document.createElement(tag);
    if (className) item.className = className;
    if (text !== undefined) item.textContent = text;
    return item;
  }
  function persist() {
    if (window.DGFactoryReset?.blocked) return;
    try {
      if (window.DGFactoryReset?.enabled) workspace.data_generation = window.DGFactoryReset.dataGeneration;
      localStorage.setItem(STORAGE_KEY, JSON.stringify(workspace));
      persistenceError = "";
    } catch (_) {
      persistenceError = tr("本地草稿暂未保存，请保存设计到服务器后再离开。");
    }
  }
  function message(text, kind = "") {
    status = text;
    statusKind = kind;
    renderStatus();
  }
  function renderStatus() {
    const draft = current();
    setText("assembly-status", persistenceError || status);
    el("assembly-status").dataset.state = persistenceError
      ? "error"
      : statusKind;
    setText(
      "assembly-draft-state",
      saving
        ? tr("正在保存设计…")
        : persistenceError
          ? tr("本地存储不可用")
          : draft?.dirty
            ? tr("草稿已保留在此浏览器")
            : draft
              ? tr("已保存 · 版本 ") + draft.revision
              : tr("本地草稿"),
    );
    const busy = assemblyBusy();
    el("assembly-back").disabled = busy || !draft || draft.step === 0;
    el("assembly-next").hidden = draft?.step === 5;
    el("assembly-save").hidden = draft?.step !== 5;
    el("assembly-next").disabled = busy || !draft || !catalogue;
    el("assembly-save").disabled =
      busy ||
      !draft ||
      !catalogue ||
      autoAssemblyPending ||
      draft.assembly_confirmed !== true ||
      assemblyPrerequisites(draft.recipe, catalogue).length > 0;
    const publication = publicationFor(draft),
      restoring = publication?.deleted === true && !draft?.dirty,
      registering = ["registering", "checking"].includes(publication?.state);
    for (const id of ["assembly-publish", "assembly-drive"]) {
      el(id).hidden = draft?.step !== 5;
      el(id).disabled = el("assembly-save").disabled || registering;
    }
    el("assembly-publish").disabled ||=
      publication?.verified === true && !publication.deleted && !draft?.dirty;
    setText(
      "assembly-publish",
      publishing
        ? tr("正在准备发布…")
        : restoring
          ? tr("恢复到机器人列表")
        : registering
          ? tr("正在注册机器人…")
          : publication?.verified && !draft?.dirty
            ? tr("已加入机器人列表")
            : tr("加入机器人列表"),
    );
    setText(
      "assembly-drive",
      restoring ? tr("恢复并驾驶") : publication?.verified && !draft?.dirty ? tr("驾驶此机器人") : tr("发布并驾驶"),
    );
    setText("assembly-publication-status", publicationText(draft));
    el("assembly-confirm").disabled = busy || !draft || !catalogue;
    setText(
      "assembly-confirm",
      assembling
        ? tr("正在对齐…")
        : tr("重新自动对齐"),
    );
    setText(
      "assembly-layout-state",
      autoAssemblyPending ? tr("自动拼装中") : draft?.assembly_confirmed ? tr("已自动拼装") : tr("选择零件即拼装"),
    );
    setText(
      "assembly-build-title",
      draft?.assembly_confirmed ? tr("已拼装零件") : tr("已选零件"),
    );
    el("assembly-layout-state").dataset.state = draft?.assembly_confirmed
      ? "assembled"
      : "parts";
    el("assembly-new").disabled = busy || !catalogue;
    const clearButton = el("assembly-clear");
    if (clearButton)
      clearButton.disabled =
        busy || !catalogue || !draft?.recipe.instances.length;
  }
  function cancelAutomaticAssembly() {
    autoAssemblyToken++;
    clearTimeout(autoAssemblyTimer);
    autoAssemblyPending = false;
  }
  function scheduleAutomaticAssembly() {
    cancelAutomaticAssembly();
    const draft = current();
    if (!draft?.recipe.instances.length || !rootInstance(draft.recipe, catalogue)) return;
    const token = autoAssemblyToken;
    autoAssemblyPending = true;
    autoAssemblyTimer = setTimeout(async () => {
      const before = clone(draft.recipe), signature = stable(before);
      try {
        const align = window.DGRobotAssemblyLayout?.assemble;
        if (typeof align !== "function") throw Error(tr("自动拼装工具尚未就绪，请重新自动对齐。"));
        const result = await align(before, catalogue, { allowIncomplete: true });
        if (token !== autoAssemblyToken || current() !== draft || stable(draft.recipe) !== signature) return;
        validateAssemblyResult(before, result, catalogue, { allowIncomplete: true });
        draft.recipe = clone(result);
        draft.assembly_confirmed = true;
        draft.layout_warnings = clone(window.DGRobotAssemblyLayout.lastReport?.warnings || []);
        confirmationErrors = [];
        status = tr("已自动拼装。继续选择零件或调整尺寸，预览会实时更新。");
        statusKind = "saved";
      } catch (error) {
        if (token !== autoAssemblyToken || current() !== draft || stable(draft.recipe) !== signature) return;
        draft.assembly_confirmed = false;
        confirmationErrors = [error.message];
        status = tr("自动拼装待调整：") + tr(error.message);
        statusKind = "error";
      } finally {
        if (token === autoAssemblyToken && current() === draft) {
          autoAssemblyPending = false;
          persist();
          renderMetrics();
          renderBuild();
          renderNotices();
          renderStatus();
          renderLibrary();
          schedulePreview();
        }
      }
    }, 35);
  }
  function changed({
    fields = false,
    options = false,
    invalidateAssembly = true,
  } = {}) {
    const draft = current();
    if (!draft || assemblyBusy()) return;
    upgradeRecipe(draft, catalogue);
    pendingDrive = null;
    draft.dirty = true;
    draft.updated_at = Date.now();
    serverValidation = null;
    previewCenterOfMass = null;
    previewBounds = null;
    confirmationErrors = [];
    if (invalidateAssembly) {
      draft.assembly_confirmed = false;
      draft.layout_warnings = [];
      scheduleAutomaticAssembly();
    }
    status = draft.assembly_confirmed
      ? tr("布局已更新，可继续编辑或保存；重新自动对齐可恢复安装位置。")
      : draft.recipe.instances.length
        ? tr("正在自动拼装已选零件…")
        : tr("当前为空白设计，请先选择零件。");
    statusKind = "";
    persist();
    renderMetrics();
    renderBuild();
    renderNotices();
    renderSteps();
    renderStatus();
    renderLibrary();
    if (fields) renderFields();
    if (options) renderOptions();
    schedulePreview();
  }
  async function jsonRequest(path, options = {}) {
    const response = await (window.DGFactoryReset?.fetch || window.DGI18n?.fetch || fetch)(path, { cache: "no-store", ...options });
    const value = await response.json();
    if (!response.ok) {
      const error = Error(value.error || tr("请求失败（") + response.status + tr("）"));
      error.status = response.status;
      throw error;
    }
    return value;
  }
  function validEnvelope(value) {
    return (
      value &&
      typeof value.design_id === "string" &&
      Number.isSafeInteger(value.revision) &&
      value.revision >= 1 &&
      [1, 2, 3, 4].includes(value.design?.schema_version) &&
      numberedRecipe(value.design)
    );
  }
  function acceptSaved(envelope, draft, pending) {
    if (!validEnvelope(envelope) || envelope.design_id !== draft.design_id)
      throw Error(tr("保存响应不属于当前设计。"));
    savedDesigns.set(envelope.design_id, envelope);
    draft.revision = envelope.revision;
    if (stable(draft.recipe) === stable(envelope.design)) {
      draft.recipe = clone(envelope.design);
      draft.dirty = false;
      draft.assembly_confirmed = true;
    }
    if (!pending || envelope.request_id === pending.request_id)
      delete draft.pending;
    serverValidation = envelope.validation || null;
    persist();
    renderLibrary();
  }
  let catalogueRead = null,
    libraryRead = null;
  async function loadCatalogue(force = false) {
    if (force) {
      catalogueRead?.abort();
      catalogueLoading = null;
    }
    if (catalogueLoading) return catalogueLoading;
    const controller = new AbortController(),
      timeout = setTimeout(() => controller.abort(), 5000);
    catalogueRead = controller;
    catalogueLoading = (async () => {
      try {
        const result = await jsonRequest("/api/assembly/catalogue", {
          signal: controller.signal,
        });
        if (controller.signal.aborted) return;
        const next = result.catalogue || result;
        if (
          next.schema_version !== 1 ||
          next.part_namespace !== PART_NAMESPACE ||
          typeof next.catalogue_revision !== "string" ||
          !next.parts ||
          !next.options ||
          !Array.isArray(next.options.chassis) ||
          next.armor_policy?.catalogue_revision !== next.catalogue_revision ||
          !Array.isArray(next.armor_policy?.armor_parts) ||
          !Array.isArray(next.armor_policy?.materials) ||
          !next.armor_policy.materials.some(
            (item) => item.id === next.armor_policy.default_material_id,
          )
        )
          throw Error(tr("零件目录格式无效。"));
        catalogue = next;
        migrateWorkspace();
        renderLibrary();
        if (dialog.open) {
          ensureDraft();
          render();
          ensureViewer();
        }
      } catch (error) {
        if (controller.signal.aborted && catalogueRead !== controller) return;
        message(tr("零件目录暂时无法载入：") + tr(error.message), "error");
        setText(
          "assembly-library-status",
          tr("零件目录暂不可用，已有草稿仍会保留。"),
        );
      } finally {
        clearTimeout(timeout);
        // A superseded read must not clear the newer request's state.
        if (catalogueRead === controller) {
          catalogueRead = null;
          catalogueLoading = null;
        }
        renderStatus();
      }
    })();
    return catalogueLoading;
  }
  async function loadLibrary(force = false) {
    if (force) {
      libraryRead?.abort();
      libraryLoading = null;
    }
    if (libraryLoading) return libraryLoading;
    const controller = new AbortController(),
      timeout = setTimeout(() => controller.abort(), 5000);
    libraryRead = controller;
    libraryLoading = (async () => {
      try {
        const value = await jsonRequest("/api/assembly/designs", {
          signal: controller.signal,
        });
        if (controller.signal.aborted) return;
        if (
          !Array.isArray(value.designs) ||
          value.designs.some((item) => !validEnvelope(item))
        )
          throw Error(tr("设计库响应无效。"));
        savedDesigns = new Map(
          value.designs.map((item) => [item.design_id, item]),
        );
        libraryLoaded = true;
        for (const envelope of value.designs) {
          const draft = workspace.drafts[envelope.design_id];
          if (
            draft?.pending &&
            envelope.request_id === draft.pending.request_id
          )
            acceptSaved(envelope, draft, draft.pending);
        }
        migrateWorkspace();
        renderLibrary();
        for (const envelope of value.designs) {
          const draft = workspace.drafts[envelope.design_id];
          if (draft) checkPublication(draft, envelope.revision);
        }
      } catch (error) {
        if (controller.signal.aborted && libraryRead !== controller) return;
        setText(
          "assembly-library-status",
          tr("服务器设计库暂不可用；本地草稿保留。") + tr(error.message),
        );
        renderLibrary(false);
      } finally {
        clearTimeout(timeout);
        if (libraryRead === controller) {
          libraryRead = null;
          libraryLoading = null;
        }
      }
    })();
    return libraryLoading;
  }
  function migrateWorkspace() {
    if (!catalogue || !libraryLoaded) return;
    for (const draft of Object.values(workspace.drafts)) {
      const saved = savedDesigns.get(draft.design_id);
      if (saved && stable(saved.design) === stable(draft.recipe)) {
        draft.revision = saved.revision;
        draft.dirty = false;
        draft.assembly_confirmed = true;
      } else if (!saved) migrateLegacyDraft(draft, catalogue);
      if (draft.assembly_confirmed === undefined)
        draft.assembly_confirmed = draft.revision > 0 && !draft.dirty;
    }
    persist();
    if (dialog.open) render();
  }
  function ensureDraft() {
    if (current() || !catalogue) return;
    const available = Object.values(workspace.drafts).sort(
      (a, b) => b.updated_at - a.updated_at,
    )[0];
    const draft = available || defaultDraft(catalogue);
    workspace.drafts[draft.design_id] = draft;
    workspace.active_id = draft.design_id;
    persist();
  }
  function newDesign(copyCurrent = false) {
    if (!catalogue || assemblyBusy()) return;
    cancelAutomaticAssembly();
    const draft =
      copyCurrent && current()
        ? {
            ...clone(current()),
            design_id: uid(),
            revision: 0,
            dirty: true,
            updated_at: Date.now(),
          }
        : defaultDraft(catalogue);
    delete draft.pending;
    delete draft.publications;
    pendingDrive = null;
    if (copyCurrent)
      draft.recipe.name =
        (draft.recipe.name.slice(0, 55) || "机器人") + " 副本";
    if (copyCurrent) upgradeRecipe(draft, catalogue);
    workspace.drafts[draft.design_id] = draft;
    workspace.active_id = draft.design_id;
    serverValidation = null;
    previewBounds = null;
    previewCenterOfMass = null;
    persist();
    render();
    message(
      copyCurrent
        ? tr("已创建独立副本，原设计与草稿保留。")
        : tr("已创建新草稿，其余设计保留。"),
    );
  }
  function clearCurrentDesign() {
    const draft = current();
    if (!draft || !catalogue || assemblyBusy()) return;
    draft.recipe.instances = [];
    draft.recipe.weapon_bindings = [];
    draft.groups = {};
    draft.choices = {};
    draft.selected_instance = null;
    draft.step = 0;
    search = "";
    weaponSlot = 0;
    accessoryPartID = "";
    el("assembly-search").value = "";
    changed();
    render();
    message(tr("已清空全部零件。设计名称、电池配置和已保存方案保留。"));
  }
  async function openDesign(id) {
    if (assemblyBusy()) return;
    if (!dialog.open) dialog.showModal();
    render();
    if (!catalogue) await loadCatalogue();
    if (!libraryLoaded) await loadLibrary();
    if (!dialog.open) return;
    cancelAutomaticAssembly();
    if (id && catalogue) {
      const local = workspace.drafts[id],
        saved = savedDesigns.get(id);
      if (local) workspace.active_id = id;
      else if (saved) {
        workspace.drafts[id] = inferDraft(saved, catalogue);
        workspace.active_id = id;
      }
    }
    ensureDraft();
    if (current())
      current().step = Math.max(0, Math.min(5, current().step || 0));
    persist();
    render();
    ensureViewer();
    if ([2, 3, 4].includes(current()?.recipe.schema_version) && current()?.recipe.instances.length && !current()?.assembly_confirmed)
      scheduleAutomaticAssembly();
    message(
      current()?.assembly_confirmed
        ? tr("已打开已拼装方案，可手动调整布局或保存修改。")
        : current()?.recipe.instances.length
          ? tr("已恢复已选零件，正在自动拼装。")
          : tr("当前为空白设计，选择零件后会自动拼装。"),
    );
    el("assembly-close").focus({ preventScroll: true });
    if (current()?.revision) checkPublication(current(), current().revision);
  }
  function closeDialog() {
    pendingDrive = null;
    persist();
    dialog.close();
    renderLibrary();
    el("assembly-open").focus({ preventScroll: true });
  }
  function isPristineDraft(draft) {
    return draft.revision === 0 && draft.dirty === true && !draft.pending && !draft.publications &&
      !draft.legacy_seed_backup && !draft.legacy_recipe_backup && draft.selected_instance === null &&
      draft.assembly_confirmed === false && stable(draft.groups) === "{}" && stable(draft.choices) === "{}" &&
      stable(draft.recipe) === stable({ schema_version: 4, catalogue_revision: draft.recipe.catalogue_revision,
        name: "未命名机器人", instances: [], weapon_bindings: [], battery: { count: 1 } });
  }
  function renderLibrary(updateStatus = true) {
    const list = el("assembly-library-list"),
      entries = new Map(savedDesigns);
    for (const draft of Object.values(workspace.drafts))
      if (!isPristineDraft(draft) && (draft.dirty || !entries.has(draft.design_id)))
        entries.set(draft.design_id, {
          design_id: draft.design_id,
          design: draft.recipe,
          local: true,
          updated_at: draft.updated_at / 1000,
        });
    list.replaceChildren();
    const ordered = [...entries.values()].sort(
      (a, b) => (b.updated_at || 0) - (a.updated_at || 0),
    );
    if (updateStatus)
      setText(
        "assembly-library-status",
        ordered.length
          ? ordered.length +
              tr(" 个设计 / 草稿 · 点击继续编辑，草稿不会改变当前机器人。")
          : tr("还没有装配设计。从一个底盘开始，创建你的第一个设计。"),
      );
    for (const item of ordered) {
      const button = node("button", "assembly-design-card");
      button.type = "button";
      button.dataset.activityTarget = "assembly_view";
      button.dataset.activityDesign = item.design_id;
      button.append(
        node(
          "span",
          "assembly-design-tag",
          item.local ? tr("LOCAL DRAFT / 本地草稿") : tr("SAVED DESIGN / 已保存设计"),
        ),
        node("strong", "", item.design.name || "未命名机器人"),
      );
      const stats =
        item.validation?.stats ||
        item.validation ||
        (catalogue ? totals(item.design, catalogue) : {});
      button.append(
        node(
          "p",
          "",
          !item.design.instances?.length
            ? tr("空白草稿 · 从选择零件开始")
            : (item.design.instances?.length || 0) +
                tr(" 个零件 · ") +
                format(stats.total_mass_kg) +
                " kg · " +
                format(stats.capacity_wh) +
                " Wh",
        ),
      );
      button.append(
        node(
          "small",
          "",
          item.local
            ? tr("继续编辑 →")
            : tr("版本 ") +
                item.revision +
                " · " +
                (item.validation?.valid === false
                  ? tr("已保存，布局待调整")
                  : tr("打开拼装方案 →")),
        ),
      );
      button.addEventListener("click", () => openDesign(item.design_id));
      const publication =
        workspace.drafts[item.design_id]?.publications?.[item.revision];
      if (publication)
        button.append(
          node(
            "small",
            "assembly-library-publication",
            publication.deleted
              ? tr("已从机器人列表移除 · 设计保留")
              : publication.verified
              ? tr("已加入机器人列表")
              : publication.state === "error"
                ? tr("注册未完成 · 可查看原因")
                : tr("原生注册确认中"),
          ),
        );
      list.append(button);
    }
  }
  function stepCategory(step) {
    return ["chassis", "wheels", "weapons", null, "armor", null][step];
  }
  function selectedGroup(step) {
    return [
      "chassis",
      "wheels",
      weaponSlot === 0 ? "weaponQ" : "weaponW",
      null,
      null,
      null,
    ][step];
  }
  function renderSteps() {
    const draft = current(),
      list = el("assembly-steps");
    list.replaceChildren();
    for (let i = 0; i < STEPS.length; i++) {
      const li = node("li"),
        button = node("button", "assembly-step-button");
      button.type = "button";
      button.append(
        node("span", "", String(i + 1).padStart(2, "0")),
        node("span", "", STEPS[i][0]),
      );
      button.dataset.activityTarget = "assembly_step";
      button.dataset.activityStep = String(i);
      button.classList.toggle("is-current", draft?.step === i);
      button.classList.toggle("is-complete", Boolean(draft && i < draft.step));
      if (draft?.step === i) button.setAttribute("aria-current", "step");
      button.disabled = assemblyBusy() || !draft;
      button.addEventListener("click", () => goStep(i));
      li.append(button);
      list.append(li);
    }
  }
  function renderOptions() {
    const draft = current(),
      list = el("assembly-options");
    list.replaceChildren();
    if (!draft || !catalogue) {
      list.append(node("p", "assembly-options-empty", tr("正在载入真实零件目录…")));
      return;
    }
    const category = stepCategory(draft.step),
      group = selectedGroup(draft.step);
    list.classList.toggle("has-size-controls", ["chassis", "wheels", "weapons", "armor"].includes(category));
    el("assembly-filter-row").hidden = !category;
    if (!category) return;
    const choices = optionsOf(catalogue, category).filter(
      (option) => !search || optionMatches(option, search, catalogue),
    );
    if (draft.step === 2) {
      const empty = node("button", "assembly-option assembly-option-wide");
      empty.type = "button";
      empty.dataset.activityTarget = "assembly_option";
      empty.dataset.activityOption = "weapon:none";
      empty.dataset.activityGroup = activityGroup(group);
      empty.setAttribute(
        "aria-pressed",
        String(
          !draft.recipe.weapon_bindings.some(
            (binding) => binding.slot === weaponSlot,
          ),
        ),
      );
      empty.append(
        node(
          "span",
          "",
          weaponSlot === 0
            ? tr("不装主武器 · 推进型设计")
            : tr("W 留空 · 不安装第二武器"),
        ),
      );
      empty.disabled = assemblyBusy();
      empty.addEventListener("click", () => {
        removeGroup(draft, group);
        draft.recipe.weapon_bindings = draft.recipe.weapon_bindings.filter(
          (binding) => binding.slot !== weaponSlot,
        );
        recordAssembly("select", "assembly_option", { option_id: "weapon:none", group: activityGroup(group), selected: false });
        changed({ fields: true, options: true });
      });
      list.append(empty);
    }
    for (const option of choices) {
      const chosen =
        draft.step === 4
          ? option.instances.length
            ? Boolean(draft.groups["armor:" + option.id])
            : !Object.keys(draft.groups).some((key) => key.startsWith("armor:"))
          : optionIsSelected(draft, group, option);
      const button = node("button", "assembly-option" + (!option.instances.length ? " assembly-option-wide" : ""));
      button.type = "button";
      button.disabled =
        assemblyBusy() ||
        (group === "weaponW" &&
          draft.choices.weaponQ === option.id &&
          (option.weapon_keys || []).length < 2);
      button.setAttribute("aria-pressed", String(chosen));
      button.setAttribute(
        "aria-label",
        displayName(option) + tr("，装配选项"),
      );
      const optionGroup = draft.step === 4 ? "armor:" + option.id : group,
        selectedCount = () => sizeGroupMembers(draft, optionGroup).length,
        selectedMass = () => sizeGroupMembers(draft, optionGroup).reduce((sum, id) => {
          const row = draft.recipe.instances.find((item) => item.instance_id === id);
          return sum + (partMass(draft.recipe, row, catalogue) ?? 0);
        }, 0),
        mass = chosen ? selectedMass() : option.instances.reduce(
          (sum, item) => sum + (partOf(catalogue, item.part_id)?.mass_kg || 0), 0),
        copy = node("span");
      button.dataset.activityTarget = "assembly_option";
      button.dataset.activityOption = option.id;
      button.dataset.activityGroup = activityGroup(optionGroup);
      copy.append(
        node("strong", "", displayName(option)),
        node(
          "small",
          "",
          (chosen ? selectedCount() : option.instances.length) +
            tr(" 件 · ") +
            format(mass) +
            " kg",
        ),
      );
      button.append(
        copy,
        node("span", "assembly-option-mark", chosen ? "✓" : "+"),
      );
      button.addEventListener("click", () => {
        if (assemblyBusy()) return;
        if (draft.step === 4) {
          const key = "armor:" + option.id;
          if (!option.instances.length)
            for (const existing of Object.keys(draft.groups).filter((key) =>
              key.startsWith("armor:"),
            ))
              removeGroup(draft, existing);
          else if (draft.groups[key]) removeGroup(draft, key);
          else applyOption(draft, catalogue, key, option);
        } else toggleOption(draft, catalogue, group, option);
        recordAssembly("select", "assembly_option", {
          option_id: option.id,
          group: activityGroup(optionGroup),
          selected: draft.step === 4 ? Boolean(draft.groups[optionGroup]) : optionIsSelected(draft, group, option),
        });
        changed({ fields: true, options: true });
        viewer?.focusPart(draft.selected_instance);
      });
      list.append(button);
      if (["chassis", "wheels", "weapons", "armor"].includes(category) && option.instances.length) {
        const sizing = sizeControl(draft, optionGroup, displayName(option), chosen, () => {
          copy.children[1].textContent =
            selectedCount() +
            tr(" 件 · ") + format(selectedMass()) + " kg";
        }, option.id);
        list.append(sizing);
      }
      if (category === "armor" && option.instances.some((row) => armorPart(catalogue, row.part_id)))
        list.append(materialControl(draft, sizeGroupMembers(draft, optionGroup), displayName(option), chosen, option.id));
      list.append(partManual(option));
    }
    if (!choices.length)
      list.append(
        node(
          "p",
          "assembly-options-empty",
          tr("没有匹配的编号，请输入零件或组件编号。"),
        ),
      );
  }
  function partManual(item) {
    const details = node("details", "assembly-manual"),
      code = displayName(item),
      manual = item?.manual,
      summary = node("summary", "", tr("说明书 · ") + code),
      body = node("div", "assembly-manual-body");
    summary.setAttribute("aria-label", code + tr("说明书"));
    details.append(summary, body);
    const line = (label, value) => {
      if (value) body.append(node("p", "", label + " · " + displayMessage(value, catalogue)));
    };
    if (!manual || typeof manual !== "object") {
      line(tr("说明"), tr("说明书待载入。"));
      return details;
    }
    line(tr("功能"), manual.kind);
    if (Array.isArray(manual.dimensions_m) && manual.dimensions_m.length === 3 && manual.dimensions_m.every(finite))
      line(tr("原尺寸"), manual.dimensions_m.map((value) => format(value, 3)).join(" × ") + " m");
    if (finite(manual.mass_kg)) line(tr("原重量"), format(manual.mass_kg) + " kg");
    const codes = (values) => (Array.isArray(values) ? values : []).filter((value) => typeof value === "string" && DISPLAY_CODE.test(value));
    line(tr("组成零件"), codes(item.part_codes || manual.part_codes).join(" / "));
    line(tr("兼容编号"), codes(manual.compatible_codes).join(" / "));
    line(tr("重叠编号"), codes(manual.overlap_codes).join(" / "));
    const actions = Array.isArray(manual.actions) && manual.actions.length ? manual.actions : [manual.action];
    for (const action of actions.filter((value) => value && typeof value === "object")) {
      const name = DISPLAY_CODE.test(action.part_code || "") ? action.part_code + " · " : "",
        kind = { static: tr("固定组件"), spin: tr("旋转动作"), cycle: tr("往复动作"), grip: tr("夹持动作") }[action.kind];
      if (kind) line(tr("操作"), name + kind);
      line(tr("操作方法"), action.description);
      line(tr("必需组件"), codes(action.required_codes).join(" / "));
      for (const [key, label, unit] of [
        ["default_rpm", tr("默认转速"), " RPM"],
        ["duration_s", tr("动作时长"), " s"],
        ["default_grip_force_n", tr("默认夹力"), " N"],
        ["amplitude_deg", tr("动作幅度"), "°"],
      ]) if (finite(action[key]) && action[key] > 0) line(label, format(action[key]) + unit);
    }
    for (const note of Array.isArray(manual.notes) ? manual.notes : [])
      if (typeof note === "string") line(tr("提示"), note);
    return details;
  }
  function sizeControl(draft, group, label, enabled, onInput, optionID) {
    const wrap = node("label", "assembly-size-control"),
      top = node("span", "assembly-size-heading"),
      output = node("output", "", format(groupScale(draft, group) * 100, 0) + "%"),
      input = node("input");
    top.append(node("span", "", tr("尺寸")), output);
    input.type = "range";
    input.min = "50";
    input.max = "200";
    input.step = "1";
    input.value = String(groupScale(draft, group) * 100);
    input.id = "assembly-size-" + (group + "_" + optionID).replace(/[^A-Za-z0-9_-]/g, "_");
    input.dataset.activityTarget = "assembly_scale";
    input.dataset.activityGroup = activityGroup(group);
    input.dataset.activityOption = optionID;
    input.setAttribute("aria-label", label + tr("尺寸百分比"));
    input.disabled = !enabled || assemblyBusy();
    input.addEventListener("input", () => {
      if (input.disabled || assemblyBusy()) return;
      if (!resizeGroup(draft, group, Number(input.value) / 100, catalogue)) return;
      output.textContent = input.value + "%";
      changed();
      onInput?.();
    });
    wrap.append(top, input, node("small", "", enabled ? "50% — 200%" : tr("选中后调整")));
    return wrap;
  }
  function materialControl(draft, ids, label, enabled, controlID) {
    const policy = armorPolicy(catalogue), selected = new Set(ids),
      values = new Set(draft.recipe.instances.filter((row) => selected.has(row.instance_id) && armorPart(catalogue, row.part_id))
        .map((row) => row.armor_material || policy.default_material_id)),
      wrap = node("label", "assembly-material-control"), select = node("select");
    wrap.append(node("span", "", tr("装甲材质")));
    if (values.size > 1) {
      const mixed = node("option", "", tr("多种材质 · 选择以统一"));
      mixed.value = "";
      select.append(mixed);
    }
    for (const material of policy.materials) {
      const option = node("option", "", tr(material.label));
      option.value = material.id;
      select.append(option);
    }
    select.value = values.size > 1 ? "" : [...values][0] || policy.default_material_id;
    select.id = "assembly-material-" + controlID.replace(/[^A-Za-z0-9_-]/g, "_");
    select.setAttribute("aria-label", label + tr("装甲材质"));
    select.disabled = !enabled || assemblyBusy();
    select.addEventListener("change", () => {
      if (select.disabled || assemblyBusy()) return;
      if (setArmorMaterial(draft, ids, select.value, catalogue)) {
        recordAssembly("change", "armor_material", {
          material_id: select.value,
          instance_id: ids.length === 1 ? ids[0] : undefined,
        });
        changed({ fields: true, options: true, invalidateAssembly: false });
      }
    });
    wrap.append(select);
    return wrap;
  }
  function inputField(label, value, onInput, config = {}) {
    const wrap = node("label", "assembly-field", label),
      input = node("input");
    input.type = config.type || "number";
    input.value = String(value ?? "");
    if (config.min !== undefined) input.min = String(config.min);
    if (config.max !== undefined) input.max = String(config.max);
    input.step = config.step || "any";
    input.disabled = assemblyBusy();
    if (config.id) input.id = config.id;
    if (config.parameter) input.dataset.activityParameter = config.parameter;
    if (config.instanceID) input.dataset.activityInstance = config.instanceID;
    if (config.maxLength) input.maxLength = config.maxLength;
    input.addEventListener("input", () => {
      if (assemblyBusy()) return;
      onInput(
        input.type === "number"
          ? input.value.trim() === ""
            ? ""
            : Number(input.value)
          : input.value,
      );
      changed({ invalidateAssembly: false });
    });
    wrap.append(input);
    return wrap;
  }
  function selectField(label, choices, value, onChange) {
    const wrap = node("label", "assembly-field", label),
      select = node("select");
    select.disabled = assemblyBusy();
    for (const item of choices) {
      const option = node("option", "", item.label);
      option.value = item.value;
      select.append(option);
    }
    select.value = value;
    select.addEventListener("change", () => {
      if (!assemblyBusy()) onChange(select.value);
    });
    wrap.append(select);
    return wrap;
  }
  function renderFields() {
    const fields = el("assembly-fields"),
      draft = current();
    fields.replaceChildren();
    if (!draft || !catalogue) return;
    if (draft.step === 1) {
      const wheels = draft.recipe.instances.filter(
        (item) => partOf(catalogue, item.part_id)?.kind === "wheel",
      );
      if (wheels.length) {
        const wheel =
          wheels.find((item) => item.instance_id === draft.selected_instance) ||
          wheels[0];
        fields.append(
          selectField(
            tr("检查或更换轮胎的轮组"),
            wheels.map((item) => ({
              value: item.instance_id,
              label: displayName(partOf(catalogue, item.part_id)),
            })),
            wheel.instance_id,
            (id) => {
              draft.selected_instance = id;
              recordAssembly("select", "assembly_part", { instance_id: id, part_id: draft.recipe.instances.find((row) => row.instance_id === id)?.part_id, action: "configure" });
              renderFields();
              renderBuild();
              viewer?.focusPart(id);
            },
          ),
        );
        const wheelPart = partOf(catalogue, wheel.part_id),
          rimId = wheelPart.rim_part_id || wheel.part_id,
          rimPart = partOf(catalogue, rimId),
          tireOptions = optionsOf(catalogue, "tires").filter(
            (option) =>
              option.compatible_rim_part_ids?.includes(rimId) &&
              rimPart?.compatible_tire_part_ids?.includes(option.part_id),
          );
        if (tireOptions.length) {
          const tire = draft.recipe.instances.find(
            (item) =>
              item.parent_instance_id === wheel.instance_id &&
              partOf(catalogue, item.part_id)?.kind === "tire",
          );
          fields.append(
            selectField(
              tr("轮胎（仅显示适配该轮毂的实际模型）"),
              [
                { value: "", label: tr("保持当前轮组") },
                ...tireOptions.map((option) => ({
                  value: option.id,
                  label: displayName(option),
                })),
              ],
              tire
                ? tireOptions.find((option) => option.part_id === tire.part_id)
                    ?.id || ""
                : "",
              (id) => {
                if (!id) {
                  recordAssembly("select", "assembly_part", { instance_id: wheel.instance_id, action: "configure" });
                  return;
                }
                const option = tireOptions.find((item) => item.id === id),
                  full = partOf(catalogue, wheel.part_id);
                if (full.rim_part_id) wheel.part_id = full.rim_part_id;
                const oldTires = draft.recipe.instances.filter(
                  (item) =>
                    item.parent_instance_id === wheel.instance_id &&
                    partOf(catalogue, item.part_id)?.kind === "tire",
                );
                const removed = new Set(
                  oldTires.map((item) => item.instance_id),
                );
                draft.recipe.instances = draft.recipe.instances.filter(
                  (item) => !removed.has(item.instance_id),
                );
                const tirePart = partOf(catalogue, option.part_id),
                  instance = {
                    instance_id: uid(),
                    part_id: option.part_id,
                    parent_instance_id: wheel.instance_id,
                    position_m: clone(tirePart.default_position_m || [0, 0, 0]),
                    rotation_deg: clone(
                      tirePart.default_rotation_deg || [0, 0, 0],
                    ),
                    mount_id: null,
                    scale: [3, 4].includes(draft.recipe.schema_version) ? wheel.scale : 1,
                  };
                draft.recipe.instances.push(instance);
                (draft.groups.wheels ||= []).push(instance.instance_id);
                recordAssembly("select", "assembly_part", { option_id: option.id, part_id: option.part_id, instance_id: instance.instance_id, group: "wheels", selected: true });
                changed({ fields: true, options: true });
              },
            ),
          );
        }
      }
    }
    if (draft.step === 2) {
      fields.append(
        selectField(
          tr("武器安装槽"),
          [
            { value: "0", label: tr("Q · 主武器") },
            { value: "1", label: tr("W · 第二武器（可选）") },
          ],
          String(weaponSlot),
          (value) => {
            weaponSlot = Number(value);
            recordAssembly("select", "weapon", { slot: weaponSlot, action: "configure" });
            renderOptions();
            renderFields();
          },
        ),
      );
      const installed = draft.recipe.instances.filter(
          (item) => partOf(catalogue, item.part_id)?.kind === "weapon",
        ),
        binding = draft.recipe.weapon_bindings.find(
          (item) => item.slot === weaponSlot,
        );
      fields.append(
        selectField(
          tr("绑定已有组件（不重复安装）"),
          [
            { value: "", label: tr("此键位留空") },
            ...installed.map((item) => ({
              value: item.instance_id,
              label: displayName(partOf(catalogue, item.part_id)),
            })),
          ],
          binding?.instance_id || "",
          (id) => {
            const occupied = draft.recipe.weapon_bindings.find(
              (item) => item.instance_id === id && item.slot !== weaponSlot,
            );
            recordAssembly("select", "weapon", { slot: weaponSlot, instance_id: id || undefined, part_id: draft.recipe.instances.find((row) => row.instance_id === id)?.part_id, selected: Boolean(id), enabled: !occupied, action: "configure" });
            if (occupied) {
              message(
                tr("该组件已绑定 ") + "QWER"[occupied.slot] + tr("，请先调整原键位。"),
                "error",
              );
              renderFields();
              return;
            }
            draft.recipe.weapon_bindings = draft.recipe.weapon_bindings.filter(
              (item) => item.slot !== weaponSlot,
            );
            if (id)
              draft.recipe.weapon_bindings.push({
                slot: weaponSlot,
                instance_id: id,
              });
            changed({ fields: true, options: true, invalidateAssembly: false });
          },
        ),
      );
    }
    if (draft.step === 3) {
      fields.append(
        inputField(
          tr("电池数量 / 块"),
          [2, 3, 4].includes(draft.recipe.schema_version) ? draft.recipe.battery.count : legacyBatteryCount(draft.recipe.battery),
          (value) => {
            upgradeRecipe(draft, catalogue);
            draft.recipe.battery = { count: value };
          },
          { min: 1, max: 5, step: "1", id: "assembly-battery-count" },
        ),
        node("p", "assembly-battery-unit", tr("每块默认规格 · 24 V / 5 Ah / 6 kg / 120 Wh")),
      );
      if (draft.recipe.schema_version === 1)
        fields.append(node("p", "assembly-field-hint",
          tr("旧版本电池配置暂时保留。修改数量后使用默认规格电池，原保存版本不变。")));
      fields.append(
        node(
          "p",
          "assembly-field-hint",
          tr("可安装 1–5 块。电池按并联估算，电压保持 24 V；容量、能量和重量随数量增加。保存装机配置不会增加当前对战电量。"),
        ),
      );
    }
    if (draft.step === 4) {
      const accessories = accessoryParts(catalogue);
      if (accessories.length) {
        if (!accessories.some((part) => part.id === accessoryPartID))
          accessoryPartID = accessories[0].id;
        fields.append(
          selectField(
            tr("添加独立配件 · 真实零件库"),
            accessories.map((part) => ({
              value: part.id,
              label:
                displayName(part) +
                " · " +
                format(part.mass_kg) +
                " kg",
            })),
            accessoryPartID,
            (id) => {
              accessoryPartID = id;
              recordAssembly("select", "assembly_part", { part_id: id, action: "configure" });
              renderFields();
            },
          ),
        );
        const selectedAccessory = draft.recipe.instances.some(
          (item) =>
            item.part_id === accessoryPartID &&
            Object.entries(draft.groups).some(
              ([key, ids]) =>
                key.startsWith("accessory:") && ids.includes(item.instance_id),
            ),
        );
        const add = node(
          "button",
          "assembly-secondary",
          selectedAccessory ? tr("− 移除此配件") : tr("＋ 添加此配件"),
        );
        add.id = "assembly-add-accessory";
        add.type = "button";
        add.dataset.activityTarget = selectedAccessory ? "assembly_remove" : "assembly_part";
        add.dataset.activityAction = selectedAccessory ? "remove" : "configure";
        add.dataset.activityPart = accessoryPartID;
        add.disabled =
          assemblyBusy() ||
          (!selectedAccessory && draft.recipe.instances.length >= 128);
        add.setAttribute("aria-pressed", String(selectedAccessory));
        add.addEventListener("click", () => {
          if (assemblyBusy()) return;
          const added = toggleAccessory(draft, catalogue, accessoryPartID);
          recordAssembly("select", "assembly_part", { part_id: accessoryPartID, selected: Boolean(added) });
          changed({ fields: true });
          if (added) viewer?.focusPart(added.instance_id);
        });
        fields.append(
          add,
          node(
            "p",
            "assembly-field-hint",
            tr("使用零件模型添加独立实例；驱动与执行器外观配件仅作布局展示，尚未连接动力。配件可在下方零件清单中移除。"),
          ),
          partManual(partOf(catalogue, accessoryPartID)),
        );
      }
      fields.append(
        selectField(
          tr("编辑零件位置与方向"),
          draft.recipe.instances.map((item) => ({
            value: item.instance_id,
            label: displayName(partOf(catalogue, item.part_id)),
          })),
          draft.selected_instance || "",
          (id) => {
            draft.selected_instance = id;
            recordAssembly("select", "assembly_part", { instance_id: id, part_id: draft.recipe.instances.find((row) => row.instance_id === id)?.part_id, action: "configure" });
            renderFields();
            renderBuild();
            viewer?.focusPart(id);
            persist();
          },
        ),
      );
      const instance = draft.recipe.instances.find(
        (item) => item.instance_id === draft.selected_instance,
      );
      if (instance && armorPart(catalogue, instance.part_id))
        fields.append(materialControl(draft, [instance.instance_id], displayName(partOf(catalogue, instance.part_id)), true, instance.instance_id));
      if (instance)
        for (const [key, title, unit, min, max] of [
          ["position_m", tr("相对安装位置"), "m", -5, 5],
          ["rotation_deg", tr("相对安装方向"), "°", -360, 360],
        ]) {
          const row = node("div", "assembly-input-row");
          for (let i = 0; i < 3; i++)
            row.append(
              inputField(
                title + " " + "XYZ"[i] + " / " + unit,
                instance[key][i],
                (value) => {
                  instance[key][i] = value;
                },
                {
                  min,
                  max,
                  step: key === "position_m" ? "0.01" : "1",
                  id: "assembly-transform-" + key + "-" + i,
                  parameter: (key === "position_m" ? "position_" : "rotation_") + "xyz"[i],
                  instanceID: instance.instance_id,
                },
              ),
            );
          fields.append(row);
        }
      fields.append(
        node(
          "p",
          "assembly-field-hint",
          tr("单位为米，Y 轴向上；每组尺寸独立等比例调整，重量按体积同步变化。手动坐标不会被自动对齐覆盖。"),
        ),
      );
    }
    if (draft.step === 5) {
      fields.append(
        inputField(
          tr("设计名称"),
          draft.recipe.name,
          (value) => {
            draft.recipe.name = value;
          },
          { type: "text", maxLength: 60, id: "assembly-design-name" },
        ),
      );
      const review = node("div", "assembly-review"),
        stats = totals(draft.recipe, catalogue);
      for (const [label, text] of [
        [
          tr("底盘"),
          rootInstance(draft.recipe, catalogue)
            ? displayName(partOf(catalogue, rootInstance(draft.recipe, catalogue).part_id)) : tr("未选择"),
        ],
        [tr("零件数量"), draft.recipe.instances.length + tr(" 件")],
        [
          tr("装配总重"),
          draft.recipe.instances.length
            ? format(stats.total_mass_kg) + tr(" kg（仿真估算）")
            : tr("未拼装"),
        ],
        [tr("机内质量预算"), format(stats.internal_mass_kg) + tr(" kg（含在总重内）")],
        [tr("装甲重量"), format(stats.armor_mass_kg) + tr(" kg（含在总重内）")],
        [tr("最大 HP"), format(stats.max_hp) + tr(" HP（仿真平衡）")],
        [tr("电池数量"), [2, 3, 4].includes(draft.recipe.schema_version) ? draft.recipe.battery.count + tr(" 块 · 每块 24 V / 5 Ah / 6 kg") : tr("原保存版本配置")],
        [
          tr("电池能量"),
          draft.recipe.instances.length
            ? format(stats.capacity_wh) + " Wh"
            : tr("未拼装"),
        ],
        [
          tr("武器绑定"),
          draft.recipe.weapon_bindings
            .map(
              (binding) =>
                "QWER"[binding.slot] +
                " · " +
                displayName(partOf(
                  catalogue,
                  draft.recipe.instances.find(
                    (item) => item.instance_id === binding.instance_id,
                  )?.part_id,
                )),
            )
            .join(" / ") || tr("无主动武器"),
        ],
      ]) {
        const line = node("div");
        line.append(node("span", "", label), node("strong", "", text));
        review.append(line);
      }
      fields.append(
        review,
        node(
          "p",
          "assembly-review-notice",
          tr("保存设计保留零件与布局；加入机器人列表后，只有原生物理注册成功的版本才可进入 PLAY / WARS。每个发布版本独立保留。"),
        ),
      );
      const publicationStatus = node(
        "p",
        "assembly-publication-status",
        publicationText(draft),
      );
      publicationStatus.id = "assembly-publication-status";
      publicationStatus.setAttribute("role", "status");
      fields.append(publicationStatus);
      const copy = node("button", "assembly-secondary", tr("另存为新设计"));
      copy.id = "assembly-copy";
      copy.type = "button";
      copy.dataset.activityTarget = "assembly_save";
      copy.dataset.activityAction = "configure";
      copy.dataset.activityDesign = draft.design_id;
      copy.disabled = assemblyBusy();
      copy.addEventListener("click", () => newDesign(true));
      fields.append(copy);
    }
  }
  function renderMetrics() {
    if (!current() || !catalogue) return;
    const stats = totals(current().recipe, catalogue);
    const empty = current().recipe.instances.length === 0;
    setText(
      "assembly-total-mass",
      empty ? "— kg" : format(stats.total_mass_kg) + " kg",
    );
    setText(
      "assembly-total-energy",
      empty ? "— Wh" : format(stats.capacity_wh) + " Wh",
    );
    setText("assembly-armor-mass", empty ? "— kg" : format(stats.armor_mass_kg) + " kg");
    setText("assembly-max-hp", empty ? "— HP" : format(stats.max_hp) + " HP");
    setText("assembly-hp-breakdown", empty ? tr("选择装甲后比较材质与尺寸")
      : current().recipe.schema_version === 4
        ? tr("核心 ") + format(stats.base_hp) + tr(" + 装甲 ") + format(stats.armor_hp) + tr(" · 仿真平衡")
        : tr("原保存版本 HP · 修改配置后升级"));
    setText(
      "assembly-internal-mass",
      empty
        ? tr("未拼装")
        : tr("含机内未建模部件预算 ") + format(stats.internal_mass_kg) + " kg",
    );
    const bounds = previewBounds,
      size =
        bounds?.size ||
        (bounds?.min && bounds?.max
          ? bounds.max.map((value, i) => value - bounds.min[i])
          : null);
    setText(
      "assembly-size",
      empty
        ? "— m"
        : !current().assembly_confirmed
        ? tr("自动拼装中")
        : Array.isArray(size) && size.every(finite)
          ? size.map((value) => format(value)).join(" / ") + " m"
          : "— m",
    );
    setText("assembly-part-count", current().recipe.instances.length + tr(" 件"));
    setText(
      "assembly-center-of-mass",
      empty
        ? "— m"
        : !current().assembly_confirmed
        ? tr("自动拼装中")
        : previewCenterOfMass
          ? previewCenterOfMass.map((value) => format(value, 3)).join(" / ") +
            " m"
          : "— m",
    );
  }
  function removeInstance(id) {
    if (assemblyBusy()) return;
    const draft = current(),
      root = rootInstance(draft.recipe, catalogue),
      removed = draft.recipe.instances.find((row) => row.instance_id === id);
    if (id === root?.instance_id) {
      removeGroup(draft, "chassis");
    } else {
      removeInstances(draft, [id], true);
    }
    changed({ fields: true, options: true });
    if (removed) recordAssembly("select", "assembly_remove", { instance_id: id, part_id: removed.part_id, selected: false, action: "remove" });
  }
  function renderBuild() {
    const list = el("assembly-build-list");
    list.replaceChildren();
    for (const item of current()?.recipe.instances || []) {
      const chip = node("span", "assembly-part-chip");
      chip.classList.toggle(
        "is-focused",
        item.instance_id === current().selected_instance,
      );
      const focus = node(
        "button",
        "",
        displayName(partOf(catalogue, item.part_id)),
      );
      focus.type = "button";
      focus.id = "assembly-focus-" + item.instance_id;
      focus.dataset.activityTarget = "assembly_part";
      focus.dataset.activityAction = "configure";
      focus.dataset.activityPart = item.part_id;
      focus.dataset.activityInstance = item.instance_id;
      focus.title = displayName(partOf(catalogue, item.part_id));
      focus.addEventListener("click", () => {
        current().selected_instance = item.instance_id;
        viewer?.focusPart(item.instance_id);
        renderBuild();
        if (current().step === 4) renderFields();
        persist();
      });
      const remove = node("button", "", "×");
      remove.type = "button";
      remove.id = "assembly-remove-" + item.instance_id;
      remove.dataset.activityTarget = "assembly_remove";
      remove.dataset.activityAction = "remove";
      remove.dataset.activityPart = item.part_id;
      remove.dataset.activityInstance = item.instance_id;
      remove.setAttribute(
        "aria-label",
        tr("移除 ") + displayName(partOf(catalogue, item.part_id)),
      );
      remove.disabled = assemblyBusy();
      remove.addEventListener("click", () => removeInstance(item.instance_id));
      chip.append(focus, remove);
      list.append(chip);
    }
    const selected = current()?.recipe.instances.find((item) => item.instance_id === current().selected_instance);
    el("assembly-part-manual").replaceChildren(...(selected ? [partManual(partOf(catalogue, selected.part_id))] : []));
  }
  function renderNotices() {
    const list = el("assembly-notices");
    list.replaceChildren();
    if (!current() || !catalogue) return;
    const issues = recipeIssues(current().recipe, catalogue),
      validation = serverValidation;
    const humanText = (item) => {
      const text =
        typeof item === "string"
          ? item
          : item.message_zh || item.message || item.code || tr("请检查装配布局。");
      if (text.startsWith("Assembly preview only"))
        return tr("当前为拼装预览方案，请继续检查机械接口与布局间隙。");
      if (text.startsWith("Source geometry overlap:"))
        return tr("存在重复覆盖的零件几何，请检查并移除包含关系重叠的零件。");
      return displayMessage(text, catalogue);
    };
    const notices = [
      ...(current().legacy_battery_notice ? [["warning", current().legacy_battery_notice]] : []),
      ...confirmationErrors.map((text) => ["error", text]),
      ...issues.errors.map((text) => ["error", text]),
      ...issues.warnings.map((text) => ["warning", text]),
      ...(validation?.errors || []).map((item) => ["error", humanText(item)]),
      ...(validation?.warnings || []).map((item) => [
        "warning",
        humanText(item),
      ]),
      ...(current().layout_warnings || []).map((text) => [
        "warning",
        humanText(text),
      ]),
    ];
    for (const [level, text] of notices) {
      const notice = node("p", "assembly-notice", displayMessage(text, catalogue));
      notice.dataset.level = level;
      list.append(notice);
    }
    if (!notices.length)
      list.append(
        node(
          "p",
          "assembly-notice",
          current().assembly_confirmed
            ? tr("已自动拼装，可继续选择零件、调整尺寸或保存设计。")
            : tr("选择零件后自动拼接；添加底盘和轮组即可继续保存。"),
        ),
      );
    if (current().recipe.catalogue_revision !== catalogue.catalogue_revision) {
      const update = node(
        "button",
        "assembly-secondary",
        tr("保留选择，更新零件目录版本"),
      );
      update.type = "button";
      update.id = "assembly-update-catalogue";
      update.dataset.activityTarget = "assembly_view";
      update.dataset.activityAction = "configure";
      update.disabled = assemblyBusy();
      update.addEventListener("click", () => {
        current().recipe.catalogue_revision = catalogue.catalogue_revision;
        changed();
      });
      list.append(update);
    }
    if (current().legacy_seed_backup) {
      const restore = node(
        "button",
        "assembly-secondary",
        tr("恢复迁移前草稿（新副本）"),
      );
      restore.type = "button";
      restore.id = "assembly-restore-draft";
      restore.dataset.activityTarget = "assembly_view";
      restore.dataset.activityAction = "back";
      restore.dataset.activityDesign = current().design_id;
      restore.disabled = assemblyBusy();
      restore.addEventListener("click", () => {
        const backup = current().legacy_seed_backup,
          draft = {
            ...emptyDraft(catalogue),
            recipe: clone(backup.recipe),
            groups: clone(backup.groups),
            choices: clone(backup.choices),
            selected_instance: backup.selected_instance,
            step: backup.step || 0,
          };
        workspace.drafts[draft.design_id] = draft;
        workspace.active_id = draft.design_id;
        persist();
        render();
        renderLibrary();
        scheduleAutomaticAssembly();
        message(tr("迁移前草稿已恢复为独立副本，空白草稿仍保留，正在自动拼装。"));
      });
      list.append(restore);
    }
  }
  async function confirmAssembly() {
    const draft = current();
    if (!draft || !catalogue || assemblyBusy()) return;
    cancelAutomaticAssembly();
    upgradeRecipe(draft, catalogue);
    confirmationErrors = assemblyPrerequisites(draft.recipe, catalogue, { allowIncomplete: true });
    if (confirmationErrors.length) {
      message(tr("暂不能拼装：") + confirmationErrors[0], "error");
      renderNotices();
      return;
    }
    if (typeof window.DGRobotAssemblyLayout?.assemble !== "function") {
      message(tr("拼装工具正在载入，请稍候重新自动对齐。"), "error");
      return;
    }
    const before = clone(draft.recipe),
      signature = stable(before),
      designID = draft.design_id;
    assembling = true;
    render();
    message(tr("正在自动拼接已选零件…"));
    try {
      const assembled = await window.DGRobotAssemblyLayout.assemble(
        before,
        catalogue,
        { allowIncomplete: true },
      );
      if (
        current()?.design_id !== designID ||
        stable(draft.recipe) !== signature
      )
        throw Error(tr("草稿已改变，本次拼装未覆盖新的修改。"));
      validateAssemblyResult(draft.recipe, assembled, catalogue, { allowIncomplete: true });
      draft.recipe = clone(assembled);
      draft.assembly_confirmed = true;
      draft.dirty = true;
      draft.updated_at = Date.now();
      draft.layout_warnings = clone(
        window.DGRobotAssemblyLayout.lastReport?.warnings || [],
      );
      serverValidation = null;
      previewBounds = null;
      previewCenterOfMass = null;
      confirmationErrors = [];
      persist();
      message(tr("已重新自动对齐。可继续选择零件、调整尺寸或保存设计。"), "saved");
    } catch (error) {
      message(tr("拼装未完成：") + tr(error.message) + tr(" 原有选择已保留。"), "error");
    } finally {
      assembling = false;
      render();
      renderLibrary();
    }
  }
  function render() {
    const draft = current(),
      step = draft?.step || 0;
    dialog.dataset.activityDesign = draft?.design_id || "";
    setText("assembly-step-index", String(step + 1).padStart(2, "0") + " / 06");
    setText("assembly-step-title", STEPS[step][1]);
    setText("assembly-step-description", STEPS[step][2]);
    renderSteps();
    renderOptions();
    renderFields();
    renderMetrics();
    renderBuild();
    renderNotices();
    renderStatus();
    schedulePreview();
  }
  function goStep(step) {
    if (assemblyBusy() || !current() || !catalogue) return;
    current().step = Math.max(0, Math.min(5, step));
    search = "";
    el("assembly-search").value = "";
    persist();
    render();
    el("assembly-step-title").tabIndex = -1;
    el("assembly-step-title").focus({ preventScroll: true });
  }
  function schedulePreview() {
    if (publishing) return;
    previewToken++;
    clearTimeout(previewTimer);
    previewTimer = setTimeout(() => updatePreview(previewToken), 70);
  }
  async function ensureViewer() {
    if (viewer || viewerCreating || !dialog.open || !catalogue) return;
    if (typeof window.createAssemblyViewer !== "function") {
      setText(
        "assembly-preview-status",
        tr("正在加载三维查看器…草稿与零件清单可继续编辑。"),
      );
      return;
    }
    viewerCreating = Promise.resolve().then(() =>
      window.createAssemblyViewer(el("assembly-preview")),
    );
    try {
      viewer = await viewerCreating;
      schedulePreview();
    } catch (error) {
      setText(
        "assembly-preview-status",
        tr("三维预览暂不可用：") + tr(error.message) + tr("。可重置视角重试，草稿会保留。"),
      );
    } finally {
      viewerCreating = null;
    }
  }
  async function updatePreview(token) {
    if (!current() || !catalogue || !dialog.open || publishing) return;
    await ensureViewer();
    if (!viewer || publishing) return;
    const waitingForLegacyCheck =
      !libraryLoaded && isLegacySeed(current(), catalogue);
    const recipe = waitingForLegacyCheck
      ? { ...clone(current().recipe), instances: [], weapon_bindings: [] }
      : clone(current().recipe);
    const layout = "assembled";
    if (
      recipe.instances.some(
        (item) =>
          !item.position_m.every(finite) || !item.rotation_deg.every(finite),
      )
    ) {
      setText(
        "assembly-preview-status",
        tr("请输入有效的位置与方向，三维预览会随后更新。"),
      );
      return;
    }
    viewerPending = { token, recipe, layout };
    if (viewerJob) return;
    while (viewerPending && dialog.open) {
      const job = viewerPending;
      viewerPending = null;
      viewerJob = job;
      setText("assembly-preview-status", tr("正在载入实际零件模型…"));
      try {
        const result = await viewer.setRecipe(job.recipe, catalogue, {
          layout: job.layout,
        });
        if (job.token === previewToken) {
          previewBounds = result?.bounds_m || result?.bounds || null;
          previewCenterOfMass =
            Array.isArray(result?.estimated_center_of_mass_m) &&
            result.estimated_center_of_mass_m.length === 3 &&
            result.estimated_center_of_mass_m.every(finite)
              ? result.estimated_center_of_mass_m
              : null;
          renderMetrics();
          setText(
            "assembly-preview-status",
            job.recipe.instances.length === 0
              ? tr("空白设计。请先选择底盘、轮组和其他零件。")
              : tr("已拼装 ") +
                  (result?.instance_count ?? job.recipe.instances.length) +
                  tr(" 件 · 拖动旋转，滚轮缩放。"),
          );
        }
      } catch (error) {
        if (job.token === previewToken)
          setText(
            "assembly-preview-status",
            tr("零件预览未完成：") + tr(error.message) + tr("。设计草稿已保留。"),
          );
      } finally {
        viewerJob = null;
        for (const resolve of viewerWaiters.splice(0)) resolve();
      }
    }
  }
  async function saveDesign(options = {}) {
    const draft = current();
    if (
      !draft ||
      !catalogue ||
      saving ||
      assembling ||
      (publishing && options.forPublication !== true)
    )
      return;
    if (draft.assembly_confirmed !== true) {
      message(tr("自动拼装尚未完成，请检查底盘、轮组和布局提示。"), "error");
      return;
    }
    const issues = recipeIssues(draft.recipe, catalogue);
    if (issues.errors.length || assemblyPrerequisites(draft.recipe, catalogue).length) {
      message(tr("请先修正标出的配置，再保存设计。"), "error");
      renderNotices();
      return;
    }
    saving = true;
    render();
    message(tr("正在保存拼装方案…"));
    try {
      if (draft.pending) {
        try {
          const old = await jsonRequest(
            "/api/assembly/designs/" + encodeURIComponent(draft.design_id),
            { signal: AbortSignal.timeout(3000) },
          );
          if (old.request_id === draft.pending.request_id)
            acceptSaved(old, draft, draft.pending);
        } catch (_) {
          /* An uncertain previous save is not replayed automatically. */
        }
      }
      if (!draft.dirty && savedDesigns.has(draft.design_id)) {
        message(tr("设计已保存。"), "saved");
        return savedDesigns.get(draft.design_id);
      }
      const signature = stable(draft.recipe),
        oldPending = draft.pending;
      const body =
        oldPending?.signature === signature
          ? oldPending.body
          : {
              design_id: draft.design_id,
              expected_revision: draft.revision,
              request_id: uid(),
              design: clone(draft.recipe),
            };
      draft.pending = { request_id: body.request_id, signature, body };
      persist();
      let envelope;
      try {
        envelope = await jsonRequest("/api/assembly/designs", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(body),
          keepalive: true,
          signal: AbortSignal.timeout(5000),
        });
      } catch (error) {
        try {
          const readback = await jsonRequest(
            "/api/assembly/designs/" + encodeURIComponent(draft.design_id),
            { signal: AbortSignal.timeout(3000) },
          );
          if (readback.request_id === body.request_id) envelope = readback;
          else if (readback.revision > draft.revision) {
            savedDesigns.set(readback.design_id, readback);
            throw Error(tr("服务器已有较新版本。本地修改已保留，可另存为新设计。"));
          }
        } catch (readError) {
          if (readError.message === tr("服务器已有较新版本。本地修改已保留，可另存为新设计。")) throw readError;
        }
        if (!envelope)
          throw Error(
            tr("保存尚未确认，草稿已保留。请刷新设计库核对后重试。") +
              error.message,
          );
      }
      if (
        envelope.request_id !== body.request_id ||
        stable(envelope.design) !== signature
      )
        throw Error(tr("保存返回的设计或请求标识不匹配，草稿已保留。"));
      acceptSaved(envelope, draft, draft.pending);
      message(
        envelope.validation?.valid === false
          ? tr("拼装方案已保存；请继续根据提示调整布局。")
          : tr("拼装方案已保存，可随时从设计库继续编辑。"),
        "saved",
      );
      return envelope;
    } catch (error) {
      message(error.message, "error");
      return null;
    } finally {
      saving = false;
      persist();
      render();
      renderLibrary();
    }
  }
  function publicationFor(draft) {
    return draft?.publications?.[draft.revision] || null;
  }
  function publicationText(draft) {
    if (!draft?.assembly_confirmed) return tr("自动拼装完成后即可保存或发布。");
    if (draft.dirty || !draft.revision)
      return tr("发布会先保存当前拼装，再等待原生物理校验；不会改动当前对局。");
    const value = publicationFor(draft);
    if (!value) return tr("此保存版本尚未加入机器人列表。");
    if (value.deleted)
      return tr("此版本已从机器人列表移除。装配设计保留，可恢复此版本，无需重新发布。");
    if (value.verified)
      return (
        tr("版本 ") + draft.revision + tr(" 已加入机器人列表，可在 PLAY / WARS 选择。")
      );
    if (value.state === "error")
      return (
        tr("发布未完成：") +
        (value.error || tr("请检查拼装与物理接口。")) +
        tr(" 设计已保留。")
      );
    if (value.state === "uncertain")
      return tr("发布结果尚未确认。设计已保留，可点击加入列表读取状态后重试。");
    return tr("正在等待原生程序注册与物理校验，设计与当前对局保持独立。");
  }
  function publicationKey(draft, revision) {
    return draft.design_id + ":" + revision;
  }
  function validPublication(value, draft, revision) {
    const robotID =
      "custom_" + draft.design_id.replaceAll("-", "") + "_v" + revision;
    return (
      value &&
      ["registering", "ready", "error"].includes(value.state) &&
      value.design_id === draft.design_id &&
      value.design_revision === revision &&
      value.robot_id === robotID &&
      (value.deleted === undefined || typeof value.deleted === "boolean") &&
      (value.visibility_revision === undefined || Number.isSafeInteger(value.visibility_revision) && value.visibility_revision >= 0) &&
      typeof value.request_id === "string"
    );
  }
  async function verifyPublishedRobot(value) {
    const bridge = window.DGSettingRobots;
    if (!bridge) throw Error(tr("机器人选择页仍在连接，请稍后重试。"));
    const roster = await bridge.refresh();
    return roster?.robots?.some(
      (robot) =>
        robot.id === value.robot_id &&
        robot.deleted !== true &&
        robot.custom === true &&
        robot.design_id === value.design_id &&
        robot.design_revision === value.design_revision,
    );
  }
  function schedulePublication(draft, revision) {
    if (leaving) return;
    const key = publicationKey(draft, revision);
    clearTimeout(publicationTimers.get(key));
    publicationTimers.set(
      key,
      setTimeout(() => {
        publicationTimers.delete(key);
        checkPublication(draft, revision).catch(() => {});
      }, 1200),
    );
  }
  async function acceptPublication(value, draft, revision) {
    if (!validPublication(value, draft, revision))
      throw Error(tr("发布响应与保存版本不匹配，设计已保留。"));
    draft.publications ||= {};
    const previous = draft.publications[revision];
    if (previous && (value.visibility_revision ?? 0) < (previous.visibility_revision ?? 0)) return previous;
    if (previous?.request_id && previous.request_id !== value.request_id) {
      // A server readback may belong to another tab publishing this immutable revision.
      if (previous.state !== "checking" && previous.state !== "uncertain")
        throw Error(tr("发布请求标识已更改，请刷新设计库核对。"));
    }
    const record = (draft.publications[revision] = {
      ...value,
      verified: false,
    });
    persist();
    if (value.state === "ready" && !value.deleted)
      record.verified = await verifyPublishedRobot(value);
    persist();
    renderStatus();
    renderLibrary();
    if (
      !value.deleted && (value.state === "registering" ||
      (value.state === "ready" && !record.verified))
    )
      schedulePublication(draft, revision);
    if (record.verified && pendingDrive === publicationKey(draft, revision)) {
      pendingDrive = null;
      if (
        !leaving &&
        dialog.open &&
        current() === draft &&
        !draft.dirty &&
        draft.revision === revision
      )
        await window.DGSettingRobots.select(record.robot_id, { enter: "play" });
    }
    return record;
  }
  async function readPublication(draft, revision) {
    try {
      const response = await jsonRequest(
        "/api/assembly/publications?design_id=" +
          encodeURIComponent(draft.design_id) +
          "&design_revision=" +
          revision,
        { signal: AbortSignal.timeout(5000) },
      );
      return response.publication
        ? await acceptPublication(response.publication, draft, revision)
        : null;
    } catch (error) {
      if (error.status === 404) return null;
      throw error;
    }
  }
  async function checkPublication(draft, revision) {
    const key = publicationKey(draft, revision);
    if (publicationChecks.has(key)) return publicationChecks.get(key);
    const job = (async () => {
      try {
        const value = await readPublication(draft, revision);
        if (!value && draft.publications?.[revision]) {
          draft.publications[revision].state = "uncertain";
          persist();
          renderStatus();
        }
        return value;
      } catch (_) {
        schedulePublication(draft, revision);
        return null;
      } finally {
        publicationChecks.delete(key);
      }
    })();
    publicationChecks.set(key, job);
    return job;
  }
  async function captureSavedDesign(envelope) {
    previewToken++;
    clearTimeout(previewTimer);
    viewerPending = null;
    if (viewerCreating) await viewerCreating;
    await ensureViewer();
    if (!viewer || typeof viewer.capture !== "function")
      throw Error(tr("三维查看器尚未就绪，暂时无法生成真实拼装缩略图。"));
    while (viewerJob)
      await new Promise((resolve) => viewerWaiters.push(resolve));
    const result = await viewer.setRecipe(clone(envelope.design), catalogue, {
      layout: "assembled",
    });
    if (
      result?.state !== "ready" ||
      result.instance_count !== envelope.design.instances.length
    )
      throw Error(tr("成品模型尚未完整载入，请稍后再发布。"));
    const capture = viewer.capture({ fit: true, width: 512, height: 384 });
    if (
      !capture ||
      capture.instance_count !== envelope.design.instances.length ||
      typeof capture.data_url !== "string" ||
      !/^data:image\/png;base64,[A-Za-z0-9+/]+=*$/.test(capture.data_url)
    )
      throw Error(tr("成品缩略图生成失败，设计已保留。"));
    const png = capture.data_url.split(",")[1];
    if (png.length > Math.ceil((512 * 1024) / 3) * 4)
      throw Error(tr("成品缩略图过大，请重置视角后重试。"));
    return png;
  }
  async function publishDesign(drive) {
    const draft = current();
    if (!draft || !catalogue || assemblyBusy()) return;
    if (
      !draft.assembly_confirmed ||
      recipeIssues(draft.recipe, catalogue).errors.length
    ) {
      message(tr("请先完成有效拼装，再加入机器人列表。"), "error");
      return;
    }
    publishing = true;
    render();
    try {
      const envelope = await saveDesign({ forPublication: true });
      if (!envelope) return;
      if (envelope.validation?.valid !== true)
        throw Error(tr("保存版本仍有布局问题，请先修正后再发布。"));
      const revision = envelope.revision;
      let publication = await readPublication(draft, revision);
      if (publication?.deleted) {
        if (typeof window.DGSettingRobots?.restore !== "function")
          throw Error(tr("选择页仍在同步，请刷新后恢复机器人列表。"));
        await window.DGSettingRobots.restore(publication.robot_id);
        publication = await readPublication(draft, revision);
        if (!publication || publication.deleted) throw Error(tr("恢复结果仍在同步，请刷新后核对。"));
      }
      if (!publication) {
        const png = await captureSavedDesign(envelope);
        draft.publications ||= {};
        const requestID = draft.publications[revision]?.request_id || uid();
        draft.publications[revision] = {
          state: "checking",
          request_id: requestID,
          design_revision: revision,
        };
        persist();
        renderStatus();
        message(tr("正在发布保存版本，等待原生物理注册…"));
        try {
          const response = await jsonRequest("/api/assembly/publish", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              design_id: draft.design_id,
              design_revision: revision,
              request_id: requestID,
              thumbnail_png: png,
            }),
            signal: AbortSignal.timeout(15000),
          });
          publication = await acceptPublication(
            response.publication,
            draft,
            revision,
          );
        } catch (error) {
          publication = await readPublication(draft, revision).catch(
            () => null,
          );
          if (!publication) {
            draft.publications[revision].state = "uncertain";
            draft.publications[revision].error = error.message;
            persist();
            if (error.status && error.status < 500) throw error;
            throw Error(
              tr("发布结果尚未确认，正在只读核对；不会重复提交。") + tr(error.message),
            );
          }
        }
      }
      if (publication?.state === "error")
        throw Error(publication.error || tr("原生物理注册失败，设计已保留。"));
      if (publication?.verified && drive) {
        await window.DGSettingRobots.select(publication.robot_id, {
          enter: "play",
        });
      } else {
        if (drive) pendingDrive = publicationKey(draft, revision);
        message(
          publication?.verified
            ? tr("已加入机器人列表。可在 PLAY / WARS 选择此保存版本。")
            : drive
              ? tr("正在等待原生物理注册，就绪后将进入 PLAY；关闭窗口可取消跳转。")
              : tr("正在等待原生物理注册，设计已保留。"),
          publication?.verified ? "saved" : "",
        );
      }
    } catch (error) {
      message(error.message, "error");
    } finally {
      publishing = false;
      persist();
      render();
      renderLibrary();
      const value = publicationFor(draft);
      if (
        value &&
        ["checking", "uncertain", "registering", "ready"].includes(
          value.state,
        ) &&
        !value.deleted &&
        !value.verified
      )
        schedulePublication(draft, draft.revision);
    }
  }
  el("assembly-open").addEventListener("click", () => openDesign());
  el("assembly-close").addEventListener("click", closeDialog);
  dialog.addEventListener("cancel", (event) => {
    event.preventDefault();
    closeDialog();
  });
  el("assembly-new").addEventListener("click", () => newDesign());
  el("assembly-clear")?.addEventListener("click", clearCurrentDesign);
  el("assembly-library-refresh").addEventListener("click", () => {
    loadCatalogue();
    loadLibrary();
  });
  el("assembly-back").addEventListener("click", () =>
    goStep((current()?.step || 0) - 1),
  );
  el("assembly-next").addEventListener("click", () =>
    goStep((current()?.step || 0) + 1),
  );
  el("assembly-save").addEventListener("click", () => saveDesign());
  el("assembly-publish").addEventListener("click", () => publishDesign(false));
  el("assembly-drive").addEventListener("click", () => publishDesign(true));
  el("assembly-confirm").addEventListener("click", confirmAssembly);
  el("assembly-search").addEventListener("input", (event) => {
    search = event.target.value;
    renderOptions();
  });
  el("assembly-reset-view").addEventListener("click", async () => {
    await ensureViewer();
    if (viewer) {
      viewer.resetView();
      schedulePreview();
    }
  });
  window.addEventListener("assembly-viewer-ready", ensureViewer);
  window.DGFactoryReset?.register("assembly", () => {
    leaving = true; cancelAutomaticAssembly(); pendingDrive = null;
    catalogueRead?.abort(); libraryRead?.abort();
    for (const timer of publicationTimers.values()) clearTimeout(timer);
    publicationTimers.clear();
    previewToken++; viewerPending = null; clearTimeout(previewTimer);
    viewer?.dispose(); viewer = null;
    renderStatus();
  });
  let lastVisibilityRevision = -1;
  window.addEventListener("dg-robot-visibility", (event) => {
    const state = event.detail;
    if (!Number.isSafeInteger(state?.revision) || state.revision < lastVisibilityRevision || !Array.isArray(state.deleted_robot_ids)) return;
    lastVisibilityRevision = state.revision;
    const removed = new Set(state.deleted_robot_ids);
    let changed = false;
    for (const draft of Object.values(workspace.drafts))
      for (const [revision, publication] of Object.entries(draft.publications || {})) {
        if (!publication.robot_id) continue;
        const deleted = removed.has(publication.robot_id);
        if (publication.deleted === deleted && publication.visibility_revision === state.revision) continue;
        publication.deleted = deleted;
        publication.visibility_revision = state.revision;
        if (deleted) {
          publication.verified = false;
          const key = publicationKey(draft, revision);
          clearTimeout(publicationTimers.get(key)); publicationTimers.delete(key);
          if (pendingDrive === key) pendingDrive = null;
        }
        changed = true;
      }
    if (changed) { persist(); renderStatus(); renderLibrary(); }
  });
  window.DGClientSync?.register("assembly-library", {
    async refresh() {
      if (leaving) return;
      if (assemblyBusy()) return false;
      await Promise.allSettled([loadCatalogue(true), loadLibrary(true)]);
    },
    canReload() {
      return !assemblyBusy();
    },
    persistDrafts() {
      persist();
      return !persistenceError;
    },
  });
  window.addEventListener("pagehide", () => {
    leaving = true;
    cancelAutomaticAssembly();
    pendingDrive = null;
    for (const timer of publicationTimers.values()) clearTimeout(timer);
    publicationTimers.clear();
    persist();
    previewToken++;
    viewerPending = null;
    clearTimeout(previewTimer);
    viewer?.dispose();
    viewer = null;
  });
  window.addEventListener("pageshow", () => {
    if (window.DGFactoryReset?.blocked) return;
    leaving = false;
    for (const draft of Object.values(workspace.drafts))
      for (const [revision, publication] of Object.entries(
        draft.publications || {},
      ))
        if (!publication.verified && publication.state !== "error")
          checkPublication(draft, Number(revision));
    if (dialog.open) {
      ensureViewer();
      schedulePreview();
    }
  });
  el("assembly-preview").addEventListener(
    "assembly-preview-status",
    (event) => {
      if (event.detail?.state === "error")
        setText(
          "assembly-preview-status",
          tr("三维模型载入失败：") + tr(event.detail.message),
        );
    },
  );
  async function initializeAssembly() {
    try {
      await window.DGFactoryReset?.ready;
      if (window.DGFactoryReset?.blocked) return;
      if (window.DGFactoryReset?.enabled && window.DGFactoryReset.dataGeneration > 0 && loadedDataGeneration !== window.DGFactoryReset.dataGeneration) {
        workspace = makeWorkspace(null);
        savedDesigns.clear();
      }
      renderLibrary(); loadCatalogue(); loadLibrary();
    } catch (error) { message(tr("装配库等待复原状态确认：") + tr(error.message), "error"); }
  }
  initializeAssembly();
})();
