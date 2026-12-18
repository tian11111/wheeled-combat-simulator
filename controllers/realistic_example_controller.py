#!/usr/bin/env python3
"""纯感知标杆外部策略 — 严格在 --obs-mode-us realistic 下工作（绝不读取任何上帝真值）。

协议（JSONL stdio）:
  1. 每 tick 从 stdin 读一行观测 JSON（obs）;
  2. 仅消费 rawSensors / sensors、camera（模拟车载相机检测流）、可选 localMotion、
     robot.vehicle（静态自车规格）、timer 与 scores;
  3. 绝不访问 opponent、objects 或 robot.x/y/th/onPlatform/hang;
  4. 向 stdout 输出 {"v": .., "w": .., "requestId": .., "note": ..}。

行为闭环:
  - MOUNT_REVERSE: 灰度低于台面阈值时倒车冲台（兼容 legacy 与 MuJoCo v2 爬坡节奏）;
  - EDGE_GUARD: 任意底盘灰度探到黑边/台外或铲下失落时立刻回拉并向安全侧转向;
  - TRACK_BUFF: 消费 camera.detections，锁定最大面积 buff 能量块，按 offset_x 比例对准并加速推下台;
  - AVOID_DEBUFF: 正前方近距出现 debuff 且无更近 buff 时向反侧绕避;
  - PATROL: 无目标或相机 stale 时平滑巡台扫描。
"""

from __future__ import annotations

import json
import sys
from typing import Any


def clamp(val: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, val))


def read_gray(obs: dict[str, Any]) -> tuple[float, float, float, float]:
    raw = obs.get("rawSensors") or {}
    leg = obs.get("sensors") or {}
    gf = float(raw.get("gray_front", leg.get("gF", 0.0)))
    gb = float(raw.get("gray_rear", leg.get("gB", 0.0)))
    gl = float(raw.get("gray_left", leg.get("gL", 0.0)))
    gr = float(raw.get("gray_right", leg.get("gR", 0.0)))
    return gf, gb, gl, gr


def read_under_ir(obs: dict[str, Any]) -> tuple[float, float]:
    raw = obs.get("rawSensors") or {}
    leg = obs.get("sensors") or {}
    ul = float(raw.get("shovel_under_left", leg.get("uL", 1.0)))
    ur = float(raw.get("shovel_under_right", leg.get("uR", 1.0)))
    return ul, ur


def bbox_area(det: dict[str, Any]) -> float:
    w = max(0.0, float(det.get("bbox_x2", 0.0)) - float(det.get("bbox_x1", 0.0)))
    h = max(0.0, float(det.get("bbox_y2", 0.0)) - float(det.get("bbox_y1", 0.0)))
    return w * h


