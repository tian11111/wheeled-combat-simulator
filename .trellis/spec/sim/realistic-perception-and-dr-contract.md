# 非特权模拟感知与领域随机化契约（12-17 包 3）

本文档固定包 3 引入的非特权观测隔离、确定性模拟车载相机、相对里程计/IMU 与领域随机化（DR）的跨层不变量。改动 `Sim.Protocol/PerceptionModels.cs`、`Sim.Core/SimulatedCamera.cs`、`Sim.Core/LocalMotionEstimator.cs`、`Sim.Core/DomainRandomizer.cs`、`Sim.Mujoco/MujocoPhysicsBackendFactory.cs` 或桌面 F3 视锥投影前必读。

## 1. 默认路径零回归不变量

- `VehicleProfile`、`PhysicsSpec`、`Observation`、`Snapshot`、`ReplayHeader`、`BatchMatchResult` 与 `DesktopSettings` 的全部新字段均为可空/默认省略序列化（`WhenWritingNull`）。
- 未启用新能力（`privileged` / `camera=off` / `localMotion=none` / `dr=off` / `turnBias=0` / `grayBias=0` / `irBias=0`）时：
  - 线格式 JSON 逐字节不变；
  - `V1ModelSha256`、`V2ModelSha256` 与 `replays/seed-42.json` 逐位不变；
  - 不向主 `Mulberry32` 消费任何随机数。

## 2. 独立确定性随机流纪律

- 所有模拟感知退化与 DR 抽样严禁调用 `MatchEngine._rng`（`Mulberry32`），必须经 `DeterministicRandom` 独立 `Mix32` / `HashString32` 派生：
  - 模拟相机：`DeterministicRandom.CameraRandom(seed, isUs, frameSequence, targetKey, tag)`
  - 里程计/IMU：`DeterministicRandom.LocalMotionRandom(seed, isUs, stepIndex, channelTag)`
  - 领域随机化：`DeterministicRandom.DomainRandom(seed, matchIndex, key)`
- 在默认 `builtin` 对局中开启/关闭模拟相机与里程计，不得改变主比赛的事件序列与比分。

## 3. 非特权隔离（`ObservationModes.Realistic`）

- 分角色生效（`vehicles[role].observationMode = "realistic"`），我方跑 `realistic` 时对手可继续使用内置陪练或外部策略。
- `MatchEngine.BuildObservation` 在 `realistic` 模式下必须严格置空并省略：
  - `opponent`、`objects`；
  - `robot.x`、`robot.y`、`robot.th`、`robot.v`、`robot.w`、`robot.onPlatform`、`robot.hang`、`robot.state`、`robot.action`（仅保留静态 `robot.vehicle`）。
- `Snapshot` 继续携带完整权威 `Robots`/`Objects` 及加性 `CameraFrames`/`LocalMotions`，专供裁判、事件日志与桌面 `F3` 叠加层渲染，严禁反向泄露给策略。
- 桌面外部控制器预检（`ControllerPreflight.BuildProbeObservation(profile, role)`）必须与角色配置的 `ObservationMode`/`CameraPreset`/`LocalMotionMode` 一致。

## 4. 模拟车载相机（`SimulatedCameraRuntime`）

- 输出 `CameraFrame` 字段名与 `VisionStreamFrame` / `tools/yolo-bridge` 对齐（`sequence`、`vision_status`、`capture_t`、`sim_t`、`age_ms`、`frame_width`、`frame_height`、`fov_deg`、`max_range`、`selected_target`、`detection_count`、`detections[]`）。
- 方位角符号与 MBri `vision_tracker.py` 保持一致：`offset_x = clamp(-sin(bearing)/sin(halfFov), -1, 1)`，目标在画面右侧时 `offset_x > 0`。
- 2D 角区间遮挡按近到远排序；**即使 `detectOpponent=false`（如 `mbri_yolo8`），对手车仍作为实体遮挡物遮挡后方能量块**；可见角比例低于 `OcclusionVisibilityThreshold`（默认 `0.25`）时裁除，部分遮挡按可见比例衰减置信度。
- 帧按固定周期采样并经 `LatencyTicks` 延迟队列交付；未到首帧或 `age_ms > MaxAgeMs` 时输出 `vision_status="stale"` 与空检测列表。
- 内置 `mbri` 控制器在车辆配置了模拟相机时改为消费该相机输出，并在事件流如实披露 `vision="simulated-camera"`（未配相机时保持 `MbriVisionProjector` 与 `"privileged-truth"` 不变）。
- 桌面 `F3` 3D 视口绘制的是按相机观测 `offset_x` 与 `estimated_range` 反推的观测方向与落点，绝不使用目标真值坐标替代相机检出。

## 5. 相对本地运动传感（`LocalMotionRuntime`）

- 预设：`none`（默认）、`wheel_odom`、`wheel_odom_imu`。
- `odomX`/`odomY`/`odomTh` 与 `yawDelta` 严格以出发点及每次 `ResetRobot` 位姿为 `(0, 0, 0)` 原点，**绝不泄露全局场地坐标或全局航向**；碰撞/堵转/高转向速率下按 `SlipFactor` 引入轮滑误差，IMU 含确定性恒定零偏与高斯白噪声。

## 6. 确定性领域随机化（`DomainRandomizer`）与回放哈希闭环

- DR 采用开局前纯函数 `Scenario → (DerivedScenario, DomainRandomizationSummary)` 派生，按 `(config, seed, matchIndex)` 确定性生成完整自包含场景，派生后必须通过 `Scenario.Validate()`（起跑位姿钳位在 `StartZone` 内缩 `0.02 m`）。
- 底盘直线跑偏 `VehicleProfile.TurnBias` 通过 `PhysicsWorld.DriveBiasOmega` 在 `PhysicsWorld` 与 `MujocoPhysicsBackend` 统一按 `cmdV / maxSpeed` 生效，静止（`cmdV == 0`）恒为 0 零漂移。
- MuJoCo DR 轮地摩擦缩放持久化写入 `PhysicsSpec.WheelSlideFrictionScale` / `WheelLateralFrictionScale` 并经 `MujocoPhysicsBackendFactory` 进入 `MujocoModel.Generate` 哈希；任何落盘的 DR `sim-replay-v1` 回放均须 100% 通过 `Sim.Cli replay-check` 与 Godot `--parity-check`。
- **保真度诚实性红线**：本契约下所有相机预设、里程计漂移系数与 DR 范围均为工程参数化模型，**不晋升 `fidelity.json` 任何子系统等级**。
