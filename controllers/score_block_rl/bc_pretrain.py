#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Collect built-in FSM demos on the training pool and pretrain an SB3 PPO policy via BC."""

from __future__ import annotations

import argparse
import copy
import json
import math
import time
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import gymnasium as gym
import numpy as np
import torch
from torch import nn
from torch.utils.data import DataLoader, TensorDataset
from stable_baselines3 import PPO

from gym_env import DR_MODES, OBSERVATION_DIMS, REWARD_VARIANTS, START_PHASES, ScoreBlockEnv, resolve_dotnet_executable
from splits import TRAIN_EPISODE_SEEDS
from train_artifacts import sha256_file
from train_config import TRAIN_SEED


def _parse_net_arch(raw: str) -> list[int]:
    sizes = [int(item.strip()) for item in raw.split(",") if item.strip()]
    if not sizes or any(size <= 0 for size in sizes):
        raise ValueError("--net-arch must be positive comma-separated integers")
    return sizes


def _hybrid_teacher_action(
    obs: np.ndarray,
    teacher_v2: PPO,
    off_ticks: int,
    post_mount_ticks: int,
) -> tuple[np.ndarray, int, int, bool]:
    """3-phase Markov Hybrid Teacher: mount -> reverse into center -> DR-PPO v2 block pushing."""
    full_on = float(obs[30]) >= 0.5
    if not full_on:
        off_ticks += 1
        post_mount_ticks = 0
        if off_ticks > 120 and (off_ticks - 120) % 40 < 12:
            return np.asarray([0.45, 0.6], dtype=np.float32), off_ticks, post_mount_ticks, True
        mf, ml = float(obs[26]), float(obs[27])
        edge_nx, edge_ny = float(obs[14]), float(obs[15])
        near_lip = math.hypot(mf, ml) <= 0.04 or float(obs[6]) >= 0.5
        if near_lip and math.hypot(edge_nx, edge_ny) > 0.1:
            # Perpendicular to the 6 cm step wall: nose along outward normal => tail strictly inward.
            err = math.atan2(edge_ny, edge_nx)
            if abs(err) > 0.45:
                return np.asarray([0.0, float(np.clip(err * 1.1, -0.65, 0.65))], dtype=np.float32), off_ticks, post_mount_ticks, True
            return np.asarray([-0.95, float(np.clip(err * 1.2, -0.40, 0.40))], dtype=np.float32), off_ticks, post_mount_ticks, True
        err = math.atan2(-ml, -mf)
        if abs(err) > 0.16:
            return np.asarray([0.0, float(np.clip(err * 1.1, -0.65, 0.65))], dtype=np.float32), off_ticks, post_mount_ticks, True
        return np.asarray([-0.92, float(np.clip(err * 1.4, -0.45, 0.45))], dtype=np.float32), off_ticks, post_mount_ticks, True

    off_ticks = 0
    if float(obs[13]) < 0.32 and math.hypot(float(obs[0]), float(obs[1])) * 2.4 > 0.42 and post_mount_ticks < 35:
        post_mount_ticks += 1
        err_c = math.atan2(-float(obs[29]), -float(obs[28]))
        return np.asarray([-0.90, float(np.clip(err_c * 1.3, -0.60, 0.60))], dtype=np.float32), off_ticks, post_mount_ticks, True

    action, _ = teacher_v2.predict(np.asarray(obs[:26], dtype=np.float32), deterministic=True)
    return np.asarray(action, dtype=np.float32), off_ticks, post_mount_ticks, False


