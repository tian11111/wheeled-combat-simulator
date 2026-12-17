# PRD：包 2 — MuJoCo 动力学结构修复与强对抗陪练体系

- 任务：`.trellis/tasks/12-17-pack2-mujoco-and-sparring`
- 日期：2026-12-17；状态：`planning`
- 前序：`12-17-pack1-desktop-debug-loop`（已归档）；承接并收口：`10-02-mujoco-domain-calibration`

---

## 1. 背景与问题

从 RoboCup 2026 武术擂台备赛视角，当前仿真器在**三维物理建模**与**对抗压力测试**两方面存在明确瓶颈：

1. **MuJoCo v2 真车物理存在结构性失真与功能硬限制**：
   - `Sim.Mujoco` 使用原生各向同性轮地摩擦（v2 扫描峰 `friction=6.0`），四轮固定朝向滑移转向的稳态偏航被锁在 **~1.17 rad/s**，仅为实车锚点（`MOTOR_TURN_CALIBRATION`：90°/0.65 s ⇒ ~2.4 rad/s）的一半；
   - 零指令出生存在约 **~0.45 m** 接触解算蠕爬残余；
   - `MujocoPhysicsBackend.Validate` 与 `CheckStateShape` 硬编码要求 `Blocks.Count == 3`（`nq=43 / nv=38`），导致桌面布局编辑器和设置页的 **0–12 块可配置布局**在 MuJoCo 后端直接报错；
   - v2 下内置默认 FSM 在 seed42 历史上无法稳定推块得分。
2. **陪练对手单一、压测与排障未成闭环**：
   - 内置策略仅有默认 `builtin`（单一固定风格）与 `mbri`（legacy 下 0:11 负于默认 FSM），缺乏针对赛场典型对手（强推撞人、极速清块、边缘守台、重车/轻车非对称）的陪练池；
   - `Sim.Cli batch` 跑完几百个 seed 发现败局或 fault 时，需要手动抄 seed 重跑 `replay-record` 再进 Godot 复盘，缺少按条件自动录回放、一键红蓝换边轮巡脚本以及桌面端一键确定性推演进回放。

---

## 2. 已拍板的设计决策（`/grill-me` 共识）

| 决策点 | 结论 |
| :--- | :--- |
| Q1 MuJoCo 改造范围 | 聚焦结构性高收益三件套：① 轮地各向异性摩擦解除 v2 ~1.2 rad/s 转向天花板（不动 2342 电机真值）；② 排查并收敛零指令出生漂移；③ 解除 3 块硬限制支持 0–12 块布局。6 cm 台沿暂保留 20° 工程倒角，待实车爬台录像/数据后再评估直角台阶。 |
| Q2 v1 vs v2 作用范围 | 各向异性摩擦与出生稳态改造**仅作用于 v2 真车几何模型**；`v1`（`V1ModelSha256`、`ScoreBlockExhibitionTests`、`IncapacitatedTests` 与既有 RL 训练/展演线）保持逐位不变。0–12 块支持对 v1/v2 同时开放，且 3 块既有场景 MJCF 零字节变更。 |
| Q3 陪练对手池形态 | 纯 C# 内置 3 档陪练预设（`aggressor` / `rusher` / `guardian`，默认 `builtin` 逐位不变），接通桌面 F10 下拉与 CLI `--builtin-us`/`--builtin-them`；配套在 `scenarios/sparring/` 提供非对称车体与干扰阵模板。 |
| Q4 批量扫雷与复盘闭环 | 三件套全打通：① `Sim.Cli batch --record-on <loss|fault|drop|all> --replay-dir <dir>`；② `tools/gauntlet/run_gauntlet.py` 红蓝换边多 seed 轮巡压测脚本；③ 桌面端后台线程「确定性推演当前配置并进入回放」（支持内置与全赛程外部策略，按契约拒绝 `external_exhibition` 与 live 视觉源）。 |
| Q5 v2 默认 FSM 索敌与 10-02 收口 | 先修 v2 物理层再实测；若 v2 下默认 FSM 仍无法稳定推块得分，仅在 `BackendId == Mujoco` 分支做最小索敌收敛修正（**legacy 与 `replays/seed-42.json` 逐位零改动**）。验收达标后更新 `mujoco-domain-calibration-contract.md` 并归档 `10-02-mujoco-domain-calibration`。 |

