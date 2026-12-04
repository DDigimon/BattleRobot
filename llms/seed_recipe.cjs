#!/usr/bin/env node
"use strict";

const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { randomUUID } = require("node:crypto");

const INPUT_FIELDS = new Set([
  "name", "chassis", "wheels", "weapons", "armor", "battery_count", "armor_material",
]);

function readJson(filename) {
  return JSON.parse(fs.readFileSync(filename, "utf8"));
}

function selectedOptions(catalogue, category, selection, optional = false) {
  const ids = Array.isArray(selection)
    ? selection
    : selection === null || (optional && selection === undefined) ? [] : [selection];
  if (new Set(ids).size !== ids.length) throw new Error(`Duplicate ${category} option ID`);
  return ids.map((id) => {
    const option = typeof id === "string"
      ? catalogue.options[category].find((item) => item.id === id)
      : null;
    if (!option) throw new Error(`Unknown ${category} option ID: ${JSON.stringify(id)}`);
    return option;
  });
}

function seedRecipe(request, catalogue, armorPolicy, layoutApi) {
  if (!request || typeof request !== "object" || Array.isArray(request)) {
    throw new Error("Expected a JSON object with exact catalogue option IDs");
  }
  for (const key of Object.keys(request)) {
    if (!INPUT_FIELDS.has(key)) throw new Error(`Unexpected field: ${key}`);
  }
  const { name, battery_count: count, armor_material: material } = request;
  if (typeof name !== "string" || !name.trim() || [...name.trim()].length > 80 || /[\x00-\x1f]/u.test(name)) {
    throw new Error("Design name must contain 1–80 characters without control characters");
  }
  if (!Number.isInteger(count) || count < 1 || count > 5) {
    throw new Error("battery_count must be an integer from 1 to 5");
  }
  if (!armorPolicy || armorPolicy.catalogue_revision !== catalogue.catalogue_revision) {
    throw new Error("Assembly material policy does not match the parts catalogue");
  }
  const armorPartIds = new Set(armorPolicy.armor_parts.map((part) => part.part_id));
  const materialId = material ?? armorPolicy.default_material_id;
  if (!armorPolicy.materials.some((item) => item.id === materialId)) {
    throw new Error(`Unknown armor material ID: ${JSON.stringify(materialId)}`);
  }
  const chassis = selectedOptions(catalogue, "chassis", request.chassis);
  const wheels = selectedOptions(catalogue, "wheels", request.wheels);
  const weapons = selectedOptions(catalogue, "weapons", request.weapons);
  const armor = selectedOptions(catalogue, "armor", request.armor, true);
  if (chassis.length !== 1) throw new Error("Select one chassis option ID");
  if (wheels.length !== 1) throw new Error("Select one wheel-set option ID");
  if (armor.length > 1 && armor.some((option) => option.id === "armor:none")) {
    throw new Error("armor:none cannot be combined with other armor options");
  }

  const recipe = {
    schema_version: 4,
    catalogue_revision: catalogue.catalogue_revision,
    name,
    instances: [],
    weapon_bindings: [],
    battery: { count },
  };
  let chassisId;
  for (const [category, options] of Object.entries({ chassis, wheels, weapons, armor })) {
    for (const option of options) {
      const ids = new Map(option.instances.map((item) => [item.key, randomUUID()]));
      if (ids.size !== option.instances.length) throw new Error(`Duplicate source instance key: ${option.id}`);
      if (category === "chassis") {
        chassisId = ids.get(option.root_key);
        if (!chassisId) throw new Error(`Missing chassis root: ${option.id}`);
      }
      for (const item of option.instances) {
        const parentId = item.parent_key
          ? ids.get(item.parent_key)
          : category === "chassis" ? null : chassisId;
        if (parentId === undefined || !catalogue.parts[item.part_id]) {
          throw new Error(`Unknown source part or parent in ${option.id}: ${item.key}`);
        }
        const row = {
          instance_id: ids.get(item.key),
          part_id: item.part_id,
          parent_instance_id: parentId,
          position_m: [...item.position_m],
          rotation_deg: [...item.rotation_deg],
          mount_id: item.mount_id ?? null,
          scale: 1,
        };
        if (armorPartIds.has(item.part_id)) row.armor_material = materialId;
        recipe.instances.push(row);
      }
      if (category !== "weapons") continue;
      const keys = [...new Set([option.weapon_key, ...(option.weapon_keys || [])].filter(Boolean))];
      for (const key of keys.length ? keys : [option.root_key]) {
        const target = option.instances.find((item) => item.key === key);
        if (!target || catalogue.parts[target.part_id]?.kind !== "weapon") {
          throw new Error(`Unknown action binding in ${option.id}: ${key}`);
        }
        const slot = recipe.weapon_bindings.length;
        if (slot >= 4) throw new Error("Selected assemblies require more than the four Q/W/E/R slots");
        recipe.weapon_bindings.push({ slot, instance_id: ids.get(key) });
      }
    }
  }
  const assembled = layoutApi.assemble(recipe, catalogue);
  return { recipe: assembled, layout: layoutApi.lastReport };
}

function main() {
  const [projectRoot, catalogueFile] = process.argv.slice(2);
  if (!projectRoot || !catalogueFile || process.argv.length !== 4) {
    throw new Error("Usage: node seed_recipe.cjs PROJECT_ROOT CATALOGUE_JSON < selections.json");
  }
  const catalogue = readJson(catalogueFile);
  const display = path.join(projectRoot, "display");
  const armorPolicy = catalogue.armor_policy ?? readJson(path.join(display, "assembly_materials.json"));
  const layoutFile = path.join(display, "static", "assembly_layout.js");
  const context = { window: {} };
  vm.runInNewContext(fs.readFileSync(layoutFile, "utf8"), context, { filename: layoutFile, timeout: 1000 });
  const result = seedRecipe(readJson(0), catalogue, armorPolicy, context.window.DGRobotAssemblyLayout);
  process.stdout.write(JSON.stringify(result) + "\n");
}

try {
  main();
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
