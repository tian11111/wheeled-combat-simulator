#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Gymnasium environment for the MuJoCo SCORE_BLOCK privileged-state pilot."""

from __future__ import annotations

import json
import shutil
import subprocess
from pathlib import Path
from typing import Any, Optional

import gymnasium as gym
import numpy as np

#: Mirrors ``RlEnvCommand.MaxPolicyTicks``: the strategy phase is capped there.
MAX_POLICY_TICKS = 2400


#: Supported observation profiles and their exact flattened lengths.
OBSERVATION_DIMS = {"v1": 11, "v2": 26, "v3_e2e": 32, "v4_e2e": 42}
#: Supported reward variants.
REWARD_VARIANTS = ("v4", "aggression-v1", "aggression-v2", "aggression-v3", "combat-v1", "e2e-v1", "e2e-v2", "e2e-v3")


class ObservationStacker:
    """Deterministic FIFO frame stacker shared by training, evaluation, and desktop runner.

    ``reset(obs)`` tiles the initial frame across all slots; ``push(obs)`` drops the
    oldest frame and appends ``obs`` at the tail. When ``frame_stack == 1``, returns
    a float32 view/array with zero stacking overhead.
    """

    def __init__(self, obs_dim: int, frame_stack: int = 1):
        if obs_dim <= 0:
            raise ValueError(f"obs_dim must be positive, got {obs_dim}")
        if frame_stack < 1:
            raise ValueError(f"frame_stack must be >= 1, got {frame_stack}")
        self.obs_dim = int(obs_dim)
        self.frame_stack = int(frame_stack)
        self._buf = np.zeros((self.frame_stack, self.obs_dim), dtype=np.float32)
        self._initialized = False

    def clear(self) -> None:
        self._buf.fill(0.0)
        self._initialized = False

    def reset(self, obs: np.ndarray) -> np.ndarray:
        frame = np.asarray(obs, dtype=np.float32)
        if frame.shape != (self.obs_dim,) or not np.isfinite(frame).all():
            raise RuntimeError(f"expected {self.obs_dim} finite values, got shape {frame.shape}")
        if self.frame_stack == 1:
            self._initialized = True
            return frame.copy()
        self._buf[:] = frame[None, :]
        self._initialized = True
        return self._buf.reshape(-1).copy()

    def push(self, obs: np.ndarray) -> np.ndarray:
        if not self._initialized:
            return self.reset(obs)
        frame = np.asarray(obs, dtype=np.float32)
        if frame.shape != (self.obs_dim,) or not np.isfinite(frame).all():
            raise RuntimeError(f"expected {self.obs_dim} finite values, got shape {frame.shape}")
        if self.frame_stack == 1:
            return frame.copy()
        self._buf[:-1] = self._buf[1:]
        self._buf[-1] = frame
        return self._buf.reshape(-1).copy()
#: Supported episode start phases.
START_PHASES = ("score_block", "t0")
#: Supported domain-randomization modes for rl-env.
DR_MODES = ("off", "mild", "heavy", "mixed")


#: Portable-SDK install locations, newest first. Only existing files are used.
_PORTABLE_DOTNET_CANDIDATES = (
    "AppData/Local/Programs/robot-simulator-dotnet/dotnet.exe",
    "AppData/Local/Temp/robot-simulator-dotnet-sdk/dotnet.exe",
)


def resolve_dotnet_executable(override: str | None = None) -> str:
    """Resolve the dotnet executable: explicit override, then PATH, then portable SDK.

    Every branch must yield an existing file: returning a stale path only moves the
    failure into ``subprocess.Popen`` and hides the real cause, so a missing dotnet
    raises ``FileNotFoundError`` naming both ways out.
    """
    executable = shutil.which(override or "dotnet")
    if executable:
        return executable
    if override:
        candidate = Path(override).expanduser()
        if candidate.is_file():
            return str(candidate.resolve())
        raise FileNotFoundError(f"dotnet executable not found at --dotnet {candidate}")
    home = Path.home()
    for relative in _PORTABLE_DOTNET_CANDIDATES:
        candidate = home / relative
        if candidate.is_file():
            return str(candidate)
    raise FileNotFoundError(
        "dotnet executable not found: pass --dotnet <path> "
        f"(portable SDK: {home / _PORTABLE_DOTNET_CANDIDATES[0]}) or put dotnet on PATH")


