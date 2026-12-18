#!/usr/bin/env python3
"""Gauntlet 轮巡脚本端到端自测（覆盖内置档 + 外部策略 + 纯感知策略/DR/换边镜像 + 硬件对比矩阵 + replay-check）。"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
from pathlib import Path

from run_gauntlet import find_dotnet, find_repo_root, resolve_cli_invocation


def run_step(cmd: list[str], cwd: Path) -> subprocess.CompletedProcess[str]:
    proc = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True, encoding="utf-8", errors="replace")
    if proc.returncode != 0:
        raise AssertionError(f"命令失败 (rc={proc.returncode}): {' '.join(cmd)}\nSTDOUT:\n{proc.stdout}\nSTDERR:\n{proc.stderr}")
    return proc


def main() -> int:
    repo = find_repo_root()
    dotnet = find_dotnet(None)
    cli = resolve_cli_invocation(repo, dotnet, None)
    script = repo / "tools" / "gauntlet" / "run_gauntlet.py"

    with tempfile.TemporaryDirectory(prefix="gauntlet-selftest-") as tmp:
        tmp_path = Path(tmp)

        # 1. 内置档 rusher vs (builtin, guardian) × 换边 × 2 seed，全录回放
        out1 = tmp_path / "builtin-run"
        run_step(
            [
                sys.executable, "-X", "utf8", str(script),
                "--us-builtin", "rusher",
                "--opponents", "builtin,guardian",
                "--seeds", "42,1",
                "--duration", "15",
                "--swap-sides",
                "--record-on", "all",
                "--out-dir", str(out1),
            ],
            repo,
        )
        rep1 = json.loads((out1 / "report.json").read_text(encoding="utf-8"))
        assert rep1["schemaVersion"] == "gauntlet-report-v1"
        assert rep1["overall"]["total"] == 8
        assert rep1["overall"]["completed"] == 8
        assert rep1["overall"]["recordedReplays"] == 8
        assert (out1 / "report.md").is_file()

        # 抽检一张自动保存的回放过 replay-check
        sample_replay = rep1["matches"][0]["replayPath"]
        assert sample_replay and Path(sample_replay).is_file()
        chk = run_step([*cli, "replay-check", sample_replay], repo)
        assert "PASS:" in chk.stdout

        # 2. 外部控制器 example_controller.py vs aggressor × 换边 × 1 seed，按 loss,fault 录盘
        out2 = tmp_path / "external-run"
        ext_cmd = f'"{sys.executable}" -X utf8 controllers/example_controller.py'
        run_step(
            [
                sys.executable, "-X", "utf8", str(script),
                "--us-cmd", ext_cmd,
                "--opponents", "aggressor",
                "--seeds", "42",
                "--duration", "10",
                "--timeout-ms", "500",
                "--swap-sides",
                "--record-on", "loss,fault",
                "--out-dir", str(out2),
            ],
            repo,
        )
        rep2 = json.loads((out2 / "report.json").read_text(encoding="utf-8"))
        assert rep2["overall"]["completed"] == 2
        assert rep2["overall"]["ourFaults"] == 0

        # 3. 纯感知控制器 realistic_example_controller.py + realistic + DR mild + 换边对称 + 硬件对比矩阵 + DR 回放校验
        out3 = tmp_path / "hardware-matrix-run"
        real_cmd = f'"{sys.executable}" -X utf8 controllers/realistic_example_controller.py'
        run_step(
            [
                sys.executable, "-X", "utf8", str(script),
                "--us-cmd", real_cmd,
                "--opponents", "guardian",
                "--seeds", "42",
                "--duration", "12",
                "--timeout-ms", "500",
                "--swap-sides",
                "--obs-mode-us", "realistic",
                "--dr", "mild",
                "--hardware-matrix", "mbri8:camera=mbri_yolo8,odom=none;cam15_imu:camera=fast_cam15,odom=wheel_odom_imu",
                "--record-on", "all",
                "--out-dir", str(out3),
            ],
            repo,
        )
        rep3 = json.loads((out3 / "report.json").read_text(encoding="utf-8"))
        assert rep3["overall"]["completed"] == 4
        assert rep3["overall"]["ourFaults"] == 0
        assert len(rep3["hardwareComparison"]) == 2
        md3 = (out3 / "report.md").read_text(encoding="utf-8")
        assert "## 硬件配置对比总表" in md3
        assert "`mbri8`" in md3 and "`cam15_imu`" in md3

        # 校验换边局落盘回放：them 侧应自动镜像了 observationMode=realistic 与 camera，且 DR 回放通过 replay-check
        them_match = next(m for m in rep3["matches"] if m["side"] == "them" and m["hardwareProfile"] == "cam15_imu")
        them_replay_path = Path(them_match["replayPath"])
        assert them_replay_path.is_file()
        them_replay = json.loads(them_replay_path.read_text(encoding="utf-8"))
        assert them_replay["scenario"]["vehicles"]["them"]["observationMode"] == "realistic"
        assert them_replay["scenario"]["vehicles"]["them"]["camera"]["preset"] == "fast_cam15"
        assert them_replay["scenario"]["vehicles"]["them"]["localMotion"]["mode"] == "wheel_odom_imu"
        assert them_replay["header"]["domainRandomization"]["preset"] == "mild"
        chk3 = run_step([*cli, "replay-check", str(them_replay_path)], repo)
        assert "PASS:" in chk3.stdout

        # 4. MuJoCo v2 异型车型碰撞包对比 (wedge-low vs scoop-wide) + 换边对称镜像 + replay-check
        out4 = tmp_path / "vehicle-pack-run"
        run_step(
            [
                sys.executable, "-X", "utf8", str(script),
                "--scenario", "scenarios/wushu-ring-2026-mujoco-v2.json",
                "--us-builtin", "rusher",
                "--opponents", "guardian",
                "--seeds", "42",
                "--duration", "10",
                "--swap-sides",
                "--vehicle-pack-us", "wedge-low",
                "--vehicle-pack-them", "scoop-wide",
                "--record-on", "all",
                "--out-dir", str(out4),
            ],
            repo,
        )
        rep4 = json.loads((out4 / "report.json").read_text(encoding="utf-8"))
        assert rep4["overall"]["completed"] == 2
        assert rep4["meta"]["vehiclePackUs"] == "wedge-low"
        assert rep4["meta"]["vehiclePackThem"] == "scoop-wide"
        them_pack_match = next(m for m in rep4["matches"] if m["side"] == "them")
        them_pack_replay = json.loads(Path(them_pack_match["replayPath"]).read_text(encoding="utf-8"))
        assert them_pack_replay["scenario"]["vehicles"]["them"]["collisionPack"] == "wedge-low"
        assert them_pack_replay["scenario"]["vehicles"]["us"]["collisionPack"] == "scoop-wide"
        chk4 = run_step([*cli, "replay-check", them_pack_match["replayPath"]], repo)
        assert "PASS:" in chk4.stdout

        print("[selftest] PASS: builtin(8/8 + replay-check), external(2/2, 0 faults), realistic+DR+hardware-matrix(4/4, 0 faults) & asymmetric vehicle-pack(2/2 + swap mirror)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
