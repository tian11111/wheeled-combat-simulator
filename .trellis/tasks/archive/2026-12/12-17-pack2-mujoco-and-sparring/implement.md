# Implement：包 2 — MuJoCo 动力学结构修复与强对抗陪练体系

> 本文件为包 2 的可执行分步计划；**全部 A1–D2 共 12 步已实施并完成全量验证（2026-12-17）**。

> 关键实测落点：v2 原生 `pyramidal` 锥 + `DefaultV2LateralSlide = 0.60` 达成满 duty 偏航 `2.557 rad/s`（四航向极差 `0.000 rad/s`）、2 s 推块 `0.544 m`、5 s 零指令静漂 `0.001 m`、v2 7/7 种子默认 FSM 稳定 `BlockScore`（无需改 `Fsm.cs` 默认分支）；`V1ModelSha256` 逐位不变，`V2ModelSha256` 更新为 `2d69e775...59a5cb`。

---

## 执行步骤

### 阶段 A：MuJoCo v2 结构性三件套与 0–12 块支持（R1–R5）

1. **A1 · 0–12 块支持 + ABI 自校基础**
   - 改动：`src/Sim.Mujoco/MujocoNative.cs`、`MujocoContacts.cs`、`MujocoPhysicsBackend.cs`
   - 内容：放开 `Blocks.Count` 至 `0..Scenario.MaxBlocks`、`CheckStateShape` 按块数动态计算 `nq/nv`；绑定 `mj_step1`/`mj_step2`/`mj_makeConstraint`/`mj_fwdVelocity`；实现 `ReadContacts` 与 `AlignAnisotropicContacts`。
   - 验证：新增 `ContactAbi_FrameAndFrictionOffsetsMatchMujoco314` 与 `Mujoco_SupportsConfigurableBlockCountsFromZeroToTwelve(0|6|12)`；确认 `MujocoVehicleMeshTests`（`V1ModelSha256`）逐位通过。

2. **A2 · v2 各向异性轮地摩擦扫描与定值**
   - 改动：`src/Sim.Mujoco/MotorDriveOptions.cs`、`MujocoModel.cs`、`MujocoPhysicsBackend.cs`
   - 内容：v2 `<option>` 追加 `cone="elliptic"`；v2 子步执行轮地接触帧对齐 + 各向异性 `(μ_long, μ_lat)`；通过受控扫描实测 `LateralSlide ∈ {0.35, 0.45, 0.50, 0.60, 0.75}` 的四航向稳态转向率、2 s 推块位移、倒车登台成功率与 120 s 耗时，选定平衡初值。
   - 验证：`v2` 满 duty 偏航率 ≥ 2.0 rad/s、四航向极差 < 0.15 rad/s、推块 ≥ 0.30 m；`v1` 全测试与 `V1ModelSha256` 零变动；按契约更新 `MujocoWheelSolrefTests.V2ModelSha256` 与 `MujocoDomainCalibrationTests`。

3. **A3 · v2 零指令出生漂移诊断与收敛**
   - 内容：先测当前 v2 5 s 零指令出生漂移及逐 tick 接触/姿态轨迹，定位主因后落地最小物理修复，并固化漂移上限回归测试。

4. **A4 · v2 双默认 FSM 对局实测与条件兜底**
   - 内容：实跑 `scenarios/wushu-ring-2026-mujoco-v2.json` 多 seed（42, 1..8）统计登台、掉台与 `BlockScore`。若仍无稳定 `BlockScore`，仅在 `Fsm.cs` 的 `BackendId == Mujoco` 分支做最小 `SEARCH` 索敌收敛修复，严禁改动 `legacy` 路径。
   - 门禁：`replay-check replays/seed-42.json` 逐位 PASS。

---

### 阶段 B：3 档内置陪练池与非对称场景模板（R6）