def _collect_chunk(args_dict: dict[str, object]) -> list[dict[str, object]]:
    seeds: list[int] = list(args_dict["seeds"])  # type: ignore[arg-type]
    max_speed = float(args_dict["max_speed"])
    max_turn = float(args_dict["max_turn"])
    gamma = float(args_dict["gamma"])
    teacher_path = args_dict.get("teacher_v2_model")
    teacher_v2: PPO | None = None
    if teacher_path:
        torch.set_num_threads(1)
        teacher_v2 = PPO.load(str(teacher_path), device="cpu")
    results: list[dict[str, object]] = []

    with ScoreBlockEnv(
        str(args_dict["dotnet"]),
        str(args_dict["cli_dll"]),
        str(args_dict["scenario"]),
        duration=120.0,
        seed_pool=seeds,
        max_policy_ticks=int(args_dict["max_policy_ticks"]),
        trace=(teacher_v2 is None),
        reward=str(args_dict["reward"]),
        obs_profile=str(args_dict["obs_profile"]),
        edge_shield=bool(args_dict["edge_shield"]),
        opponent_pool=args_dict["opponent_pool"],  # type: ignore[arg-type]
        us_pack=args_dict["us_pack"],  # type: ignore[arg-type]
        them_pack=args_dict["them_pack"],  # type: ignore[arg-type]
        dr=str(args_dict.get("dr", "off")),
        dr_buckets=int(args_dict.get("dr_buckets", 0)),
        start_phase=str(args_dict.get("start_phase", "score_block")),
        random_start_prob=float(args_dict.get("random_start_prob", 0.0)),
    ) as env:
        for seed in seeds:
            obs, info = env.reset(seed=seed)
            if info.get("no_score_block"):
                results.append({
                    "seed": seed,
                    "no_score_block": True,
                    "opponent_controller": info.get("opponent_controller", "builtin"),
                })
                continue

            ep_obs: list[np.ndarray] = []
            ep_act: list[np.ndarray] = []
            ep_rew: list[float] = []
            ep_mc: list[bool] = []
            keep_mask: list[bool] = []
            locked_target = int(info.get("target_index", -1))
            init_us = (info.get("trace") or {}).get("us") or {}
            pre_state = init_us.get("fsm_state")
            pre_target_idx = int(init_us.get("score_target_index", -1))
            all_states = bool(args_dict["all_states"])
            off_ticks = 0
            post_mount_ticks = 0
            last_info = info
            total_reward = 0.0
            for _ in range(int(args_dict["max_policy_ticks"])):
                if teacher_v2 is not None:
                    act, off_ticks, post_mount_ticks, is_mc = _hybrid_teacher_action(
                        obs, teacher_v2, off_ticks, post_mount_ticks)
                    next_obs, reward, terminated, truncated, step_info = env.step(act)
                    ep_obs.append(np.asarray(obs, dtype=np.float32))
                    ep_act.append(np.clip(act, -1.0, 1.0).astype(np.float32))
                    ep_rew.append(float(reward))
                    ep_mc.append(is_mc)
                    keep_mask.append(True)
                else:
                    next_obs, reward, terminated, truncated, step_info = env.step_fsm()
                    trace_us = (step_info.get("trace") or {}).get("us") or {}
                    fsm_v = float(trace_us.get("v", 0.0))
                    fsm_w = float(trace_us.get("w", 0.0))
                    norm_v = float(np.clip(fsm_v / max_speed, -1.0, 1.0))
                    norm_w = float(np.clip(fsm_w / max_turn, -1.0, 1.0))
                    ep_obs.append(np.asarray(obs, dtype=np.float32))
                    ep_act.append(np.asarray([norm_v, norm_w], dtype=np.float32))
                    ep_rew.append(float(reward))
                    ep_mc.append(False)
                    keep_mask.append(all_states or (pre_state == "SCORE_BLOCK" and pre_target_idx == locked_target))
                    pre_state = trace_us.get("fsm_state")
                    pre_target_idx = int(trace_us.get("score_target_index", -1))
                total_reward += float(reward)
                obs = next_obs
                last_info = step_info
                if terminated or truncated:
                    break

            returns = np.zeros(len(ep_rew), dtype=np.float32)
            running = 0.0
            for idx in range(len(ep_rew) - 1, -1, -1):
                running = ep_rew[idx] + gamma * running
                returns[idx] = running

            mask = np.asarray(keep_mask, dtype=bool)
            raw_count = len(ep_rew)
            if mask.any():
                kept_obs = np.stack(ep_obs, axis=0)[mask]
                kept_act = np.stack(ep_act, axis=0)[mask]
                kept_ret = returns[mask]
                kept_mc = np.asarray(ep_mc, dtype=bool)[mask]
            else:
                kept_obs = np.zeros((0, len(obs)), dtype=np.float32)
                kept_act = np.zeros((0, 2), dtype=np.float32)
                kept_ret = np.zeros((0,), dtype=np.float32)
                kept_mc = np.zeros((0,), dtype=bool)

            results.append({
                "seed": seed,
                "no_score_block": False,
                "opponent_controller": last_info.get("opponent_controller", "builtin"),
                "us_block_scores": int(last_info.get("us_block_scores", 0)),
                "us_drops": int(last_info.get("us_drops", 0)),
                "us_debuff_pushes": int(last_info.get("us_debuff_pushes", 0)),
                "mounted_ever": bool(last_info.get("mounted_ever", False)),
                "center_reached": bool(last_info.get("center_reached", False)),
                "policy_ticks": int(last_info.get("policy_ticks", raw_count)),
                "raw_transitions": raw_count,
                "total_reward": float(total_reward),
                "obs": kept_obs,
                "act": kept_act,
                "ret": kept_ret,
                "mc": kept_mc,
            })
    return results


