#!/usr/bin/env python3
"""Render a saved workshop revision using its verified Unity runtime geometry."""
import argparse
from array import array
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import tempfile
import zlib

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
IDENTITY = (1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0)


def vector_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def normalized(v):
    length = math.sqrt(dot(v, v))
    return tuple(x / length for x in v)


def compose(a, b):
    """Row-major 3x4 affine matrices acting on column vectors."""
    return tuple(
        a[r] * b[c] + a[r + 1] * b[c + 4] + a[r + 2] * b[c + 8] + (a[r + 3] if c == 3 else 0)
        for r in (0, 4, 8)
        for c in range(4)
    )


def transform(m, v):
    x, y, z = v
    return (
        m[0] * x + m[1] * y + m[2] * z + m[3],
        m[4] * x + m[5] * y + m[6] * z + m[7],
        m[8] * x + m[9] * y + m[10] * z + m[11],
    )


def with_scale_and_position(rotation, scale, position):
    return tuple(
        component
        for row in range(3)
        for component in (
            rotation[row * 3] * scale[0],
            rotation[row * 3 + 1] * scale[1],
            rotation[row * 3 + 2] * scale[2],
            position[row],
        )
    )


def recipe_transform(row, scale):
    x, y, z = map(math.radians, row["rotation_deg"])
    cx, cy, cz = math.cos(x), math.cos(y), math.cos(z)
    sx, sy, sz = math.sin(x), math.sin(y), math.sin(z)
    # The assembly viewer and Unity factory use Rx * Ry * Rz.
    rotation = (
        cy * cz, -cy * sz, sy,
        cx * sz + sx * sy * cz, cx * cz - sx * sy * sz, -sx * cy,
        sx * sz - cx * sy * cz, sx * cz + cx * sy * sz, cx * cy,
    )
    return with_scale_and_position(rotation, (scale,) * 3, row["position_m"])


def node_transform(node):
    x, y, z, w = node["rotation"]
    rotation = (
        1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w),
        2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w),
        2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y),
    )
    return with_scale_and_position(rotation, node["scale"], node["position"])


def assembly_transforms(rows, schema):
    by_id = {row["instance_id"]: row for row in rows}
    if len(by_id) != len(rows) or sum(not row["parent_instance_id"] for row in rows) != 1:
        raise ValueError("Invalid saved assembly hierarchy")
    resolved = {}
    active = set()

    def resolve(identity):
        if identity in resolved:
            return resolved[identity]
        if identity in active or identity not in by_id:
            raise ValueError("Invalid saved assembly parent chain")
        active.add(identity)
        row = by_id[identity]
        parent_id = row["parent_instance_id"]
        parent_matrix = resolve(parent_id) if parent_id else IDENTITY
        scale = row["scale"] if schema >= 2 else 1
        # Schema 3+ stores absolute scale. Unity divides by the immediate
        # parent's absolute scale to obtain the local Transform scale.
        if schema >= 3 and parent_id:
            scale /= by_id[parent_id]["scale"]
        resolved[identity] = compose(parent_matrix, recipe_transform(row, scale))
        active.remove(identity)
        return resolved[identity]

    for identity in by_id:
        resolve(identity)
    return resolved


def read_geometry(root, revision):
    display = Path(root) / "display"
    metadata = json.loads((display / "assembly_runtime_catalogue.json").read_bytes())
    if metadata["schema_version"] != 1 or metadata["geometry_file"] != "assembly_parts_runtime.json":
        raise ValueError("Unsupported Unity geometry catalogue")
    raw = (display / metadata["geometry_file"]).read_bytes()
    if hashlib.sha256(raw).hexdigest() != metadata["geometry_sha256"]:
        raise ValueError("Unity geometry catalogue checksum does not match")
    data = json.loads(raw)
    if (data["schema_version"] != 1 or data["catalogue_revision"] != revision
            or metadata["catalogue_revision"] != revision or data["parts_revision"] != metadata["parts_revision"]):
        raise ValueError("The saved design and Unity geometry catalogue have different revisions")
    return data


