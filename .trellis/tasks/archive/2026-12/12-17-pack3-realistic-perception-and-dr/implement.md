# 包 3 实施计划（12-17-pack3-realistic-perception-and-dr）

按 4 个阶段串行推进，每阶段完成后独立跑通对应单测/门禁，再进入下一阶段。

---

## Phase A：协议扩展、非特权隔离、模拟车载相机与本地里程计/IMU（`Sim.Protocol` + `Sim.Core`）

### 任务项
1. **协议 DTO 与验证（`Sim.Protocol`）**：
   - 新建 `src/Sim.Protocol/PerceptionModels.cs`：`ObservationModes`、`CameraPresets`、`SimulatedCameraSpec`、`CameraFrame`、`CameraDetection`、`LocalMotionModes`、`LocalMotionSpec`、`LocalMotionView`、`DomainRandomizationPresets`、`DomainRandomizationConfig`、`DomainRandomizationSummary`。
   - 更新 `src/Sim.Protocol/Profiles.cs`：`VehicleProfile` 加性新增 `ObservationMode`、`Camera`、`LocalMotion`、`TurnBias`、`GrayBias`、`IrBias` 及 `Validate()` 校验。
   - 更新 `src/Sim.Protocol/Scenario.cs`：`PhysicsSpec` 加性新增 `WheelSlideFrictionScale`、`WheelLateralFrictionScale`（仅 MuJoCo 合法）。
   - 更新 `src/Sim.Protocol/Observation.cs`：`RobotView` 动态特权字段可空化；`Observation` 新增 `ObservationMode`/`Camera`/`LocalMotion`，`Validate()` 放行 `realistic` 模式下 `Opponent == null`。
   - 更新 `src/Sim.Protocol/Snapshot.cs`、`ReplayHeader.cs`、`BatchMatchResult.cs` 加性字段。
2. **独立确定性随机流与感知内核（`Sim.Core`）**：
   - 更新 `src/Sim.Core/DeterministicRandom.cs`：新增 `CameraRandom`、`LocalMotionRandom`、`DomainRandom`、`NextGaussian`。
   - 新建 `src/Sim.Core/SimulatedCamera.cs`：3 档预设（`mbri_yolo8` / `fast_cam15` / `ideal_pinhole`）、2D 角区间遮挡（含对手遮挡物）、距离衰减/抖动/漏检/误分类、延迟队列与 `stale` 判定、以及 `ToMbriVisionFrame()` 转换。
   - 新建 `src/Sim.Core/LocalMotionEstimator.cs`：`wheel_odom` / `wheel_odom_imu` 带打滑衰减、零偏漂移与相对出生/重启原点归零。
   - 更新 `src/Sim.Core/Sensors.cs`：`GrayBias` / `IrBias` 注入（默认 0 逐位不变）。
   - 更新 `src/Sim.Core/Physics.cs`：`DriveBiasOmega` 注入 `MotionFor`（默认 0 逐位不变）。
   - 更新 `src/Sim.Core/MbriFsm.cs`：新增 `VisionDisclosureTag` 属性（默认 `"privileged-truth"`，接入模拟相机时设为 `"simulated-camera"`）。
   - 更新 `src/Sim.Core/MatchEngine.cs`：装配 `SimulatedCameraRuntime` / `LocalMotionRuntime`，`BuildObservation` 按角色严格剥离真值，`BuildSnapshot` 填充 `CameraFrames`/`LocalMotions`，`BuildReplayHeader` 填充 `ObservationModes`/`DomainRandomization`，`ResetRobot` 重置相机队列与里程计原点，`mbri` 相机联动。
3. **Phase A 单元测试**：
   - 新建 `src/Sim.Tests/Pack3PerceptionTests.cs`：覆盖默认路径逐字节兼容、`realistic` 严格剥离（JSON 键级断言）、FOV/符号/2D 遮挡/延迟/`stale`/漏检误分类、主 `Mulberry32` 零位移、`mbri` 接模拟相机披露事件、`wheel_odom`/`wheel_odom_imu` 原点隔离与漂移特性、`GrayBias`/`IrBias`/`TurnBias` 行为与零值不变量。