---

## 3. 需求与定量验收标准

| 编号 | 需求项 | 验收标准（可机器判定） |
| :--- | :--- | :--- |
| **R1** | **v2 各向异性转向权限** | `Sim.Mujoco` v2 满 duty 原地稳态偏航率 **≥ 2.0 rad/s**（贴近实车 ~2.4 rad/s 锚点），在 0°/45°/90°/135° 四初始航向下极差 **< 0.15 rad/s**（航向不变）；不动 2342 电机真值（1.72 N·m / 120 rpm / `kv=0.136873`）与实测几何；v2 单车 2 s 推块位移 **≥ 0.30 m**；倒车登台仍稳定。 |
| **R2** | **v2 出生静漂收敛** | v2 官方出发区零指令静置 5 s，双车水平漂移显著收敛（以实测探针定锚并写入断言，目标 ≤ 0.05 m 或披露真实物理残余）。 |
| **R3** | **MuJoCo 0–12 块支持** | `MujocoPhysicsBackend` 支持 `0..Scenario.MaxBlocks`（12）任意增益/减益混排；单测覆盖 0 / 3 / 6 / 12 块推演与 `PhysicsPoses` 校验；3 块场景 MJCF 相对改前零字节变更。 |
| **R4** | **v1 与 legacy 逐位不变** | `MujocoVehicleMeshTests.V1ModelSha256`、`ScoreBlockExhibitionTests`、`IncapacitatedTests` 全绿；`Sim.Cli replay-check replays/seed-42.json` 与 Godot `--parity-check` 逐位 PASS；`fidelity.json` 不因结构修复晋升。 |
| **R5** | **v2 默认 FSM 端到端得分 & 10-02 收口** | v2 官方场景（`scenarios/wushu-ring-2026-mujoco-v2.json`）双内置 FSM 比赛可稳定登台并产出真实 `BlockScore`（若仅改物理未达成，仅在 `BackendId == Mujoco` 分支做最小 `SEARCH` 收敛修正，零影响 legacy）；更新 `mujoco-domain-calibration-contract.md` 并归档 `10-02-mujoco-domain-calibration`。 |
| **R6** | **3 档纯 C# 内置陪练与非对称模板** | `VehicleControllers` 增量新增 `aggressor`（激进推人）、`rusher`（极速清块）、`guardian`（稳健守台）；桌面 F10 下拉、配置校验中文化与源扫描测试同步通过；CLI `match`/`batch`/`replay-record` 支持 `--builtin-us`/`--builtin-them`；`scenarios/sparring/` 交付 4 套非对称场景模板；单测断言 3 档相对默认 `builtin` 有可复现的行为/指标区分度。 |
| **R7** | **`batch` 条件自动录回放** | `Sim.Cli batch` 支持 `--record-on <loss\|fault\|drop\|all>`（支持逗号组合）与 `--replay-dir <dir>`；未开启时 stdout JSONL 与退出码逐位不变；开启后落盘的标准 `sim-replay-v1` 文件经 `replay-check` 逐位 PASS。 |
| **R8** | **一键轮巡压测脚本（Gauntlet）** | `tools/gauntlet/run_gauntlet.py` 支持指定我方内置档或外部命令，自动跑通“我方 vs 全部陪练池 × 红蓝换边 × 多 seed”，产出可读 Markdown + 机器可读 JSON 报告与失败回放路径索引。 |
| **R9** | **桌面一键确定性推演进回放** | 桌面 HUD 提供「推演回放」入口：后台线程按当前场景/seed/双方控制器确定性跑完整场并自动载入时间轴回放（不阻塞 UI，内置档与全赛程外部控制器均可用，遇到 `external_exhibition` 或 live 视觉源明确拒绝并提示原因）。 |

---

## 4. 显式非目标（范围外）

- 不做真实 6 cm 直角台阶无倒角爬台（待实车高速录像与爬台遥测后评估）；
- 不做真机遥测采集与 `fidelity.json` 子系统晋升（归 `08-28-real-telemetry-capture-first-promotion`）；
- 不做包 3（非特权模拟相机 FOV/遮挡/延迟/噪声与车端日志转换工具）；
- 不重训 RL checkpoint（v1 保持逐位不变，旧 RL 线不受破坏）。