def scene_meshes(data, recipe):
    rows = recipe["instances"]
    if not 1 <= len(rows) <= 128 or recipe["schema_version"] not in (1, 2, 3, 4):
        raise ValueError("Unsupported saved assembly")
    matrices = assembly_transforms(rows, recipe["schema_version"])
    parts = {part["part_id"]: part["nodes"] for part in data["parts"]}
    source_meshes = {mesh["id"]: mesh for mesh in data["meshes"]}
    materials = {material["id"]: material for material in data["materials"]}
    scene = []
    for row in rows:
        nodes = parts.get(row["part_id"])
        if nodes is None:
            raise ValueError(f"Part has no Unity runtime geometry: {row['part_id']}")
        part_matrix = matrices[row["instance_id"]]
        node_matrices = []
        for node in nodes:
            index = node["parent_index"]
            parent_matrix = part_matrix if index == -1 else node_matrices[index]
            world = compose(parent_matrix, node_transform(node))
            node_matrices.append(world)
            for primitive in node["primitives"]:
                source = source_meshes[primitive["mesh_id"]]
                vertices = source["vertices"]
                world_vertices = [transform(world, v) for v in zip(vertices[::3], vertices[1::3], vertices[2::3])]
                scene.append((world_vertices, source["triangles"], materials[primitive["material_id"]]))
    if not scene:
        raise ValueError("Saved assembly has no visible mesh primitives")
    return scene


def make_camera(scene, width, height):
    bounds = [[math.inf] * 3, [-math.inf] * 3]
    for vertices, _, _ in scene:
        for point in vertices:
            for i, value in enumerate(point):
                bounds[0][i] = min(bounds[0][i], value)
                bounds[1][i] = max(bounds[1][i], value)
    center = tuple((low + high) / 2 for low, high in zip(*bounds))
    look = normalized((2.7, 2.1, 3.0))
    right = normalized(cross((0, 1, 0), look))
    up = cross(look, right)
    points = [
        (dot(v, right), dot(v, up), dot(v, look))
        for vertices, _, _ in scene
        for vertex in vertices
        for v in (vector_sub(vertex, center),)
    ]
    xmin, xmax = min(p[0] for p in points), max(p[0] for p in points)
    ymin, ymax = min(p[1] for p in points), max(p[1] for p in points)
    scale = min(width * 0.83 / max(xmax - xmin, 1e-6), height * 0.76 / max(ymax - ymin, 1e-6))
    u0, v0 = (xmin + xmax) / 2, (ymin + ymax) / 2

    def project(point):
        point = vector_sub(point, center)
        return (
            width / 2 + (dot(point, right) - u0) * scale,
            height / 2 - (dot(point, up) - v0) * scale,
            dot(point, look),
        )

    foot = project((center[0], bounds[0][1], center[2]))
    return project, look, foot, ((xmax - xmin) * scale, (ymax - ymin) * scale)


KEY = normalized((1.5, 3.0, 2.8))
FILL = normalized((-3.0, 1.6, -0.7))


def linear_to_display(value):
    value = max(0, min(1, value))
    return round(255 * (12.92 * value if value <= 0.0031308 else 1.055 * value ** (1 / 2.4) - 0.055))


def shade(normal, material, look):
    light = 0.27 + max(0, dot(normal, KEY)) * 0.65 + max(0, dot(normal, FILL)) * 0.22
    metallic = material["metallic"]
    gloss = 1 - material["roughness"]
    reflected_key = normalized(tuple(a + b for a, b in zip(KEY, look)))
    specular = max(0, dot(normal, reflected_key)) ** (6 + 32 * gloss) * (0.025 + metallic * 0.15)
    return bytes(linear_to_display(channel * light + specular) for channel in material["color"][:3])


def studio_background(width, height, foot, view_span):
    pixels = bytearray(width * height * 3)
    x0, y0, _ = foot
    shadow_x = max(12, view_span[0] * 0.49)
    shadow_y = max(7, view_span[1] * 0.16)
    for y in range(height):
        spotlight_y = ((y - height * 0.46) / height) ** 2
        shadow_v = ((y - y0) / shadow_y) ** 2
        for x in range(width):
            spotlight = math.exp(-4.8 * (((x - width * 0.48) / width) ** 2 + spotlight_y))
            shadow = math.exp(-2.7 * (((x - x0) / shadow_x) ** 2 + shadow_v))
            i = 3 * (y * width + x)
            pixels[i] = max(0, round(11 + 18 * spotlight - 12 * shadow))
            pixels[i + 1] = max(0, round(18 + 23 * spotlight - 17 * shadow))
            pixels[i + 2] = max(0, round(24 + 27 * spotlight - 20 * shadow))
    return pixels