### 阶段验收
- `dotnet test src/Sim.Tests/Sim.Tests.csproj --filter "FullyQualifiedName~Pack3Perception"` 全绿；
- `replays/seed-42.json` 相关基线测试全绿。

---

## Phase B：领域随机化派生器与 MuJoCo 摩擦/跑偏联动（`Sim.Core` + `Sim.Mujoco` + `Sim.Hosting`）

### 任务项
1. **领域随机化引擎（`Sim.Core`）**：
   - 新建 `src/Sim.Core/DomainRandomizer.cs`：`off`/`mild`/`heavy` 预设定义、JSON 配置文件加载与校验、`Apply(Scenario, config, seed, matchIndex)` 纯函数派生（含起跑区安全钳位、独立角色电机/传感/跑偏采样、公共场地摩擦/灯光漂移、可选相机参数扰动、派生后 `Validate()` 自检）。
2. **MuJoCo 联动与回放哈希闭环（`Sim.Mujoco` + `Sim.Hosting`）**：
   - 更新 `src/Sim.Mujoco/MujocoPhysicsBackend.cs`：`SetControls` 注入 `TurnBias`（与 legacy 共用 `DriveBiasOmega` 公式，0 时逐位不变）。
   - 更新 `src/Sim.Mujoco/MujocoPhysicsBackendFactory.cs`：读取 `PhysicsSpec.WheelSlideFrictionScale` / `WheelLateralFrictionScale` 并映射为 `WheelContactOptions`（全 null 时保持 `default`，确保 `V1ModelSha256`/`V2ModelSha256` 逐位不变）。
   - 核验 `src/Sim.Hosting/MatchEngineHost.cs`：`CreateForReplay` 对 DR 派生后的 MuJoCo 回放能正确重建模型并通过哈希一致性检查。
3. **Phase B 单元测试**：
   - 新建 `src/Sim.Tests/Pack3DomainRandomizationTests.cs`：覆盖 `off` 零改动、`mild`/`heavy`/自定义 JSON 确定性可复现、跨 `(seed, idx)` 差异性、起跑区边界安全、legacy 与 MuJoCo v2 的 `TurnBias` 静止零漂移/行驶偏航、MuJoCo v2 DR 场景哈希变化且 `CreateForReplay` 100% 复现、既有 `V1ModelSha256`/`V2ModelSha256` 钉死测试全绿。

### 阶段验收
- `dotnet test src/Sim.Tests/Sim.Tests.csproj --filter "FullyQualifiedName~Pack3DomainRandomization|FullyQualifiedName~MujocoWheelSolref|FullyQualifiedName~Pack2Mujoco"` 全绿。

---

## Phase C：CLI 选项、纯感知标杆策略与 Gauntlet 硬件对比压测（`Sim.Cli` + `controllers` + `tools/gauntlet`）

### 任务项
1. **CLI 接入（`Sim.Cli`）**：
   - 新建 `src/Sim.Cli/PerceptionCliOptions.cs`：统一解析/校验 `--obs-mode-us/them`、`--camera-us/them`、`--odom-us/them`、`--dr`、`--dr-config`（非法值退出码 2），提供 `ApplyToScenario(scenario, seed, matchIndex)`。
   - 更新 `src/Sim.Cli/Program.cs`、`MatchRunner.cs`、`BatchCommand.cs`：将 `PerceptionCliOptions` 接入 `match`、`replay-record`、`batch`（含 `--record-on` 落盘派生场景与 `ReplayHeader.DomainRandomization`，`BatchMatchResult` 写出 `DrPreset`/`DrSummary`）。
2. **纯感知标杆示例策略（`controllers`）**：
   - 新建 `controllers/realistic_example_controller.py`：仅消费 `rawSensors`、`camera`、可选 `localMotion`、`timer`、`scores` 的完整登台/避边巡台/视觉追块/避减益策略（附带可读 `note`）。
3. **Gauntlet 扩展（`tools/gauntlet`）**：
   - 更新 `tools/gauntlet/run_gauntlet.py`：透传 `--obs-mode-us`、`--camera-us`、`--odom-us`、`--dr`、`--dr-config`（换边局自动镜像到 `them` 侧），新增 `--hardware-matrix` 多硬件对比执行与 `report.md`/`report.json` 总表汇总。
   - 更新 `tools/gauntlet/selftest.py` 与 `tools/gauntlet/README.md`：增加 `realistic_example_controller.py` + DR + 换边对称 + `--hardware-matrix` 自动化自测。
