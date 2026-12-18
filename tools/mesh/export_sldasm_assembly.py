#!/usr/bin/env python3
"""可选: 用 SolidWorks COM 从 .SLDASM 装配体导出各零件的二进制 STL + 世界变换矩阵清单。

输出 <out-dir>/assembly-manifest.json, 可直接喂给:
  python tools/mesh/build_vehicle_pack.py --assembly-manifest <out-dir>/assembly-manifest.json \\
      --pack-id 2027-v3 --axis-map sw

需要: Windows + 已安装的 SolidWorks + pywin32 (pip install pywin32), 且装配引用的零件文件齐全。
本机没有 SolidWorks / pywin32 时脚本会给出指引并以退出码 3 结束 (--help 在任何环境可用)。
STL 以米为单位导出 (SolidWorks 内部单位), 装配矩阵为零件局部系 → 装配世界系的 4x4 行主序矩阵。
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path


SW_USER_PREF_STL_BINARY_FORMAT = 69  # swUserPreferenceToggle_e.swSTLBinaryFormat


def sw_array_to_matrix4x4(array_data) -> list[float]:
    """SolidWorks MathTransform.ArrayData (16 个 double) → 列向量齐次矩阵 4x4 (M @ [x, y, z, 1]^T)。

    ArrayData 布局: 前 9 个 double 按行向量约定存放变换后基向量(v_row * R_sw),
    第 10-12 为平移 tx, ty, tz, 第 13 为统一缩放。下游采用列向量左乘, 需对 3x3 旋转块转置。
    """
    if len(array_data) < 13:
        raise ValueError(f"ArrayData needs >= 13 values, got {len(array_data)}")
    r = [float(v) for v in array_data[:9]]
    tx, ty, tz = (float(v) for v in array_data[9:12])
    s = float(array_data[12]) or 1.0
    return [
        r[0] * s, r[3] * s, r[6] * s, tx,
        r[1] * s, r[4] * s, r[7] * s, ty,
        r[2] * s, r[5] * s, r[8] * s, tz,
        0.0, 0.0, 0.0, 1.0,
    ]


def _safe_name(name: str) -> str:
    return "".join(c if c.isalnum() or c in "._-" else "_" for c in name)


def export_assembly(sldasm: Path, out_dir: Path) -> int:
    try:
        import win32com.client  # type: ignore
        import pythoncom  # type: ignore
    except ImportError:
        print("缺少 pywin32: pip install pywin32 (且需 Windows + SolidWorks)。", file=sys.stderr)
        return 3
    try:
        app = win32com.client.Dispatch("SldWorks.Application")
    except Exception as exc:  # noqa: BLE001
        print(f"无法启动 SolidWorks COM ({exc}); 请确认已安装 SolidWorks。", file=sys.stderr)
        return 3
    app.Visible = False
    err = win32com.client.VARIANT(pythoncom.VT_BYREF | pythoncom.VT_I4, 0)
    warn = win32com.client.VARIANT(pythoncom.VT_BYREF | pythoncom.VT_I4, 0)
    model = app.OpenDoc6(str(sldasm), 2, 1, "", err, warn)  # swDocASSEMBLY, swOpenDocOptions_Silent
    if model is None:
        print(f"打开装配体失败 (errors={err.value}, warnings={warn.value}): {sldasm}", file=sys.stderr)
        return 4
    doc_title = ""
    prev_binary = None
    parts = []
    try:
        try:
            doc_title = model.GetTitle()
        except Exception:  # noqa: BLE001
            doc_title = str(sldasm)
        try:
            prev_binary = bool(app.GetUserPreferenceToggle(SW_USER_PREF_STL_BINARY_FORMAT))
            app.SetUserPreferenceToggle(SW_USER_PREF_STL_BINARY_FORMAT, True)
        except Exception:  # noqa: BLE001
            prev_binary = None

        out_dir.mkdir(parents=True, exist_ok=True)
        used: set[str] = set()
        for comp in model.GetComponents(False) or []:
            if comp.IsSuppressed() or not comp.Visible:
                continue
            part_model = comp.GetModelDoc2()
            if part_model is None or part_model.GetType() != 1:  # swDocPART
                continue
            base = _safe_name(comp.Name2)
            name, k = base, 1
            while name in used:
                k += 1
                name = f"{base}_{k}"
            used.add(name)
            stl = out_dir / f"{name}.stl"
            # 以零件局部系导出二进制 STL (米), 装配位姿单独写矩阵。
            ext = part_model.Extension
            if not ext.SaveAs(str(stl), 0, 1, None, err, warn):
                print(f"[WARN] 零件 {name} 导出 STL 失败, 已跳过。", file=sys.stderr)
                continue
            parts.append({
                "name": name,
                "stl": stl.name,
                "matrix4x4": sw_array_to_matrix4x4(comp.Transform2.ArrayData),
                "role": None,
                "decompose": False,
            })
        (out_dir / "assembly-manifest.json").write_text(
            json.dumps({"unit": "m", "axisMap": "sw", "source": sldasm.name, "parts": parts},
                       indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    finally:
        if prev_binary is not None:
            try:
                app.SetUserPreferenceToggle(SW_USER_PREF_STL_BINARY_FORMAT, prev_binary)
            except Exception:  # noqa: BLE001
                pass
        try:
            if doc_title:
                app.CloseDoc(doc_title)
        except Exception:  # noqa: BLE001
            pass
    print(f"导出 {len(parts)} 个零件 → {out_dir / 'assembly-manifest.json'}")
    print("提示: 在 manifest 的 parts[].role 里标注 chassis/shovel/wheel/ignore, 凹件(如铲2型)设 decompose=true。")
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("sldasm", type=Path, help="装配体 .SLDASM 路径")
    ap.add_argument("--out-dir", type=Path, default=Path("tmp/sldasm-export"))
    args = ap.parse_args(argv)
    if not args.sldasm.is_file():
        print(f"找不到装配体: {args.sldasm}", file=sys.stderr)
        return 2
    return export_assembly(args.sldasm.resolve(), args.out_dir.resolve())


if __name__ == "__main__":
    raise SystemExit(main())