class _DummyBoxEnv(gym.Env):
    metadata = {"render_modes": []}

    def __init__(self, obs_dim: int):
        super().__init__()
        self.observation_space = gym.spaces.Box(low=-1.0, high=1.0, shape=(obs_dim,), dtype=np.float32)
        self.action_space = gym.spaces.Box(low=-1.0, high=1.0, shape=(2,), dtype=np.float32)

    def reset(self, *, seed=None, options=None):
        super().reset(seed=seed)
        return np.zeros(self.observation_space.shape, dtype=np.float32), {}

    def step(self, action):
        return np.zeros(self.observation_space.shape, dtype=np.float32), 0.0, True, False, {}


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--scenario", required=True)
    parser.add_argument("--dotnet", default=None)
    parser.add_argument("--cli-dll", default="tmp/rl-cli-release/Sim.Cli.dll")
    parser.add_argument("--episodes", type=int, default=200)
    parser.add_argument("--workers", type=int, default=16)
    parser.add_argument("--max-policy-ticks", type=int, default=1800)
    parser.add_argument("--obs-profile", default="v2", choices=sorted(OBSERVATION_DIMS.keys()))
    parser.add_argument("--edge-shield", action="store_true")
    parser.add_argument("--opponent-pool", default="builtin,aggressor,rusher,guardian")
    parser.add_argument("--us-pack", default=None)
    parser.add_argument("--them-pack", default=None)
    parser.add_argument("--dr", default="off", choices=list(DR_MODES))
    parser.add_argument("--dr-buckets", type=int, default=0)
    parser.add_argument("--start-phase", default="score_block", choices=list(START_PHASES))
    parser.add_argument("--random-start-prob", type=float, default=0.0)
    parser.add_argument("--teacher-v2-model", default=None)
    parser.add_argument("--reward", default="combat-v1", choices=list(REWARD_VARIANTS))
    parser.add_argument("--net-arch", default="128,128")
    parser.add_argument("--epochs", type=int, default=30)
    parser.add_argument("--batch-size", type=int, default=256)
    parser.add_argument("--lr", type=float, default=1e-3)
    parser.add_argument("--gamma", type=float, default=0.99)
    parser.add_argument("--score-weight", type=float, default=3.0)
    parser.add_argument("--init-std", type=float, default=0.25)
    parser.add_argument("--keep-drops", action="store_true")
    parser.add_argument("--all-states", action="store_true")
    parser.add_argument("--seed", type=int, default=20261227)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()

    repo_root = Path(__file__).resolve().parents[2]
    out = Path(args.out).expanduser().resolve()
    out.mkdir(parents=True, exist_ok=True)
    scenario = Path(args.scenario)
    if not scenario.is_absolute():
        scenario = repo_root / scenario
    scenario = scenario.resolve()
    cli_dll = Path(args.cli_dll)
    if not cli_dll.is_absolute():
        cli_dll = repo_root / cli_dll
    cli_dll = cli_dll.resolve()
    dotnet = resolve_dotnet_executable(args.dotnet)

    teacher_v2_model: str | None = None
    if args.teacher_v2_model:
        tp = Path(args.teacher_v2_model).expanduser()
        if not tp.is_absolute():
            tp = repo_root / tp
        tp = tp.resolve()
        if not tp.is_file():
            raise FileNotFoundError(f"--teacher-v2-model not found: {tp}")
        teacher_v2_model = str(tp)

    scenario_data = json.loads(scenario.read_text(encoding="utf-8"))
    us_profile = (scenario_data.get("vehicles") or {}).get("us") or {}
    max_speed = float(us_profile.get("maxSpeed") or 1.5)
    if max_speed <= 0:
        max_speed = 1.5
    raw_max_turn = float(us_profile.get("maxTurnRate") or 4.0)
    max_turn = min(raw_max_turn if raw_max_turn > 0 else 4.0, 3.0)
    obs_dim = OBSERVATION_DIMS[args.obs_profile]
    net_arch = _parse_net_arch(args.net_arch)

    pool = sorted(TRAIN_EPISODE_SEEDS - {TRAIN_SEED})
    if args.episodes > len(pool):
        raise ValueError(f"--episodes {args.episodes} exceeds training pool size {len(pool)}")
    seeds = pool[:args.episodes]
    workers = max(1, min(args.workers, len(seeds)))
    chunks = [seeds[i::workers] for i in range(workers)]

    t0 = time.time()
    print(f"Collecting {len(seeds)} FSM demos with {workers} workers (max_speed={max_speed}, max_turn={max_turn})...", flush=True)
    tasks = [
        {
            "dotnet": dotnet,
            "cli_dll": str(cli_dll),
            "scenario": str(scenario),
            "seeds": chunk,
            "max_policy_ticks": args.max_policy_ticks,
            "obs_profile": args.obs_profile,
            "edge_shield": bool(args.edge_shield),
            "opponent_pool": args.opponent_pool,
            "us_pack": args.us_pack,
            "them_pack": args.them_pack,
            "dr": args.dr,
            "dr_buckets": args.dr_buckets,
            "start_phase": args.start_phase,
            "random_start_prob": args.random_start_prob,
            "teacher_v2_model": teacher_v2_model,
            "reward": args.reward,
            "gamma": args.gamma,
            "max_speed": max_speed,
            "max_turn": max_turn,
            "all_states": bool(args.all_states),
        }
        for chunk in chunks
    ]
    episodes: list[dict[str, object]] = []
    with ProcessPoolExecutor(max_workers=workers) as ex:
        for batch in ex.map(_collect_chunk, tasks):
            episodes.extend(batch)
    collect_sec = round(time.time() - t0, 2)

    valid_eps = [ep for ep in episodes if not ep["no_score_block"]]
    no_sb_count = len(episodes) - len(valid_eps)
    total_raw_transitions = sum(int(ep["raw_transitions"]) for ep in valid_eps)
    hybrid_mode = teacher_v2_model is not None
    if hybrid_mode:
        kept_eps = [
            ep for ep in valid_eps
            if bool(ep.get("mounted_ever", False))
            and int(ep["us_drops"]) == 0
            and int(ep["us_debuff_pushes"]) == 0
            and int(ep["us_block_scores"]) >= 1
            and len(ep["ret"]) > 0
        ]
    else:
        kept_eps = [
            ep for ep in valid_eps
            if (args.keep_drops or (int(ep["us_drops"]) == 0 and int(ep["us_debuff_pushes"]) == 0))
            and len(ep["ret"]) > 0
        ]
    filtered_score_block_transitions = sum(len(ep["ret"]) for ep in kept_eps)
    dropped_filtered = len(valid_eps) - len(kept_eps)
    scored_kept = sum(int(ep["us_block_scores"]) > 0 for ep in kept_eps)
    mounted_episodes = sum(bool(ep.get("mounted_ever", False)) for ep in valid_eps)
    center_reached_episodes = sum(bool(ep.get("center_reached", False)) for ep in valid_eps)
    scored_2_episodes = sum(int(ep["us_block_scores"]) >= 2 for ep in valid_eps)
    scored_1_episodes = sum(int(ep["us_block_scores"]) == 1 for ep in valid_eps)
    if not kept_eps:
        raise RuntimeError("no demonstration episodes kept for BC training")

    rng = np.random.default_rng(args.seed)
    order = rng.permutation(len(kept_eps)).tolist()
    val_count = max(1, int(round(0.1 * len(kept_eps))))
    val_idx = set(order[:val_count])

    def _pack(ep_list: list[dict[str, object]]):
        obs_all = np.concatenate([ep["obs"] for ep in ep_list], axis=0).astype(np.float32)  # type: ignore[arg-type]
        act_all = np.concatenate([ep["act"] for ep in ep_list], axis=0).astype(np.float32)  # type: ignore[arg-type]
        ret_all = np.concatenate([ep["ret"] for ep in ep_list], axis=0).astype(np.float32)  # type: ignore[arg-type]
        if hybrid_mode:
            w_chunks = []
            for ep in ep_list:
                ep_w = args.score_weight if int(ep["us_block_scores"]) >= 2 else 1.5
                mc = np.asarray(ep["mc"], dtype=bool)
                w_chunks.append(np.where(mc, ep_w * 2.0, ep_w).astype(np.float32))
            w_all = np.concatenate(w_chunks, axis=0)
        else:
            w_all = np.concatenate([
                np.full(len(ep["ret"]), args.score_weight if int(ep["us_block_scores"]) > 0 else 1.0, dtype=np.float32)  # type: ignore[arg-type]
                for ep in ep_list
            ], axis=0)
        return obs_all, act_all, ret_all, w_all

    train_eps = [ep for i, ep in enumerate(kept_eps) if i not in val_idx]
    val_eps = [ep for i, ep in enumerate(kept_eps) if i in val_idx]
    tr_obs, tr_act, tr_ret, tr_w = _pack(train_eps)
    va_obs, va_act, va_ret, va_w = _pack(val_eps)

    np.savez_compressed(
        out / "bc_dataset.npz",
        train_obs=tr_obs, train_act=tr_act, train_ret=tr_ret, train_w=tr_w,
        val_obs=va_obs, val_act=va_act, val_ret=va_ret, val_w=va_w,
    )

    torch.set_num_threads(4)
    torch.manual_seed(args.seed)
    np.random.seed(args.seed)

    dummy_env = _DummyBoxEnv(obs_dim)
    model = PPO(
        "MlpPolicy",
        dummy_env,
        seed=args.seed,
        policy_kwargs={"net_arch": net_arch},
        learning_rate=1e-4,
        ent_coef=0.0,
        target_kl=0.02,
        verbose=0,
    )
    policy = model.policy
    policy.train()

    actor_params = list(policy.mlp_extractor.policy_net.parameters()) + list(policy.action_net.parameters())
    critic_params = list(policy.mlp_extractor.value_net.parameters()) + list(policy.value_net.parameters())
    actor_opt = torch.optim.Adam(actor_params, lr=args.lr, weight_decay=1e-4)
    critic_opt = torch.optim.Adam(critic_params, lr=args.lr, weight_decay=1e-4)
    actor_sched = torch.optim.lr_scheduler.CosineAnnealingLR(actor_opt, T_max=args.epochs)
    critic_sched = torch.optim.lr_scheduler.CosineAnnealingLR(critic_opt, T_max=args.epochs)
    huber = nn.SmoothL1Loss(reduction="none")

    tr_ds = TensorDataset(
        torch.from_numpy(tr_obs),
        torch.from_numpy(tr_act),
        torch.from_numpy(tr_ret),
        torch.from_numpy(tr_w),
    )
    tr_loader = DataLoader(tr_ds, batch_size=args.batch_size, shuffle=True)
    va_obs_t = torch.from_numpy(va_obs)
    va_act_t = torch.from_numpy(va_act)
    va_ret_t = torch.from_numpy(va_ret)
    va_w_t = torch.from_numpy(va_w)

    t1 = time.time()
    actor_train_mse = 0.0
    critic_train_loss = 0.0
    actor_val_mse = 0.0
    critic_val_loss = 0.0
    best_actor_val = float("inf")
    best_critic_val = float("inf")
    best_actor_epoch = 0
    best_critic_epoch = 0
    best_actor_state = None
    best_critic_state = None
    for epoch in range(1, args.epochs + 1):
        a_sum = 0.0
        c_sum = 0.0
        count = 0
        for bx, ba, br, bw in tr_loader:
            actor_opt.zero_grad()
            pred_a = policy.action_net(policy.mlp_extractor.policy_net(bx))
            loss_a = (((pred_a - ba) ** 2).mean(dim=1) * bw).mean()
            loss_a.backward()
            actor_opt.step()

            critic_opt.zero_grad()
            pred_v = policy.value_net(policy.mlp_extractor.value_net(bx)).squeeze(-1)
            loss_c = (huber(pred_v, br) * bw).mean()
            loss_c.backward()
            critic_opt.step()

            bs = len(bx)
            a_sum += float(loss_a.item()) * bs
            c_sum += float(loss_c.item()) * bs
            count += bs
        actor_sched.step()
        critic_sched.step()
        actor_train_mse = a_sum / max(1, count)
        critic_train_loss = c_sum / max(1, count)

        with torch.no_grad():
            vp_a = policy.action_net(policy.mlp_extractor.policy_net(va_obs_t))
            actor_val_mse = float(((vp_a - va_act_t) ** 2).mean().item())
            vp_v = policy.value_net(policy.mlp_extractor.value_net(va_obs_t)).squeeze(-1)
            critic_val_loss = float(huber(vp_v, va_ret_t).mean().item())
        if actor_val_mse < best_actor_val:
            best_actor_val = actor_val_mse
            best_actor_epoch = epoch
            best_actor_state = (
                copy.deepcopy(policy.mlp_extractor.policy_net.state_dict()),
                copy.deepcopy(policy.action_net.state_dict()),
            )
        if critic_val_loss < best_critic_val:
            best_critic_val = critic_val_loss
            best_critic_epoch = epoch
            best_critic_state = (
                copy.deepcopy(policy.mlp_extractor.value_net.state_dict()),
                copy.deepcopy(policy.value_net.state_dict()),
            )
        if epoch in (1, 5, 10, 15, 20, args.epochs):
            print(f"epoch {epoch:2d}/{args.epochs} | actor_mse train={actor_train_mse:.5f} val={actor_val_mse:.5f} (best={best_actor_val:.5f}@{best_actor_epoch}) | critic_huber train={critic_train_loss:.5f} val={critic_val_loss:.5f} (best={best_critic_val:.5f}@{best_critic_epoch})", flush=True)

    if best_actor_state is not None:
        policy.mlp_extractor.policy_net.load_state_dict(best_actor_state[0])
        policy.action_net.load_state_dict(best_actor_state[1])
    if best_critic_state is not None:
        policy.mlp_extractor.value_net.load_state_dict(best_critic_state[0])
        policy.value_net.load_state_dict(best_critic_state[1])

    with torch.no_grad():
        policy.log_std.data.fill_(math.log(args.init_std))
    policy.eval()

    model_stem = out / "bc_pretrained"
    model.save(model_stem)
    model_zip = out / "bc_pretrained.zip"
    train_sec = round(time.time() - t1, 2)

    by_opp: dict[str, dict[str, int]] = {}
    for ep in valid_eps:
        opp = str(ep["opponent_controller"])
        bucket = by_opp.setdefault(opp, {"episodes": 0, "scored": 0, "drops": 0, "debuffs": 0})
        bucket["episodes"] += 1
        bucket["scored"] += int(int(ep["us_block_scores"]) > 0)
        bucket["drops"] += int(int(ep["us_drops"]) > 0)
        bucket["debuffs"] += int(int(ep["us_debuff_pushes"]) > 0)

    summary = {
        "episodes_requested": args.episodes,
        "no_score_block": no_sb_count,
        "valid_episodes": len(valid_eps),
        "dropped_or_debuff_filtered": dropped_filtered,
        "kept_episodes": len(kept_eps),
        "scored_kept_episodes": scored_kept,
        "train_episodes": len(train_eps),
        "val_episodes": len(val_eps),
        "train_transitions": int(len(tr_obs)),
        "val_transitions": int(len(va_obs)),
        "total_raw_transitions": int(total_raw_transitions),
        "filtered_score_block_transitions": int(filtered_score_block_transitions),
        "all_states": bool(args.all_states),
        "collect_seconds": collect_sec,
        "bc_train_seconds": train_sec,
        "max_speed": max_speed,
        "max_turn": max_turn,
        "net_arch": net_arch,
        "epochs": args.epochs,
        "score_weight": args.score_weight,
        "init_std": args.init_std,
        "dr": args.dr,
        "dr_buckets": args.dr_buckets,
        "start_phase": args.start_phase,
        "random_start_prob": args.random_start_prob,
        "teacher_v2_model": teacher_v2_model,
        "mounted_episodes": mounted_episodes,
        "center_reached_episodes": center_reached_episodes,
        "scored_2_episodes": scored_2_episodes,
        "scored_1_episodes": scored_1_episodes,
        "opponent_pool": args.opponent_pool,
        "us_pack": args.us_pack,
        "them_pack": args.them_pack,
        "actor_train_mse": round(actor_train_mse, 6),
        "actor_val_mse": round(best_actor_val, 6),
        "best_actor_epoch": best_actor_epoch,
        "critic_train_huber": round(critic_train_loss, 6),
        "critic_val_huber": round(best_critic_val, 6),
        "best_critic_epoch": best_critic_epoch,
        "by_opponent": by_opp,
        "model_zip": str(model_zip),
        "model_zip_sha256": sha256_file(model_zip),
    }
    (out / "bc_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
