(() => {
  "use strict";
  const tr = (text) => window.DGI18n?.t(text) ?? text;
  const clone = (v) => JSON.parse(JSON.stringify(v));
  const finite = (v) => typeof v === "number" && Number.isFinite(v);
  const vector = (v, bound = Infinity) =>
    Array.isArray(v) &&
    v.length === 3 &&
    v.every((n) => finite(n) && Math.abs(n) <= bound);
  const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
  const add = (a, b) => a.map((v, i) => v + b[i]);
  const sub = (a, b) => a.map((v, i) => v - b[i]);
  const round = (a) =>
    a.map((v) => (Math.abs(v) < 5e-10 ? 0 : Number(v.toFixed(9))));
  const identity = () => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  function multiply(a, b) {
    return Array.from({ length: 16 }, (_, i) => {
      const r = Math.floor(i / 4),
        c = i % 4;
      return [0, 1, 2, 3].reduce(
        (sum, k) => sum + a[r * 4 + k] * b[k * 4 + c],
        0,
      );
    });
  }
  function matrix(position, rotation, scale = 1) {
    const [x, y, z] = rotation.map((v) => (v * Math.PI) / 180),
      a = Math.cos(x),
      b = Math.sin(x),
      c = Math.cos(y),
      d = Math.sin(y),
      e = Math.cos(z),
      f = Math.sin(z);
    return [
      c * e * scale,
      -c * f * scale,
      d * scale,
      position[0],
      (a * f + b * d * e) * scale,
      (a * e - b * d * f) * scale,
      -b * c * scale,
      position[1],
      (b * f - a * d * e) * scale,
      (b * e + a * d * f) * scale,
      a * c * scale,
      position[2],
      0,
      0,
      0,
      1,
    ];
  }
  function pose(m) {
    const y = Math.asin(clamp(m[2], -1, 1)),
      x =
        Math.abs(m[2]) < 0.9999999
          ? Math.atan2(-m[6], m[10])
          : Math.atan2(m[9], m[5]),
      z = Math.abs(m[2]) < 0.9999999 ? Math.atan2(-m[1], m[0]) : 0;
    return {
      position_m: round([m[3], m[7], m[11]]),
      rotation_deg: round([x, y, z].map((v) => (v * 180) / Math.PI)),
    };
  }
  function inverseRigid(m) {
    const out = identity();
    for (let r = 0; r < 3; r++)
      for (let c = 0; c < 3; c++) out[r * 4 + c] = m[c * 4 + r];
    for (let r = 0; r < 3; r++)
      out[r * 4 + 3] = -[0, 1, 2].reduce(
        (sum, c) => sum + out[r * 4 + c] * m[c * 4 + 3],
        0,
      );
    return out;
  }
  function inverseUniform(m) {
    const squared = m[0] ** 2 + m[4] ** 2 + m[8] ** 2;
    if (!finite(squared) || squared < 1e-12) throw new Error(tr("安装变换无法求逆。"));
    const out = identity();
    for (let r = 0; r < 3; r++)
      for (let c = 0; c < 3; c++) out[r * 4 + c] = m[c * 4 + r] / squared;
    for (let r = 0; r < 3; r++)
      out[r * 4 + 3] = -[0, 1, 2].reduce((sum, c) => sum + out[r * 4 + c] * m[c * 4 + 3], 0);
    return out;
  }
  function inversePose(m) {
    const scale = Math.hypot(m[0], m[4], m[8]), rigid = m.slice();
    for (let r = 0; r < 3; r++)
      for (let c = 0; c < 3; c++) rigid[r * 4 + c] /= scale;
    return inverseRigid(rigid);
  }
  function point(m, p) {
    return [0, 1, 2].map(
      (r) =>
        m[r * 4] * p[0] +
        m[r * 4 + 1] * p[1] +
        m[r * 4 + 2] * p[2] +
        m[r * 4 + 3],
    );
  }
  function transformBox(box, m) {
    const corners = [];
    for (const x of [box.min[0], box.max[0]])
      for (const y of [box.min[1], box.max[1]])
        for (const z of [box.min[2], box.max[2]])
          corners.push(point(m, [x, y, z]));
    return bounds(corners);
  }
  function bounds(points) {
    const min = [0, 1, 2].map((i) => Math.min(...points.map((p) => p[i]))),
      max = [0, 1, 2].map((i) => Math.max(...points.map((p) => p[i])));
    return {
      min,
      max,
      center: min.map((v, i) => (v + max[i]) / 2),
      size: min.map((v, i) => max[i] - v),
    };
  }
  const union = (boxes) => bounds(boxes.flatMap((b) => [b.min, b.max]));
  const gap = (a, b) =>
    Math.hypot(
      ...[0, 1, 2].map((i) =>
        Math.max(0, a.min[i] - b.max[i], b.min[i] - a.max[i]),
      ),
    );
  const intersect = (a, b) => {
    const min = a.min.map((v, i) => Math.max(v, b.min[i])),
      max = a.max.map((v, i) => Math.min(v, b.max[i]));
    return min.every((v, i) => v <= max[i]) ? bounds([min, max]) : null;
  };
  const closest = (b, p) => p.map((v, i) => clamp(v, b.min[i], b.max[i]));
  const api = { lastReport: null, lastWarnings: [] };

  function assemble(recipe, catalogue, { allowIncomplete = false } = {}) {
    const independent = [3, 4].includes(recipe?.schema_version);
    const report = {
      assembled: false,
      warnings: [],
      changes: [],
      ground_y_m: 0,
      model_scale: 1,
      basis:
        "existing source assembly poses and mesh bounds; visual placement only",
    };
    api.lastReport = report;
    api.lastWarnings = report.warnings;
    const warn = (text) => {
      if (!report.warnings.includes(text)) report.warnings.push(text);
    };
    const fail = (text) => {
      throw new Error(text);
    };
    try {
      if (
        !recipe ||
        ![1, 2, 3, 4].includes(recipe.schema_version) ||
        !catalogue?.parts ||
        recipe.catalogue_revision !== catalogue.catalogue_revision
      )
        fail(tr("零件目录已更新，请重新载入后拼装。"));
      if (
        !Array.isArray(recipe.instances) ||
        !recipe.instances.length ||
        recipe.instances.length > 128
      )
        fail(tr("请选择有效的零件后再拼装。"));
      const originalRows = recipe.instances,
        originals = new Map();
      for (const row of originalRows) {
        if (
          typeof row.instance_id !== "string" ||
          originals.has(row.instance_id) ||
          !catalogue.parts[row.part_id]
        )
          fail(tr("零件编号重复或零件已不在目录中。"));
        if (!vector(row.position_m, 5) || !vector(row.rotation_deg, 360))
          fail(tr("零件坐标需为有限数值，位置在±5米、角度在±360度内。"));
        if (recipe.schema_version === 2 &&
          (!finite(row.scale) || row.scale < 0.5 || row.scale > 2 ||
            (!["weapon", "accessory"].includes(catalogue.parts[row.part_id].kind) && row.scale !== 1)))
          fail(tr("只有武器与装甲可调整尺寸，范围为 50%–200%。"));
        if (independent && (!finite(row.scale) || row.scale < 0.5 || row.scale > 2))
          fail(tr("零件实际尺寸需在 50%–200% 内。"));
        originals.set(row.instance_id, row);
      }
      const chassisRows = originalRows.filter(
        (r) => catalogue.parts[r.part_id].kind === "chassis",
      );
      if (
        chassisRows.length !== 1 ||
        chassisRows[0].parent_instance_id !== null
      )
        fail(tr("自动拼装需要且只允许一个根底盘。"));
      for (const row of originalRows) {
        if (row !== chassisRows[0] && row.parent_instance_id === null)
          fail(tr("所有零件需要连接到所选底盘。"));
        const seen = new Set([row.instance_id]);
        let combinedScale = [2, 3, 4].includes(recipe.schema_version) ? row.scale : 1;
        let parent = row.parent_instance_id;
        while (parent !== null) {
          if (!originals.has(parent) || seen.has(parent))
            fail(tr("零件父级缺失或安装关系存在循环。"));
          seen.add(parent);
          combinedScale *= recipe.schema_version === 2 ? originals.get(parent).scale : 1;
          parent = originals.get(parent).parent_instance_id;
        }
        if (combinedScale < 0.5 || combinedScale > 2)
          fail(tr("父子零件叠加后的实际尺寸需在 50%–200% 内。"));
        if (recipe.schema_version === 2 &&
          !["weapon", "accessory"].includes(catalogue.parts[row.part_id].kind) && combinedScale !== 1)
          fail(tr("底盘、轮组和轮胎保持原尺寸，不能通过父级间接缩放。"));
        const b = catalogue.parts[row.part_id].geometry?.bounds_m;
        if (
          !b ||
          !vector(b.min) ||
          !vector(b.max) ||
          b.min.some((v, i) => v > b.max[i])
        )
          fail(tr("零件缺少可用的真实尺寸。"));
      }
      if (
        originalRows.filter((r) => catalogue.parts[r.part_id].kind === "wheel")
          .length < 2 && !allowIncomplete
      )
        fail(tr("请至少选择两个驱动轮后再拼装。"));
      const out = clone(recipe),
        rows = out.instances,
        byID = new Map(rows.map((r) => [r.instance_id, r])),
        root = byID.get(chassisRows[0].instance_id),
        rootPart = catalogue.parts[root.part_id],
        rootFamily = rootPart.family_id,
        options = catalogue.options || {},
        chassisOptions = options.chassis || [],
        sourceChassis = new Map(chassisOptions.map((o) => [o.family_id, o])),
        body = catalogue.parts[root.part_id].geometry.bounds_m,
        bodyBox = independent
          ? transformBox(body, matrix([0, 0, 0], [0, 0, 0], root.scale))
          : bounds([body.min, body.max]);
      const part = (row) => catalogue.parts[row.part_id],
        sourceID = (p) =>
          p.geometry_variant === "rim_only"
            ? p.derived_from
            : p.id;
      const sourceBody = (robot, scale = 1) => {
        const option = sourceChassis.get(robot),
          id = option?.instances?.[0]?.part_id;
        if (!id || !catalogue.parts[id])
          fail(tr("该零件缺少来源底盘尺寸，暂时不能自动拼接。"));
        const b = catalogue.parts[id].geometry.bounds_m;
        return bounds([b.min.map((v) => v * scale), b.max.map((v) => v * scale)]);
      };
      const children = (id) => rows.filter((r) => r.parent_instance_id === id);
      const descend = (id) => [
        byID.get(id),
        ...children(id).flatMap((r) => descend(r.instance_id)),
      ];
      const localScale = (row) => independent
        ? row.scale / (row.parent_instance_id === null ? 1 : byID.get(row.parent_instance_id).scale)
        : recipe.schema_version === 2 ? row.scale : 1;
      const world = (row) =>
        row.parent_instance_id === null
          ? matrix(row.position_m, row.rotation_deg, localScale(row))
          : multiply(
              world(byID.get(row.parent_instance_id)),
              matrix(row.position_m, row.rotation_deg, localScale(row)),
            );
      const setWorldPosition = (row, position) => {
        row.position_m = row.parent_instance_id === null ? position
          : point(inverseUniform(world(byID.get(row.parent_instance_id))), position);
      };
      const translate = (row, delta) => {
        if (independent) setWorldPosition(row, add(point(world(row), [0, 0, 0]), delta));
        else row.position_m = add(row.position_m, delta);
      };
      const ownBox = (row) =>
        transformBox(part(row).geometry.bounds_m, world(row));
      const treeBox = (row) => union(descend(row.instance_id).map(ownBox));
      const candidates = new Map();
      for (const category of ["wheels", "weapons", "armor"])
        for (const option of options[category] || []) {
          const keyed = new Map(
            (option.instances || []).map((i) => [i.key, i]),
          );
          for (const item of option.instances || []) {
            const list = candidates.get(item.part_id) || [];
            list.push({
              ...item,
              category,
              option: option.id,
              parent_part_id: item.parent_key
                ? keyed.get(item.parent_key)?.part_id
                : null,
            });
            candidates.set(item.part_id, list);
          }
        }
      const used = new Set(),
        specs = new Map();
      root.position_m = [0, 0, 0];
      root.rotation_deg = [0, 0, 0];
      for (const row of rows) {
        if (row === root) continue;
        const p = part(row),
          id = sourceID(p),
          parent = byID.get(row.parent_instance_id),
          parentID = parent && sourceID(part(parent));
        if (p.kind === "tire") {
          if (
            !parent ||
            part(parent).geometry_variant !== "rim_only" ||
            !p.compatible_rim_part_ids?.includes(parent.part_id)
          )
            fail(tr("轮胎必须安装在尺寸匹配的独立轮毂上。"));
          if (independent && row.scale !== parent.scale)
            fail(tr("轮胎与轮毂的实际尺寸必须一致。"));
          row.position_m = [0, 0, 0];
          row.rotation_deg = [0, 0, 0];
          continue;
        }
        const list = (candidates.get(id) || []).filter(
          (s) => s.parent_part_id === (parent === root ? null : parentID),
        );
        const available = list.filter((s) => !used.has(s.option + "/" + s.key));
        const pool = available.length ? available : list;
        pool.sort(
          (a, b) =>
            Math.hypot(...sub(a.position_m, row.position_m)) -
              Math.hypot(...sub(b.position_m, row.position_m)) ||
            a.key.localeCompare(b.key),
        );
        if (pool.length) {
          const spec = pool[0];
          used.add(spec.option + "/" + spec.key);
          specs.set(row.instance_id, spec);
          row.position_m = clone(spec.position_m);
          row.rotation_deg = clone(spec.rotation_deg);
        } else if (parent === root) {
          const source = sourceChassis.get(p.family_id),
            m = p.assembly_frame?.world_matrix_gltf_row_major;
          if (!source || !Array.isArray(m) || m.length !== 16)
            fail(tr("零件缺少有效的原始安装坐标。"));
          Object.assign(
            row,
            pose(
              multiply(
                (independent ? inverseUniform : inverseRigid)(source.chassis_world_matrix_gltf_row_major),
                m,
              ),
            ),
          );
        } else {
          warn(tr("部分自定义父子安装保留了已有相对坐标，请检查连接位置。"));
        }
      }
      const wheelRoots = rows.filter(
        (r) =>
          part(r).kind === "wheel" ||
          specs.get(r.instance_id)?.category === "wheels",
      );
      for (const r of wheelRoots)
        if (r.parent_instance_id !== root.instance_id)
          fail(tr("驱动轮和地面支撑件需要直接安装到底盘。"));
      const crossWheels = wheelRoots.some(
        (r) => part(r).family_id !== rootFamily,
      );
      if (crossWheels || independent) {
        const reference = (options.wheels || []).find(
          (o) => o.family_id === rootFamily,
        );
        const axleValues = reference?.instances
          .filter((i) => catalogue.parts[i.part_id].kind === "wheel")
          .map((i) => i.position_m[1] * (independent ? root.scale : 1)) || [bodyBox.center[1]];
        const margin = Math.min(0.03, bodyBox.size[1] * 0.2);
        const axle = clamp(
          axleValues.reduce((a, b) => a + b, 0) / axleValues.length,
          bodyBox.min[1] + margin,
          bodyBox.max[1] - margin,
        );
        const shapeBoxes = new Map(
          wheelRoots.map((r) => [
            r.instance_id,
            transformBox(treeBox(r), (independent ? inversePose : inverseRigid)(world(r))),
          ]),
        );
        const radius = Math.max(
          ...wheelRoots.map((r) => -shapeBoxes.get(r.instance_id).min[1]),
        );
        const floor = Math.min(axle - radius, bodyBox.min[1] - 0.008);
        let sideFallback = -1;
        for (const r of wheelRoots) {
          const p = part(r),
            src = sourceBody(p.family_id),
            shape = shapeBoxes.get(r.instance_id),
            ratio = clamp(bodyBox.size[0] / src.size[0], 0.45, 2.2),
            side =
              Math.sign(r.position_m[2] - src.center[2]) ||
              (sideFallback *= -1),
            xMargin = Math.min(
              bodyBox.size[0] * 0.25,
              Math.max(0.02, shape.size[0] * 0.15),
            );
          const position = [
            clamp(
              bodyBox.center[0] + (r.position_m[0] - src.center[0]) * ratio,
              bodyBox.min[0] + xMargin,
              bodyBox.max[0] - xMargin,
            ),
            floor - shape.min[1],
            side > 0
              ? bodyBox.max[2] + 0.003 - shape.min[2]
              : bodyBox.min[2] - 0.003 - shape.max[2],
          ];
          if (independent) setWorldPosition(r, position);
          else r.position_m = position;
          if (shape.size[0] > bodyBox.size[0] * 1.6)
            warn(tr("轮径明显大于底盘长度；已贴侧落地，请检查轮距与转向空间。"));
        }
        report.changes.push(
          tr("按底盘实际宽度与轴位重新安装跨型号轮组，保持轮子原尺寸。"),
        );
      }
      let supportFloor = wheelRoots.length
        ? Math.min(...wheelRoots.map((r) => treeBox(r).min[1]))
        : bodyBox.min[1];
      const assigned = new Set(
          wheelRoots.flatMap((r) =>
            descend(r.instance_id).map((v) => v.instance_id),
          ),
        ),
        groups = [];
      const hasWeaponAncestor = (row) => {
        let parent = row.parent_instance_id;
        while (parent !== null && parent !== root.instance_id) {
          if (part(byID.get(parent)).kind === "weapon") return true;
          parent = byID.get(parent).parent_instance_id;
        }
        return false;
      };
      const weaponRoots = rows.filter(
        (r) => part(r).kind === "weapon" && !hasWeaponAncestor(r),
      );
      for (const main of weaponRoots) {
        if (assigned.has(main.instance_id)) continue;
        if (main.parent_instance_id !== root.instance_id)
          fail(tr("主武器组件需要连接到底盘，内部摆臂/锯盘可以保留父子安装。"));
        const p = part(main),
          robot = p.family_id,
          option = (options.weapons || []).find(
            (o) =>
              o.family_id === robot &&
              o.instances.some((i) => i.part_id === sourceID(p)),
          ),
          roots = [main];
        if (option)
          for (const spec of option.instances) {
            if (spec.part_id === sourceID(p) || spec.parent_key) continue;
            const support = rows.find(
              (r) =>
                r !== main &&
                r.parent_instance_id === root.instance_id &&
                sourceID(part(r)) === spec.part_id &&
                !assigned.has(r.instance_id) &&
                !roots.includes(r),
            );
            if (support && part(support).kind !== "weapon") roots.push(support);
          }
        for (const r of roots)
          for (const child of descend(r.instance_id))
            assigned.add(child.instance_id);
        const group = { main, roots, robot };
        groups.push(group);
        const bundleScale = independent ? main.scale : 1;
        if (independent)
          for (const r of roots) r.position_m = r.position_m.map((v) => v * bundleScale / root.scale);
        if (robot !== rootFamily || independent) {
          const src = sourceBody(robot, bundleScale),
            mountBoxes = roots.filter((r) => r !== main).map(ownBox),
            contacts = mountBoxes.map((b) => intersect(b, src)).filter(Boolean),
            mainBounds = treeBox(main),
            contact = contacts.length
              ? union(contacts)
              : intersect(mainBounds, src),
            from = contact ? contact.center : closest(mainBounds, src.center),
            to = from.map(
              (v, i) =>
                bodyBox.min[i] +
                clamp((v - src.min[i]) / Math.max(src.size[i], 0.02), 0, 1) *
                  bodyBox.size[i],
            ),
            delta = sub(to, from);
          if (!contact)
            warn(
              tr("部分武器缺少独立支座，已按真实包围盒贴靠底盘；请检查连接结构。"),
            );
          for (const r of roots) translate(r, delta);
          report.changes.push(
            tr("将") + p.label + tr("及配套组件作为整体贴靠底盘，保留组件内部姿态。"),
          );
        }
      }
      for (const row of rows) {
        if (
          row === root ||
          assigned.has(row.instance_id) ||
          row.parent_instance_id !== root.instance_id
        )
          continue;
        const p = part(row),
          robot = p.family_id;
        const resized = [2, 3, 4].includes(recipe.schema_version) && row.scale !== 1 || independent && root.scale !== 1;
        if (robot === rootFamily && !resized) continue;
        const src = sourceBody(robot),
          own = ownBox(row),
          center = own.center,
          sourceCenter = transformBox(p.geometry.bounds_m, independent
            ? matrix(row.position_m, row.rotation_deg)
            : multiply(world(root), matrix(row.position_m, row.rotation_deg))).center,
          ratio = bodyBox.size.map((v, i) =>
            clamp(v / Math.max(src.size[i], 0.02), 0.45, 2.2),
          ),
          mapped = sourceCenter.map(
            (v, i) => bodyBox.center[i] + (v - src.center[i]) * ratio[i],
          );
        const lateral =
            Math.abs(sourceCenter[2] - src.center[2]) /
            Math.max(src.size[2] / 2, 0.02),
          upper = (sourceCenter[1] - src.min[1]) / Math.max(src.size[1], 0.02);
        if (lateral > 0.7)
          mapped[2] =
            sourceCenter[2] > src.center[2]
              ? bodyBox.max[2] + own.size[2] / 2
              : bodyBox.min[2] - own.size[2] / 2;
        else if (upper > 0.7 && p.category === "armor")
          mapped[1] = bodyBox.max[1] + own.size[1] / 2;
        translate(row, sub(mapped, center));
        if (own.size.some((v, i) => v > bodyBox.size[i] * 2.5 && i !== 1))
          warn(tr("部分装甲超出底盘尺寸，保留原尺寸贴靠后仍有外伸，请检查干涉。"));
      }
      // A rigid weapon bundle may be lifted only while a real bounding-box
      // connection to the chassis is retained. Otherwise reject this pairing.
      for (const group of groups) {
        const boxes = group.roots.map(treeBox),
          groupBox = union(boxes),
          needed = supportFloor - groupBox.min[1];
        if (needed > 0.002) {
          const maxLift = Math.min(0.4, Math.max(0.12, bodyBox.size[1] + 0.12));
          if (needed > maxLift)
            fail(
              tr("武器与当前轮组的落地高度不兼容；请换用较大的轮组或较小的武器。"),
            );
          for (const r of group.roots) translate(r, [0, needed, 0]);
          if (gap(union(group.roots.map(treeBox)), bodyBox) > 0.035)
            fail(tr("武器避开地面后无法贴靠底盘，请更换底盘或武器。"));
          warn(tr("已整体抬高武器避免穿地，请检查安装高度和活动空间。"));
        }
      }
      const allBox = union(rows.map(ownBox)),
        ground = Math.min(supportFloor, allBox.min[1]);
      root.position_m[1] = -ground;
      for (const row of rows) {
        row.position_m = round(row.position_m);
        row.rotation_deg = round(row.rotation_deg);
        if (!vector(row.position_m, 5) || !vector(row.rotation_deg, 360))
          fail(tr("该组合超出自动拼装范围，请选择尺寸更接近的零件。"));
      }
      const finished = union(rows.map(ownBox)),
        gaps = wheelRoots.map((r) => treeBox(r).min[1]);
      if (
        finished.min[1] < -0.00001 ||
        Math.min(...gaps) < -0.00001 ||
        Math.max(...gaps) > 0.018
      )
        fail(tr("当前组合无法同时让轮组落地并避免零件穿地，请调整零件组合。"));
      if (finished.min.some((v) => v < -5) || finished.max.some((v) => v > 5))
        fail(tr("该组合的整体尺寸超出五米拼装范围。"));
      if (rows.some((r) => part(r).family_id !== rootFamily))
        warn(tr("跨型号已完成几何拼接；安装接口、运动干涉和受力尚未验证。"));
      report.assembled = true;
      report.chassis_instance_id = root.instance_id;
      report.chassis_family_id = rootFamily;
      report.bounds_m = { min: round(finished.min), max: round(finished.max) };
      report.wheel_ground_gaps_m = round(gaps);
      report.changes.unshift(
        rows.some((row) => [2, 3, 4].includes(recipe.schema_version) && row.scale !== 1)
          ? tr("按已选尺寸计算实际零件边界，保留安装关系并统一落地。")
          : tr("保留来源组件的内部安装关系，整机统一落地。"),
      );
      return out;
    } catch (error) {
      report.error = error.message;
      throw error;
    }
  }
  api.assemble = assemble;
  window.DGRobotAssemblyLayout = api;
})();
