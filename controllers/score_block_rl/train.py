#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Train the MuJoCo SCORE_BLOCK PPO pilot.

Task semantics are frozen from the previous round: 11-value privileged
observation (simulator ground-truth block coordinates), reward v2, official
scenario, and SB3 PPO hyper-parameters. Single environment remains the default;
subprocess vectorization is explicit through ``--n-envs``.

The default remains the frozen single-environment PPO configuration. Explicit
training seeds and subprocess environments are available for the gated v4
throughput experiment:

* an SB3 CSV logger (``progress.csv``) with PPO optimisation diagnostics;
* a ``CheckpointCallback`` snapshot every ``--checkpoint-interval`` global
  transitions (default 51,200);
* ``run-config.json`` recording the split version, every checkpoint's training
  steps and SHA-256, and the scenario/CLI/dependency hashes.

No ``EvalCallback``: its default "best model" rule ranks by mean episode
reward, which is not this project's gate (locked-target real ``BlockScore`` and
our own ``Drop`` count). See design.md.

``--config <json>`` loads the snake_case field table defined in train_config.py
(the same fields as the CLI flags; explicit CLI arguments always win, unknown
keys are rejected). Without ``--config`` parsing is byte-identical to the
historical pure-CLI behavior.
"""

from __future__ import annotations

import math
import argparse
import json
import locale
import os
import platform
import subprocess
import sys
import time
import uuid
from pathlib import Path

from stable_baselines3 import PPO
from stable_baselines3.common.callbacks import CheckpointCallback
from stable_baselines3.common.logger import CSVOutputFormat, Logger
from stable_baselines3.common.monitor import Monitor
from stable_baselines3.common.vec_env import DummyVecEnv, SubprocVecEnv, VecMonitor, VecNormalize

from gym_env import MAX_POLICY_TICKS, OBSERVATION_DIMS, ScoreBlockEnv, resolve_dotnet_executable
from splits import (
    NAMED_SPLITS,
    SPLIT_SEEDS,
    SPLIT_USAGE,
    SPLIT_VERSION,
    TRAIN_EPISODE_SEEDS,
    training_pool_manifest,
)
from train_artifacts import (
    CHECKPOINT_DIR_NAME,
    CHECKPOINT_NAME_PREFIX,
    FINAL_MODEL_STEM,
    MONITOR_CSV_NAME,
    PROGRESS_CSV_NAME,
    audit_checkpoints,
    discover_checkpoints,
    package_version,
    read_monitor_csv,
    sha256_file,
)
# CLI/配置文件解析与冻结默认值 (TRAIN_SEED/CHECKPOINT_INTERVAL_STEPS) 在
# train_config.py: train.py 只是消费方, 纯解析语义可在无 SB3 环境下单测。
from train_config import (
    CHECKPOINT_INTERVAL_STEPS,
    TRAIN_SEED,
    build_argument_parser,
    load_train_config,
)

V4_TRAIN_SEEDS = (20260927, 20260928, 20260929, 20260930, 20261001)
TRAIN_SEED_POOL = sorted(TRAIN_EPISODE_SEEDS - {TRAIN_SEED})
ROLLOUT_TRANSITIONS = 2_048
EPISODE_SEED_PARTITION = 0x53434F52
EPISODE_SEED_DOMAIN = 0x45504953
INFO_LOG_FIELDS = (
    "seed", "entry_tick", "policy_ticks", "target_index", "us_block_scores",
    "us_block_score_events", "them_block_score_events", "target_block_offs",
    "unowned_block_offs", "us_drops", "attribution_ambiguous", "done_reason",
    "faults", "score_us", "score_them",
)


def resolve_vector_config(n_envs: int, checkpoint_interval: int = CHECKPOINT_INTERVAL_STEPS
                          ) -> tuple[int, int]:
    """Return rollout steps and callback calls while preserving global counts."""
    if n_envs < 1 or n_envs > len(TRAIN_SEED_POOL):
        raise ValueError(f"--n-envs must be between 1 and {len(TRAIN_SEED_POOL)}")
    smallest_v4_worker_pool = len(TRAIN_SEED_POOL) // len(V4_TRAIN_SEEDS)
    if n_envs > smallest_v4_worker_pool // 2:
        raise ValueError("--n-envs must leave at least two registered episode seeds per worker")
    if ROLLOUT_TRANSITIONS % n_envs:
        raise ValueError(f"--n-envs must divide {ROLLOUT_TRANSITIONS} global rollout transitions")
    if checkpoint_interval < 1 or checkpoint_interval % n_envs:
        raise ValueError("--checkpoint-interval must be positive and divisible by --n-envs")
    return ROLLOUT_TRANSITIONS // n_envs, checkpoint_interval // n_envs


def build_episode_seed_streams(train_seed: int, n_envs: int,
                               seed_pool: list[int] | None = None) -> list[list[int]]:
    """Build isolated per-run/per-worker episode streams from registered seeds.

    The five preregistered RL-v4 training seeds receive disjoint partitions of
    the registered training pool. The historical default keeps its old stream.
    Other explicit seeds get a deterministic, domain-separated pool ordering.
    """
    pool = list(TRAIN_SEED_POOL if seed_pool is None else seed_pool)
    if n_envs < 1 or n_envs > len(pool):
        raise ValueError(f"n_envs must be between 1 and the {len(pool)} episode seeds")
    if train_seed == TRAIN_SEED and n_envs == 1:
        return [pool]  # Preserve the established single-env episode order.
    import numpy as np

    if train_seed in V4_TRAIN_SEEDS:
        shuffled = np.random.default_rng(EPISODE_SEED_PARTITION).permutation(pool).tolist()
        run_pool = shuffled[V4_TRAIN_SEEDS.index(train_seed)::len(V4_TRAIN_SEEDS)]
    else:
        # A separate seed domain avoids reusing the PPO seed as the episode RNG.
        episode_rng = np.random.default_rng(
            np.random.SeedSequence([EPISODE_SEED_DOMAIN, train_seed]))
        run_pool = episode_rng.permutation(pool).tolist()
    streams = [run_pool[worker::n_envs] for worker in range(n_envs)]
    if any(len(stream) < 2 for stream in streams):
        raise ValueError("--n-envs must leave an initial and a subsequent episode seed per worker")
    return streams


def prepare_output_directory(path: Path) -> Path:
    """Create a fresh run directory and refuse paths that could overwrite a run."""
    out = path.expanduser().resolve()
    if out.exists():
        if not out.is_dir() or any(out.iterdir()):
            raise FileExistsError(f"training output directory already exists and is not empty: {out}")
    else:
        out.mkdir(parents=True)
    return out


def code_identity(repo_root: Path) -> dict[str, object]:
    files = ("controllers/score_block_rl/train.py",
             "controllers/score_block_rl/gym_env.py",
             "controllers/score_block_rl/train_artifacts.py",
             "controllers/score_block_rl/splits.py",
             "controllers/score_block_rl/train_config.py")
    result: dict[str, object] = {name: sha256_file(repo_root / name) for name in files}
    try:
        result["git_commit"] = subprocess.run(
            ["git", "rev-parse", "HEAD"], cwd=repo_root, check=True,
            capture_output=True, text=True, encoding="utf-8").stdout.strip()
        dirty = subprocess.run(
            ["git", "status", "--porcelain", "--", "controllers/score_block_rl",
             "src/Sim.Cli", "src/Sim.Core", "src/Sim.Mujoco", "src/Sim.Protocol"],
            cwd=repo_root, check=True, capture_output=True, text=True, encoding="utf-8")
        result["git_worktree_dirty"] = bool(dirty.stdout.strip())
        result["git_dirty_paths"] = [line[3:].strip() for line in dirty.stdout.splitlines()]
    except (OSError, subprocess.CalledProcessError):
        result["git_commit"] = None
        result["git_worktree_dirty"] = None
        result["git_dirty_paths"] = None
    return result


def hardware_identity() -> dict[str, object]:
    identity: dict[str, object] = {
        "hostname": platform.node(), "platform": platform.platform(),
        "processor": platform.processor(), "logical_cpu_count": os.cpu_count(),
    }
    try:
        import psutil
        identity["memory_total_bytes"] = int(psutil.virtual_memory().total)
    except ImportError:
        identity["memory_total_bytes"] = None
    return identity


def dotnet_identity(executable: str) -> dict[str, object]:
    """Capture SDK and runtime versions for the host used by the rl-env bridge."""
    identity: dict[str, object] = {"executable": str(Path(executable).expanduser().resolve())}
    for field, arguments in (("sdk_version", ["--version"]),
                             ("installed_runtimes", ["--list-runtimes"])):
        try:
            result = subprocess.run(
                [executable, *arguments], check=True, capture_output=True,
                text=True, encoding="utf-8", timeout=10)
            identity[field] = result.stdout.strip()
        except (OSError, subprocess.CalledProcessError, subprocess.TimeoutExpired) as exc:
            identity[field] = None
            identity[f"{field}_error"] = str(exc)
    return identity


def make_env_factory(dotnet: str, cli_dll: Path, scenario: Path,
                     worker_seeds: list[int], initial_episode_seed: int | None = None,
                     reward: str = "v4", obs_profile: str = "v1",
                     edge_shield: bool = False, opponent_pool: str | None = None,
                     us_pack: str | None = None, them_pack: str | None = None,
                     them_pack_pool: str | None = None,
                     rig_us: str | None = None, rig_them: str | None = None,
                     dr: str = "off", dr_buckets: int = 0,
                     start_phase: str = "score_block", random_start_prob: float = 0.0,
                     max_policy_ticks: int = MAX_POLICY_TICKS,
                     frame_stack: int = 1):
    """Return a cloudpickle-compatible subprocess worker initializer."""
    def create():
        return ScoreBlockEnv(dotnet, str(cli_dll), str(scenario), duration=120.0,
                             seed_pool=worker_seeds, initial_episode_seed=initial_episode_seed,
                             max_policy_ticks=max_policy_ticks,
                             reward=reward, obs_profile=obs_profile,
                             edge_shield=edge_shield, opponent_pool=opponent_pool,
                             us_pack=us_pack, them_pack=them_pack,
                             them_pack_pool=them_pack_pool,
                             rig_us=rig_us, rig_them=rig_them,
                             dr=dr, dr_buckets=dr_buckets,
                             start_phase=start_phase, random_start_prob=random_start_prob,
                             frame_stack=frame_stack)
    return create


def _build_lr_schedule(initial_lr: float, schedule: str, lr_min: float | None):
    lr0 = float(initial_lr)
    lo = float(lr_min) if lr_min is not None else lr0 * 0.1
    if schedule == "constant":
        return lr0
    if schedule == "linear":
        def _linear(progress_remaining: float) -> float:
            return lo + (lr0 - lo) * float(progress_remaining)
        return _linear
    if schedule == "cosine":
        def _cosine(progress_remaining: float) -> float:
            return lo + 0.5 * (lr0 - lo) * (1.0 + math.cos(math.pi * (1.0 - float(progress_remaining))))
        return _cosine
    raise ValueError(f"unsupported lr_schedule: {schedule!r}")


V4_E2E_FIELDS = [
    "target_relative_forward/platform_side",
    "target_relative_left/platform_side",
    "target_x_from_platform_center/platform_half_side",
    "target_y_from_platform_center/platform_half_side",
    "us_real_v_fwd/vehicle_max_speed",
    "us_real_v_lat/vehicle_max_speed",
    "us_yaw_rate/vehicle_max_turn_rate",
    "us_signed_edge_dist/platform_half_side",
    "us_center_on_platform",
    "remaining_match_time_ratio",
    "us_x_from_platform_center/platform_half_side",
    "us_y_from_platform_center/platform_half_side",
    "us_cos_th",
    "us_sin_th",
    "us_edge_outward_normal_forward",
    "us_edge_outward_normal_left",
    "them_relative_forward/platform_side",
    "them_relative_left/platform_side",
    "them_relative_vx/(2*vehicle_max_speed)",
    "them_relative_vy/(2*vehicle_max_speed)",
    "them_cos_rel_th",
    "them_sin_rel_th",
    "them_center_on_platform",
    "nearest_debuff_relative_forward/platform_side",
    "nearest_debuff_relative_left/platform_side",
    "nearest_debuff_exists",
    "debuff_corridor_hazard",
    "target_push_outward_forward_soft",
    "target_push_outward_left_soft",
    "target_real_v_fwd/vehicle_max_speed",
    "target_real_v_lat/vehicle_max_speed",
    "second_buff_relative_forward/platform_side",
    "second_buff_relative_left/platform_side",
    "second_buff_exists",
    "nearest_mount_point_relative_forward/0.70",
    "nearest_mount_point_relative_left/0.70",
    "platform_center_relative_forward/platform_side",
    "platform_center_relative_left/platform_side",
    "us_pitch/(pi/4)",
    "prev_cmd_v_norm",
    "prev_cmd_w_norm",
    "prev_shield_active",
]


def _parse_net_arch(raw: str | None) -> list[int] | None:
    if raw is None or not raw.strip():
        return None
    parts = [item.strip() for item in raw.split(",") if item.strip()]
    if not parts:
        raise ValueError("--net-arch must contain at least one positive integer")
    sizes = [int(item) for item in parts]
    if any(size <= 0 for size in sizes):
        raise ValueError("--net-arch sizes must be positive integers")
    return sizes


def main() -> None:
    # 两段解析: 先用只认 --config 的引导解析器定位配置文件, 配置文件字段再作为
    # 完整解析器的默认值; 显式 CLI 参数因此天然覆盖配置值, 无 --config 时完整
    # 解析器的默认值/required/choices 与历史版本逐位一致。
    bootstrap = argparse.ArgumentParser(add_help=False, usage="%(prog)s [options]")
    bootstrap.add_argument("--config")
    preliminary, _ = bootstrap.parse_known_args()
    config_defaults: dict[str, object] = {}
    if preliminary.config is not None:
        try:
            config_defaults = load_train_config(Path(preliminary.config))
        except (OSError, ValueError) as exc:
            bootstrap.error(f"--config {preliminary.config}: {exc}")
    parser = build_argument_parser(config_defaults)
    args = parser.parse_args()
    if args.steps <= 0:
        parser.error("--steps must be positive")
    if args.checkpoint_interval <= 0:
        parser.error("--checkpoint-interval must be positive")
    if args.train_seed < 0 or args.train_seed > 0xFFFFFFFF:
        parser.error("--train-seed must be an unsigned 32-bit integer")
    if args.max_policy_ticks <= 0:
        parser.error("--max-policy-ticks must be positive")
    if args.dr_buckets < 0:
        parser.error("--dr-buckets must be non-negative")
    if not (0.0 <= float(args.random_start_prob or 0.0) <= 1.0):
        parser.error("--random-start-prob must be in [0, 1]")
    if args.frame_stack < 1:
        parser.error("--frame-stack must be >= 1")
    if args.critic_warmup_steps < 0:
        parser.error("--critic-warmup-steps must be non-negative")
    if args.clip_range is not None and not (0.0 < float(args.clip_range) <= 1.0):
        parser.error("--clip-range must be in (0, 1]")
    if args.critic_warmup_lr is not None and not (float(args.critic_warmup_lr) > 0.0):
        parser.error("--critic-warmup-lr must be > 0")
    if args.them_pack and args.them_pack_pool:
        parser.error("--them-pack and --them-pack-pool are mutually exclusive")
    try:
        if args.n_steps is not None:
            if args.n_steps < 1:
                raise ValueError("--n-steps must be >= 1")
            if args.checkpoint_interval < 1 or args.checkpoint_interval % args.n_envs:
                raise ValueError("--checkpoint-interval must be positive and divisible by --n-envs")
            n_steps = int(args.n_steps)
            checkpoint_calls = args.checkpoint_interval // args.n_envs
        else:
            n_steps, checkpoint_calls = resolve_vector_config(args.n_envs, args.checkpoint_interval)
        net_arch = _parse_net_arch(args.net_arch)
    except ValueError as exc:
        parser.error(str(exc))
    obs_dim = OBSERVATION_DIMS[args.obs_profile]
    stacked_obs_dim = obs_dim * int(args.frame_stack)
    init_model_path: Path | None = None
    if args.init_model:
        candidate = Path(args.init_model).expanduser()
        if not candidate.is_absolute():
            candidate = (Path(__file__).resolve().parents[2] / candidate)
        init_model_path = candidate.resolve()
        if not init_model_path.is_file():
            parser.error(f"--init-model not found: {init_model_path}")
    if not sys.flags.utf8_mode and locale.getencoding().lower().replace("-", "") != "utf8":
        parser.error("run Python with -X utf8 so SB3 writes the episode CSV in UTF-8")

    repo_root = Path(__file__).resolve().parents[2]
    try:
        out = prepare_output_directory(Path(args.out))
    except (OSError, FileExistsError) as exc:
        parser.error(str(exc))
    dotnet = resolve_dotnet_executable(args.dotnet)
    cli_dll = Path(args.cli_dll)
    scenario = Path(args.scenario)
    if not cli_dll.is_absolute():
        cli_dll = repo_root / cli_dll
    if not scenario.is_absolute():
        scenario = repo_root / scenario
    scenario = scenario.resolve()
    cli_dll = cli_dll.resolve()
    checkpoint_dir = out / CHECKPOINT_DIR_NAME

    episode_seed_streams = build_episode_seed_streams(args.train_seed, args.n_envs)
    legacy_seed_compat = args.train_seed == TRAIN_SEED and args.n_envs == 1
    initial_episode_seeds = ([args.train_seed] if legacy_seed_compat else
                             [stream[0] for stream in episode_seed_streams])
    subsequent_episode_seed_streams = (
        episode_seed_streams if legacy_seed_compat else
        [stream[1:] for stream in episode_seed_streams]
    )
    registered_training_split = training_pool_manifest()
    legacy_initial_seed = registered_training_split.pop("initial_sb3_reset_episode_seed", None)
    registered_training_split["legacy_default_initial_sb3_reset_episode_seed"] = legacy_initial_seed
    registered_training_split["initial_episode_seeds_for_this_run"] = initial_episode_seeds
    # Monitor appends '.monitor.csv' unless the filename already has that suffix.
    monitor_path = out / MONITOR_CSV_NAME
    if args.n_envs == 1:
        env = ScoreBlockEnv(dotnet, str(cli_dll), str(scenario), duration=120.0,
                            seed_pool=subsequent_episode_seed_streams[0],
                            initial_episode_seed=(None if legacy_seed_compat else
                                                  initial_episode_seeds[0]),
                            max_policy_ticks=args.max_policy_ticks,
                            reward=args.reward, obs_profile=args.obs_profile,
                            edge_shield=args.edge_shield, opponent_pool=args.opponent_pool,
                            us_pack=args.us_pack, them_pack=args.them_pack,
                            them_pack_pool=args.them_pack_pool,
                            rig_us=args.rig_us, rig_them=args.rig_them,
                            dr=args.dr, dr_buckets=args.dr_buckets,
                            start_phase=args.start_phase,
                            random_start_prob=float(args.random_start_prob or 0.0),
                            frame_stack=int(args.frame_stack))
        monitored_env = Monitor(env, filename=str(monitor_path), info_keywords=INFO_LOG_FIELDS)
        vec_env_for_norm = DummyVecEnv([lambda: monitored_env]) if args.vec_norm_reward else None
    else:
        vector_env = SubprocVecEnv(
            [make_env_factory(dotnet, cli_dll, scenario,
                              subsequent_episode_seed_streams[index],
                              initial_episode_seeds[index],
                              reward=args.reward, obs_profile=args.obs_profile,
                              edge_shield=args.edge_shield, opponent_pool=args.opponent_pool,
                              us_pack=args.us_pack, them_pack=args.them_pack,
                              them_pack_pool=args.them_pack_pool,
                              rig_us=args.rig_us, rig_them=args.rig_them,
                              dr=args.dr, dr_buckets=args.dr_buckets,
                              start_phase=args.start_phase,
                              random_start_prob=float(args.random_start_prob or 0.0),
                              max_policy_ticks=args.max_policy_ticks,
                              frame_stack=int(args.frame_stack))
             for index in range(args.n_envs)],
            start_method="spawn")
        monitored_env = VecMonitor(vector_env, filename=str(monitor_path),
                                   info_keywords=INFO_LOG_FIELDS)
        vec_env_for_norm = monitored_env if args.vec_norm_reward else None
    effective_gamma = float(args.gamma) if args.gamma is not None else 0.99
    if args.vec_norm_reward:
        assert vec_env_for_norm is not None
        train_env = VecNormalize(
            vec_env_for_norm, norm_obs=False, norm_reward=True,
            clip_reward=10.0, gamma=effective_gamma)
    else:
        train_env = monitored_env
    progress_path = out / PROGRESS_CSV_NAME
    started = time.time()
    config = {
        "run_id": str(uuid.uuid4()),
        "status": "running",
        "cli_arguments": list(sys.argv),
        "algorithm": "Stable-Baselines3 PPO MlpPolicy",
        "python": platform.python_version(),
        "platform": platform.platform(),
        "dependencies": {
            "numpy": package_version("numpy"),
            "gymnasium": package_version("gymnasium"),
            "stable-baselines3": package_version("stable-baselines3"),
            "torch": package_version("torch"),
        },
        "dotnet_runtime": dotnet_identity(dotnet),
        "total_timesteps_requested": args.steps,
        "train_seed": args.train_seed,
        "n_envs": args.n_envs,
        "train_episode_seed_pool": {"fixed": [42], "inclusive_range": [1000, 1999]},
        "legacy_seed_compatibility": legacy_seed_compat,
        "sb3_env_reset_seeds": [args.train_seed + worker for worker in range(args.n_envs)],
        "initial_episode_seeds": initial_episode_seeds,
        "episode_seed_streams": {
            "scheme": ("legacy_training_pool_order" if legacy_seed_compat else
                       "disjoint_registered_pool_partitions_for_v4_training_seeds" if
                       args.train_seed in V4_TRAIN_SEEDS else
                       "domain_separated_deterministic_registered_pool_permutation"),
            "workers": [{"worker_index": worker,
                         "initial_episode_seed": initial_episode_seeds[worker],
                         "subsequent_seeds": subsequent_episode_seed_streams[worker]}
                        for worker in range(len(episode_seed_streams))],
        },
        "split_version": SPLIT_VERSION,
        "training_split": registered_training_split,
        "evaluation_seed_splits": {name: list(SPLIT_SEEDS[name]) for name in NAMED_SPLITS},
        "evaluation_split_usage": {name: SPLIT_USAGE[name] for name in NAMED_SPLITS},
        "scenario": str(scenario),
        "scenario_sha256": sha256_file(scenario),
        "reward_variant": args.reward,
        "obs_profile": args.obs_profile,
        "frame_stack": int(args.frame_stack),
        "edge_shield": bool(args.edge_shield),
        "opponent_pool": args.opponent_pool,
        "us_pack": args.us_pack,
        "them_pack": args.them_pack,
        "them_pack_pool": args.them_pack_pool,
        "rig_us": args.rig_us,
        "rig_them": args.rig_them,
        "dr": args.dr,
        "dr_buckets": args.dr_buckets,
        "start_phase": args.start_phase,
        "random_start_prob": float(args.random_start_prob or 0.0),
        "init_model": str(init_model_path) if init_model_path is not None else None,
        "net_arch": net_arch,
        "ent_coef_override": args.ent_coef,
        "learning_rate_override": args.learning_rate,
        "lr_schedule": args.lr_schedule,
        "lr_min": args.lr_min,
        "target_kl_override": args.target_kl,
        "clip_range_override": args.clip_range,
        "gamma_override": args.gamma,
        "gae_lambda_override": args.gae_lambda,
        "n_steps_override": args.n_steps,
        "batch_size_override": args.batch_size,
        "n_epochs_override": args.n_epochs,
        "vec_norm_reward": bool(args.vec_norm_reward),
        "critic_warmup_steps": int(args.critic_warmup_steps),
        "critic_warmup_lr": args.critic_warmup_lr,
        "max_policy_ticks": args.max_policy_ticks,
        "cli_dll": str(cli_dll),
        "cli_dll_sha256": sha256_file(cli_dll),
        "dotnet_executable": str(Path(dotnet).expanduser().resolve()),
        "monitor_csv": str(monitor_path),
        "progress_csv": str(progress_path),
        "episode_info_fields": list(INFO_LOG_FIELDS),
        "checkpoint_dir": str(checkpoint_dir),
        "checkpoint_interval_transitions": args.checkpoint_interval,
        "checkpoint_callback": {
            "class": "stable_baselines3.common.callbacks.CheckpointCallback",
            "save_freq_env_step_calls": checkpoint_calls,
            "n_envs": args.n_envs,
            "save_freq_divided_by_n_envs": args.n_envs > 1,
            "global_transition_interval": args.checkpoint_interval,
            "name_prefix": CHECKPOINT_NAME_PREFIX,
            "note": "save_freq counts vector env.step() calls; num_timesteps advances by n_envs",
        },
        "logger": {
            "class": "stable_baselines3.common.logger.Logger + CSVOutputFormat",
            "progress_csv": str(progress_path),
            "note": "SB3's default configure_logger installs no writers at verbose=0 "
                    "without tensorboard_log, so the CSV logger is set explicitly",
        },
        "best_model_selection": {
            "uses_eval_callback_mean_reward": False,
            "note": "EvalCallback's default best_model rule ranks by mean episode reward; "
                    "this pilot selects models on referee events in evaluate.py instead",
        },
        "ppo_parameters": {
            "policy": "MlpPolicy",
            "defaults_from_installed_sb3_version": True,
            "seed": args.train_seed,
            "n_envs": args.n_envs,
            "n_steps": n_steps,
        },
        "global_rollout_transitions_per_update": n_steps * args.n_envs,
        "observation": {
            "dimension": stacked_obs_dim,
            "single_frame_dimension": obs_dim,
            "frame_stack": int(args.frame_stack),
            "profile": args.obs_profile,
            "privileged_state": True,
            "fields": (V4_E2E_FIELDS if args.obs_profile == "v4_e2e" else ([
                "target_relative_forward/platform_side",
                "target_relative_left/platform_side",
                "target_x/platform_side",
                "target_y/platform_side",
                "us_forward_speed/vehicle_max_speed",
                "us_yaw_rate/vehicle_max_turn_rate",
                "us_on_platform",
                "target_on_platform",
                "remaining_match_time_ratio",
                "us_x_from_platform_center/platform_half_side",
                "us_y_from_platform_center/platform_half_side",
            ] + ([
                "us_cos_th",
                "us_sin_th",
                "us_dist_to_edge/platform_half_side",
                "us_edge_outward_normal_forward",
                "us_edge_outward_normal_left",
                "them_relative_forward/platform_side",
                "them_relative_left/platform_side",
                "them_relative_vx/vehicle_max_speed",
                "them_relative_vy/vehicle_max_speed",
                "them_on_platform",
                "nearest_debuff_relative_forward/platform_side",
                "nearest_debuff_relative_left/platform_side",
                "nearest_debuff_exists",
                "target_push_outward_forward",
                "target_push_outward_left",
            ] if args.obs_profile in ("v2", "v3_e2e") else []) + ([
                "nearest_mount_point_relative_forward/platform_side",
                "nearest_mount_point_relative_left/platform_side",
                "platform_center_relative_forward/platform_side",
                "platform_center_relative_left/platform_side",
                "us_full_on",
                "us_pitch/(pi/2)",
            ] if args.obs_profile == "v3_e2e" else []))),
            "block_coordinates_are_simulator_ground_truth": True,
        },
        "action": (
            "Box(-1,1)^2 -> normalized v/w scaled in C# by vehicle.MaxSpeed & min(vehicle.MaxTurnRate, 3.0)"
            if args.obs_profile in ("v2", "v3_e2e", "v4_e2e")
            else "Box(-1,1)^2 -> v=action[0] m/s, w=2*action[1] rad/s"
        ),
        "code_identity": code_identity(repo_root),
        "hardware_identity": hardware_identity(),
    }
    config_path = out / "run-config.json"
    config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    csv_logger: Logger | None = None
    try:
        if init_model_path is not None:
            custom_objects: dict[str, object] = {"n_steps": n_steps}
            lr_sched_obj: object | None = None
            if args.learning_rate is not None:
                lr_sched_obj = _build_lr_schedule(args.learning_rate, args.lr_schedule, args.lr_min)
                custom_objects["learning_rate"] = lr_sched_obj
                custom_objects["lr_schedule"] = lr_sched_obj if callable(lr_sched_obj) else (lambda _, v=float(lr_sched_obj): v)
            if args.clip_range is not None:
                custom_objects["clip_range"] = float(args.clip_range)
            if args.gamma is not None:
                custom_objects["gamma"] = float(args.gamma)
            if args.gae_lambda is not None:
                custom_objects["gae_lambda"] = float(args.gae_lambda)
            if args.batch_size is not None:
                custom_objects["batch_size"] = int(args.batch_size)
            if args.n_epochs is not None:
                custom_objects["n_epochs"] = int(args.n_epochs)
            model = PPO.load(init_model_path, env=train_env, seed=args.train_seed,
                             custom_objects=custom_objects)
            loaded_shape = tuple(model.observation_space.shape)
            if loaded_shape != (stacked_obs_dim,):
                raise RuntimeError(
                    f"--init-model observation shape {loaded_shape} does not match "
                    f"obs_profile={args.obs_profile} frame_stack={args.frame_stack} ({stacked_obs_dim},)")
            if args.learning_rate is not None:
                model.learning_rate = lr_sched_obj
                model.lr_schedule = lr_sched_obj if callable(lr_sched_obj) else (lambda _, v=float(lr_sched_obj): v)
            if args.clip_range is not None:
                cr = float(args.clip_range)
                model.clip_range = lambda _, v=cr: v
            if args.ent_coef is not None:
                model.ent_coef = float(args.ent_coef)
            if args.target_kl is not None:
                model.target_kl = float(args.target_kl)
            if args.gamma is not None:
                model.gamma = float(args.gamma)
            if args.gae_lambda is not None:
                model.gae_lambda = float(args.gae_lambda)
            if args.batch_size is not None:
                model.batch_size = int(args.batch_size)
            if args.n_epochs is not None:
                model.n_epochs = int(args.n_epochs)
            model.n_steps = n_steps
        else:
            extra_kwargs: dict[str, object] = {}
            if net_arch is not None:
                extra_kwargs["policy_kwargs"] = {"net_arch": net_arch}
            if args.ent_coef is not None:
                extra_kwargs["ent_coef"] = float(args.ent_coef)
            if args.learning_rate is not None:
                extra_kwargs["learning_rate"] = _build_lr_schedule(args.learning_rate, args.lr_schedule, args.lr_min)
            if args.clip_range is not None:
                extra_kwargs["clip_range"] = float(args.clip_range)
            if args.target_kl is not None:
                extra_kwargs["target_kl"] = float(args.target_kl)
            if args.gamma is not None:
                extra_kwargs["gamma"] = float(args.gamma)
            if args.gae_lambda is not None:
                extra_kwargs["gae_lambda"] = float(args.gae_lambda)
            if args.batch_size is not None:
                extra_kwargs["batch_size"] = int(args.batch_size)
            if args.n_epochs is not None:
                extra_kwargs["n_epochs"] = int(args.n_epochs)
            model = PPO("MlpPolicy", train_env, seed=args.train_seed,
                        n_steps=n_steps, verbose=0, **extra_kwargs)
        if int(model.n_envs) != args.n_envs:
            raise RuntimeError(f"requested {args.n_envs} environments, got n_envs={model.n_envs}")
        csv_logger = Logger(folder=str(out),
                            output_formats=[CSVOutputFormat(str(progress_path))])
        model.set_logger(csv_logger)
        checkpoint_callback = CheckpointCallback(
            save_freq=checkpoint_calls,
            save_path=str(checkpoint_dir),
            name_prefix=CHECKPOINT_NAME_PREFIX,
            verbose=0,
        )
        config["ppo_parameters"].update({
            "n_steps": model.n_steps,
            "batch_size": model.batch_size,
            "n_epochs": model.n_epochs,
            "gamma": model.gamma,
            "gae_lambda": model.gae_lambda,
            "clip_range": float(model.clip_range(1.0)),
            "normalize_advantage": model.normalize_advantage,
            "ent_coef": model.ent_coef,
            "vf_coef": model.vf_coef,
            "max_grad_norm": model.max_grad_norm,
            "learning_rate_initial": float(model.lr_schedule(1.0)),
            "learning_rate_final": float(model.lr_schedule(0.0)),
            "target_kl": model.target_kl,
            "use_sde": model.use_sde,
            "device": str(model.device),
        })
        config["logger"]["log_interval"] = int(getattr(model, "log_interval", 1))
        config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n",
                               encoding="utf-8")
        if int(args.critic_warmup_steps) > 0:
            # 冻结 Actor 参数与 log_std，使用静默 logger 与恒定 lr 热身 Critic（同时预热 VecNormalize 奖励方差）。
            actor_tensors = (
                list(model.policy.mlp_extractor.policy_net.parameters())
                + list(model.policy.action_net.parameters())
                + [model.policy.log_std]
            )
            saved_flags = [p.requires_grad for p in actor_tensors]
            saved_ent = model.ent_coef
            saved_lr_schedule = model.lr_schedule
            warmup_lr = (
                float(args.critic_warmup_lr)
                if args.critic_warmup_lr is not None
                else (float(args.learning_rate) if args.learning_rate is not None else 1.5e-4)
            )
            silent_logger = Logger(folder=None, output_formats=[])
            try:
                model.set_logger(silent_logger)
                model.lr_schedule = lambda _, v=warmup_lr: v
                for p in actor_tensors:
                    p.requires_grad = False
                model.ent_coef = 0.0
                model.learn(total_timesteps=int(args.critic_warmup_steps),
                            progress_bar=False, reset_num_timesteps=True)
            finally:
                for p, flag in zip(actor_tensors, saved_flags):
                    p.requires_grad = flag
                model.ent_coef = saved_ent
                model.lr_schedule = saved_lr_schedule
                model.set_logger(csv_logger)
            # 清零步数与 buffer，使主训练进度、余弦 LR 与 checkpoint 文件名从 0 严格对齐 --steps。
        model.learn(total_timesteps=args.steps, progress_bar=False,
                    callback=checkpoint_callback,
                    reset_num_timesteps=True)
        model.save(out / FINAL_MODEL_STEM)
        if args.vec_norm_reward:
            train_env.save(str(out / "vec_normalize.pkl"))
        train_env.close()  # flush Monitor's episode CSV before counting rows
        csv_logger.close()  # flush the PPO diagnostics CSV
        # Python UTF-8 mode makes SB3 Monitor write portable UTF-8 directly.
        monitor_text = monitor_path.read_text(encoding="utf-8")
        monitor_data = read_monitor_csv(monitor_path)
        fault_values: list[int] = []
        for row in monitor_data["rows"]:
            try:
                fault_values.append(int(row["faults"]))
            except (KeyError, TypeError, ValueError) as exc:
                raise RuntimeError("monitor CSV has a missing or invalid faults value") from exc
        config["faults_total"] = sum(fault_values)
        if config["faults_total"] != 0:
            raise RuntimeError(f"training recorded {config['faults_total']} controller faults")
        config["status"] = "completed"
        config["elapsed_seconds"] = round(time.time() - started, 3)
        config["total_timesteps_trained"] = int(model.num_timesteps)
        config["actual_global_transitions"] = int(model.num_timesteps)
        config["steps_per_second"] = round(model.num_timesteps / config["elapsed_seconds"], 3)
        config["model_zip_sha256"] = sha256_file(out / f"{FINAL_MODEL_STEM}.zip")
        config["episode_log_rows"] = max(0, len(monitor_text.splitlines()) - 2)
        config["checkpoints"] = discover_checkpoints(checkpoint_dir)
        config["checkpoint_count"] = len(config["checkpoints"])
        config["artifact_hashes"] = {
            "final_model": sha256_file(out / f"{FINAL_MODEL_STEM}.zip"),
            "monitor_csv": sha256_file(monitor_path),
            "progress_csv": sha256_file(progress_path),
        }
        config["checkpoint_audit"] = audit_checkpoints(config, out)
        if not config["checkpoint_audit"]["ok"]:
            config["status"] = "failed"
            raise RuntimeError("training artifact audit failed: " +
                               "; ".join(config["checkpoint_audit"]["issues"]))
    except Exception as exc:
        config["status"] = "failed"
        config["elapsed_seconds"] = round(time.time() - started, 3)
        config["error_type"] = type(exc).__name__
        config["error"] = str(exc)
        raise
    finally:
        active_exception = sys.exc_info()[0] is not None
        cleanup_error: Exception | None = None
        try:
            train_env.close()
        except Exception as exc:  # noqa: BLE001 - preserve a final failure record
            config["status"] = "failed"
            config["cleanup_error_type"] = type(exc).__name__
            config["cleanup_error"] = str(exc)
            if not active_exception:
                cleanup_error = exc
        finally:
            if csv_logger is not None:
                try:
                    csv_logger.close()
                except Exception:  # noqa: BLE001 - closing twice must never mask the real error
                    pass
            config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n",
                                   encoding="utf-8")
        if cleanup_error is not None:
            raise cleanup_error
    print(json.dumps(config, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
