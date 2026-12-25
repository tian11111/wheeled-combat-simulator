#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""train.py 的 CLI 与 JSON 训练配置文件解析（仅标准库, 可在无 SB3 环境下单测）。

``--config <json>`` 约定 (design.md 批1 §1c):

* 配置字段 = 现有 CLI 参数的 snake_case 形式, 只接受 TRAIN_CONFIG_FIELDS 中的键,
  出现未知键直接报错拒绝 —— 拼写错误绝不静默失效;
* 配置值只作为 argparse 默认值, 显式 CLI 参数永远覆盖配置值;
* 无 ``--config`` 时 ``build_argument_parser({})`` 与历史纯 CLI 解析逐位一致
  (同样的默认值 / required / choices), 既有训练命令行为不变。

解析逻辑单独成模块, 让 Sim.Tests 能在没有 stable-baselines3/gymnasium 的环境里
直接 ``python -c "import train_config"`` 断言解析语义; train.py 是唯一产品消费方。
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

#: 配置文件允许出现的字段 (snake_case, 与 CLI 参数一一对应)。
TRAIN_CONFIG_FIELDS = (
    "steps", "out", "train_seed", "n_envs", "dotnet", "cli_dll", "scenario",
    "reward", "checkpoint_interval",
    "obs_profile", "edge_shield", "opponent_pool", "us_pack", "them_pack", "them_pack_pool",
    "rig_us", "rig_them",
    "dr", "dr_buckets",
    "start_phase", "random_start_prob", "frame_stack",
    "init_model", "net_arch", "ent_coef", "max_policy_ticks",
    "learning_rate", "lr_schedule", "lr_min", "target_kl", "clip_range",
    "gamma", "gae_lambda", "n_steps", "batch_size", "n_epochs",
    "vec_norm_reward", "critic_warmup_steps", "critic_warmup_lr",
)

#: 与 train.py --reward 的 choices 保持一致 (argparse 不校验默认值, 这里显式校验)。
REWARD_CHOICES = ("v4", "aggression-v1", "aggression-v2", "aggression-v3", "combat-v1", "e2e-v1", "e2e-v2", "e2e-v3")
OBS_PROFILE_CHOICES = ("v1", "v2", "v3_e2e", "v4_e2e")
START_PHASE_CHOICES = ("score_block", "t0")
DR_CHOICES = ("off", "mild", "heavy", "mixed")
LR_SCHEDULE_CHOICES = ("constant", "cosine", "linear")

#: 冻结的历史默认值 (单环境 PPO 档), 与 train.py 原常量同值。
TRAIN_SEED = 20260925
CHECKPOINT_INTERVAL_STEPS = 51_200
DEFAULT_STEPS = 500_000
DEFAULT_CLI_DLL = "src/Sim.Cli/bin/Debug/net8.0/Sim.Cli.dll"
DEFAULT_SCENARIO = "scenarios/wushu-ring-2026-mujoco.json"

_INT_FIELDS = ("steps", "train_seed", "n_envs", "checkpoint_interval", "max_policy_ticks", "dr_buckets",
               "frame_stack", "critic_warmup_steps")
_OPT_INT_FIELDS = ("n_steps", "batch_size", "n_epochs")
_STR_FIELDS = ("out", "cli_dll", "scenario", "reward", "obs_profile", "dr", "start_phase", "lr_schedule")
_OPT_STR_FIELDS = ("dotnet", "opponent_pool", "us_pack", "them_pack", "them_pack_pool", "rig_us", "rig_them", "init_model", "net_arch")
_BOOL_FIELDS = ("edge_shield", "vec_norm_reward")
_OPT_FLOAT_FIELDS = ("ent_coef", "learning_rate", "lr_min", "target_kl", "clip_range", "critic_warmup_lr", "random_start_prob", "gamma", "gae_lambda")


