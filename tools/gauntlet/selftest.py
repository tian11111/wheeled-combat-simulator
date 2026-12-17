#!/usr/bin/env python3
"""Gauntlet 轮巡脚本端到端自测（覆盖内置档 + 外部 Python 策略 + 红蓝换边 + 失败录盘 + replay-check）。"""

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
        print(f"[selftest] PASS: builtin(8/8 + replay-check) & external(2/2, 0 faults)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
