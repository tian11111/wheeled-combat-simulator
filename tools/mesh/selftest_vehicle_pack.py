#!/usr/bin/env python3
"""build_vehicle_pack.py / export_sldasm_assembly.py 离线工具链自测。"""
from __future__ import annotations

import json
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(HERE))
import export_sldasm_assembly as sw_export  # noqa: E402


def write_box_obj_part(name: str, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float,
                       vertex_offset: int) -> tuple[list[str], int]:
    verts = [(x, y, z) for z in (z0, z1) for y in (y0, y1) for x in (x0, x1)]
    faces = [
        (1, 3, 4, 2), (5, 6, 8, 7),
        (1, 2, 6, 5), (3, 7, 8, 4),
        (1, 5, 7, 3), (2, 4, 8, 6),
    ]
    lines = [f"o {name}"]
    for vx, vy, vz in verts:
        lines.append(f"v {vx:.6f} {vy:.6f} {vz:.6f}")
    for a, b, c, d in faces:
        lines.append(f"f {a + vertex_offset} {b + vertex_offset} {c + vertex_offset} {d + vertex_offset}")
    return lines, vertex_offset + len(verts)


def write_synthetic_obj(path: Path, extra_parts: int = 0, hull_min_z: float = -0.024) -> None:
    lines: list[str] = []
    off = 0
    parts = [
        ("chassis", -0.10, 0.08, -0.09, 0.09, hull_min_z, 0.045),
        ("front_shovel", 0.08, 0.16, -0.10, 0.10, hull_min_z, 0.025),
        ("wheel_fl", 0.055, 0.085, 0.10, 0.128, -0.0325, 0.0325),
        ("wheel_fr", 0.055, 0.085, -0.128, -0.10, -0.0325, 0.0325),
        ("wheel_rl", -0.085, -0.055, 0.10, 0.128, -0.0325, 0.0325),
        ("wheel_rr", -0.085, -0.055, -0.128, -0.10, -0.0325, 0.0325),
    ]
    for i in range(extra_parts):
        parts.append((f"shovel_fin_{i}", 0.08 + i * 0.002, 0.082 + i * 0.002, -0.05, 0.05, 0.01, 0.04))
    for name, *box in parts:
        chunk, off = write_box_obj_part(name, *box, off)
        lines.extend(chunk)
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def write_synthetic_glb(path: Path) -> None:
    """写一个带 1 个底盘网格 + 4 个轮子节点的最小有效二进制 GLB。"""
    def box_mesh(x0, x1, y0, y1, z0, z1):
        pos = np.array([[x, y, z] for z in (z0, z1) for y in (y0, y1) for x in (x0, x1)], dtype="<f4")
        idx = np.array([
            0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6,
            0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3,
            0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5,
        ], dtype="<u2")
        return pos, idx

    parts = [
        ("chassis", (-0.10, 0.09, -0.09, 0.09, -0.022, 0.05)),
        ("wheel_fl", (0.055, 0.085, 0.10, 0.128, -0.0325, 0.0325)),
        ("wheel_fr", (0.055, 0.085, -0.128, -0.10, -0.0325, 0.0325)),
        ("wheel_rl", (-0.085, -0.055, 0.10, 0.128, -0.0325, 0.0325)),
        ("wheel_rr", (-0.085, -0.055, -0.128, -0.10, -0.0325, 0.0325)),
    ]
    bin_buf = bytearray()
    buffer_views = []
    accessors = []
    meshes = []
    nodes = []
    for i, (name, box) in enumerate(parts):
        pos, idx = box_mesh(*box)
        p_off = len(bin_buf)
        bin_buf.extend(pos.tobytes())
        while len(bin_buf) % 4:
            bin_buf.append(0)
        i_off = len(bin_buf)
        bin_buf.extend(idx.tobytes())
        while len(bin_buf) % 4:
            bin_buf.append(0)
        bv_p = len(buffer_views)
        buffer_views.append({"buffer": 0, "byteOffset": p_off, "byteLength": pos.nbytes})
        bv_i = len(buffer_views)
        buffer_views.append({"buffer": 0, "byteOffset": i_off, "byteLength": idx.nbytes})
        acc_p = len(accessors)
        accessors.append({
            "bufferView": bv_p, "componentType": 5126, "count": len(pos), "type": "VEC3",
            "min": pos.min(axis=0).tolist(), "max": pos.max(axis=0).tolist(),
        })
        acc_i = len(accessors)
        accessors.append({"bufferView": bv_i, "componentType": 5123, "count": len(idx), "type": "SCALAR"})
        meshes.append({"name": name, "primitives": [{"attributes": {"POSITION": acc_p}, "indices": acc_i}]})
        nodes.append({"name": name, "mesh": i})

    gltf = {
        "asset": {"version": "2.0"},
        "scene": 0,
        "scenes": [{"nodes": list(range(len(nodes)))}],
        "nodes": nodes,
        "meshes": meshes,
        "buffers": [{"byteLength": len(bin_buf)}],
        "bufferViews": buffer_views,
        "accessors": accessors,
    }
    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4:
        json_bytes += b" "
    while len(bin_buf) % 4:
        bin_buf.append(0)
    total = 12 + 8 + len(json_bytes) + 8 + len(bin_buf)
    header = struct.pack("<3I", 0x46546C67, 2, total)
    c0 = struct.pack("<2I", len(json_bytes), 0x4E4F534A) + json_bytes
    c1 = struct.pack("<2I", len(bin_buf), 0x004E4942) + bytes(bin_buf)
    path.write_bytes(header + c0 + c1)


