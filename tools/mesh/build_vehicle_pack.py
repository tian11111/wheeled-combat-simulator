#!/usr/bin/env python3
"""离线构建 vehicle-pack-v1 车型 3D 碰撞资产包 (运行时零计算, 见 tools/mesh/README.md)。

输出目录 vehicles/<pack-id>/:
  vehicle-pack.json        schema "vehicle-pack-v1" (hulls/wheels/ballast/footprint2d/...)
  hull_*.stl               二进制 STL 凸块 (车体局部系: +X 前 +Y 左 +Z 上, 原点 = 轮轴面)

输入模式 (四选一)
-----------------
  --glb <file>               整车装配 .glb/.gltf (节点世界矩阵 + 网格)
  --obj <file>               Wavefront OBJ (按 o/g 分组为零件)
  --stl <file|dir ...>       单个/多个 .stl 文件或目录 (二进制/ASCII STL; 单件通常需配合 --config 指定四轮)
  --assembly-manifest <json> export_sldasm_assembly.py 产出的分件 STL + 世界矩阵清单
  --preset-generate          生成(或 --check 校验)仓库内置 3 套对照车 v2-real / wedge-low / scoop-wide

流水线: 坐标/单位映射 → 剔除内部电子件 → 分离四轮(解析圆柱, 永不做凸分解)
        → 可选 CoACD 凸分解(pip install coacd; 缺失时按零件单凸包回退并告警)
        → 健康体检(块数<=16 / STL 合法 / 离地间隙 / 三角面上限) → footprint2d 投影 → 落盘。

依赖: numpy; 可选 scipy(通用单凸包)、coacd(凹件自动拆解)。预设生成不依赖 scipy。
"""
from __future__ import annotations

import argparse
import base64
import itertools
import json
import math
import re
import struct
import sys
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
SCHEMA = "vehicle-pack-v1"
MAX_HULLS = 16
MAX_STL_BYTES = 4 * 1024 * 1024
MAX_TOTAL_TRIANGLES = 80_000
MIN_ALLOWED_CLEARANCE = -0.005
RECOMMENDED_CLEARANCE = 0.001
WHEEL_NAMES = ("front_left", "front_right", "rear_left", "rear_right")

WHEEL_PATTERN = re.compile(r"wheel|tire|tyre|胎|轮", re.I)
SHOVEL_PATTERN = re.compile(r"shovel|scoop|blade|铲|arm", re.I)
IGNORE_PATTERN = re.compile(
    r"sensor|传感器|motor|电机|board|驱动|中控|platform|平台|screw|螺|battery|电池|wire|线", re.I)


# ----------------------------------------------------------------------------
# STL helpers
# ----------------------------------------------------------------------------

def stl_bytes(tris: np.ndarray, header: bytes = b"vehicle-pack-v1 hull") -> bytes:
    tris = np.asarray(tris, dtype=np.float64).reshape(-1, 3, 3)
    out = bytearray(header.ljust(80, b" ")[:80])
    out += struct.pack("<I", len(tris))
    for t in tris:
        n = np.cross(t[1] - t[0], t[2] - t[0])
        ln = float(np.linalg.norm(n))
        n = n / ln if ln > 1e-18 else np.array([0.0, 0.0, 1.0])
        out += struct.pack("<3f", *n.astype(np.float32))
        for v in t:
            out += struct.pack("<3f", *v.astype(np.float32))
        out += struct.pack("<H", 0)
    return bytes(out)


def read_stl(data: bytes) -> np.ndarray:
    if len(data) >= 84:
        (count,) = struct.unpack_from("<I", data, 80)
        if 84 + 50 * count == len(data):
            arr = np.frombuffer(
                data, dtype=np.dtype([("n", "<3f4"), ("v", "<9f4"), ("a", "<u2")]),
                count=count, offset=84,
            )
            return arr["v"].astype(np.float64).reshape(-1, 3, 3)
    if data.lstrip().startswith(b"solid"):
        text = data.decode("utf-8", errors="replace")
        matches = re.findall(
            r"vertex\s+([-+0-9.eE]+)\s+([-+0-9.eE]+)\s+([-+0-9.eE]+)", text, flags=re.I)
        if not matches or len(matches) % 3 != 0:
            raise ValueError(f"invalid ASCII STL (vertex count={len(matches)})")
        return np.asarray(matches, dtype=np.float64).reshape(-1, 3, 3)
    raise ValueError("not a valid binary or ASCII STL")


def tri_volume(tris: np.ndarray) -> float:
    t = np.asarray(tris, dtype=np.float64).reshape(-1, 3, 3)
    return abs(float(np.einsum("ij,ij->i", t[:, 0], np.cross(t[:, 1], t[:, 2])).sum()) / 6.0)


# ----------------------------------------------------------------------------
# Convex hull (brute force for tiny preset point sets / scipy for general meshes)
# ----------------------------------------------------------------------------