class ScoreBlockEnv(gym.Env):
    """Wrap the persistent ``rl-env`` JSONL process as a Gymnasium Env.

    The eleven-value observation includes simulator ground-truth block coordinates;
    this is privileged training state and is not a real-robot sensor policy.
    """

    metadata = {"render_modes": []}

    def __init__(self, dotnet_exe: str, cli_dll: str, scenario_path: str,
                 duration: float = 120.0, seed_pool: Optional[list[int]] = None,
                 initial_episode_seed: Optional[int] = None,
                 max_policy_ticks: int = MAX_POLICY_TICKS, trace: bool = False,
                 reward: str = "v4", obs_profile: str = "v1",
                 edge_shield: bool = False, opponent_pool: Optional[str] = None,
                 us_pack: Optional[str] = None, them_pack: Optional[str] = None,
                 them_pack_pool: Optional[str] = None,
                 dr: str = "off", dr_buckets: int = 0,
                 start_phase: str = "score_block", random_start_prob: float = 0.0,
                 frame_stack: int = 1,
                 rig_us: Optional[str] = None, rig_them: Optional[str] = None):
        super().__init__()
        if seed_pool is not None and not seed_pool:
            raise ValueError("seed_pool must contain at least one seed")
        #: Opt-in diagnostic trace. Off by default so training/evaluation requests
        #: (and therefore the rl-env response shape) stay byte-identical.
        self._trace = bool(trace)
        self._dotnet = str(dotnet_exe)
        self._cli = str(cli_dll)
        self._scenario = str(scenario_path)
        self._duration = float(duration)
        self._seed_pool = list(seed_pool) if seed_pool is not None else [42]
        self._pool_idx = 0
        self._initial_episode_seed = (None if initial_episode_seed is None
                                      else int(initial_episode_seed))
        self._initial_episode_seed_pending = initial_episode_seed is not None
        self._max_policy_ticks = int(max_policy_ticks)
        if self._duration <= 0 or self._max_policy_ticks <= 0:
            raise ValueError("duration and max_policy_ticks must be positive")
        self._obs_profile = str(obs_profile)
        if self._obs_profile not in OBSERVATION_DIMS:
            raise ValueError(f"unknown obs_profile: {self._obs_profile!r}")
        self._obs_dim = OBSERVATION_DIMS[self._obs_profile]
        self._frame_stack = int(frame_stack)
        if self._frame_stack < 1:
            raise ValueError(f"frame_stack must be >= 1, got {self._frame_stack}")
        self._stacker = ObservationStacker(self._obs_dim, self._frame_stack)
        self._edge_shield = bool(edge_shield)
        self._opponent_pool = opponent_pool
        self._us_pack = us_pack
        self._them_pack = them_pack
        self._them_pack_pool = them_pack_pool
        self._rig_us = rig_us
        self._rig_them = rig_them
        self._dr = str(dr)
        if self._dr not in DR_MODES:
            raise ValueError(f"unknown dr mode: {self._dr!r}")
        self._dr_buckets = int(dr_buckets)
        if self._dr_buckets < 0:
            raise ValueError("dr_buckets must be non-negative")
        self._start_phase = str(start_phase)
        if self._start_phase not in START_PHASES:
            raise ValueError(f"unknown start_phase: {self._start_phase!r}")
        self._random_start_prob = float(random_start_prob)
        if not (0.0 <= self._random_start_prob <= 1.0):
            raise ValueError("random_start_prob must be in [0.0, 1.0]")
        self.action_space = gym.spaces.Box(low=-1.0, high=1.0, shape=(2,), dtype=np.float32)
        self.observation_space = gym.spaces.Box(
            low=-1.0, high=1.0, shape=(self._obs_dim * self._frame_stack,), dtype=np.float32)
        self._reward = str(reward)
        if self._reward not in REWARD_VARIANTS:
            raise ValueError(f"unknown reward variant: {self._reward!r}")
        cmd = [self._dotnet, self._cli, "rl-env", "--scenario", self._scenario,
               "--duration", str(self._duration)]
        if self._reward != "v4":
            # 默认 v4 不加参数: 既有训练/评测的 rl-env 启动命令与 wire 保持逐字节一致。
            cmd += ["--reward", self._reward]
        if self._obs_profile != "v1":
            cmd += ["--obs-profile", self._obs_profile]
        if self._start_phase != "score_block":
            cmd += ["--start-phase", self._start_phase]
        if self._random_start_prob > 0.0:
            cmd += ["--random-start-prob", str(self._random_start_prob)]
        if self._edge_shield:
            cmd.append("--edge-shield")
        if self._opponent_pool:
            cmd += ["--opponent-pool", str(self._opponent_pool)]
        if self._us_pack:
            cmd += ["--us-pack", str(self._us_pack)]
        if self._them_pack:
            cmd += ["--them-pack", str(self._them_pack)]
        if self._them_pack_pool:
            cmd += ["--them-pack-pool", str(self._them_pack_pool)]
        if self._rig_us:
            cmd += ["--rig-us", str(self._rig_us)]
        if self._rig_them:
            cmd += ["--rig-them", str(self._rig_them)]
        if self._dr != "off":
            cmd += ["--dr", self._dr]
        if self._dr_buckets > 0:
            cmd += ["--dr-buckets", str(self._dr_buckets)]
        if self._max_policy_ticks != MAX_POLICY_TICKS:
            cmd += ["--max-policy-ticks", str(self._max_policy_ticks)]
        self._proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            # CLI stdout is the JSONL protocol. Inherit stderr so diagnostics remain visible.
            stderr=None, text=True, encoding="utf-8", errors="replace",
            bufsize=1, cwd=self._repo_root())
        self._last_info: dict[str, Any] = {}
        self._closed = False

    @staticmethod
    def _repo_root() -> str:
        return str(Path(__file__).resolve().parents[2])

    def _send(self, payload: dict[str, Any]) -> dict[str, Any]:
        if self._closed:
            raise RuntimeError("rl-env bridge is closed")
        if self._proc.stdin is None or self._proc.stdout is None:
            raise RuntimeError("rl-env bridge pipes are unavailable")
        try:
            self._proc.stdin.write(json.dumps(payload, separators=(",", ":")) + "\n")
            self._proc.stdin.flush()
            line = self._proc.stdout.readline()
        except (BrokenPipeError, OSError, ValueError) as exc:
            raise RuntimeError(f"rl-env bridge I/O failed: {exc}") from exc
        if not line:
            code = self._proc.poll()
            raise RuntimeError(f"rl-env bridge exited without a response (exit code {code})")
        try:
            reply = json.loads(line)
        except json.JSONDecodeError as exc:
            raise RuntimeError(f"rl-env returned invalid JSONL: {exc}") from exc
        if not isinstance(reply, dict):
            raise RuntimeError("rl-env response must be a JSON object")
        if reply.get("type") == "error":
            raise RuntimeError(f"rl-env error: {reply.get('message', 'unspecified error')}")
        return reply

    def _observation(self, reply: dict[str, Any]) -> np.ndarray:
        try:
            obs = np.asarray(reply["obs"], dtype=np.float32)
        except (KeyError, TypeError, ValueError) as exc:
            raise RuntimeError("rl-env response is missing a valid observation") from exc
        if obs.shape != (self._obs_dim,) or not np.isfinite(obs).all():
            raise RuntimeError(
                f"rl-env observation must be {self._obs_dim} finite values, got shape {obs.shape}")
        return obs

    @staticmethod
    def _info(reply: dict[str, Any]) -> dict[str, Any]:
        info = reply.get("info", {})
        if not isinstance(info, dict):
            raise RuntimeError("rl-env response info must be an object")
        return info

    def _next_seed(self) -> int:
        seed = self._seed_pool[self._pool_idx % len(self._seed_pool)]
        self._pool_idx += 1
        return seed

    def reset(self, *, seed: Optional[int] = None, options: Optional[dict] = None):
        super().reset(seed=seed)
        if self._initial_episode_seed_pending:
            chosen = self._initial_episode_seed
            self._initial_episode_seed_pending = False
        else:
            chosen = int(seed) if seed is not None else self._next_seed()
        assert chosen is not None
        request: dict[str, Any] = {"op": "reset", "seed": chosen}
        if self._trace:
            request["trace"] = True
        reply = self._send(request)
        if reply.get("type") != "reset":
            raise RuntimeError(f"expected reset response, got {reply.get('type')!r}")
        raw_obs = self._observation(reply)
        obs = self._stacker.reset(raw_obs)
        self._last_info = self._info(reply)
        return obs, {"seed": chosen, **self._last_info}

    def step(self, action):
        action_array = np.asarray(action, dtype=np.float32)
        if action_array.shape != (2,) or not np.isfinite(action_array).all():
            raise ValueError("action must contain two finite values")
        v = float(np.clip(action_array[0], -1.0, 1.0))
        if self._obs_profile in ("v2", "v3_e2e", "v4_e2e"):
            # v2 / v3_e2e / v4_e2e send normalized [-1, 1] commands; C# scales by vehicle MaxSpeed / TurnRate.
            w = float(np.clip(action_array[1], -1.0, 1.0))
        else:
            w = float(np.clip(action_array[1], -1.0, 1.0)) * 2.0
        return self._unpack_step(self._send({"op": "step", "v": v, "w": w}))

    def step_fsm(self):
        """Advance one tick with the built-in FSM driving both robots.

        Evaluation-only baseline path: it never accepts a policy action, so the
        FSM and the policy can be compared from the same seed and the same first
        ``SCORE_BLOCK`` entry produced by :meth:`reset`.
        """
        if self._closed:
            raise RuntimeError("rl-env bridge is closed")
        return self._unpack_step(self._send({"op": "step_fsm"}))

    def _unpack_step(self, reply: dict[str, Any]):
        if reply.get("type") != "step":
            raise RuntimeError(f"expected step response, got {reply.get('type')!r}")
        try:
            reward = float(reply["reward"])
            terminated = reply["terminated"]
            truncated = reply["truncated"]
        except (KeyError, TypeError, ValueError) as exc:
            raise RuntimeError("rl-env step response is incomplete") from exc
        if not np.isfinite(reward) or not isinstance(terminated, bool) or not isinstance(truncated, bool):
            raise RuntimeError("rl-env returned invalid reward or termination flags")
        self._last_info = self._info(reply)
        raw_obs = self._observation(reply)
        return self._stacker.push(raw_obs), reward, terminated, truncated, self._last_info

    def export_replay(self, path: str | Path, *, post_ticks: int = 0) -> dict[str, Any]:
        """Export the current episode as a standard ``sim-replay-v1`` ReplayFile."""
        reply = self._send({
            "op": "export_replay",
            "path": str(Path(path).expanduser().resolve()),
            "post_ticks": int(post_ticks),
        })
        if reply.get("type") != "replay_exported":
            raise RuntimeError(f"expected replay_exported response, got {reply.get('type')!r}")
        return reply

    def close(self):
        if self._closed:
            return
        self._closed = True
        try:
            if self._proc.poll() is None and self._proc.stdin is not None:
                self._proc.stdin.write('{"op":"close"}\n')
                self._proc.stdin.flush()
                self._proc.wait(timeout=30)
        except (BrokenPipeError, OSError, ValueError, subprocess.TimeoutExpired):
            if self._proc.poll() is None:
                self._proc.terminate()
                try:
                    self._proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self._proc.kill()
                    self._proc.wait()
        finally:
            for stream in (self._proc.stdin, self._proc.stdout):
                if stream is not None:
                    try:
                        stream.close()
                    except (OSError, ValueError):
                        # The child may already have exited while a request was
                        # in flight. Closing a broken Windows pipe must not mask
                        # that original bridge error.
                        pass

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, traceback):
        self.close()