def fill_triangle(pixels, depth, width, height, a, b, c, color):
    ax, ay, az = a
    bx, by, bz = b
    cx, cy, cz = c
    area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
    if abs(area) < 1e-8:
        return
    if area < 0:
        bx, by, bz, cx, cy, cz = cx, cy, cz, bx, by, bz
        area = -area
    x0 = max(0, math.ceil(min(ax, bx, cx) - 0.5))
    x1 = min(width - 1, math.floor(max(ax, bx, cx) - 0.5))
    y0 = max(0, math.ceil(min(ay, by, cy) - 0.5))
    y1 = min(height - 1, math.floor(max(ay, by, cy) - 0.5))
    if x0 > x1 or y0 > y1:
        return
    x_step = (by - cy, cy - ay, ay - by)
    inv_area = 1 / area
    for y in range(y0, y1 + 1):
        px, py = x0 + 0.5, y + 0.5
        e0 = (cx - bx) * (py - by) + x_step[0] * (px - bx)
        e1 = (ax - cx) * (py - cy) + x_step[1] * (px - cx)
        e2 = (bx - ax) * (py - ay) + x_step[2] * (px - ax)
        off = y * width + x0
        for _ in range(x0, x1 + 1):
            if e0 >= -1e-8 and e1 >= -1e-8 and e2 >= -1e-8:
                z = (e0 * az + e1 * bz + e2 * cz) * inv_area
                if z > depth[off]:
                    depth[off] = z
                    pixel = off * 3
                    pixels[pixel:pixel + 3] = color
            e0 += x_step[0]
            e1 += x_step[1]
            e2 += x_step[2]
            off += 1


def draw_scene(scene, width, height):
    project, look, foot, span = make_camera(scene, width, height)
    pixels = studio_background(width, height, foot, span)
    depth = array("f", [-math.inf]) * (width * height)
    triangle_count = 0
    for vertices, indices, material in scene:
        screen = [project(v) for v in vertices]
        for ai, bi, ci in zip(indices[::3], indices[1::3], indices[2::3]):
            triangle_count += 1
            a, b, c = vertices[ai], vertices[bi], vertices[ci]
            normal = cross(vector_sub(b, a), vector_sub(c, a))
            facing = dot(normal, look)
            if abs(facing) < 1e-12:
                continue
            if facing < 0:
                if not material["double_sided"]:
                    continue
                normal = tuple(-v for v in normal)
            color = shade(normalized(normal), material, look)
            fill_triangle(pixels, depth, width, height, screen[ai], screen[bi], screen[ci], color)
    if not any(math.isfinite(value) for value in depth):
        raise ValueError("No visible triangles from the assembly camera")
    return pixels, triangle_count


def chunk(kind, payload):
    return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))


def png_bytes(pixels, width, height):
    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    row_bytes = 3 * width
    scanlines = b"".join(b"\0" + pixels[offset:offset + row_bytes] for offset in range(0, len(pixels), row_bytes))
    return PNG_SIGNATURE + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(scanlines, 9)) + chunk(b"IEND", b"")


def render_preview(envelope, project_root, output_path, *, width=640, height=400):
    """Render the immutable saved recipe and atomically write the requested PNG."""
    if type(width) is not int or type(height) is not int or not 128 <= width <= 1024 or not 128 <= height <= 768:
        raise ValueError("PNG dimensions must be 128–1024 by 128–768")
    if envelope.get("validation", {}).get("valid") is not True or type(envelope.get("revision")) is not int:
        raise ValueError("A successfully validated, saved design revision is required")
    recipe = envelope["design"]
    data = read_geometry(project_root, recipe["catalogue_revision"])
    scene = scene_meshes(data, recipe)
    pixels, triangle_count = draw_scene(scene, width, height)
    image = png_bytes(pixels, width, height)
    if len(image) > 512 * 1024:
        raise ValueError("Thumbnail exceeds the workshop PNG size limit; use smaller dimensions")
    target = Path(output_path)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".preview-", delete=False) as handle:
            temporary = Path(handle.name)
            handle.write(image)
        os.replace(temporary, target)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)
    return {
        "design_id": envelope["design_id"],
        "revision": envelope["revision"],
        "width": width,
        "height": height,
        "instance_count": len(recipe["instances"]),
        "triangle_count": triangle_count,
        "sha256": hashlib.sha256(image).hexdigest(),
        "output": str(target),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--design", type=Path, required=True, help="Exact saved design envelope JSON")
    parser.add_argument("--project-root", type=Path, required=True, help="dg_robot_war project directory")
    parser.add_argument("--output", type=Path, required=True, help="PNG path in the isolated run directory")
    parser.add_argument("--width", type=int, default=640)
    parser.add_argument("--height", type=int, default=400)
    args = parser.parse_args()
    try:
        result = render_preview(json.loads(args.design.read_bytes()), args.project_root, args.output,
                                width=args.width, height=args.height)
    except (OSError, ValueError, KeyError, TypeError) as error:
        parser.exit(1, f"Render failed: {error}\n")
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