def hull_triangles_bruteforce(points, eps: float = 1e-9) -> np.ndarray:
    """小点集(<=64)凸包: 枚举支撑平面, 共面点按角度排序后扇形三角化, 输出外法向 CCW 三角面(确定性)。"""
    pts = np.asarray(points, dtype=np.float64)
    planes: dict[tuple, tuple[np.ndarray, float]] = {}
    for i, j, k in itertools.combinations(range(len(pts)), 3):
        n = np.cross(pts[j] - pts[i], pts[k] - pts[i])
        ln = float(np.linalg.norm(n))
        if ln < 1e-12:
            continue
        n = n / ln
        d = float(n @ pts[i])
        side = pts @ n - d
        if np.all(side <= eps):
            outward = n
        elif np.all(side >= -eps):
            outward, d = -n, -d
        else:
            continue
        if np.all(np.abs(side) <= eps):
            continue
        key = (tuple(float(x) + 0.0 for x in np.round(outward, 6)), round(d, 6) + 0.0)
        planes.setdefault(key, (outward, d))
    tris = []
    for outward, d in planes.values():
        on = pts[np.abs(pts @ outward - d) <= eps * 10]
        c = on.mean(axis=0)
        ref = np.array([1.0, 0.0, 0.0]) if abs(outward[0]) < 0.9 else np.array([0.0, 1.0, 0.0])
        u = np.cross(outward, ref)
        u /= np.linalg.norm(u)
        v = np.cross(outward, u)
        order = np.argsort([math.atan2(float((p - c) @ v), float((p - c) @ u)) for p in on], kind="stable")
        ring = on[order]
        for idx in range(1, len(ring) - 1):
            tris.append([ring[0], ring[idx], ring[idx + 1]])
    return np.array(tris, dtype=np.float64).reshape(-1, 3, 3)


def hull_triangles(points) -> np.ndarray:
    pts = np.unique(np.round(np.asarray(points, dtype=np.float64), 7), axis=0)
    if len(pts) <= 24:
        return hull_triangles_bruteforce(pts)
    try:
        from scipy.spatial import ConvexHull  # type: ignore
    except ImportError as exc:  # pragma: no cover - environment dependent
        raise SystemExit("通用单凸包需要 scipy (pip install scipy), 或安装 coacd") from exc
    hull = ConvexHull(pts)
    tris = []
    centroid = pts[hull.vertices].mean(axis=0)
    for simplex in hull.simplices:
        a, b, c = pts[simplex]
        n = np.cross(b - a, c - a)
        if float(n @ (a - centroid)) < 0:
            b, c = c, b
        tris.append([a, b, c])
    return np.array(tris, dtype=np.float64).reshape(-1, 3, 3)


# ----------------------------------------------------------------------------
# Part loading
# ----------------------------------------------------------------------------

class Part:
    def __init__(self, name: str, tris: np.ndarray, role: str | None = None, decompose: bool = False,
                 slices: int = 0, slice_z: list[float] | None = None,
                 friction: list[float] | None = None, mass_fraction: float | None = None):
        self.name = name
        self.tris = np.asarray(tris, dtype=np.float64).reshape(-1, 3, 3)
        self.role = role
        self.decompose = decompose
        self.slices = slices
        self.slice_z = slice_z
        self.friction = friction
        self.mass_fraction = mass_fraction


GLB_DT = {5126: "<f4", 5125: "<u4", 5123: "<u2", 5121: "<u1"}
GLB_NC = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}