4. **Phase C 单元测试与 CLI 回归**：
   - 新建 `src/Sim.Tests/Pack3CliTests.cs`（标注 `[Collection("cli-console")]`）：覆盖 CLI 参数校验（退出码 2）、`batch --dr mild --obs-mode-us realistic --camera-us mbri_yolo8 --record-on all` 落盘与 `replay-check` 100% 通过、纯感知策略端到端运行 0 fault（legacy + MuJoCo v2）。

### 阶段验收
- `dotnet test src/Sim.Tests/Sim.Tests.csproj --filter "FullyQualifiedName~Pack3Cli"` 全绿；
- `python -X utf8 tools/gauntlet/selftest.py` 全绿；
- 实跑 `realistic_example_controller.py` 在 legacy 与 MuJoCo v2 + `realistic` + `mbri_yolo8` + `mild DR` 下 0 fault 完成并录回放通过 `Sim.Cli replay-check`。

---

## Phase D：Godot 桌面端 F10 配置、F3 3D 视锥可视化、文档同步与真窗验收（`godot` + `docs` + `.trellis/spec`）

### 任务项
1. **桌面设置、预检与快速推演（`godot/src`）**：
   - 更新 `godot/src/DesktopSettings.cs`：`ControllerProfile` 加性新增 `ObservationMode`/`CameraPreset`/`LocalMotionMode`，`DesktopSettings` 加性新增 `DomainRandomizationPreset`，`ApplyToScenario` 注入感知与 DR（默认设置下零改动）。
   - 更新 `godot/src/ControllerPreflight.cs`：按配置形态构造 `privileged` 或 `realistic`（含相机/里程计样本）预检探测帧。
   - 更新 `godot/src/SettingsUiText.cs`、`godot/src/SettingsPanel.cs`：F10「小车控制器」页增加分角色观测/相机/里程计下拉，「仿真参数」页增加 DR 档位选择；确保 1280×720 无截断/无重叠。
   - 更新 `godot/src/Main.cs`：把 DR 摘要与非特权提示输出到控制台/状态反馈，确保「推演回放」与「保存」无缝承接。
2. **F3 3D 模拟相机视锥与检测叠加层（`godot/src`）**：
   - 更新 `godot/src/DebugOverlayProjection.cs`：新增 `DebugCameraOverlay` / `DebugCameraDetectionVisual` 投影逻辑（FOV 边界、扇弧、检测方向标线、`stale` 态区分）与 F3 BBCode 相机/里程计摘要行。
   - 更新 `godot/src/ArenaVisualizer.cs`：在 F3 3D `ImmediateMesh` 渲染中绘制相机视锥扇面、检测目标方向线与类别颜色标记。
   - 更新 `src/Sim.Tests/SettingsInteractionTests.cs` 与新建 `src/Sim.Tests/Pack3DesktopTests.cs`（覆盖设置序列化/校验/预检探测帧形态/F3 相机视锥投影与 `DesktopFastReplay` DR 回放闭环）。
3. **文档与 Spec 同步**：
   - 新建 `.trellis/spec/sim/realistic-perception-and-dr-contract.md` 并更新 `.trellis/spec/sim/index.md`。
   - 同步 `docs/CLI.md`、`godot/README.md`、`README.md`。
4. **全量门禁与真实窗口视觉验收**：
   - 全量 `dotnet test src/Sim.Tests/Sim.Tests.csproj` 全绿；
   - `dotnet build godot/GodotSim.csproj --no-restore -m:1` 0 警告 0 错误；
   - `Sim.Cli replay-check replays/seed-42.json` 通过；
   - Godot headless `--parity-check`、`--settings-smoke`、`--camera-smoke`、`--edit-smoke` 全绿；
   - 真实 GPU 1280×720 窗口验收截图检查：F10 新控件布局、实跑 `realistic_example_controller.py` + `mbri_yolo8` + `mild DR`、F3 3D 相机视锥与检测叠加层（实况与回放）。