def run_cli(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, "-X", "utf8", str(HERE / "build_vehicle_pack.py"), *args],
        cwd=str(REPO), capture_output=True, text=True, encoding="utf-8", errors="replace",
    )


def main() -> int:
    # 1. 内置 3 套包与生成脚本严格一致
    chk = run_cli("--preset-generate", "--check", "--out-root", str(REPO / "vehicles"))
    assert chk.returncode == 0, f"preset --check 失败:\n{chk.stdout}\n{chk.stderr}"

    with tempfile.TemporaryDirectory(prefix="vpack-selftest-") as tmp:
        root = Path(tmp)

        # 2. OBJ 构建 + 四轮分离 + --no-coacd 回退提示
        obj_path = root / "sample.obj"
        obj_out = root / "out-obj"
        write_synthetic_obj(obj_path)
        res_obj = run_cli("--obj", str(obj_path), "--pack-id", "test-obj", "--out", str(obj_out), "--no-coacd")
        assert res_obj.returncode == 0, f"OBJ 构建失败:\n{res_obj.stdout}\n{res_obj.stderr}"
        manifest = json.loads((obj_out / "vehicle-pack.json").read_text(encoding="utf-8"))
        assert manifest["schema"] == "vehicle-pack-v1"
        assert len(manifest["wheels"]) == 4
        assert len(manifest["hulls"]) == 2
        assert all("wheel" not in h["name"] for h in manifest["hulls"])
        assert manifest["footprint2d"]["wheelBase"] > 0.10
        assert "coacd" in res_obj.stderr.lower()

        # 3. GLB 构建
        glb_path = root / "sample.glb"
        glb_out = root / "out-glb"
        write_synthetic_glb(glb_path)
        res_glb = run_cli("--glb", str(glb_path), "--pack-id", "test-glb", "--out", str(glb_out))
        assert res_glb.returncode == 0, f"GLB 构建失败:\n{res_glb.stdout}\n{res_glb.stderr}"
        assert (glb_out / "vehicle-pack.json").is_file()

        # 4. 穿地告警/拒绝 (离地间隙 < -5 mm 必须非零退出)
        low_obj = root / "low.obj"
        write_synthetic_obj(low_obj, hull_min_z=-0.050)
        res_low = run_cli("--obj", str(low_obj), "--pack-id", "test-low", "--out", str(root / "out-low"))
        assert res_low.returncode != 0, "穿入轮底平面 -17.5mm 应被拒绝"

        # 5. 超过 16 块凹铲件时必须拒绝
        many_obj = root / "many.obj"
        write_synthetic_obj(many_obj, extra_parts=16)
        res_many = run_cli("--obj", str(many_obj), "--pack-id", "test-many", "--out", str(root / "out-many"))
        assert res_many.returncode != 0, "超过 16 块凸体应被拒绝"

        # 6. --pack-id 不得接受 . / .. 路径穿越
        for bad_id in (".", ".."):
            res_bad = run_cli("--obj", str(obj_path), "--pack-id", bad_id, "--out", str(root / "out-bad"))
            assert res_bad.returncode != 0, f"pack-id={bad_id!r} 应被拒绝"

        # 7. 清洗后重名部件 (part#1 vs part 1) 必须去重为不同名
        collide_obj = root / "collide.obj"
        lines: list[str] = []
        off = 0
        for name, box in [
            ("part#1", (-0.10, 0.02, -0.09, 0.09, -0.024, 0.045)),
            ("part 1", (0.02, 0.10, -0.09, 0.09, -0.024, 0.045)),
            ("wheel_fl", (0.055, 0.085, 0.10, 0.128, -0.0325, 0.0325)),
            ("wheel_fr", (0.055, 0.085, -0.128, -0.10, -0.0325, 0.0325)),
            ("wheel_rl", (-0.085, -0.055, 0.10, 0.128, -0.0325, 0.0325)),
            ("wheel_rr", (-0.085, -0.055, -0.128, -0.10, -0.0325, 0.0325)),
        ]:
            chunk, off = write_box_obj_part(name, *box, off)
            lines.extend(chunk)
        collide_obj.write_text("\n".join(lines) + "\n", encoding="utf-8")
        collide_out = root / "out-collide"
        res_col = run_cli("--obj", str(collide_obj), "--pack-id", "test-collide", "--out", str(collide_out))
        assert res_col.returncode == 0, f"重名去重失败:\n{res_col.stdout}\n{res_col.stderr}"
        col_manifest = json.loads((collide_out / "vehicle-pack.json").read_text(encoding="utf-8"))
        hull_names = [h["name"] for h in col_manifest["hulls"]]
        assert len(hull_names) == 2 and len(set(hull_names)) == 2 and all(hull_names)

        # 8. --stl 入口: 单件二进制 STL + 显式 wheels(含 mass) + --concave-slices 分层凸切
        def box_tris(x0, x1, y0, y1, z0, z1):
            v = np.array([(x, y, z) for z in (z0, z1) for y in (y0, y1) for x in (x0, x1)], dtype=np.float64)
            f = [(0, 2, 3), (0, 3, 1), (4, 5, 7), (4, 7, 6), (0, 1, 5), (0, 5, 4),
                 (2, 6, 7), (2, 7, 3), (0, 4, 6), (0, 6, 2), (1, 3, 7), (1, 7, 5)]
            return np.array([[v[a], v[b], v[c]] for a, b, c in f], dtype=np.float64)

        def write_bin_stl(path: Path, tris: np.ndarray) -> None:
            buf = bytearray(b"selftest".ljust(80, b" ") + struct.pack("<I", len(tris)))
            for t in tris:
                buf += struct.pack("<3f", 0.0, 0.0, 1.0)
                for pt in t:
                    buf += struct.pack("<3f", *pt.astype(np.float32))
                buf += struct.pack("<H", 0)
            path.write_bytes(bytes(buf))

        def write_ascii_stl(path: Path, tris: np.ndarray) -> None:
            out = ["solid box"]
            for t in tris:
                out.append("  facet normal 0 0 1")
                out.append("    outer loop")
                for pt in t:
                    out.append(f"      vertex {pt[0]:.6f} {pt[1]:.6f} {pt[2]:.6f}")
                out.append("    endloop")
                out.append("  endfacet")
            out.append("endsolid box")
            path.write_text("\n".join(out) + "\n", encoding="utf-8")

        stl_cfg = root / "stl-config.json"
        stl_cfg.write_text(json.dumps({
            "wheels": {
                "front_left":  {"x": 0.07, "y": 0.11, "z": 0.0, "radius": 0.0325, "halfWidth": 0.0145, "mass": 0.032},
                "front_right": {"x": 0.07, "y": -0.11, "z": 0.0, "radius": 0.0325, "halfWidth": 0.0145, "mass": 0.032},
                "rear_left":   {"x": -0.07, "y": 0.11, "z": 0.0, "radius": 0.0325, "halfWidth": 0.0145, "mass": 0.032},
                "rear_right":  {"x": -0.07, "y": -0.11, "z": 0.0, "radius": 0.0325, "halfWidth": 0.0145, "mass": 0.032},
            },
        }), encoding="utf-8")
        body_tris = box_tris(-0.10, 0.12, -0.09, 0.09, -0.025, 0.065)
        bin_stl = root / "single_body.stl"
        write_bin_stl(bin_stl, body_tris)
        stl_bin_out = root / "out-stl-bin"
        res_sb = run_cli("--stl", str(bin_stl), "--config", str(stl_cfg), "--concave-slices", "3",
                         "--pack-id", "test-stl-bin", "--out", str(stl_bin_out))
        assert res_sb.returncode == 0, f"二进制 --stl 构建失败:\n{res_sb.stdout}\n{res_sb.stderr}"
        sb_manifest = json.loads((stl_bin_out / "vehicle-pack.json").read_text(encoding="utf-8"))
        assert len(sb_manifest["hulls"]) == 3
        assert abs(sb_manifest["wheels"][0]["mass"] - 0.032) < 1e-6

        # 9. --stl 入口: 单件 ASCII STL
        ascii_stl = root / "single_ascii.stl"
        write_ascii_stl(ascii_stl, body_tris)
        stl_asc_out = root / "out-stl-ascii"
        res_sa = run_cli("--stl", str(ascii_stl), "--config", str(stl_cfg), "--no-coacd",
                         "--pack-id", "test-stl-ascii", "--out", str(stl_asc_out))
        assert res_sa.returncode == 0, f"ASCII --stl 构建失败:\n{res_sa.stdout}\n{res_sa.stderr}"
        assert (stl_asc_out / "vehicle-pack.json").is_file()

        # 10. --stl 入口: 多文件目录自动识别轮子并剔除
        stl_dir = root / "stl-dir"
        stl_dir.mkdir()
        write_bin_stl(stl_dir / "chassis.stl", box_tris(-0.10, 0.09, -0.09, 0.09, -0.022, 0.05))
        write_bin_stl(stl_dir / "wheel_fl.stl", box_tris(0.055, 0.085, 0.10, 0.128, -0.0325, 0.0325))
        write_bin_stl(stl_dir / "wheel_fr.stl", box_tris(0.055, 0.085, -0.128, -0.10, -0.0325, 0.0325))
        write_bin_stl(stl_dir / "wheel_rl.stl", box_tris(-0.085, -0.055, 0.10, 0.128, -0.0325, 0.0325))
        write_bin_stl(stl_dir / "wheel_rr.stl", box_tris(-0.085, -0.055, -0.128, -0.10, -0.0325, 0.0325))
        stl_dir_out = root / "out-stl-dir"
        res_sd = run_cli("--stl", str(stl_dir), "--pack-id", "test-stl-dir", "--out", str(stl_dir_out))
        assert res_sd.returncode == 0, f"目录 --stl 构建失败:\n{res_sd.stdout}\n{res_sd.stderr}"
        sd_manifest = json.loads((stl_dir_out / "vehicle-pack.json").read_text(encoding="utf-8"))
        assert len(sd_manifest["hulls"]) == 1 and len(sd_manifest["wheels"]) == 4

    # 11. SolidWorks 导出辅助脚本: 平移与非对称 90° Z 旋转矩阵转置验证 + --help
    mat = sw_export.sw_array_to_matrix4x4([1, 0, 0, 0, 1, 0, 0, 0, 1, 0.1, -0.2, 0.3, 1.0, 0, 0, 0])
    assert mat == [1.0, 0.0, 0.0, 0.1, 0.0, 1.0, 0.0, -0.2, 0.0, 0.0, 1.0, 0.3, 0.0, 0.0, 0.0, 1.0]
    rot90 = sw_export.sw_array_to_matrix4x4([0, 1, 0, -1, 0, 0, 0, 0, 1, 0.1, -0.2, 0.3, 1.0, 0, 0, 0])
    transformed = np.array(rot90).reshape(4, 4) @ np.array([1.0, 0.0, 0.0, 1.0])
    assert np.allclose(transformed, [0.1, 0.8, 0.3, 1.0])
    sw_help = subprocess.run([sys.executable, str(HERE / "export_sldasm_assembly.py"), "--help"],
                             capture_output=True, text=True)
    assert sw_help.returncode == 0

    print("[selftest] PASS: presets --check, OBJ+GLB+STL(bin/ascii/dir)+slices, no-coacd notice, caps/dedup & SolidWorks rotation transpose")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