def _trs(node) -> np.ndarray:
    if "matrix" in node:
        return np.array(node["matrix"], dtype=float).reshape(4, 4).T
    m = np.eye(4)
    if "rotation" in node:
        x, y, z, w = node["rotation"]
        m[:3, :3] = np.array([
            [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
            [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
            [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])
    if "scale" in node:
        for i in range(3):
            m[:3, i] *= node["scale"][i]
    if "translation" in node:
        m[:3, 3] = node["translation"]
    return m


def _accessor(gltf, bins, idx) -> np.ndarray:
    acc = gltf["accessors"][idx]
    bv = gltf["bufferViews"][acc["bufferView"]]
    dtype, ncomp = GLB_DT[acc["componentType"]], GLB_NC[acc["type"]]
    start = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
    itemsize = np.dtype(dtype).itemsize * ncomp
    stride = bv.get("byteStride") or itemsize
    buf = bins[bv["buffer"]]
    if stride == itemsize:
        return np.frombuffer(buf, dtype=dtype, count=acc["count"] * ncomp, offset=start).reshape(-1, ncomp)
    out = np.empty((acc["count"], ncomp), dtype=dtype)
    for i in range(acc["count"]):
        out[i] = np.frombuffer(buf, dtype=dtype, count=ncomp, offset=start + i * stride)
    return out


def load_gltf_parts(path: Path) -> list[Part]:
    raw = path.read_bytes()
    bins: list[bytes] = []
    if raw[:4] == b"glTF":
        _, _, total = struct.unpack_from("<4sII", raw, 0)
        off, chunks = 12, []
        while off < total:
            clen, ctype = struct.unpack_from("<II", raw, off)
            off += 8
            chunks.append((ctype, raw[off:off + clen]))
            off += clen
        gltf = json.loads(chunks[0][1].decode("utf-8").rstrip("\x00"))
        bins = [c[1] for c in chunks[1:]]
    else:
        gltf = json.loads(raw.decode("utf-8"))
        for buf in gltf.get("buffers", []):
            uri = buf.get("uri", "")
            if uri.startswith("data:"):
                bins.append(base64.b64decode(uri.split(",", 1)[1]))
            else:
                bins.append((path.parent / uri).read_bytes())
    nodes, meshes = gltf.get("nodes", []), gltf.get("meshes", [])
    parts: dict[str, list[np.ndarray]] = {}

    def visit(idx, parent):
        node = nodes[idx]
        world = parent @ _trs(node)
        if "mesh" in node:
            name = node.get("name") or meshes[node["mesh"]].get("name") or f"node{idx}"
            tris = []
            for prim in meshes[node["mesh"]].get("primitives", []):
                pos = _accessor(gltf, bins, prim["attributes"]["POSITION"]).astype(np.float64)
                world_pos = (world @ np.hstack([pos, np.ones((len(pos), 1))]).T).T[:, :3]
                order = (_accessor(gltf, bins, prim["indices"]).astype(np.int64).ravel()
                         if "indices" in prim else np.arange(len(pos)))
                tris.append(world_pos[order].reshape(-1, 3, 3))
            if tris:
                parts.setdefault(name, []).append(np.vstack(tris))
        for child in node.get("children", []):
            visit(child, world)

    scenes = gltf.get("scenes") or [{"nodes": list(range(len(nodes)))}]
    for root in scenes[gltf.get("scene", 0)]["nodes"]:
        visit(root, np.eye(4))
    result = []
    for name, lists in parts.items():
        for i, tris in enumerate(lists):
            result.append(Part(name if i == 0 else f"{name}#{i}", tris))
    return result


def load_obj_parts(path: Path) -> list[Part]:
    verts: list[list[float]] = []
    groups: dict[str, list[list[int]]] = {}
    current = "part0"
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        tok = line.strip().split()
        if not tok:
            continue
        if tok[0] == "v":
            verts.append([float(tok[1]), float(tok[2]), float(tok[3])])
        elif tok[0] in ("o", "g") and len(tok) > 1:
            current = " ".join(tok[1:])
        elif tok[0] == "f":
            idx = [int(t.split("/")[0]) for t in tok[1:]]
            idx = [i - 1 if i > 0 else len(verts) + i for i in idx]
            groups.setdefault(current, []).extend([idx[0], idx[k], idx[k + 1]] for k in range(1, len(idx) - 1))
    v = np.array(verts, dtype=np.float64)
    return [Part(name, v[np.array(faces)]) for name, faces in groups.items() if faces]


def load_stl_parts(raw_paths: list[str]) -> list[Part]:
    files: list[Path] = []
    for raw in raw_paths:
        p = Path(raw)
        if not p.exists():
            raise SystemExit(f"找不到 STL 路径: {p}")
        if p.is_dir():
            for child in sorted(p.iterdir(), key=lambda item: item.name.lower()):
                if child.is_file() and child.suffix.lower() == ".stl" and child.stem:
                    files.append(child)
        elif p.is_file():
            files.append(p)
        else:
            raise SystemExit(f"无效 STL 路径: {p}")
    if not files:
        raise SystemExit("未找到可用的 .stl 文件")
    parts: list[Part] = []
    for f in files:
        tris = read_stl(f.read_bytes())
        parts.append(Part(f.stem or "part", tris))
    return parts


def load_assembly_manifest(path: Path) -> tuple[list[Part], str, str]:
    data = json.loads(path.read_text(encoding="utf-8"))
    parts = []
    for p in data["parts"]:
        tris = read_stl((path.parent / p["stl"]).read_bytes())
        m = np.array(p.get("matrix4x4") or np.eye(4).ravel(), dtype=np.float64).reshape(4, 4)
        flat = tris.reshape(-1, 3)
        moved = (m @ np.hstack([flat, np.ones((len(flat), 1))]).T).T[:, :3]
        parts.append(Part(
            p["name"], moved.reshape(-1, 3, 3), p.get("role"), bool(p.get("decompose", False)),
            slices=int(p.get("slices", 0) or 0),
            slice_z=p.get("sliceZ"),
            friction=p.get("friction"),
            mass_fraction=p.get("massFraction"),
        ))
    return parts, data.get("unit", "m"), data.get("axisMap", "identity")


def to_body(tris: np.ndarray, axis_map: str) -> np.ndarray:
    if axis_map == "identity":
        return tris
    if axis_map == "sw":  # model Y-up, nose -Z -> body Z-up, nose +X
        x, y, z = tris[..., 0], tris[..., 1], tris[..., 2]
        return np.stack([-z, -x, y], axis=-1)
    raise SystemExit(f"unknown axis map '{axis_map}' (identity|sw)")


# ----------------------------------------------------------------------------
# Pack assembly
# ----------------------------------------------------------------------------

def bbox(tris: np.ndarray):
    pts = tris.reshape(-1, 3)
    return pts.min(axis=0), pts.max(axis=0)


def r6(x: float) -> float:
    return round(float(x), 6) + 0.0


def measure_wheel(part: Part) -> dict:
    lo, hi = bbox(part.tris)
    size = hi - lo
    centre = (lo + hi) / 2
    return {"x": centre[0], "y": centre[1], "z": centre[2],
            "radius": max(size[0], size[2]) / 2, "halfWidth": size[1] / 2}


def assign_wheel_slots(wheels: list[dict]) -> dict[str, dict]:
    if len(wheels) != 4:
        raise SystemExit(f"需要恰好 4 个轮子部件, 实际识别到 {len(wheels)} 个(用 --config 显式指定 wheels/部件 role)")
    by_x = sorted(wheels, key=lambda w: w["x"], reverse=True)
    slots = {}
    for names, pair in (("front", by_x[:2]), ("rear", by_x[2:])):
        left, right = sorted(pair, key=lambda w: w["y"], reverse=True)
        slots[f"{names}_left"], slots[f"{names}_right"] = left, right
    return slots


def _clip_poly_z(poly: list[np.ndarray], z_val: float, keep_ge: bool) -> list[np.ndarray]:
    if not poly:
        return []
    out: list[np.ndarray] = []
    count = len(poly)
    for i in range(count):
        a, b = poly[i], poly[(i + 1) % count]
        da = (float(a[2]) - z_val) if keep_ge else (z_val - float(a[2]))
        db = (float(b[2]) - z_val) if keep_ge else (z_val - float(b[2]))
        in_a = da >= -1e-12
        in_b = db >= -1e-12
        if in_a:
            out.append(a)
        if in_a != in_b:
            denom = float(b[2] - a[2])
            if abs(denom) > 1e-18:
                t = (z_val - float(a[2])) / denom
                out.append(a + t * (b - a))
    return out


def decompose_z_slabs(tris: np.ndarray, z_cuts: list[float]) -> list[np.ndarray]:
    """按给定 Z 平面序列做 Sutherland-Hodgman 分层裁切，每层独立求凸包以保留凹腔轮廓。"""
    cuts = sorted(float(z) for z in z_cuts)
    slabs: list[np.ndarray] = []
    for z0, z1 in zip(cuts[:-1], cuts[1:]):
        if z1 - z0 <= 1e-7:
            continue
        pts: list[np.ndarray] = []
        for tri in tris:
            zmin = float(tri[:, 2].min())
            zmax = float(tri[:, 2].max())
            if zmax < z0 - 1e-9 or zmin > z1 + 1e-9:
                continue
            poly = _clip_poly_z(_clip_poly_z([tri[0], tri[1], tri[2]], z0, True), z1, False)
            if len(poly) >= 3:
                pts.extend(poly)
        if len(pts) < 4:
            continue
        arr = np.unique(np.round(np.asarray(pts, dtype=np.float64), 7), axis=0)
        if len(arr) < 4 or float(np.ptp(arr, axis=0).min()) < 1e-7:
            continue
        hull = hull_triangles(arr)
        if len(hull) > 0 and tri_volume(hull) > 1e-12:
            slabs.append(hull)
    return slabs


def decompose_part(part: Part, args) -> list[np.ndarray]:
    """返回该零件的凸块三角面列表。"""
    if part.decompose and not args.no_coacd:
        try:
            import coacd  # type: ignore
        except ImportError:
            coacd = None
        if coacd is not None:
            verts = part.tris.reshape(-1, 3)
            faces = np.arange(len(verts)).reshape(-1, 3)
            budget = max(1, min(args.max_hulls, MAX_HULLS))
            result = coacd.run_coacd(coacd.Mesh(verts, faces), threshold=args.coacd_threshold,
                                     max_convex_hull=budget)
            return [np.asarray(v)[np.asarray(f)] for v, f in result]

    explicit_slices = bool(part.slice_z and len(part.slice_z) >= 2) or part.slices > 1
    if explicit_slices or (part.decompose and args.concave_slices > 1):
        if part.slice_z and len(part.slice_z) >= 2:
            cuts = part.slice_z
        else:
            count = part.slices if part.slices > 1 else args.concave_slices
            lo, hi = bbox(part.tris)
            cuts = np.linspace(float(lo[2]) - 1e-4, float(hi[2]) + 1e-4, count + 1).tolist()
        slabs = decompose_z_slabs(part.tris, cuts)
        if slabs:
            print(f"[INFO] 零件 '{part.name}' 使用 Z 轴分层凸切 ({len(slabs)} 块)。", file=sys.stderr)
            return slabs

    if part.decompose and not args.no_coacd:
        print(f"[WARN] 零件 '{part.name}' 标记为凹件, 但未安装 coacd: 回退为单凸包(会把凹腔填平)。"
              " 建议 pip install coacd 或使用 --concave-slices。", file=sys.stderr)
    elif part.decompose and args.no_coacd:
        print(f"[WARN] --no-coacd: 凹件 '{part.name}' 使用单凸包。", file=sys.stderr)
    return [hull_triangles(part.tris.reshape(-1, 3))]


def footprint_from(hulls: list[dict], wheels: dict[str, dict], override: dict | None = None) -> dict:
    chassis = [h["tris"] for h in hulls if h["role"] != "shovel"] or [h["tris"] for h in hulls]
    c_lo, c_hi = bbox(np.vstack(chassis))
    a_lo, a_hi = bbox(np.vstack([h["tris"] for h in hulls]))
    wheel_y = max(abs(w["y"]) + w["halfWidth"] for w in wheels.values())
    front = max(a_hi[0], max(w["x"] + w["radius"] for w in wheels.values()))
    rear = max(-a_lo[0], max(-(w["x"] - w["radius"]) for w in wheels.values()))
    side = max(a_hi[1], -a_lo[1], wheel_y)
    length = float(c_hi[0] - c_lo[0])
    width = float(c_hi[1] - c_lo[1])
    shovels = [h["tris"] for h in hulls if h["role"] == "shovel"]
    wheel_bottom = min(w["z"] - w["radius"] for w in wheels.values())
    if shovels:
        s_lo, s_hi = bbox(np.vstack(shovels))
        shovel_width = float(s_hi[1] - s_lo[1])
        shovel_height = max(0.0, float(s_lo[2] - wheel_bottom))
    else:
        shovel_width, shovel_height = width, 0.0
    shovel_length = max(0.0, float(front) - length / 2)
    fx = [w["x"] for w in wheels.values()]
    fy = [w["y"] for w in wheels.values()]
    fp = {
        "length": length, "width": width, "height": float(c_hi[2] - c_lo[2]),
        "frontExtent": float(front), "rearExtent": float(rear), "sideExtent": float(side),
        "collisionRadius": 0.8 * math.hypot(max(front, rear), side),
        "shovelLength": shovel_length, "shovelWidth": shovel_width, "shovelHeight": shovel_height,
        "wheelBase": float(max(fx) - min(fx)), "trackWidth": float(max(fy) - min(fy)),
    }
    if override:
        fp.update(override)
    return {k: r6(v) for k, v in fp.items()}


def build_pack(pack_id: str, name: str, description: str, source: str, hull_specs: list[dict],
               wheels: dict[str, dict], ballast: dict, default_mass: float,
               footprint_override: dict | None = None, motor: dict | None = None,
               allow_negative_clearance: bool = False,
               visual_glb: str | None = None,
               sensor_mounts_hint: list[dict] | None = None) -> tuple[dict, dict[str, bytes]]:
    """hull_specs: [{name, file, role, tris, friction?, massFraction?}] -> (manifest dict, {file: bytes})."""
    if not re.fullmatch(r"[A-Za-z0-9._-]{1,64}", pack_id) or pack_id in (".", ".."):
        raise SystemExit(f"pack-id '{pack_id}' 非法（仅允许字母/数字/._-，且不能为 . 或 ..）")
    if not 1 <= len(hull_specs) <= MAX_HULLS:
        raise SystemExit(f"凸块数 {len(hull_specs)} 超出 1..{MAX_HULLS}")
    files: dict[str, bytes] = {}
    total_tris = 0
    volumes = [max(tri_volume(h["tris"]), 1e-12) for h in hull_specs]
    vol_sum = sum(volumes)
    hulls_json = []
    for h, vol in zip(hull_specs, volumes):
        data = h.get("bytes") or stl_bytes(h["tris"])
        if len(data) > MAX_STL_BYTES:
            raise SystemExit(f"{h['file']} 超过 {MAX_STL_BYTES} 字节")
        total_tris += (len(data) - 84) // 50
        files[h["file"]] = data
        entry = {"name": h["name"], "file": h["file"],
                 "massFraction": r6(h["massFraction"] if "massFraction" in h else vol / vol_sum),
                 "role": h["role"]}
        if h.get("friction"):
            entry["friction"] = [r6(x) for x in h["friction"]]
        hulls_json.append(entry)
    if total_tris > MAX_TOTAL_TRIANGLES:
        raise SystemExit(f"总三角面 {total_tris} 超过上限 {MAX_TOTAL_TRIANGLES}")

    hull_min_z = min(float(bbox(h["tris"])[0][2]) for h in hull_specs)
    wheel_bottom = min(w["z"] - w["radius"] for w in wheels.values())
    clearance = hull_min_z - wheel_bottom
    if clearance < MIN_ALLOWED_CLEARANCE and not allow_negative_clearance:
        raise SystemExit(f"[FAIL] 车体最低点比轮底低 {-clearance * 1000:.1f} mm (>5 mm 穿入轮底平面), "
                         "车会生成即卡进地面; 修正模型或加 --allow-negative-clearance。")
    if clearance < RECOMMENDED_CLEARANCE:
        print(f"[WARN] 离地间隙仅 {clearance * 1000:.2f} mm (< 1 mm): 存在托底风险。", file=sys.stderr)

    manifest = {
        "schema": SCHEMA, "id": pack_id, "name": name, "description": description, "source": source,
        "hulls": hulls_json,
        "wheels": [{"name": n, "x": r6(wheels[n]["x"]), "y": r6(wheels[n]["y"]), "z": r6(wheels[n]["z"]),
                    "radius": r6(wheels[n]["radius"]), "halfWidth": r6(wheels[n]["halfWidth"]),
                    "mass": r6(wheels[n].get("mass", 0.03))} for n in WHEEL_NAMES],
        "ballast": {"x": r6(ballast["x"]), "y": r6(ballast["y"]), "z": r6(ballast["z"]),
                    "halfSize": [r6(v) for v in ballast["halfSize"]], "mass": r6(ballast["mass"])},
        "footprint2d": footprint_from(hull_specs, wheels, footprint_override),
        "defaultMass": r6(default_mass),
    }
    if motor:
        manifest["motor"] = {"stallTorque": r6(motor["stallTorque"]), "noLoadSpeed": r6(motor["noLoadSpeed"])}
    if visual_glb:
        manifest["visualGlb"] = visual_glb
    if sensor_mounts_hint:
        manifest["sensorMountsHint"] = sensor_mounts_hint
    print(f"[pack] {pack_id}: {len(hull_specs)} hulls, {total_tris} triangles, clearance {clearance * 1000:.2f} mm")
    return manifest, files


def write_pack(out_dir: Path, manifest: dict, files: dict[str, bytes]) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    keep = set(files) | {"vehicle-pack.json"}
    for stale in out_dir.glob("hull_*.stl"):
        if stale.name not in keep:
            stale.unlink()
    for fname, data in files.items():
        (out_dir / fname).write_bytes(data)
    (out_dir / "vehicle-pack.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


# ----------------------------------------------------------------------------
# Built-in presets
# ----------------------------------------------------------------------------

def box_points(x0, x1, y0, y1, z0, z1):
    return [(x, y, z) for x in (x0, x1) for y in (y0, y1) for z in (z0, z1)]


def prism_xz(profile, y0, y1):
    """XZ 轮廓沿 Y 拉伸 [y0,y1] 的凸棱柱点集。"""
    return [(x, y, z) for (x, z) in profile for y in (y0, y1)]


def preset_v2_real() -> tuple[dict, dict[str, bytes]]:
    chassis = (REPO / "src" / "Sim.Mujoco" / "assets" / "robot_chassis.stl").read_bytes()
    shovel = (REPO / "src" / "Sim.Mujoco" / "assets" / "robot_rear_shovel.stl").read_bytes()
    hulls = [
        {"name": "chassis", "file": "hull_chassis.stl", "role": "chassis", "massFraction": 0.994,
         "tris": read_stl(chassis), "bytes": chassis},
        {"name": "rear_shovel", "file": "hull_rear_shovel.stl", "role": "shovel", "massFraction": 0.006,
         "tris": read_stl(shovel), "bytes": shovel},
    ]
    wheels = {
        "front_left": dict(x=0.073, y=0.11635, z=0.0, radius=0.0325, halfWidth=0.0145, mass=0.03),
        "front_right": dict(x=0.073, y=-0.11265, z=0.0, radius=0.0325, halfWidth=0.0145, mass=0.03),
        "rear_left": dict(x=-0.077, y=0.11635, z=0.0, radius=0.0325, halfWidth=0.0145, mass=0.03),
        "rear_right": dict(x=-0.077, y=-0.11265, z=0.0, radius=0.0325, halfWidth=0.0145, mass=0.03),
    }
    ballast = {"x": 0.0, "y": 0.0, "z": -0.0008, "halfSize": [0.06, 0.08, 0.0015], "mass": 0.9}
    footprint = {"length": 0.2, "width": 0.24, "height": 0.034, "frontExtent": 0.103, "rearExtent": 0.16949,
                 "sideExtent": 0.12185, "collisionRadius": 0.16, "shovelLength": 0.003, "shovelWidth": 0.19,
                 "shovelHeight": 0.02, "wheelBase": 0.15, "trackWidth": 0.229}
    return build_pack("v2-real", "2026 真车 v2 对照包",
                      "与内置 MuJoCo v2 几何等价: 底盘凸体 + 后铲 + 实测四轮 (装配.glb 提取)",
                      "assembly.glb (tools/mesh/extract_vehicle_mesh.py)", hulls, wheels, ballast, 3.5, footprint)


def preset_wedge_low() -> tuple[dict, dict[str, bytes]]:
    wheel = dict(z=0.0, radius=0.0325, halfWidth=0.0145, mass=0.03)
    wheels = {
        "front_left": dict(wheel, x=0.072, y=0.114), "front_right": dict(wheel, x=0.072, y=-0.114),
        "rear_left": dict(wheel, x=-0.074, y=0.114), "rear_right": dict(wheel, x=-0.074, y=-0.114),
    }
    # 前铲刃口离地 3.0 mm (轮底 -0.0325, 刃口 -0.0295); 铲宽收在两前轮内侧(±0.097), 不与轮子体积重叠。
    wedge_profile = [(0.168, -0.0295), (0.168, -0.0275), (0.085, 0.020), (0.085, -0.0295)]
    hulls = [
        {"name": "chassis", "file": "hull_chassis.stl", "role": "chassis", "massFraction": 0.62,
         "tris": hull_triangles_bruteforce(box_points(-0.105, 0.085, -0.095, 0.095, -0.024, 0.046))},
        {"name": "wedge", "file": "hull_wedge.stl", "role": "shovel", "massFraction": 0.24,
         "friction": [0.25, 0.005, 0.001],
         "tris": hull_triangles_bruteforce(prism_xz(wedge_profile, -0.097, 0.097))},
    ]
    for side, sign in (("left", 1), ("right", -1)):
        pts = [(x, sign * y, z) for x, y, z in [
            (-0.038, 0.095, -0.012), (0.038, 0.095, -0.012), (-0.038, 0.095, 0.030), (0.038, 0.095, 0.030),
            (-0.034, 0.118, -0.008), (0.034, 0.118, -0.008), (-0.038, 0.122, 0.030), (0.038, 0.122, 0.030)]]
        hulls.append({"name": f"skirt_{side}", "file": f"hull_skirt_{side}.stl", "role": "chassis",
                      "massFraction": 0.07, "tris": hull_triangles_bruteforce(pts)})
    ballast = {"x": 0.01, "y": 0.0, "z": -0.012, "halfSize": [0.06, 0.07, 0.004], "mass": 1.0}
    return build_pack("wedge-low", "低矮斜楔前铲对照车",
                      "工程对照模型: 贴地低摩擦斜楔前铲 + 紧凑低重心底盘 + 侧裙板 (非实车标定)",
                      "procedural-reference", hulls, wheels, ballast, 3.5)


def preset_scoop_wide() -> tuple[dict, dict[str, bytes]]:
    wheel = dict(z=0.0, radius=0.034, halfWidth=0.015, mass=0.035)
    wheels = {
        "front_left": dict(wheel, x=0.076, y=0.122), "front_right": dict(wheel, x=0.076, y=-0.122),
        "rear_left": dict(wheel, x=-0.078, y=0.122), "rear_right": dict(wheel, x=-0.078, y=-0.122),
    }
    friction = [0.35, 0.008, 0.002]
    lip = [(0.172, -0.029), (0.172, -0.022), (0.082, -0.010), (0.082, -0.021)]
    curve = [(0.132, -0.016), (0.118, -0.016), (0.082, 0.048), (0.096, 0.048)]
    upper = [(0.096, 0.048), (0.082, 0.048), (0.104, 0.102), (0.118, 0.102)]
    hulls = [
        {"name": "chassis", "file": "hull_chassis.stl", "role": "chassis", "massFraction": 0.56,
         "tris": hull_triangles_bruteforce(box_points(-0.120, 0.082, -0.102, 0.102, -0.022, 0.072))},
        {"name": "scoop_lip", "file": "hull_scoop_lip.stl", "role": "shovel", "massFraction": 0.10,
         "friction": friction, "tris": hull_triangles_bruteforce(prism_xz(lip, -0.104, 0.104))},
        {"name": "scoop_curve", "file": "hull_scoop_curve.stl", "role": "shovel", "massFraction": 0.10,
         "friction": friction, "tris": hull_triangles_bruteforce(prism_xz(curve, -0.104, 0.104))},
        {"name": "scoop_upper", "file": "hull_scoop_upper.stl", "role": "shovel", "massFraction": 0.08,
         "friction": friction, "tris": hull_triangles_bruteforce(prism_xz(upper, -0.104, 0.104))},
    ]
    for side, sign in (("left", 1), ("right", -1)):
        y0, y1 = (0.104, 0.118) if sign > 0 else (-0.118, -0.104)
        hulls.append({"name": f"guard_{side}", "file": f"hull_guard_{side}.stl", "role": "shovel",
                      "massFraction": 0.08, "friction": friction,
                      "tris": hull_triangles_bruteforce(box_points(0.114, 0.168, y0, y1, -0.026, 0.078))})
    ballast = {"x": -0.01, "y": 0.0, "z": -0.010, "halfSize": [0.065, 0.08, 0.004], "mass": 1.1}
    return build_pack("scoop-wide", "大弧面凹铲宽护围重推车",
                      "工程对照模型: 多片凹弧铲槽 + 加宽双侧护板 (结构参考 2027 第三版铲2型, 非实车标定)",
                      "procedural-reference", hulls, wheels, ballast, 4.2)


PRESETS = {"v2-real": preset_v2_real, "wedge-low": preset_wedge_low, "scoop-wide": preset_scoop_wide}


def run_presets(out_root: Path, check: bool) -> int:
    failures = 0
    for pack_id, factory in PRESETS.items():
        manifest, files = factory()
        target = out_root / pack_id
        text = json.dumps(manifest, indent=2, ensure_ascii=False) + "\n"
        if check:
            same = (target / "vehicle-pack.json").is_file() and (target / "vehicle-pack.json").read_text(encoding="utf-8") == text
            for fname, data in files.items():
                same = same and (target / fname).is_file() and (target / fname).read_bytes() == data
            print(f"  {'OK  ' if same else 'DIFF'} {target}")
            failures += 0 if same else 1
        else:
            write_pack(target, manifest, files)
            print(f"  wrote {target}")
    return 1 if failures else 0


# ----------------------------------------------------------------------------
# Generic pipeline
# ----------------------------------------------------------------------------

def run_generic(args) -> int:
    config = json.loads(Path(args.config).read_text(encoding="utf-8")) if args.config else {}
    unit, axis_map = args.unit, args.axis_map
    if args.glb:
        parts, source = load_gltf_parts(Path(args.glb)), Path(args.glb).name
    elif args.obj:
        parts, source = load_obj_parts(Path(args.obj)), Path(args.obj).name
    elif args.stl:
        parts = load_stl_parts(args.stl)
        source = Path(args.stl[0]).name if len(args.stl) == 1 and Path(args.stl[0]).is_file() else f"{len(parts)} STL files"
    else:
        parts, m_unit, m_axis = load_assembly_manifest(Path(args.assembly_manifest))
        source = Path(args.assembly_manifest).name
        unit = unit or m_unit
        axis_map = axis_map or m_axis
    unit, axis_map = unit or "m", axis_map or "identity"
    scale = 0.001 if unit == "mm" else 1.0
    part_cfg = config.get("parts", {})
    for part in parts:
        part.tris = to_body(part.tris * scale, axis_map)
        cfg = part_cfg.get(part.name, {})
        if cfg.get("ignore") or part.role == "ignore":
            part.role = "ignore"
        elif "role" in cfg:
            part.role = cfg["role"]
        elif part.role is None:
            if WHEEL_PATTERN.search(part.name):
                part.role = "wheel"
            elif IGNORE_PATTERN.search(part.name):
                part.role = "ignore"
            elif SHOVEL_PATTERN.search(part.name):
                part.role = "shovel"
            else:
                part.role = "chassis"
        if "decompose" in cfg:
            part.decompose = bool(cfg["decompose"])
        elif args.stl and len(parts) == 1 and part.role in ("chassis", "shovel"):
            part.decompose = True
        elif part.role == "shovel" and not part.decompose:
            part.decompose = True
        if "slices" in cfg:
            part.slices = int(cfg["slices"] or 0)
        if "sliceZ" in cfg:
            part.slice_z = cfg["sliceZ"]
        if "friction" in cfg:
            part.friction = cfg["friction"]
        if "massFraction" in cfg:
            part.mass_fraction = float(cfg["massFraction"])

    wheel_parts = [p for p in parts if p.role == "wheel"]
    explicit = config.get("wheels")
    if explicit:
        wheels = {n: {"mass": 0.03, **explicit[n]} for n in WHEEL_NAMES}
    else:
        measured = [measure_wheel(p) for p in wheel_parts]
        wheels = assign_wheel_slots(measured)
        for w in wheels.values():
            w["mass"] = config.get("wheelMass", 0.03)
    # 原点 = 轮轴面: z 以四轮心均值归零; xy 以四轮心质心居中(config.recenterXY=false 可关)
    dz = float(np.mean([w["z"] for w in wheels.values()]))
    dx = dy = 0.0
    if config.get("recenterXY", True):
        dx = float(np.mean([w["x"] for w in wheels.values()]))
        dy = float(np.mean([w["y"] for w in wheels.values()]))
    shift = np.array([dx, dy, dz])
    for w in wheels.values():
        w["x"] -= dx
        w["y"] -= dy
        w["z"] -= dz
    body_parts = [p for p in parts if p.role in ("chassis", "shovel")]
    for p in body_parts:
        p.tris = p.tris - shift
    if not body_parts:
        raise SystemExit("没有可用的车体零件(全部被识别为轮子/忽略)")

    hull_specs: list[dict] = []
    for p in body_parts:
        sub_hulls = decompose_part(p, args)
        sub_vols = [max(tri_volume(t), 1e-12) for t in sub_hulls]
        sub_vol_sum = sum(sub_vols)
        for k, (tris, vol) in enumerate(zip(sub_hulls, sub_vols)):
            entry: dict = {"name": f"{p.name}_{k}" if len(sub_hulls) > 1 else p.name, "role": p.role, "tris": tris}
            if p.friction:
                entry["friction"] = p.friction
            if p.mass_fraction is not None:
                entry["massFraction"] = p.mass_fraction * (vol / sub_vol_sum)
            hull_specs.append(entry)
    if len(hull_specs) > min(args.max_hulls, MAX_HULLS):
        chassis = [h for h in hull_specs if h["role"] == "chassis"]
        if len(chassis) > 1:
            merged = hull_triangles(np.vstack([h["tris"] for h in chassis]).reshape(-1, 3))
            hull_specs = [{"name": "chassis_merged", "role": "chassis", "tris": merged}] + \
                         [h for h in hull_specs if h["role"] != "chassis"]
            print(f"[WARN] 凸块数超过 --max-hulls {args.max_hulls}: 已把 {len(chassis)} 个底盘件合并为单凸包。",
                  file=sys.stderr)
    if len(hull_specs) > MAX_HULLS:
        raise SystemExit(f"[FAIL] 凸块数 {len(hull_specs)} 超过硬上限 {MAX_HULLS}; 请合并零件或调低 coacd 精度。")
    used_names: set[str] = set()
    for i, h in enumerate(hull_specs):
        h["file"] = f"hull_{i:02d}.stl"
        cleaned = re.sub(r"[^\w.\-]", "_", h["name"], flags=re.UNICODE).strip("_")
        base_name = cleaned or f"hull_{i:02d}"
        name = base_name
        suffix = 2
        while name in used_names:
            name = f"{base_name}_{suffix}"
            suffix += 1
        used_names.add(name)
        h["name"] = name

    ballast = config.get("ballast") or {"x": 0.0, "y": 0.0, "z": -0.0008, "halfSize": [0.06, 0.08, 0.0015], "mass": 0.9}
    manifest, files = build_pack(
        args.pack_id, args.name or args.pack_id, args.description or f"由 {source} 构建",
        source, hull_specs, wheels, ballast, config.get("defaultMass", args.default_mass),
        config.get("footprint2d"), config.get("motor"), args.allow_negative_clearance,
        config.get("visualGlb"), config.get("sensorMountsHint"))
    out = Path(args.out) if args.out else REPO / "vehicles" / args.pack_id
    write_pack(out, manifest, files)
    print(f"[pack] wrote {out}")
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    src = ap.add_mutually_exclusive_group(required=True)
    src.add_argument("--glb")
    src.add_argument("--obj")
    src.add_argument("--stl", nargs="+", help="单个/多个 .stl 文件或包含 .stl 的目录（支持二进制与 ASCII STL）")
    src.add_argument("--assembly-manifest")
    src.add_argument("--preset-generate", action="store_true")
    ap.add_argument("--check", action="store_true", help="与 --preset-generate 配合: 只比对已入库内置包")
    ap.add_argument("--out-root", default=str(REPO / "vehicles"))
    ap.add_argument("--pack-id")
    ap.add_argument("--name")
    ap.add_argument("--description")
    ap.add_argument("--out")
    ap.add_argument("--config")
    ap.add_argument("--axis-map", choices=("sw", "identity"))
    ap.add_argument("--unit", choices=("m", "mm"))
    ap.add_argument("--max-hulls", type=int, default=12)
    ap.add_argument("--coacd-threshold", type=float, default=0.05)
    ap.add_argument("--concave-slices", type=int, default=0,
                    help="未安装 coacd 时，对标记凹件按 Z 轴切分 N 层凸包以保留凹腔轮廓")
    ap.add_argument("--no-coacd", action="store_true")
    ap.add_argument("--default-mass", type=float, default=3.5)
    ap.add_argument("--allow-negative-clearance", action="store_true")
    args = ap.parse_args(argv)
    if args.preset_generate:
        return run_presets(Path(args.out_root), args.check)
    if not args.pack_id:
        ap.error("--pack-id is required for --glb/--obj/--stl/--assembly-manifest")
    if not re.fullmatch(r"[A-Za-z0-9._-]{1,64}", args.pack_id) or args.pack_id in (".", ".."):
        ap.error("--pack-id may only contain letters, digits, '.', '_' and '-', and cannot be '.' or '..'")
    return run_generic(args)


if __name__ == "__main__":
    raise SystemExit(main())