5. **B1 · 协议常量与 `Sim.Core` 3 档陪练实现**
   - 改动：`src/Sim.Protocol/Profiles.cs`、`src/Sim.Core/SparringStyle.cs`（新建）、`src/Sim.Core/Fsm.cs`、`src/Sim.Core/MatchEngine.cs`
   - 内容：`VehicleControllers` 新增 `aggressor` / `rusher` / `guardian`；`SparringStyle.Default` 走 `builtin` 零改写快路径；新增行为区分度回归测试（同 seed 对照攻击/推块/掉台指标显著不同，且 `builtin` 逐位不变）。

6. **B2 · CLI `--builtin-us`/`--builtin-them` 与桌面 F10 接入**
   - 改动：`src/Sim.Cli/Program.cs`、`BatchCommand.cs`、`godot/src/DesktopSettings.cs`、`ControllerWiring.cs`、`SettingsUiText.cs`、`SettingsPanel.cs`、`src/Sim.Tests/SettingsInteractionTests.cs`
   - 内容：CLI 透传内置控制器覆写并拦截与外部命令冲突；F10 下拉接入 3 档新陪练并保持源扫描测试全绿。

7. **B3 · 非对称陪练场景模板**
   - 新增：`scenarios/sparring/{heavy-rammer-them,agile-rusher-them,debuff-minefield,rotated-guardian-them}.json`
   - 验证：全部通过 `Scenario.Validate()` 与 `MatchEngineHost.Create` 短时冒烟测试。

---

### 阶段 C：批量扫雷、Gauntlet 轮巡与桌面推演进回放（R7–R9）

8. **C1 · `Sim.Cli batch --record-on` / `--replay-dir`**
   - 改动：`src/Sim.Protocol/BatchMatchResult.cs`、`src/Sim.Cli/BatchCommand.cs`、`docs/CLI.md`
   - 内容：实现 `loss|fault|drop|all` 条件触发与原子落盘 `sim-replay-v1`（加性可选 `replayPath` 字段，未启用时零变化）；新增端到端单测验证落盘回放过 `replay-check`。

9. **C2 · 一键轮巡脚本 `tools/gauntlet/run_gauntlet.py`**
   - 新增：`tools/gauntlet/run_gauntlet.py`、`tools/gauntlet/README.md`、`tools/gauntlet/selftest.py`
   - 内容：封装并行 `batch` + 红蓝换边 + 聚合 Markdown/JSON 报告 + 失败回放清单；用 `example_controller.py` 与内置档做实跑自测。

10. **C3 · 桌面一键确定性推演进回放**
    - 新增：`godot/src/DesktopFastReplay.cs`（纯逻辑，链进 `Sim.Tests.csproj`）
    - 改动：`godot/src/HudPanel.cs`、`godot/src/Main.cs`
    - 内容：资格门禁（拒绝 `external_exhibition` 与 live 视觉源）+ 后台线程推演构建内存 `ReplayFile` + `CallDeferred` 直接切入时间轴回放模式 + 回放条可选「保存回放」。

---

### 阶段 D：文档同步、全量验证与 `10-02` 收口

11. **D1 · 规范与文档更新**
    - 更新 `.trellis/spec/sim/mujoco-domain-calibration-contract.md`、`.trellis/spec/sim/index.md`、`docs/CLI.md`、`godot/README.md`、`README.md`；
    - 归档历史任务 `10-02-mujoco-domain-calibration`（附指向本轮的收口说明）。

12. **D2 · 全量验收门禁**
    - `dotnet test src/Sim.Tests/Sim.Tests.csproj --no-restore -m:1` 全绿；
    - `dotnet build godot/GodotSim.csproj --no-restore -m:1` 0 警告 0 错误；
    - `Sim.Cli replay-check replays/seed-42.json` 逐位 PASS；
    - `scripts/run-desktop.ps1 -Headless` 跑通 `--parity-check`、`--settings-smoke`、`--camera-smoke`、`--edit-smoke`；
    - `py -3.12 -X utf8 tools/gauntlet/run_gauntlet.py` 实跑产出完整报告并抽检一份自动落盘回放。

---

## 回滚策略

- 三个阶段（A / B / C）彼此解耦，建议按阶段独立 commit；
- 任一阶段破坏 `replays/seed-42.json` 逐位一致或 `V1ModelSha256` 时立即停止并回滚该步改动。