def load_train_config(path: Path) -> dict[str, object]:
    """读取并校验训练配置文件, 返回可直接作为 argparse 默认值的字段表。

    ValueError 覆盖所有语义错误 (非法 JSON / 根不是对象 / 未知键 / 类型不符 /
    reward 越域), 由调用方转成 CLI 报错; OSError 保留文件系统原因。
    """
    text = Path(path).read_text(encoding="utf-8")
    try:
        payload = json.loads(text)
    except json.JSONDecodeError as exc:
        raise ValueError(f"不是合法 JSON: {exc}") from exc
    if not isinstance(payload, dict):
        raise ValueError("根节点必须是 JSON 对象")
    unknown = sorted(set(payload) - set(TRAIN_CONFIG_FIELDS))
    if unknown:
        raise ValueError("未知字段 " + ", ".join(repr(key) for key in unknown)
                         + " (允许: " + ", ".join(TRAIN_CONFIG_FIELDS) + ")")
    values: dict[str, object] = {}
    for field, raw in payload.items():
        if field in _INT_FIELDS:
            # JSON 的 true/false 在 Python 里也是 int, 必须排除。
            if isinstance(raw, bool) or not isinstance(raw, int):
                raise ValueError(f"字段 {field!r} 必须是整数, 收到 {type(raw).__name__}")
        elif field in _OPT_INT_FIELDS:
            if raw is not None and (isinstance(raw, bool) or not isinstance(raw, int)):
                raise ValueError(f"字段 {field!r} 必须是整数或 null, 收到 {type(raw).__name__}")
        elif field in _STR_FIELDS:
            if not isinstance(raw, str) or not raw.strip():
                raise ValueError(f"字段 {field!r} 必须是非空字符串")
        elif field in _BOOL_FIELDS:
            if not isinstance(raw, bool):
                raise ValueError(f"字段 {field!r} 必须是布尔值, 收到 {type(raw).__name__}")
        elif field in _OPT_FLOAT_FIELDS:
            if raw is not None and (isinstance(raw, bool) or not isinstance(raw, (int, float))):
                raise ValueError(f"字段 {field!r} 必须是数字或 null, 收到 {type(raw).__name__}")
        elif field in _OPT_STR_FIELDS:
            if raw is not None and not isinstance(raw, str):
                raise ValueError(f"字段 {field!r} 必须是字符串或 null")
        values[field] = raw
    reward = values.get("reward")
    if reward is not None and reward not in REWARD_CHOICES:
        raise ValueError(f"字段 'reward' 必须是 {', '.join(REWARD_CHOICES)} 之一, 收到 {reward!r}")
    obs_profile = values.get("obs_profile")
    if obs_profile is not None and obs_profile not in OBS_PROFILE_CHOICES:
        raise ValueError(
            f"字段 'obs_profile' 必须是 {', '.join(OBS_PROFILE_CHOICES)} 之一, 收到 {obs_profile!r}")
    dr = values.get("dr")
    if dr is not None and dr not in DR_CHOICES:
        raise ValueError(f"字段 'dr' 必须是 {', '.join(DR_CHOICES)} 之一, 收到 {dr!r}")
    dr_buckets = values.get("dr_buckets")
    if dr_buckets is not None and dr_buckets < 0:
        raise ValueError("字段 'dr_buckets' 不能为负数")
    start_phase = values.get("start_phase")
    if start_phase is not None and start_phase not in START_PHASE_CHOICES:
        raise ValueError(
            f"字段 'start_phase' 必须是 {', '.join(START_PHASE_CHOICES)} 之一, 收到 {start_phase!r}")
    rsp = values.get("random_start_prob")
    if rsp is not None and not (0.0 <= float(rsp) <= 1.0):
        raise ValueError("字段 'random_start_prob' 必须在 [0, 1] 之间")
    fs = values.get("frame_stack")
    if fs is not None and fs < 1:
        raise ValueError("字段 'frame_stack' 必须 >= 1")
    cw = values.get("critic_warmup_steps")
    if cw is not None and cw < 0:
        raise ValueError("字段 'critic_warmup_steps' 不能为负数")
    lr_sched = values.get("lr_schedule")
    if lr_sched is not None and lr_sched not in LR_SCHEDULE_CHOICES:
        raise ValueError(f"字段 'lr_schedule' 必须是 {', '.join(LR_SCHEDULE_CHOICES)} 之一, 收到 {lr_sched!r}")
    for key in ("n_steps", "batch_size", "n_epochs"):
        val = values.get(key)
        if val is not None and val < 1:
            raise ValueError(f"字段 {key!r} 必须 >= 1")
    gamma = values.get("gamma")
    if gamma is not None and not (0.0 < float(gamma) <= 1.0):
        raise ValueError("字段 'gamma' 必须在 (0, 1] 之间")
    gae = values.get("gae_lambda")
    if gae is not None and not (0.0 <= float(gae) <= 1.0):
        raise ValueError("字段 'gae_lambda' 必须在 [0, 1] 之间")
    cr = values.get("clip_range")
    if cr is not None and not (0.0 < float(cr) <= 1.0):
        raise ValueError("字段 'clip_range' 必须在 (0, 1] 之间")
    cw_lr = values.get("critic_warmup_lr")
    if cw_lr is not None and not (float(cw_lr) > 0.0):
        raise ValueError("字段 'critic_warmup_lr' 必须 > 0")
    return values