class RealisticPolicy:
    def __init__(self) -> None:
        self.on_stage_ticks = 0
        self.mount_ticks = 0
        self.edge_recover_ticks = 0
        self.edge_turn_dir = 1.0
        self.patrol_tick = 0
        self.last_buff_dir = 1.0

    def decide(self, obs: dict[str, Any]) -> dict[str, Any]:
        req_id = obs.get("requestId")
        vehicle = (obs.get("robot") or {}).get("vehicle") or {}
        max_v = max(0.25, float(vehicle.get("maxSpeed", 1.5)))
        max_w = max(1.0, float(vehicle.get("maxTurnRate", 4.0)))

        gf, gb, gl, gr = read_gray(obs)
        ul, ur = read_under_ir(obs)
        gray_min = min(gf, gb, gl, gr)
        gray_avg = 0.25 * (gf + gb + gl + gr)

        # 1. 在台下（走道灰度接近 0）：执行倒车登台（开局车尾正对台沿）
        if gray_avg < 240.0 or (gf < 220.0 and gb < 220.0):
            self.on_stage_ticks = 0
            self.edge_recover_ticks = 0
            self.mount_ticks += 1
            # 轻度微偏避免正顶卡死；若持续超时则小幅摆头重对
            if self.mount_ticks % 90 > 75:
                v = 0.25 * max_v
                w = 0.45 * max_w
                note = "登台重对"
            else:
                v = -0.95 * max_v
                # 若左右灰度已有明显差（斜爬），朝高灰度侧微调
                w = clamp((gl - gr) / 600.0, -0.35, 0.35) * max_w
                note = "倒车登台"
            return self._out(v, w, req_id, note, max_v, max_w)

        self.mount_ticks = 0
        self.on_stage_ticks += 1

        # 刚登台前几帧先远离台沿进入台心
        if self.on_stage_ticks <= 10:
            return self._out(-0.55 * max_v, 0.0, req_id, "登台进心", max_v, max_w)

        # 2. 边缘守卫：底盘灰度探到黑边/台外或铲下失落时立刻回拉转向
        front_edge = gf < 460.0 or ul < 0.45 or ur < 0.45
        rear_edge = gb < 420.0
        side_edge = gl < 430.0 or gr < 430.0

        if front_edge:
            self.edge_recover_ticks = 10
            # 左边灰度更低（更靠近台沿）就向右转（w < 0），否则向左转（w > 0）
            self.edge_turn_dir = -1.0 if gl < gr else 1.0
            return self._out(-0.65 * max_v, 0.65 * self.edge_turn_dir * max_w, req_id, "避边后退", max_v, max_w)

        if self.edge_recover_ticks > 0:
            self.edge_recover_ticks -= 1
            v = -0.25 * max_v if self.edge_recover_ticks > 5 else 0.15 * max_v
            return self._out(v, 0.72 * self.edge_turn_dir * max_w, req_id, "避边转向", max_v, max_w)

        if rear_edge and not front_edge:
            return self._out(0.55 * max_v, 0.25 * max_w, req_id, "后沿前离", max_v, max_w)

        if side_edge and gray_min < 430.0:
            turn = -0.55 if gl < gr else 0.55
            return self._out(0.25 * max_v, turn * max_w, req_id, "侧沿修正", max_v, max_w)

        # 3. 模拟车载相机感知决策（仅在非 stale 且有效检测时追击）
        cam = obs.get("camera")
        if isinstance(cam, dict):
            status = cam.get("vision_status")
            age_ms = float(cam.get("age_ms", 9999.0))
            dets = cam.get("detections") or []
            if status == "target" and age_ms <= 480.0 and dets:
                buffs = [d for d in dets if d.get("label") == "buff"]
                debuffs = [d for d in dets if d.get("label") == "debuff"]

                best_buff = max(buffs, key=bbox_area) if buffs else None
                best_debuff = max(debuffs, key=bbox_area) if debuffs else None

                # 近距减益块挡道时优先绕开
                if best_debuff is not None:
                    d_range = float(best_debuff.get("estimated_range") or 2.0)
                    d_ox = float(best_debuff.get("offset_x", 0.0))
                    b_range = float(best_buff.get("estimated_range") or 9.0) if best_buff is not None else 9.0
                    if d_range < 0.55 and abs(d_ox) < 0.42 and d_range < b_range:
                        # offset_x > 0 在右侧 => 向左转 (w > 0) 绕避
                        avoid_dir = 1.0 if d_ox >= 0.0 else -1.0
                        return self._out(0.20 * max_v, 0.70 * avoid_dir * max_w, req_id, "绕避减益", max_v, max_w)

                if best_buff is not None:
                    ox = float(best_buff.get("offset_x", 0.0))
                    conf = float(best_buff.get("confidence", 0.0))
                    # offset_x > 0 表示目标在画面右侧，需顺时针右转（w < 0）
                    self.last_buff_dir = -1.0 if ox >= 0.0 else 1.0
                    w_cmd = clamp(-2.6 * ox, -0.85 * max_w, 0.85 * max_w)
                    if abs(ox) < 0.22:
                        v_cmd = 0.95 * max_v
                        note = f"视觉推块({conf:.2f})"
                    elif abs(ox) < 0.50:
                        v_cmd = 0.55 * max_v
                        note = f"视觉弧追({ox:+.2f})"
                    else:
                        v_cmd = 0.15 * max_v
                        note = f"视觉对准({ox:+.2f})"
                    return self._out(v_cmd, w_cmd, req_id, note, max_v, max_w)

        # 4. 巡台扫描（可选结合 localMotion 信息标注状态）
        self.patrol_tick += 1
        phase = self.patrol_tick % 50
        local_motion = obs.get("localMotion")
        lm_tag = "+odom" if isinstance(local_motion, dict) else ""
        if phase < 26:
            return self._out(0.10 * max_v, 0.52 * self.last_buff_dir * max_w, req_id, f"旋转寻块{lm_tag}", max_v, max_w)
        return self._out(0.45 * max_v, 0.20 * self.last_buff_dir * max_w, req_id, f"巡台推进{lm_tag}", max_v, max_w)

    @staticmethod
    def _out(v: float, w: float, req_id: Any, note: str, max_v: float, max_w: float) -> dict[str, Any]:
        return {
            "v": round(clamp(v, -max_v, max_v), 4),
            "w": round(clamp(w, -max_w, max_w), 4),
            "requestId": req_id,
            "note": note,
        }


def main() -> None:
    policy = RealisticPolicy()
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            obs = json.loads(line)
        except json.JSONDecodeError as exc:
            print(json.dumps({"error": f"bad observation json: {exc}"}), file=sys.stderr, flush=True)
            continue
        try:
            action = policy.decide(obs)
        except Exception as exc:
            print(json.dumps({"error": str(exc)}), file=sys.stderr, flush=True)
            action = {"v": 0.0, "w": 0.0, "requestId": obs.get("requestId"), "note": "异常回零"}
        print(json.dumps(action, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
