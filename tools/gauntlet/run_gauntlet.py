#!/usr/bin/env python3
"""
Gauntlet — 武术擂台策略一键轮巡压测工具（红蓝换边 × 多陪练对手 × 多 seed）。

内部调用 `Sim.Cli batch` 并行执行，汇总：
- 按对手与红蓝边的胜/平/负、胜率、平均净胜分、我方 fault；
- 自动落盘的失败/异常回放索引（可直接交给 `Sim.Cli replay-check` 或 Godot 桌面端按 L 打开复盘）。
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any


KNOWN_BUILTINS = ("builtin", "aggressor", "rusher", "guardian", "mbri")
VALID_TRIGGERS = ("loss", "fault", "drop", "all")
DEFAULT_OPPONENTS = "builtin,aggressor,rusher,guardian,mbri"


def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for parent in [here.parent, *here.parents]:
        if (parent / "src" / "Sim.Cli" / "Sim.Cli.csproj").is_file():
            return parent
    raise RuntimeError("无法定位仓库根目录（未找到 src/Sim.Cli/Sim.Cli.csproj）")


def find_dotnet(explicit: str | None) -> str:
    if explicit:
        return explicit
    env_root = os.environ.get("DOTNET_ROOT")
    if env_root:
        cand = Path(env_root) / ("dotnet.exe" if os.name == "nt" else "dotnet")
        if cand.is_file():
            return str(cand)
    local_app = os.environ.get("LOCALAPPDATA")
    if local_app:
        portable = Path(local_app) / "Programs" / "robot-simulator-dotnet" / "dotnet.exe"
        if portable.is_file():
            return str(portable)
    found = shutil.which("dotnet")
    if found:
        return found
    raise RuntimeError("未找到 dotnet SDK，请通过 --dotnet 或 DOTNET_ROOT 指定")


def resolve_cli_invocation(repo_root: Path, dotnet: str, cli_dll: str | None) -> list[str]:
    if cli_dll:
        return [dotnet, str(Path(cli_dll).resolve())]
    candidates = [
        repo_root / "src" / "Sim.Cli" / "bin" / config / "net8.0" / "Sim.Cli.dll"
        for config in ("Debug", "Release")
    ]
    existing = [p for p in candidates if p.is_file()]
    if existing:
        newest = max(existing, key=lambda p: p.stat().st_mtime)
        return [dotnet, str(newest)]
    return [dotnet, "run", "--project", str(repo_root / "src" / "Sim.Cli" / "Sim.Cli.csproj"), "--"]


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    p = argparse.ArgumentParser(
        description="对内置策略或外部策略执行“多陪练对手 × 红蓝换边 × 多 seed”轮巡压测并生成报告。"
    )
    subject = p.add_mutually_exclusive_group()
    subject.add_argument("--us-cmd", help="我方外部策略启动命令（JSONL stdio，工作目录为仓库根）")
    subject.add_argument(
        "--us-builtin",
        choices=KNOWN_BUILTINS,
        help="我方内置策略档位（不指定 --us-cmd 时默认 builtin）",
    )
    p.add_argument("--scenario", help="场景 JSON 路径（缺省为官方 2026 legacy 布局；可传 MuJoCo v2 场景）")
    p.add_argument("--seeds", default="1,2,3,4", help="逗号分隔的非负整数种子列表（默认 1,2,3,4）")
    p.add_argument(
        "--opponents",
        default=DEFAULT_OPPONENTS,
        help=f"逗号分隔的内置陪练对手池（默认 {DEFAULT_OPPONENTS}）",
    )
    p.add_argument("--duration", type=float, help="可选覆盖单场时长（秒）")
    p.add_argument("--timeout-ms", type=float, default=100.0, help="外部策略单帧超时 ms（默认 100）")
    p.add_argument("--parallelism", type=int, help="传给 Sim.Cli batch 的并行度（1..32）")
    p.add_argument("--swap-sides", action="store_true", help="同时跑红蓝换边（我方置入 them 侧，胜负/净胜分按我方视角归一化）")
    p.add_argument(
        "--record-on",
        default="",
        help="条件自动录回放触发器（逗号组合：loss,fault,drop,all；空串表示不录回放）",
    )
    p.add_argument("--out-dir", default="tmp/gauntlet", help="输出目录（report.md / report.json / replays/）")
    p.add_argument("--dotnet", help="显式指定 dotnet 可执行文件路径")
    p.add_argument("--cli-dll", help="显式指定 Sim.Cli.dll 路径")
    return p.parse_args(argv)


def parse_seeds(raw: str) -> list[int]:
    seeds: list[int] = []
    for part in raw.split(","):
        s = part.strip()
        if not s:
            continue
        val = int(s)
        if val < 0:
            raise ValueError(f"seed 必须是非负整数，收到 {val}")
        seeds.append(val)
    if not seeds:
        raise ValueError("--seeds 不能为空")
    return seeds


def parse_opponents(raw: str) -> list[str]:
    opponents = [p.strip() for p in raw.split(",") if p.strip()]
    if not opponents:
        raise ValueError("--opponents 不能为空")
    for op in opponents:
        if op not in KNOWN_BUILTINS:
            raise ValueError(f"未知陪练对手 '{op}'，可选：{', '.join(KNOWN_BUILTINS)}")
    return opponents


def parse_triggers(raw: str) -> list[str]:
    if not raw.strip():
        return []
    triggers = [p.strip() for p in raw.split(",") if p.strip()]
    for t in triggers:
        if t not in VALID_TRIGGERS:
            raise ValueError(f"未知 --record-on 触发器 '{t}'，可选：{', '.join(VALID_TRIGGERS)}")
    return triggers


def run_batch_slice(
    base_cmd: list[str],
    repo_root: Path,
    scenario: str | None,
    seeds: list[int],
    duration: float | None,
    timeout_ms: float,
    parallelism: int | None,
    us_cmd: str | None,
    us_builtin: str | None,
    opponent: str,
    side: str,
    triggers: list[str],
    replay_dir: Path | None,
) -> tuple[int, list[dict[str, Any]], str]:
    cmd = [*base_cmd, "batch", "--seeds", ",".join(str(s) for s in seeds), "--timeout-ms", str(timeout_ms)]
    if scenario:
        cmd.extend(["--scenario", scenario])
    if duration is not None:
        cmd.extend(["--duration", str(duration)])
    if parallelism is not None:
        cmd.extend(["--parallelism", str(parallelism)])

    if side == "us":
        if us_cmd:
            cmd.extend(["--controller-us", us_cmd])
        else:
            cmd.extend(["--builtin-us", us_builtin or "builtin"])
        cmd.extend(["--builtin-them", opponent])
    else:
        cmd.extend(["--builtin-us", opponent])
        if us_cmd:
            cmd.extend(["--controller-them", us_cmd])
        else:
            cmd.extend(["--builtin-them", us_builtin or "builtin"])

    # 换边时 Sim.Cli 的 loss/drop 是以场景 us 侧（此时为对手）为基准，因此先按 all 录盘再按我方视角裁剪。
    effective_triggers: list[str] = []
    if triggers and replay_dir is not None:
        replay_dir.mkdir(parents=True, exist_ok=True)
        if side == "them" and any(t in ("loss", "drop") for t in triggers):
            effective_triggers = ["all"]
        else:
            effective_triggers = triggers
        cmd.extend(["--record-on", ",".join(effective_triggers), "--replay-dir", str(replay_dir)])

    proc = subprocess.run(
        cmd,
        cwd=str(repo_root),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    rows: list[dict[str, Any]] = []
    for line in proc.stdout.splitlines():
        line = line.strip()
        if not line:
            continue
        rows.append(json.loads(line))
    return proc.returncode, rows, proc.stderr


def normalize_match(
    row: dict[str, Any],
    opponent: str,
    side: str,
    triggers: list[str],
) -> dict[str, Any]:
    status = row.get("status", "failed")
    seed = row.get("seed")
    replay_path = row.get("replayPath")
    if status != "completed":
        return {
            "opponent": opponent,
            "side": side,
            "seed": seed,
            "status": status,
            "ourScore": None,
            "oppScore": None,
            "netScore": None,
            "outcome": "failed",
            "ourFaults": (row.get("faults") or {}).get(side, 0),
            "oppFaults": (row.get("faults") or {}).get("them" if side == "us" else "us", 0),
            "ticks": None,
            "doneReason": None,
            "replayPath": None,
            "failure": row.get("failure"),
        }

    scores = row["scores"]
    faults = row["faults"]
    our_score = float(scores["us"] if side == "us" else scores["them"])
    opp_score = float(scores["them"] if side == "us" else scores["us"])
    our_faults = int(faults["us"] if side == "us" else faults["them"])
    opp_faults = int(faults["them"] if side == "us" else faults["us"])
    net = our_score - opp_score
    outcome = "win" if net > 0 else ("loss" if net < 0 else "draw")

    # 若换边时为了按我方视角过滤 loss 而走了 all，则删除未命中条件的回放文件，避免污染索引。
    if side == "them" and replay_path and triggers and "all" not in triggers:
        keep = False
        if "loss" in triggers and outcome == "loss":
            keep = True
        if "fault" in triggers and (our_faults > 0 or opp_faults > 0):
            keep = True
        if "drop" in triggers:
            # batch 行不含 them 侧 drop 计数时保守保留，防止漏录
            keep = True
        if not keep:
            try:
                Path(replay_path).unlink(missing_ok=True)
            except OSError:
                pass
            replay_path = None

    return {
        "opponent": opponent,
        "side": side,
        "seed": seed,
        "status": status,
        "ourScore": our_score,
        "oppScore": opp_score,
        "netScore": net,
        "outcome": outcome,
        "ourFaults": our_faults,
        "oppFaults": opp_faults,
        "ticks": row.get("ticks"),
        "doneReason": row.get("doneReason"),
        "physicsBackend": row.get("physicsBackend") or "legacy",
        "replayPath": replay_path,
    }


def summarize_group(matches: list[dict[str, Any]]) -> dict[str, Any]:
    completed = [m for m in matches if m["status"] == "completed"]
    wins = sum(1 for m in completed if m["outcome"] == "win")
    draws = sum(1 for m in completed if m["outcome"] == "draw")
    losses = sum(1 for m in completed if m["outcome"] == "loss")
    failed = len(matches) - len(completed)
    avg_net = sum(m["netScore"] for m in completed) / len(completed) if completed else 0.0
    win_rate = (wins / len(completed) * 100.0) if completed else 0.0
    our_faults = sum(int(m["ourFaults"] or 0) for m in matches)
    replays = [m["replayPath"] for m in matches if m.get("replayPath")]
    return {
        "total": len(matches),
        "completed": len(completed),
        "failed": failed,
        "wins": wins,
        "draws": draws,
        "losses": losses,
        "winRatePct": round(win_rate, 1),
        "avgNetScore": round(avg_net, 2),
        "ourFaults": our_faults,
        "recordedReplays": len(replays),
    }


def render_markdown(report: dict[str, Any]) -> str:
    meta = report["meta"]
    overall = report["overall"]
    lines = [
        "# Gauntlet 轮巡压测报告",
        "",
        f"- 时间（UTC）：`{meta['generatedAtUtc']}`",
        f"- 被测策略：`{meta['subject']}`",
        f"- 场景：`{meta['scenario']}`",
        f"- 种子：`{', '.join(str(s) for s in meta['seeds'])}`（换边：`{'是' if meta['swapSides'] else '否'}`）",
        f"- 自动录回放：`{', '.join(meta['recordOn']) if meta['recordOn'] else '关闭'}`",
        "",
        "## 总体成绩",
        "",
        f"- 场次：{overall['completed']}/{overall['total']} 完成（失败 {overall['failed']}）",
        f"- 战绩：**{overall['wins']} 胜 / {overall['draws']} 平 / {overall['losses']} 负**（胜率 **{overall['winRatePct']:.1f}%**，均净胜分 **{overall['avgNetScore']:+.2f}**）",
        f"- 我方总 Fault：**{overall['ourFaults']}**；自动保存回放：**{overall['recordedReplays']}** 份",
        "",
        "## 分对手 × 红蓝边汇总",
        "",
        "| 对手 | 侧别 | 场次 | 胜/平/负 | 胜率 | 均净胜分 | 我方 Fault | 录盘数 |",
        "| :--- | :--- | ---: | :--- | ---: | ---: | ---: | ---: |",
    ]
    for entry in report["byOpponent"]:
        s = entry["summary"]
        lines.append(
            f"| `{entry['opponent']}` | `{entry['side']}` | {s['completed']}/{s['total']} | "
            f"{s['wins']}/{s['draws']}/{s['losses']} | {s['winRatePct']:.1f}% | "
            f"{s['avgNetScore']:+.2f} | {s['ourFaults']} | {s['recordedReplays']} |"
        )

    recorded = [m for m in report["matches"] if m.get("replayPath")]
    if recorded:
        lines.extend(["", "## 自动保存的复盘回放清单", ""])
        for m in recorded:
            lines.append(
                f"- `{m['opponent']}` ({m['side']}, seed={m['seed']}, {m['outcome']}, "
                f"{m['ourScore']:.0f}:{m['oppScore']:.0f}, faults={m['ourFaults']}): `{m['replayPath']}`"
            )
    lines.append("")
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    repo_root = find_repo_root()
    dotnet = find_dotnet(args.dotnet)
    base_cmd = resolve_cli_invocation(repo_root, dotnet, args.cli_dll)

    seeds = parse_seeds(args.seeds)
    opponents = parse_opponents(args.opponents)
    triggers = parse_triggers(args.record_on)
    sides = ["us", "them"] if args.swap_sides else ["us"]

    out_dir = Path(args.out_dir)
    if not out_dir.is_absolute():
        out_dir = (repo_root / out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    replays_root = out_dir / "replays"

    all_matches: list[dict[str, Any]] = []
    by_opponent: list[dict[str, Any]] = []
    any_error = False

    for opponent in opponents:
        for side in sides:
            slice_replay_dir = (replays_root / f"vs-{opponent}-{side}") if triggers else None
            rc, rows, stderr = run_batch_slice(
                base_cmd=base_cmd,
                repo_root=repo_root,
                scenario=args.scenario,
                seeds=seeds,
                duration=args.duration,
                timeout_ms=args.timeout_ms,
                parallelism=args.parallelism,
                us_cmd=args.us_cmd,
                us_builtin=args.us_builtin,
                opponent=opponent,
                side=side,
                triggers=triggers,
                replay_dir=slice_replay_dir,
            )
            if rc == 2:
                print(f"[gauntlet] 参数/预检失败（vs {opponent}, side={side}）:\n{stderr}", file=sys.stderr)
                return 2
            if rc != 0:
                any_error = True
            slice_matches = [normalize_match(r, opponent, side, triggers) for r in rows]
            all_matches.extend(slice_matches)
            by_opponent.append(
                {
                    "opponent": opponent,
                    "side": side,
                    "summary": summarize_group(slice_matches),
                }
            )

    subject = f"external: {args.us_cmd}" if args.us_cmd else f"builtin: {args.us_builtin or 'builtin'}"
    report = {
        "schemaVersion": "gauntlet-report-v1",
        "meta": {
            "generatedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "subject": subject,
            "scenario": args.scenario or "(default official 2026 legacy)",
            "seeds": seeds,
            "opponents": opponents,
            "swapSides": args.swap_sides,
            "duration": args.duration,
            "timeoutMs": args.timeout_ms,
            "recordOn": triggers,
        },
        "overall": summarize_group(all_matches),
        "byOpponent": by_opponent,
        "matches": all_matches,
    }

    report_json = out_dir / "report.json"
    report_md = out_dir / "report.md"
    report_json.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    report_md.write_text(render_markdown(report), encoding="utf-8")

    ov = report["overall"]
    print(
        f"[gauntlet] 完成 {ov['completed']}/{ov['total']} 场 | "
        f"{ov['wins']}W/{ov['draws']}D/{ov['losses']}L ({ov['winRatePct']:.1f}%) | "
        f"均净胜分 {ov['avgNetScore']:+.2f} | fault={ov['ourFaults']} | 回放={ov['recordedReplays']}"
    )
    print(f"[gauntlet] 报告: {report_md}")
    print(f"[gauntlet] JSON: {report_json}")
    return 1 if any_error or ov["failed"] > 0 else 0


if __name__ == "__main__":
    raise SystemExit(main())
