#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Export standard sim-replay-v1 replays from SCORE_BLOCK RL or FSM baseline episodes."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

from gym_env import OBSERVATION_DIMS, REWARD_VARIANTS, ScoreBlockEnv, resolve_dotnet_executable


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Export standard replays for Godot desktop playback.")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--model", help="Path to a Stable-Baselines3 PPO .zip checkpoint.")
    mode.add_argument("--fsm-baseline", action="store_true", help="Export the built-in FSM baseline instead of a PPO model.")
    parser.add_argument("--seeds", required=True, help="Comma-separated integer seeds, e.g. 10042,10028,10009.")
    parser.add_argument("--out-dir", default=".sim_runs/replays", help="Output directory for replay JSON files.")
    parser.add_argument("--prefix", default=None, help="Output filename prefix (default: fsm-baseline or model stem).")
    parser.add_argument("--post-ticks", type=int, default=60, help="Tail ticks appended after episode end (0..600).")
    parser.add_argument("--duration", type=float, default=120.0, help="Match duration in seconds.")
    parser.add_argument("--scenario", default="scenarios/wushu-ring-2026-mujoco-v2.json")
    parser.add_argument("--dotnet", default=None)
    parser.add_argument("--cli-dll", default="tmp/rl-cli-release/Sim.Cli.dll")
    parser.add_argument("--obs-profile", default="v2", choices=sorted(OBSERVATION_DIMS.keys()))
    parser.add_argument("--frame-stack", type=int, default=None)
    parser.add_argument("--edge-shield", action="store_true")
    parser.add_argument("--opponent-pool", default="builtin")
    parser.add_argument("--us-pack", default=None)
    parser.add_argument("--them-pack", default=None)
    parser.add_argument("--them-pack-pool", default=None)
    parser.add_argument("--reward", default="combat-v1", choices=list(REWARD_VARIANTS))
    return parser.parse_args()


def _resolve_repo_path(repo_root: Path, raw: str) -> Path:
    path = Path(raw).expanduser()
    return path.resolve() if path.is_absolute() else (repo_root / path).resolve()


def main() -> None:
    args = parse_args()
    if args.post_ticks < 0 or args.post_ticks > 600:
        raise SystemExit("--post-ticks must be in [0, 600]")

    try:
        seeds = [int(item.strip()) for item in args.seeds.split(",") if item.strip()]
    except ValueError as exc:
        raise SystemExit(f"invalid --seeds: {exc}") from exc
    if not seeds:
        raise SystemExit("--seeds must contain at least one seed")

    repo_root = Path(__file__).resolve().parents[2]
    scenario = _resolve_repo_path(repo_root, args.scenario)
    cli_dll = _resolve_repo_path(repo_root, args.cli_dll)
    out_dir = _resolve_repo_path(repo_root, args.out_dir)
    if not scenario.is_file():
        raise SystemExit(f"scenario not found: {scenario}")
    if not cli_dll.is_file():
        raise SystemExit(f"CLI dll not found: {cli_dll}")
    out_dir.mkdir(parents=True, exist_ok=True)
    dotnet = resolve_dotnet_executable(args.dotnet)

    policy = None
    base_dim = OBSERVATION_DIMS[args.obs_profile]
    effective_frame_stack = int(args.frame_stack) if args.frame_stack is not None else 1
    if args.fsm_baseline:
        prefix = args.prefix or "fsm-baseline"
    else:
        from stable_baselines3 import PPO

        model_path = _resolve_repo_path(repo_root, args.model)
        if not model_path.is_file():
            raise SystemExit(f"model not found: {model_path}")
        policy = PPO.load(str(model_path))
        actual_shape = tuple(policy.observation_space.shape)
        if args.frame_stack is None and len(actual_shape) == 1 and actual_shape[0] % base_dim == 0 and actual_shape[0] >= base_dim:
            effective_frame_stack = actual_shape[0] // base_dim
        expected_shape = (base_dim * effective_frame_stack,)
        if actual_shape != expected_shape:
            raise SystemExit(
                f"model observation_space.shape {actual_shape} does not match "
                f"--obs-profile {args.obs_profile} frame_stack={effective_frame_stack} shape {expected_shape}"
            )
        prefix = args.prefix or model_path.stem

    summaries: list[dict[str, Any]] = []
    with ScoreBlockEnv(
        dotnet,
        str(cli_dll),
        str(scenario),
        duration=args.duration,
        seed_pool=seeds,
        reward=args.reward,
        obs_profile=args.obs_profile,
        edge_shield=args.edge_shield,
        opponent_pool=args.opponent_pool,
        us_pack=args.us_pack,
        them_pack=args.them_pack,
        them_pack_pool=args.them_pack_pool,
        frame_stack=effective_frame_stack,
    ) as env:
        for seed in seeds:
            obs, info = env.reset(seed=seed)
            terminated = bool(info.get("no_score_block", False))
            truncated = False
            while not (terminated or truncated):
                if policy is None:
                    obs, _reward, terminated, truncated, info = env.step_fsm()
                else:
                    action, _ = policy.predict(obs, deterministic=True)
                    obs, _reward, terminated, truncated, info = env.step(action)
            rl_end_tick = int(info.get("tick", -1))
            out_file = out_dir / f"{prefix}-seed{seed}.json"
            exported = env.export_replay(out_file, post_ticks=args.post_ticks)
            summaries.append({
                "seed": seed,
                "entry_tick": info.get("phase_entry_tick", info.get("entry_tick", -1)),
                "outcome_tick": info.get("target_outcome_tick", -1),
                "rl_end_tick": rl_end_tick,
                "total_ticks": exported["ticks"],
                "recorded_ticks": exported["recorded_ticks"],
                "events": exported["events"],
                "locked_target_us_block_scores": info.get("us_block_scores", 0),
                "us_drops": info.get("us_drops", 0),
                "edge_shield_triggers": info.get("edge_shield_triggers", 0),
                "scores": f"{exported['final_score_us']:g}:{exported['final_score_them']:g}",
                "done_reason": exported.get("done_reason"),
                "path": exported["path"],
            })

    print(json.dumps(summaries, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