def build_argument_parser(config: dict[str, object] | None = None) -> argparse.ArgumentParser:
    """train.py 完整参数解析器; config 值作为可被显式 CLI 参数覆盖的默认值。"""
    values = dict(config or {})
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", default=None,
                        help="JSON 训练配置文件; 显式 CLI 参数覆盖配置字段")
    parser.add_argument("--steps", type=int, default=values.get("steps", DEFAULT_STEPS))
    if "out" in values:
        # 配置文件给了 out 就不再要求 CLI 必填; 显式 --out 仍然覆盖。
        parser.add_argument("--out", default=values["out"])
    else:
        parser.add_argument("--out", required=True)
    parser.add_argument("--train-seed", type=int, default=values.get("train_seed", TRAIN_SEED))
    parser.add_argument("--n-envs", type=int, default=values.get("n_envs", 1),
                        help="opt-in subprocess environments; 1 preserves the legacy path")
    parser.add_argument("--dotnet", default=values.get("dotnet"))
    parser.add_argument("--cli-dll", default=values.get("cli_dll", DEFAULT_CLI_DLL))
    parser.add_argument("--scenario", default=values.get("scenario", DEFAULT_SCENARIO))
    parser.add_argument("--reward", default=values.get("reward", "v4"),
                        choices=list(REWARD_CHOICES),
                        help="reward variant; v4 (default) keeps the frozen v4 terms byte-identical")
    parser.add_argument("--checkpoint-interval", type=int,
                        default=values.get("checkpoint_interval", CHECKPOINT_INTERVAL_STEPS),
                        help="global transitions between CheckpointCallback snapshots")
    parser.add_argument("--obs-profile", default=values.get("obs_profile", "v1"),
                        choices=list(OBS_PROFILE_CHOICES),
                        help="observation profile: v1 (11-dim legacy) or v2 (26-dim combat)")
    parser.add_argument("--edge-shield", action="store_true",
                        default=bool(values.get("edge_shield", False)),
                        help="enable deterministic platform-edge safety shield for policy actions")
    parser.add_argument("--opponent-pool", default=values.get("opponent_pool"),
                        help="comma-separated built-in opponent styles rotated deterministically by seed")
    parser.add_argument("--us-pack", default=values.get("us_pack"),
                        help="optional vehicle collision pack id for us")
    parser.add_argument("--them-pack", default=values.get("them_pack"),
                        help="optional vehicle collision pack id for them")
    parser.add_argument("--them-pack-pool", default=values.get("them_pack_pool"),
                        help="comma-separated collision pack pool for them (default/none = legacy body)")
    parser.add_argument("--rig-us", default=values.get("rig_us"),
                        help="optional vehicle-rig-v1 id or JSON path for us")
    parser.add_argument("--rig-them", default=values.get("rig_them"),
                        help="optional vehicle-rig-v1 id or JSON path for them")
    parser.add_argument("--frame-stack", type=int, default=values.get("frame_stack", 1),
                        help="number of consecutive observation frames to stack (default: 1)")
    parser.add_argument("--dr", default=values.get("dr", "off"),
                        choices=list(DR_CHOICES),
                        help="domain randomization mode: off|mild|heavy|mixed")
    parser.add_argument("--dr-buckets", type=int, default=values.get("dr_buckets", 0),
                        help="deterministic DR bucket count (0 = per-seed DR)")
    parser.add_argument("--start-phase", default=values.get("start_phase", "score_block"),
                        choices=list(START_PHASE_CHOICES),
                        help="episode start phase: score_block (default) or t0 (end-to-end)")
    parser.add_argument("--random-start-prob", type=float, default=values.get("random_start_prob", 0.0),
                        help="probability in [0,1] of spawning us on a random straight aisle segment in t0")
    parser.add_argument("--init-model", default=values.get("init_model"),
                        help="optional SB3 PPO checkpoint zip to warm-start from")
    parser.add_argument("--net-arch", default=values.get("net_arch"),
                        help="optional comma-separated MLP hidden layer sizes, e.g. 128,128")
    parser.add_argument("--ent-coef", type=float, default=values.get("ent_coef"),
                        help="optional PPO entropy coefficient override")
    parser.add_argument("--max-policy-ticks", type=int,
                        default=values.get("max_policy_ticks", 2400),
                        help="max policy ticks per training episode before truncation (default: 2400)")
    parser.add_argument("--learning-rate", type=float, default=values.get("learning_rate"),
                        help="optional PPO learning rate override")
    parser.add_argument("--lr-schedule", default=values.get("lr_schedule", "constant"),
                        choices=list(LR_SCHEDULE_CHOICES),
                        help="learning rate schedule: constant (default) | cosine | linear")
    parser.add_argument("--lr-min", type=float, default=values.get("lr_min"),
                        help="minimum learning rate for cosine/linear decay")
    parser.add_argument("--target-kl", type=float, default=values.get("target_kl"),
                        help="optional PPO target KL early-stop threshold")
    parser.add_argument("--clip-range", type=float, default=values.get("clip_range"),
                        help="optional PPO clip_range override in (0, 1]")
    parser.add_argument("--gamma", type=float, default=values.get("gamma"),
                        help="optional PPO discount factor override")
    parser.add_argument("--gae-lambda", type=float, default=values.get("gae_lambda"),
                        help="optional PPO GAE lambda override")
    parser.add_argument("--n-steps", type=int, default=values.get("n_steps"),
                        help="optional per-env rollout steps override (bypasses 2048/n_envs default)")
    parser.add_argument("--batch-size", type=int, default=values.get("batch_size"),
                        help="optional PPO minibatch size override")
    parser.add_argument("--n-epochs", type=int, default=values.get("n_epochs"),
                        help="optional PPO epoch count override")
    parser.add_argument("--vec-norm-reward", action="store_true",
                        default=bool(values.get("vec_norm_reward", False)),
                        help="wrap env with VecNormalize(norm_obs=False, norm_reward=True)")
    parser.add_argument("--critic-warmup-steps", type=int,
                        default=values.get("critic_warmup_steps", 0),
                        help="optional steps to train only critic (actor frozen) before PPO updates")
    parser.add_argument("--critic-warmup-lr", type=float,
                        default=values.get("critic_warmup_lr"),
                        help="optional constant learning rate for frozen-actor critic warmup")
    return parser
