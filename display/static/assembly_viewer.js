import {
  THREE,
  GLTFLoader,
  OrbitControls,
  RoomEnvironment,
} from "./vendor/assembly-three.js";

const tr = (text) => window.DGI18n?.t(text) ?? text;
const number = (v) => typeof v === "number" && Number.isFinite(v);
const vector = (v) => Array.isArray(v) && v.length === 3 && v.every(number);
const degrees = THREE.MathUtils.degToRad;

window.createAssemblyViewer = async function createAssemblyViewer(container) {
  if (!(container instanceof HTMLElement))
    throw new Error(tr("未找到拼装预览窗口"));
  const canvas = document.createElement("canvas");
  canvas.setAttribute(
    "aria-label",
    tr("机器人零件的交互式三维拼装预览，拖动旋转、滚轮缩放"),
  );
  canvas.style.cssText =
    "display:block;width:100%;height:100%;touch-action:none;";
  const renderer = new THREE.WebGLRenderer({
    canvas,
    antialias: true,
    alpha: false,
  });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 1.75));
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.35;
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFShadowMap;
  container.append(canvas);
  const scene = new THREE.Scene();
  scene.background = new THREE.Color("#101c23");
  const room = new RoomEnvironment();
  const generator = new THREE.PMREMGenerator(renderer);
  const environment = generator.fromScene(room, 0.04);
  scene.environment = environment.texture;
  room.dispose();
  generator.dispose();
  const camera = new THREE.PerspectiveCamera(38, 1, 0.01, 100);
  camera.position.set(2.7, 2.1, 3);
  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;
  controls.dampingFactor = 0.11;
  controls.minDistance = 0.3;
  controls.maxDistance = 14;
  controls.maxPolarAngle = Math.PI * 0.49;
  const hemi = new THREE.HemisphereLight(0xddeeff, 0x34434c, 2.6);
  scene.add(hemi);
  const key = new THREE.DirectionalLight(0xfff5e8, 4);
  key.position.set(2, 5, 3);
  key.castShadow = true;
  key.shadow.mapSize.set(1024, 1024);
  key.shadow.camera.left = key.shadow.camera.bottom = -4;
  key.shadow.camera.right = key.shadow.camera.top = 4;
  key.shadow.normalBias = 0.025;
  scene.add(key);
  const rim = new THREE.DirectionalLight(0xa9e5d5, 2);
  rim.position.set(-3, 2, -2);
  scene.add(rim);
  const floor = new THREE.Mesh(
    new THREE.PlaneGeometry(30, 30),
    new THREE.MeshBasicMaterial({ color: 0x101c23, toneMapped: false }),
  );
  floor.rotation.x = -Math.PI / 2;
  floor.position.y = -0.003;
  floor.receiveShadow = true;
  scene.add(floor);
  const shadowFloor = new THREE.Mesh(
    new THREE.PlaneGeometry(30, 30),
    new THREE.ShadowMaterial({ opacity: 0.25 }),
  );
  shadowFloor.rotation.x = -Math.PI / 2;
  shadowFloor.receiveShadow = true;
  scene.add(shadowFloor);
  const grid = new THREE.GridHelper(8, 40, 0x436156, 0x253940);
  grid.material.transparent = true;
  grid.material.opacity = 0.45;
  scene.add(grid);
  const model = new THREE.Group();
  scene.add(model);
  const outline = new THREE.Box3Helper(new THREE.Box3(), 0xa9e4ce);
  outline.material.transparent = true;
  outline.material.opacity = 0.7;
  outline.visible = false;
  scene.add(outline);
  const massMarker = new THREE.Mesh(
    new THREE.SphereGeometry(0.018, 16, 8),
    new THREE.MeshBasicMaterial({
      color: 0xc3f3a0,
      depthTest: false,
      depthWrite: false,
      toneMapped: false,
    }),
  );
  massMarker.renderOrder = 10;
  massMarker.visible = false;
  scene.add(massMarker);
  const manager = new THREE.LoadingManager();
  manager.setURLModifier((value) => {
    if (value.startsWith("data:") || value.startsWith("blob:")) return value;
    const url = new URL(value, window.location.href);
    if (
      url.origin !== window.location.origin ||
      !url.pathname.startsWith("/assembly-assets/")
    ) {
      throw new Error(tr("零件模型引用了库外资源"));
    }
    return url.href;
  });
  const loader = new GLTFLoader(manager);
  const assets = new Map();
  const requests = new Set();
  let disposed = false,
    generation = 0,
    dirty = true,
    framedGeometry = null;
  let currentInstances = new Map();
  let selectedInstance = null;
  const notify = (state, message, extra = {}) => {
    container.dataset.previewState = state;
    if (extra.layout) container.dataset.layout = extra.layout;
    if (Number.isInteger(extra.instance_count))
      container.dataset.instanceCount = String(extra.instance_count);
    container.dispatchEvent(
      new CustomEvent("assembly-preview-status", {
        detail: { state, message, ...extra },
      }),
    );
  };
  const releaseMaterials = (root) =>
    root.traverse((item) => {
      if (item.isMesh)
        for (const material of [].concat(item.material || []))
          material.dispose();
    });
  function clearModel() {
    for (const child of [...model.children]) {
      model.remove(child);
      releaseMaterials(child);
    }
    currentInstances.clear();
    outline.visible = false;
    massMarker.visible = false;
  }
  async function loadAsset(part) {
    const source = part.asset_url;
    if (
      typeof source !== "string" ||
      !/^\/assembly-assets\/[A-Za-z0-9_.-]+$/.test(source)
    ) {
      throw new Error(tr("零件缺少有效的模型地址"));
    }
    const cacheKey = part.sha256 || source;
    if (!assets.has(cacheKey)) {
      const task = (async () => {
        const controller = new AbortController();
        requests.add(controller);
        try {
          const response = await fetch(source, {
            signal: controller.signal,
            credentials: "same-origin",
          });
          if (!response.ok) throw new Error(tr("零件模型暂时无法读取"));
          const bytes = await response.arrayBuffer();
          if (part.sha256) {
            const hash = await crypto.subtle.digest("SHA-256", bytes);
            const hex = [...new Uint8Array(hash)]
              .map((n) => n.toString(16).padStart(2, "0"))
              .join("");
            if (hex !== part.sha256)
              throw new Error(tr("零件库已更新，请重新载入目录"));
          }
          const gltf = await loader.parseAsync(
            bytes,
            new URL("/assembly-assets/", window.location.href).href,
          );
          // Multi-scene GLBs reduce parser.associations to the last scene.
          // Node dependencies retain their original indices in every scene.
          const nodes = await gltf.parser.getDependencies("node");
          gltf.assemblyNodeIndices = new Map(
            nodes.map((node, index) => [node, index]),
          );
          return gltf;
        } finally {
          requests.delete(controller);
        }
      })();
      assets.set(cacheKey, task);
      task.catch(() => assets.delete(cacheKey));
    }
    return assets.get(cacheKey);
  }
  function copyFiltered(gltf, part) {
    const spec = part.geometry || {};
    const allowed = new Set(
      spec.root_node_indices || part.root_node_indices || [],
    );
    const excluded = new Set(spec.exclude_node_indices || []);
    if (!allowed.size) throw new Error(tr("零件缺少已验证的模型节点"));
    const association = (object) => gltf.assemblyNodeIndices.get(object);
    const copy = (original) => {
      if (excluded.has(association(original))) return null;
      const item = original.clone(false);
      if (item.isMesh) {
        item.material = Array.isArray(original.material)
          ? original.material.map((m) => m.clone())
          : original.material.clone();
        item.castShadow = item.receiveShadow = true;
      }
      for (const child of original.children) {
        const clone = copy(child);
        if (clone) item.add(clone);
      }
      return item;
    };
    const result = new THREE.Group();
    for (const root of gltf.scene.children) {
      if (allowed.has(association(root))) {
        const child = copy(root);
        if (child) result.add(child);
      }
    }
    if (!result.children.length)
      throw new Error(tr("零件模型与目录中的节点不一致"));
    return result;
  }
  function frameModel() {
    const box = new THREE.Box3().setFromObject(model);
    if (box.isEmpty()) return;
    const size = box.getSize(new THREE.Vector3());
    const center = box.getCenter(new THREE.Vector3());
    const span = Math.max(size.x, size.y, size.z, 0.4);
    const vfov = degrees(camera.fov),
      hfov = 2 * Math.atan(Math.tan(vfov / 2) * camera.aspect);
    const direction = new THREE.Vector3(1, 0.8, 1.15).normalize();
    const right = new THREE.Vector3()
      .crossVectors(new THREE.Vector3(0, 1, 0), direction)
      .normalize();
    const up = new THREE.Vector3().crossVectors(direction, right).normalize();
    let distance = span;
    model.traverse((mesh) => {
      if (!mesh.isMesh || !mesh.geometry) return;
      if (!mesh.geometry.boundingBox) mesh.geometry.computeBoundingBox();
      const local = mesh.geometry.boundingBox;
      if (!local || local.isEmpty()) return;
      for (const x of [local.min.x, local.max.x])
        for (const y of [local.min.y, local.max.y])
          for (const z of [local.min.z, local.max.z]) {
            const corner = new THREE.Vector3(x, y, z)
                .applyMatrix4(mesh.matrixWorld)
                .sub(center),
              depth = corner.dot(direction);
            distance = Math.max(
              distance,
              Math.abs(corner.dot(right)) / (Math.tan(hfov / 2) * 0.84) + depth,
              Math.abs(corner.dot(up)) / (Math.tan(vfov / 2) * 0.84) + depth,
            );
          }
    });
    controls.target.copy(center);
    camera.position.copy(center).add(direction.multiplyScalar(distance));
    camera.near = Math.max(0.003, span / 200);
    camera.far = Math.max(50, span * 30);
    camera.updateProjectionMatrix();
    controls.maxDistance = Math.max(span * 9, 4);
    controls.update();
    dirty = true;
  }
  function focusPart(id) {
    selectedInstance =
      currentInstances.get(id) ||
      [...currentInstances.values()].find(
        (item) => item.userData.part_id === id,
      ) ||
      null;
    if (selectedInstance) {
      model.updateMatrixWorld(true);
      outline.box.setFromObject(selectedInstance);
      outline.visible = !outline.box.isEmpty();
    } else outline.visible = false;
    dirty = true;
  }
  function displayLooseParts(built) {
    const count = built.length;
    const columns = Math.max(1, Math.ceil(Math.sqrt(count)));
    const rows = [];
    for (let start = 0; start < count; start += columns) {
      const row = built.slice(start, start + columns).map(({ pivot }) => {
        pivot.position.set(0, 0, 0);
        pivot.updateMatrixWorld(true);
        const box = new THREE.Box3().setFromObject(pivot);
        return {
          pivot,
          box,
          width: Math.max(box.max.x - box.min.x, 0.08),
          depth: Math.max(box.max.z - box.min.z, 0.08),
        };
      });
      rows.push(row);
    }
    const gap = 0.15;
    const depths = rows.map((row) =>
      Math.max(...row.map((part) => part.depth)),
    );
    const totalDepth =
      depths.reduce((sum, value) => sum + value, 0) + gap * (rows.length - 1);
    let z = -totalDepth / 2;
    rows.forEach((row, index) => {
      const width =
        row.reduce((sum, part) => sum + part.width, 0) + gap * (row.length - 1);
      let x = -width / 2;
      for (const part of row) {
        const center = part.box.getCenter(new THREE.Vector3());
        part.pivot.position.set(
          x + part.width / 2 - center.x,
          -part.box.min.y,
          z + depths[index] / 2 - center.z,
        );
        model.add(part.pivot);
        x += part.width + gap;
      }
      z += depths[index] + gap;
    });
  }
  async function setRecipe(recipe, catalogue, options = {}) {
    const version = ++generation;
    const instances = recipe?.instances;
    const layout = options.layout === "parts" ? "parts" : "assembled";
    if (
      !Array.isArray(instances) ||
      instances.length > 128 ||
      !catalogue?.parts
    ) {
      notify("error", tr("拼装方案不完整"));
      throw new Error(tr("拼装方案不完整"));
    }
    if (!instances.length) {
      clearModel();
      framedGeometry = null;
      floor.position.y = -0.006;
      shadowFloor.position.y = -0.005;
      grid.position.y = -0.004;
      controls.target.set(0, 0, 0);
      camera.position.set(2.7, 2.1, 3);
      camera.near = 0.01;
      camera.far = 100;
      camera.updateProjectionMatrix();
      controls.update();
      dirty = true;
      const result = {
        state: "empty",
        layout,
        instance_count: 0,
        bounds_m: null,
        estimated_center_of_mass_m: null,
      };
      notify("empty", tr("尚未选择零件，从底盘或零件库开始。"), result);
      return result;
    }
    notify(
      "loading",
      layout === "parts" ? tr("正在载入已选零件…") : tr("正在组装真实零件…"),
      {
        instance_count: instances.length,
      },
    );
    let built = [];
    try {
      const ids = new Set(instances.map((i) => i.instance_id)),
        rowsByID = new Map(instances.map((row) => [row.instance_id, row]));
      if (ids.size !== instances.length) throw new Error(tr("零件实例编号重复"));
      for (const row of instances) {
        if (
          !vector(row.position_m) ||
          !vector(row.rotation_deg) ||
          ([2, 3, 4].includes(recipe.schema_version) && (!number(row.scale) || row.scale < 0.5 || row.scale > 2)) ||
          row.position_m.some((v) => Math.abs(v) > 5) ||
          (row.parent_instance_id !== null && !ids.has(row.parent_instance_id))
        ) {
          throw new Error(tr("零件安装位置无效"));
        }
        const seen = new Set([row.instance_id]);
        let accumulatedScale = [2, 3, 4].includes(recipe.schema_version) ? row.scale : 1;
        let ancestor = row.parent_instance_id;
        while (ancestor !== null) {
          if (seen.has(ancestor)) throw new Error(tr("零件安装关系存在循环"));
          seen.add(ancestor);
          const parent = instances.find((item) => item.instance_id === ancestor);
          accumulatedScale *= recipe.schema_version === 2 ? parent.scale : 1;
          ancestor = parent?.parent_instance_id ?? null;
        }
        if (accumulatedScale < 0.5 || accumulatedScale > 2)
          throw new Error(tr("父子零件叠加后的实际尺寸需在 50%–200% 内"));
        if (recipe.schema_version === 2 &&
          !["weapon", "accessory"].includes(catalogue.parts[row.part_id]?.kind) &&
          (row.scale !== 1 || accumulatedScale !== 1))
          throw new Error(tr("底盘、轮组和轮胎保持原尺寸"));
        if ([3, 4].includes(recipe.schema_version) && catalogue.parts[row.part_id]?.kind === "tire" &&
          row.scale !== rowsByID.get(row.parent_instance_id)?.scale)
          throw new Error(tr("轮胎与轮毂的实际尺寸必须一致"));
      }
      const outcomes = await Promise.allSettled(
        instances.map(async (row) => {
          const part = catalogue.parts[row.part_id];
          if (!part) throw new Error(tr("方案引用了已移除的零件"));
          const gltf = await loadAsset(part);
          const pivot = new THREE.Group();
          pivot.userData = {
            instance_id: row.instance_id,
            part_id: row.part_id,
          };
          pivot.name = row.instance_id;
          pivot.position.fromArray(row.position_m);
          pivot.rotation.set(...row.rotation_deg.map(degrees), "XYZ");
          pivot.scale.setScalar([3, 4].includes(recipe.schema_version)
            ? row.scale / (row.parent_instance_id === null ? 1 : rowsByID.get(row.parent_instance_id).scale)
            : recipe.schema_version === 2 ? row.scale : 1);
          pivot.add(copyFiltered(gltf, part));
          return { row, pivot };
        }),
      );
      built = outcomes
        .filter((row) => row.status === "fulfilled")
        .map((row) => row.value);
      const failed = outcomes.find((row) => row.status === "rejected");
      if (failed) throw failed.reason;
      if (disposed || version !== generation) {
        for (const { pivot } of built) releaseMaterials(pivot);
        return { state: "superseded" };
      }
      clearModel();
      currentInstances = new Map(
        built.map(({ row, pivot }) => [row.instance_id, pivot]),
      );
      if (layout === "parts") displayLooseParts(built);
      else
        for (const { row, pivot } of built) {
          const parent =
            row.parent_instance_id === null
              ? model
              : currentInstances.get(row.parent_instance_id);
          parent.add(pivot);
        }
      model.updateMatrixWorld(true);
      const box = new THREE.Box3().setFromObject(model);
      if (!box.isEmpty()) {
        floor.position.y = box.min.y - 0.006;
        shadowFloor.position.y = floor.position.y + 0.001;
        grid.position.y = floor.position.y + 0.002;
      }
      const geometrySignature =
        layout +
        ":" +
        instances
          .map((row) =>
            [
              row.part_id,
              row.parent_instance_id,
              row.position_m,
              row.rotation_deg,
              row.scale ?? 1,
            ].join(":"),
          )
          .join("|");
      if (geometrySignature !== framedGeometry) {
        framedGeometry = geometrySignature;
        frameModel();
      }
      const size = box.isEmpty()
        ? new THREE.Vector3()
        : box.getSize(new THREE.Vector3());
      const weighted = new THREE.Vector3();
      let totalMass = 0;
      const byID = new Map(instances.map((row) => [row.instance_id, row]));
      const scaleOf = (row) => {
        if ([3, 4].includes(recipe.schema_version)) return row.scale;
        let scale = 1;
        while (row) {
          scale *= recipe.schema_version === 2 ? row.scale : 1;
          row = row.parent_instance_id === null ? null : byID.get(row.parent_instance_id);
        }
        return scale;
      };
      for (const row of instances) {
        const mass = recipe.schema_version === 4
          ? window.DGAssembly?.partMass(recipe, row, catalogue)
          : catalogue.parts[row.part_id].mass_kg * scaleOf(row) ** 3;
        const geometry = currentInstances.get(row.instance_id).children[0];
        const ownBounds = new THREE.Box3().setFromObject(geometry, true);
        if (number(mass) && mass > 0 && !ownBounds.isEmpty()) {
          weighted.addScaledVector(
            ownBounds.getCenter(new THREE.Vector3()),
            mass,
          );
          totalMass += mass;
        }
      }
      const rootRow = instances.find((row) => row.parent_instance_id === null);
      const rootPart = rootRow && catalogue.parts[rootRow.part_id];
      const profile =
        rootPart &&
        catalogue.family_profiles?.[rootPart.family_id];
      const internal = profile?.other_unmodeled_internal_mass_kg ?? 0;
      const batteryMass = [2, 3, 4].includes(recipe.schema_version)
        ? (Number.isInteger(recipe.battery?.count) && recipe.battery.count >= 1 && recipe.battery.count <= 5 ? recipe.battery.count * 6 : null)
        : recipe.battery?.mass_kg;
      let estimatedCenter = null;
      if (
        layout === "assembled" &&
        rootRow &&
        number(batteryMass) &&
        batteryMass > 0 &&
        number(internal) &&
        internal >= 0
      ) {
        const chassisBounds = new THREE.Box3().setFromObject(
          currentInstances.get(rootRow.instance_id).children[0],
          true,
        );
        weighted.addScaledVector(
          chassisBounds.getCenter(new THREE.Vector3()),
          batteryMass + internal,
        );
        totalMass += batteryMass + internal;
        if (totalMass > 0) {
          estimatedCenter = weighted.divideScalar(totalMass).toArray();
          massMarker.position.fromArray(estimatedCenter);
          massMarker.visible = true;
        }
      }
      const result = {
        state: "ready",
        layout,
        instance_count: instances.length,
        estimated_center_of_mass_m: estimatedCenter,
        estimate_basis:
          "geometry_bounds_centers; battery+internal at chassis center",
        bounds_m:
          layout === "parts"
            ? null
            : {
                min: box.min.toArray(),
                max: box.max.toArray(),
                size: size.toArray(),
                length: size.x,
                height: size.y,
                width: size.z,
              },
      };
      focusPart(selectedInstance?.userData.instance_id);
      notify(
        "ready",
        layout === "parts"
          ? tr("已选零件散放预览 · 点击“确定拼装”后自动拼接")
          : tr("拼装完成 · 拖动旋转，滚轮缩放"),
        result,
      );
      dirty = true;
      return result;
    } catch (error) {
      for (const { pivot } of built) releaseMaterials(pivot);
      if (!disposed && version === generation) {
        clearModel();
        notify("error", error?.message || tr("三维预览暂时不可用"));
        dirty = true;
      }
      if (disposed || version !== generation) return { state: "superseded" };
      throw error;
    }
  }
  const resize = () => {
    const rect = container.getBoundingClientRect();
    if (rect.width < 1 || rect.height < 1) return;
    renderer.setSize(rect.width, rect.height, false);
    camera.aspect = rect.width / rect.height;
    camera.updateProjectionMatrix();
    if (model.children.length) frameModel();
    dirty = true;
  };
  const observer = new ResizeObserver(resize);
  observer.observe(container);
  controls.addEventListener("change", () => {
    dirty = true;
  });
  const pointerStart = { x: 0, y: 0 };
  const pointerDown = (event) => {
    pointerStart.x = event.clientX;
    pointerStart.y = event.clientY;
  };
  const pointerUp = (event) => {
    if (
      Math.hypot(
        event.clientX - pointerStart.x,
        event.clientY - pointerStart.y,
      ) > 5
    )
      return;
    const rect = canvas.getBoundingClientRect();
    const ray = new THREE.Raycaster();
    ray.setFromCamera(
      new THREE.Vector2(
        ((event.clientX - rect.left) / rect.width) * 2 - 1,
        1 - ((event.clientY - rect.top) / rect.height) * 2,
      ),
      camera,
    );
    const hit = ray.intersectObject(model, true)[0];
    let object = hit?.object;
    while (object && !object.userData.instance_id) object = object.parent;
    if (object) {
      focusPart(object.userData.instance_id);
      container.dispatchEvent(
        new CustomEvent("assembly-part-selected", { detail: object.userData }),
      );
    }
  };
  canvas.addEventListener("pointerdown", pointerDown);
  canvas.addEventListener("pointerup", pointerUp);
  resize();
  renderer.setAnimationLoop(() => {
    if (disposed || document.hidden || !canvas.getClientRects().length) return;
    const moving = controls.update();
    if (dirty || moving) {
      renderer.render(scene, camera);
      dirty = false;
    }
  });
  function capture({ width = 512, height = 384, fit = true } = {}) {
    if (
      disposed ||
      container.dataset.previewState !== "ready" ||
      container.dataset.layout !== "assembled" ||
      !currentInstances.size
    )
      throw new Error(tr("请等待已拼装模型载入后再生成缩略图"));
    if (
      !Number.isInteger(width) ||
      !Number.isInteger(height) ||
      width < 128 ||
      width > 1024 ||
      height < 128 ||
      height > 768
    )
      throw new Error(tr("缩略图尺寸无效"));
    const size = renderer.getSize(new THREE.Vector2());
    const ratio = renderer.getPixelRatio();
    const previous = {
      position: camera.position.clone(),
      rotation: camera.quaternion.clone(),
      target: controls.target.clone(),
      aspect: camera.aspect,
      near: camera.near,
      far: camera.far,
      maxDistance: controls.maxDistance,
      outlineVisible: outline.visible,
      massMarkerVisible: massMarker.visible,
    };
    try {
      renderer.setPixelRatio(1);
      renderer.setSize(width, height, false);
      camera.aspect = width / height;
      camera.updateProjectionMatrix();
      if (fit) frameModel();
      outline.visible = false;
      massMarker.visible = false;
      renderer.render(scene, camera);
      return {
        data_url: canvas.toDataURL("image/png"),
        width,
        height,
        instance_count: currentInstances.size,
      };
    } finally {
      renderer.setPixelRatio(ratio);
      renderer.setSize(size.x, size.y, false);
      camera.position.copy(previous.position);
      camera.quaternion.copy(previous.rotation);
      controls.target.copy(previous.target);
      camera.aspect = previous.aspect;
      camera.near = previous.near;
      camera.far = previous.far;
      controls.maxDistance = previous.maxDistance;
      outline.visible = previous.outlineVisible;
      massMarker.visible = previous.massMarkerVisible;
      camera.updateProjectionMatrix();
      renderer.render(scene, camera);
      dirty = true;
    }
  }
  return {
    setRecipe,
    focusPart,
    capture,
    resetView: frameModel,
    dispose() {
      if (disposed) return;
      disposed = true;
      generation++;
      for (const request of requests) request.abort();
      observer.disconnect();
      controls.dispose();
      renderer.setAnimationLoop(null);
      clearModel();
      for (const task of assets.values())
        task
          .then((gltf) =>
            gltf.scene.traverse((item) => {
              item.geometry?.dispose();
              if (item.material)
                for (const material of [].concat(item.material))
                  material.dispose();
            }),
          )
          .catch(() => {});
      for (const object of [floor, shadowFloor, grid, outline, massMarker]) {
        object.geometry.dispose();
        object.material.dispose();
      }
      renderer.dispose();
      environment.dispose();
      canvas.remove();
    },
  };
};

window.dispatchEvent(new Event("assembly-viewer-ready"));
