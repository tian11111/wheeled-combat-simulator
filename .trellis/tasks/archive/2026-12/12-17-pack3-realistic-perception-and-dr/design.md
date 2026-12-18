# 包 3 技术设计（12-17-pack3-realistic-perception-and-dr）

## 1. 架构总览与跨层数据流

```mermaid
flowchart LR
    CLI["Sim.Cli / Gauntlet / Godot F10"] -->|"drPreset / drConfig + seed + idx"| DR["DomainRandomizer (Sim.Core)"]
    DR -->|"DerivedScenario + DrSummary"| ME["MatchEngine (Sim.Core)"]
    ME -->|"PhysicsSpec scales + Vehicle.TurnBias"| PHYS["PhysicsWorld / MujocoPhysicsBackend"]
    ME -->|"Vehicle.GrayBias / IrBias"| SENS["SensorSampler"]
    ME -->|"poses + blocks + seed (独立 Mix32 流)"| CAM["SimulatedCamera"]
    ME -->|"step dx/dy/dth + slip (独立 Mix32 流)"| ODOM["LocalMotionEstimator"]
    SENS --> OBS["BuildObservation (按 Role 隔离)"]
    CAM --> OBS
    ODOM --> OBS
    CAM -->|"Snapshot.CameraFrames"| SNAP["Snapshot -> Godot F3 / Replay"]
    CAM -->|"controller=mbri 时可选接管"| MBRI["MbriFsmController"]
    OBS -->|"JSONL stdio"| EXT["External Controller (realistic_example_controller.py)"]
```

设计核心原则：
1. **默认路径零漂移**：所有协议新增字段均为 `null` 或 `default` 省略序列化；未启用新能力时，不分配额外状态、不消费主 `Mulberry32` 随机数，既有 920 条单测、`V1ModelSha256`/`V2ModelSha256`、`replays/seed-42.json` 保持 100% 逐位一致。
2. **随机流严格隔离**：相机退化、里程计/IMU 噪声与 DR 采样全部经 `DeterministicRandom` 独立 `Mix32` / `HashString32` 派生，与主比赛 `Mulberry32` 物理隔离。
3. **单一派生真值保证回放可复现**：DR 不在 `MatchEngine.Step` 里做不可记录的隐式随机，而是在建引擎前通过纯函数 `DomainRandomizer.Apply` 生成完整自包含的 `DerivedScenario`，并原样写入 `ReplayFile.Scenario`；MuJoCo 轮地摩擦缩放也落入 `PhysicsSpec` 并纳入 `PhysicsModelSha256`。

---

## 2. 协议层设计（`Sim.Protocol`）

### 2.1 `PerceptionModels.cs`（新建）
集中定义非特权观测、模拟相机、本地运动传感与 DR 的协议 DTO 与常量：

1. **观测模式常量 `ObservationModes`**
   - `Privileged = "privileged"`、`Realistic = "realistic"`、`All`、`IsKnown(...)`
2. **相机预设与配置 `CameraPresets` / `SimulatedCameraSpec`**
   - 预设 ID：`Off = "off"`、`MbriYolo8 = "mbri_yolo8"`、`FastCam15 = "fast_cam15"`、`IdealPinhole = "ideal_pinhole"`、`Custom = "custom"`
   - `SimulatedCameraSpec` 字段（支持仅填 `Preset` 或覆写任意字段）：
     - `Preset` (`string`, 默认 `mbri_yolo8`)
     - `FovDeg` (`double?`, `(10, 170]`)、`MaxRange` (`double?`, `(0.1, 10]`)、`MountForward` (`double?`, `[-0.3, 0.5]`)
     - `Fps` (`double?`, `(0, 100]`)、`LatencyTicks` (`int?`, `[0, 20]`)、`MaxAgeMs` (`double?`, `(0, 5000]`)
     - `FrameWidth` (`int?`, `[32, 4096]`)、`FrameHeight` (`int?`, `[32, 4096]`)
     - `DetectOpponent` (`bool?`)、`IncludeOffPlatformBlocks` (`bool?`)
     - `OffsetNoiseStd` (`double?`, `[0, 0.5]`)、`ConfidenceNoiseStd` (`double?`, `[0, 0.5]`)
     - `BaseDropRate` (`double?`, `[0, 1]`)、`FarDropRate` (`double?`, `[0, 1]`)、`MisclassRate` (`double?`, `[0, 0.5]`)
     - `OcclusionVisibilityThreshold` (`double?`, `(0, 1]`, 默认 `0.25`)
   - `Validate()` 严格校验所有非空字段的有限性与上下界。
3. **相机帧输出 `CameraFrame` / `CameraDetection`**（字段名与 `VisionStreamFrame` / `yolo-bridge` 一致）
   - `CameraFrame`：
     - `sequence` (`long`)、`vision_status` (`target|no_target|stale|error`)、`capture_t` (`double`)、`sim_t` (`double`)、`age_ms` (`double`)
     - `frame_width` (`int`)、`frame_height` (`int`)、`fov_deg` (`double`)、`max_range` (`double`)
     - `selected_target` (`int?`)、`detection_count` (`int`)、`detections` (`List<CameraDetection>`)
     - `label` (`string?`)、`confidence` (`double?`)（选中目标的扁平副本）
   - `CameraDetection`：
     - `class_id` (`int`: `0=good/buff`, `1=bad/debuff`, `2=opponent`)、`target_type` (`"good"|"bad"|"opponent"`)、`label` (`"buff"|"debuff"|"opponent"`)
     - `confidence` (`double` ∈ `[0, 1]`)
     - `bbox_x1`, `bbox_y1`, `bbox_x2`, `bbox_y2`, `center_x`, `center_y` (`double`)
     - `offset_x`, `offset_y` (`double` ∈ `[-1, 1]`, 正=画面右侧/下方)
     - `estimated_range` (`double?`, 由带噪视宽反推的估算距离，非真值距离)
     - `visible_fraction` (`double?`, 仅用于调试与审计；是否暴露给策略？→ 为避免任何额外特权，只作为内部/F3 调试字段或从面积可得，**不序列化进 `Observation` 或改由 `Snapshot` 携带**；决定：**不放进 `CameraDetection` wire 字段**，仅保留真实视觉检测字段，确保绝对干净)。
4. **本地运动传感 `LocalMotionModes` / `LocalMotionSpec` / `LocalMotionView`**
   - 模式：`None = "none"`、`WheelOdom = "wheel_odom"`、`WheelOdomImu = "wheel_odom_imu"`
   - `LocalMotionSpec`：`Mode` + 可选 `VelocityNoiseStd`、`YawRateNoiseStd`、`SlipFactor`、`GyroNoiseStd`、`GyroBiasDriftRadPerSec`
   - `LocalMotionView`：
     - `Mode` (`string`)、`Vx` (`double`)、`Wz` (`double`)
     - `OdomX` (`double`)、`OdomY` (`double`)、`OdomTh` (`double`)（相对出生/重启位姿 `(0, 0, 0)`）
     - `GyroZ` (`double?`, 仅 `wheel_odom_imu`)、`YawDelta` (`double?`, 仅 `wheel_odom_imu`)
5. **领域随机化配置与审计摘要 `DomainRandomizationPresets` / `DomainRandomizationConfig` / `DomainRandomizationSummary`**
   - 预设：`Off = "off"`、`Mild = "mild"`、`Heavy = "heavy"`、`Custom = "custom"`
   - `DomainRandomizationConfig`：各维度 `[Min, Max]` 区间记录（`RangeSpec(double Min, double Max)`）+ 离散整数范围 `CmdLatencyMaxTicks` / `CameraLatencyExtraTicks`，自带 `Validate()`（有限且 `Min <= Max` 且在物理安全边界内）。
   - `DomainRandomizationSummary`：`Preset`、`Seed`、`MatchIndex`、`Applied`（`Dictionary<string, double>`，记录关键已生效倍率/偏置，如 `us.maxSpeedScale`、`us.turnBias`、`us.grayBias`、`field.blockMuK`、`physics.wheelLateralFrictionScale` 等，方便 Gauntlet 报告与回放头追溯）。

### 2.2 既有协议 DTO 的加性修改
- **`Profiles.cs` (`VehicleProfile`)**：
  - 加性新增（均默认 `null`，`WhenWritingNull` 省略）：
    - `public string? ObservationMode { get; init; }`
    - `public SimulatedCameraSpec? Camera { get; init; }`
    - `public LocalMotionSpec? LocalMotion { get; init; }`
    - `public double? TurnBias { get; init; }`（范围 `[-1.0, 1.0]` rad/s）
    - `public double? GrayBias { get; init; }`（范围 `[-200, 200]`）
    - `public double? IrBias { get; init; }`（范围 `[-0.25, 0.25]`）
  - `VehicleProfile.Validate()` 增加上述字段的严格范围校验。
- **`Scenario.cs` (`PhysicsSpec`)**：
  - 加性新增（默认 `null`，仅 `Backend == "mujoco"` 允许非空）：
    - `public double? WheelSlideFrictionScale { get; init; }`（`(0.1, 3.0]`）
    - `public double? WheelLateralFrictionScale { get; init; }`（`(0.1, 3.0]`）
- **`Observation.cs` (`Observation` / `RobotView`)**：
  - `Observation` 加性新增：
    - `public string? ObservationMode { get; init; }`
    - `public CameraFrame? Camera { get; init; }`
    - `public LocalMotionView? LocalMotion { get; init; }`
  - `RobotView` 将特权动态字段改为可空：
    - `public double? X { get; init; }`、`Y`、`Th`、`V`、`W`
    - `public bool? OnPlatform { get; init; }`、`Hang`
    - 兼容保证：`privileged` 模式下 `MatchEngine.BuildObservation` 与 `ControllerPreflight` 显式填充全部字段，序列化字节与旧版完全一致；`realistic` 模式下全置 `null`，由 `WhenWritingNull` 彻底省略。
  - `Observation.Validate()`：`Opponent is null` 仅在 `ObservationMode == ObservationModes.Realistic` 时放行；并对 `Camera` / `LocalMotion` 数值有限性做校验。
- **`Snapshot.cs` (`Snapshot`)**：
  - 加性新增 `public Dictionary<string, CameraFrame>? CameraFrames { get; init; }`（双车均未启用模拟相机时为 `null`）与 `public Dictionary<string, LocalMotionView>? LocalMotions { get; init; }`（均未启用时为 `null`）。
- **`ReplayHeader.cs` (`ReplayHeader`)** 与 **`BatchMatchResult.cs` (`BatchMatchResult`)**：
  - `ReplayHeader` 加性新增 `ObservationModes`（`Dictionary<string, string>?`，仅当至少一方为 `realistic` 时写入）与 `DomainRandomization`（`DomainRandomizationSummary?`，仅当启用 DR 时写入）。
  - `BatchMatchResult` 加性新增 `DrPreset`（`string?`）与 `DrSummary`（`DomainRandomizationSummary?`）。

---

## 3. 内核与物理层设计（`Sim.Core` / `Sim.Mujoco` / `Sim.Hosting`）

### 3.1 独立随机流扩展（`DeterministicRandom.cs`）
新增 3 个基于 `Mix32` + `HashString32` 的确定性无状态采样函数（严禁触碰 `Mulberry32`）：
- `CameraRandom(long seed, bool isUs, long frameSeq, string targetKey, string tag)` → `[0, 1)`
- `LocalMotionRandom(long seed, bool isUs, long stepIndex, string channelTag)` → `[0, 1)`
- `DomainRandom(long seed, int matchIndex, string key)` → `[0, 1)`
- 附带确定性近似高斯工具 `NextGaussian(double u1, double u2)`（Box-Muller，截断到 `[-3.5, 3.5]` 防极端离群值）。

### 3.2 模拟车载相机（`Sim.Core/SimulatedCamera.cs`，新建）
每台配置了 `VehicleProfile.Camera` 的小车在 `MatchEngine` 中持有一个独立的 `SimulatedCameraRuntime` 实例：
1. **预设解析**：`SimulatedCameraDefaults.Resolve(SimulatedCameraSpec spec)` 将预设基线与用户显式覆写合并为完整不可变参数对象 `ResolvedCameraConfig`。
2. **相机安装位姿**：
   - `mountForward = cfg.MountForward ?? r.Vehicle.FrontExtent * 0.5`
   - 世界坐标 `(cx, cy) = (r.X + cos(r.Th) * mountForward, r.Y + sin(r.Th) * mountForward)`，朝向 `r.Th`。
3. **候选目标与 2D 视线遮挡**：
   - 收集能量块（默认过滤 `!b.Out && field.OnPlatform(b.X, b.Y)`；若 `IncludeOffPlatformBlocks` 为 true 则包含未出局或全块）和可选对手车（`DetectOpponent == true` 且非自车）。
   - 计算距离 `d = hypot(tx - cx, ty - cy)`、相对方位角 `bearing = Norm(atan2(ty - cy, tx - cx) - r.Th)`。
   - 视场/距裁剪：`d < 0.05 || d > cfg.MaxRange || |bearing| > halfFov + angularRadius` 跳过（其中 `angularRadius = asin(min(1, radius / max(d, 0.05)))`）。
   - 按 `d` 从近到远排序；维护已遮挡角度区间列表 `List<(double Lo, double Hi)>`：
     - 目标原始角区间 `[max(-halfFov, bearing - angularRadius), min(halfFov, bearing + angularRadius)]`；
     - 计算该区间与已遮挡区间的重叠长度，得可见比例 `visibleFraction = remainingWidth / originalWidth`；
     - 无论目标是否本身属于可检类别（例如 `detectOpponent=false` 时，对手车**仍然作为遮挡物**挡住后方能量块！这是一个关键物理真实性细节），都将其角区间并入已遮挡集合；
     - 若目标可检且 `visibleFraction >= cfg.OcclusionVisibilityThreshold`，进入检测生成。
4. **噪声、漏检与误分类**（`ideal_pinhole` 参数全 0 时全部退化为精确几何投影）：
   - 距离归一化 `distRatio = Clamp(d / cfg.MaxRange, 0, 1)`；
   - 漏检概率 `pDrop = Clamp(cfg.BaseDropRate + (cfg.FarDropRate - cfg.BaseDropRate) * distRatio * distRatio, 0, 0.95)`；随机抽样命中则跳过该目标；
   - 误分类：仅对 `buff`/`debuff` 生效，概率 `cfg.MisclassRate` 时翻转 `buff ↔ debuff`（保持 `class_id`、`target_type`、`label` 同步一致）；
   - 置信度：`baseConf = (0.94 - 0.34 * distRatio * distRatio) * (0.5 + 0.5 * visibleFraction)`，叠加确定性高斯抖动后钳位 `[0.15, 0.99]`（`ideal_pinhole` 取恒定 `0.95`）；
   - 画面几何：
     - `rawOffsetX = Clamp(-sin(bearing) / sin(halfFov), -1, 1)`，叠加 `offsetNoiseStd` 噪声并钳位 `[-1, 1]`；
     - `rawOffsetY = Clamp(0.55 - 0.90 * distRatio, -0.85, 0.85)`（近处靠画面下方、远处靠上方），叠加 `0.5 * offsetNoiseStd` 噪声；
     - 像素宽 `wPx = Clamp(frameWidth * (2 * angularRadius / fovRad) * visibleFraction, 6, frameWidth)`，像素高 `hPx` 按目标物理宽高比计算（块 1:1，对手车 0.65:1），结合 `centerX/Y` 得到合法夹紧的 `bbox_x1..y2`；
     - `estimatedRange` 由带噪 `wPx` 反推（仅作粗略视觉测距参考，不泄露精确距离）。
   - `selected_target` 选最大 bbox 面积（`wPx * hPx`）的检测下标（并列取先，对齐 MBri `hunt.py`）。
5. **采样节拍与延迟队列**：
   - `intervalTicks = Math.Max(1, (int)Math.Round(1.0 / (cfg.Fps * tickSeconds), MidpointRounding.AwayFromZero))`
   - 在 `tick % intervalTicks == 0` 时调用 `Capture(tick, simT)` 并将 `(deliverTick = tick + cfg.LatencyTicks, frame)` 入队；
   - 每 tick 从队首弹出所有 `deliverTick <= tick` 的帧，更新 `_latestDelivered`；
   - `CurrentFrame(simT)` 计算 `ageMs = Math.Max(0, (simT - _latestDelivered.CaptureT) * 1000.0)`；若尚未收到任何帧或 `ageMs > cfg.MaxAgeMs`，输出 `vision_status = "stale"` 的空检测帧（保留 `sequence` / `age_ms` / `fov_deg` / `max_range` 供诊断与 F3 渲染）。
   - `Reset()`（重启或 `ResetRobot` 时清空延迟队列，避免重启前旧帧污染重启后的首帧）。

### 3.3 本地里程计与 IMU（`Sim.Core/LocalMotionEstimator.cs`，新建）
每台配置了 `LocalMotion`（非 `none`）的小车持有一个 `LocalMotionRuntime`：
- 初始锚点与 `ResetRobot` 时调用 `Reset(r.X, r.Y, r.Th)`，将 `OdomX = 0`, `OdomY = 0`, `OdomTh = 0`, `YawDelta = 0`，并按 `(seed, isUs, "gyro_bias")` 采样恒定零偏（`wheel_odom_imu` 默认 ±0.008 rad/s）。
- 每 tick 根据本步真实位移 `(dx, dy)` 与航向变化 `dth`（相对上一 tick）：
  - 投影到车体系前向位移 `dForward` 与侧滑量 `|dLateral|`；
  - 轮滑衰减：当大侧滑、高转速或处于堵转/撞击时（`|dLateral| > 0.005` 或 `r.IsStalled`），模拟轮胎空转/打滑——轮速读数向 `r.CmdV` 偏移（由 `SlipFactor` 控制，如 0.35），叠加确定性噪声得 `vx`、`wz`；
  - 航位推算积分：`OdomTh = Norm(OdomTh + wz * dt)`，`OdomX += vx * cos(OdomTh) * dt`，`OdomY += vx * sin(OdomTh) * dt`；
  - 若 `wheel_odom_imu`：`gyroZ = trueWz + gyroBias + gyroNoise`，`YawDelta = Norm(YawDelta + gyroZ * dt)`。

### 3.4 跑偏、传感偏置与 MuJoCo 摩擦缩放接线
- **底盘直线跑偏 `TurnBias`**：
  - 统一辅助函数 `DriveBiasOmega(RobotRuntime r)`：
    ```csharp
    var bias = r.Vehicle.TurnBias ?? 0;
    if (bias == 0 || Math.Abs(r.CmdV) <= 1e-6) return 0;
    var ratio = Js.Clamp(r.CmdV / Math.Max(0.05, r.Vehicle.MaxSpeed), -1.0, 1.0);
    return bias * ratio;
    ```
  - `PhysicsWorld.MotionFor`（`src/Sim.Core/Physics.cs`）：`wCmd += DriveBiasOmega(r);`（仅当 `bias != 0` 时变动，0 时浮点计算与旧版逐位相同）。
  - `MujocoPhysicsBackend.SetControls`（`src/Sim.Mujoco/MujocoPhysicsBackend.cs`）：`cmdW += DriveBiasOmega(robot);`（同上，0 时逐位不变）。
- **传感偏置 `GrayBias` / `IrBias`**：
  - `SensorSampler.SampleSensorChannelFor`（`src/Sim.Core/Sensors.cs`）：在叠加随机噪声之后、迟滞与限幅之前：
    - `Gray` 通道若 `r.Vehicle.GrayBias is { } gb && gb != 0`，`value += gb;`
    - `IrDistance`/`IrGround`/`IrEdge`/`Digital` 通道若 `r.Vehicle.IrBias is { } ib && ib != 0`，`value += ib;`
- **MuJoCo 轮地摩擦缩放**：
  - `MujocoPhysicsBackendFactory.Create`（`src/Sim.Mujoco/MujocoPhysicsBackendFactory.cs`）：当调用方未显式覆写 `WheelContactOptions` 且 `context.Scenario.Physics` 带有 `WheelSlideFrictionScale` 或 `WheelLateralFrictionScale` 时，按基础摩擦（v1 `5.0`，v2 `6.0` / 侧向 `0.60`）乘以对应缩放系数构造 `WheelContactOptions`；
  - 两字段均为 `null` 时传 `default(WheelContactOptions)`，**确保 `V1ModelSha256` 与 `V2ModelSha256` 逐位不变**。

### 3.5 `MatchEngine` 与 `MbriFsmController` 接线
- `MatchEngine` 构造时：
  - 若 `us`/`them` 配置了 `Vehicle.Camera`（且 `Preset != "off"`），创建对应 `SimulatedCameraRuntime`；并在构造后及每 tick `Step` 尾部同步采样更新；
  - 若 `us`/`them` 配置了 `Vehicle.LocalMotion`（且 `Mode != "none"`），创建对应 `LocalMotionRuntime`，在 `Step` 尾部更新并在 `ResetRobot` 时重置；
  - 若某侧 `Vehicle.Controller == "mbri"` 且该侧启用了 `SimulatedCameraRuntime`，把该侧 `MbriFsmController.VisionSource` 绑定到 `camera.ToMbriVisionFrame()`，并将 `MbriFsmController.VisionDisclosureTag` 设为 `"simulated-camera"`（默认 `"privileged-truth"`）。
- `MatchEngine.BuildObservation(RobotRuntime r)`：
  - 检查 `isRealistic = string.Equals(r.Vehicle.ObservationMode, ObservationModes.Realistic, StringComparison.Ordinal)`；
  - `isRealistic == false`：保持现有全部字段不变，仅在启用 `Camera` / `LocalMotion` 时附加可空字段；
  - `isRealistic == true`：设置 `ObservationMode = "realistic"`、`Opponent = null`、`Objects = null`、`Robot = new RobotView { Vehicle = r.Vehicle }`，并填充 `Camera` / `LocalMotion`。
- `MatchEngine.BuildSnapshot()`：仅在至少一侧启用时填充 `CameraFrames` / `LocalMotions`，否则 `null`。
- `MatchEngine.BuildReplayHeader()`：仅在至少一侧为 `realistic` 时填充 `ObservationModes`；通过 `Scenario` 上的元数据或可选构造参数保留 `DomainRandomizationSummary` 写入 `ReplayHeader.DomainRandomization`。

### 3.6 领域随机化派生器（`Sim.Core/DomainRandomizer.cs`，新建）
- 纯静态入口：`DomainRandomizer.Apply(Scenario baseScenario, DomainRandomizationConfig config, long seed, int matchIndex)`；
- `config.Preset == "off"` 时直接返回原 `baseScenario` 引用与 `null` 摘要；
- 非 `off` 时深拷贝派生新 `Scenario`：
  - 公共场地/规则参数：`Parameters["BLOCK_MU_K"]`、`Parameters["COLLISION_RESTITUTION"]`、`Parameters["cmdLatencyFrames"]`（取整）、`Parameters["grayNoise"]`、`Parameters["irNoise"]`；若 `Physics?.Backend == "mujoco"`，同步派生 `WheelSlideFrictionScale` 与 `WheelLateralFrictionScale`；
  - 分角色车辆独立派生（`us` / `them` 各自用 `us.*` / `them.*` 随机键）：`MaxSpeed`、`AccelK`、`Mass`、`LatFrictionK`、`AngDamping`、`TurnBias`、`GrayBias`、`IrBias`；若该车配了 `Camera`，按区间微调 `BaseDropRate`/`FarDropRate`/`LatencyTicks`；
  - 分角色出生位姿微扰：`Field.Starts[role]` 叠加 `(dx, dy, dth)` 并严格钳位在 `Field.StartZones[role]` 内（留足 `0.02 m` 边界余量防越界校验失败）；
  - 返回前调用 `derived.Validate()` 自检，确保派生出的任何 `Scenario` 都是 100% 合法协议对象。

---

## 4. CLI、示例策略与 Gauntlet 设计（`Sim.Cli` / `controllers` / `tools/gauntlet`）

### 4.1 `Sim.Cli` 参数与行为
在 `Program.cs`、`MatchRunner.cs`、`BatchCommand.cs` 统一支持加性参数（经公共辅助 `PerceptionCliOptions` 解析校验，非法参数退出码 2）：
- `--obs-mode-us <privileged|realistic>`、`--obs-mode-them <privileged|realistic>`
- `--camera-us <off|mbri_yolo8|fast_cam15|ideal_pinhole>`、`--camera-them <...>`
- `--odom-us <none|wheel_odom|wheel_odom_imu>`、`--odom-them <...>`
- `--dr <off|mild|heavy>` 与 `--dr-config <path>`（两者同时显式指定时报错退出码 2）
- 应用顺序：`加载场景 → 应用 --builtin-* 覆盖 → 应用 --obs-mode/--camera/--odom 覆盖 → 对每局 (seed, idx) 调用 DomainRandomizer.Apply`。
- `BatchCommand` 将派生后的 `Scenario` 与 `DrSummary` 交给 `MatchRunner`，落盘回放自然包含派生后场景与 `ReplayHeader.DomainRandomization`，保证 `replay-check` 100% 复现。

### 4.2 `controllers/realistic_example_controller.py`（新建）
- 零外部依赖（纯 Python 标准库 `json`/`math`/`sys`），遵循 JSONL stdio 协议并回显 `requestId` + `note`；
- 严格断言只读取 `rawSensors`、`camera`、`localMotion`、`timer`、`scores`（内部不含任何 `obs["opponent"]`、`obs["objects"]`、`robot["x"]` 读取代码）；
- 状态机流程：
  1. `MOUNT`：检测四路灰度均值 `< 450` 视为在台下，利用前后灰度差与计时节拍执行倒车登台（兼容 legacy 与 MuJoCo v2 爬坡节奏），连续上台后转入 `PATROL`；
  2. `EDGE_GUARD`：任一前/侧灰度 `< 420` 或铲下红外失落时立即退回并转向台心（若 `localMotion` 存在，额外结合近期航向变化减少原地抖动）；
  3. `TRACK_BUFF`：消费 `camera` 帧（检查 `vision_status == "target"` 且 `age_ms <= 450`）：优先找面积最大的 `buff` 目标，按 `offset_x` 做比例转向 + 前冲推块；若近处正前方出现大面积 `debuff`（且无更近 `buff`），向反侧偏转规避；
  4. `PATROL`：无有效视觉目标时以平滑旋转+弧线巡台搜索能量块，并处理 `stale` / `no_target` 优雅回退。

### 4.3 `tools/gauntlet/run_gauntlet.py` 扩展
- 新增 CLI 参数：`--obs-mode-us`、`--camera-us`、`--odom-us`、`--dr`、`--dr-config`、`--hardware-matrix`；
- **换边对称规则**：当 `--swap-sides` 开启时：
  - 正向局（受测方在 `us`）：传 `--obs-mode-us` / `--camera-us` / `--odom-us`；
  - 换边局（受测方在 `them`）：自动传 `--obs-mode-them` / `--camera-them` / `--odom-them`，而对手侧保持默认（陪练内置策略不受影响）。
- **多硬件矩阵对比 `--hardware-matrix`**：
  - 语法示例：`--hardware-matrix "mbri8:camera=mbri_yolo8,odom=none;cam15_imu:camera=fast_cam15,odom=wheel_odom_imu;ideal:camera=ideal_pinhole,odom=none"`；
  - 对每个配置项在相同 `--seeds` / `--opponents` / `--dr` / `--swap-sides` 下执行，统一输出 `report.md`（顶层「硬件配置对比总表」+ 分配置明细）与 `report.json`（含 `hardwareComparison[]`）；
  - 更新 `tools/gauntlet/selftest.py` 覆盖真实非特权策略 + DR + 换边对称 + 硬件对比矩阵自测。

---

## 5. Godot 桌面端设计（`godot/src/`）

### 5.1 设置与预检（`DesktopSettings.cs` / `ControllerPreflight.cs` / `SettingsPanel.cs` / `SettingsUiText.cs` / `Main.cs`）
- `ControllerProfile`（或独立 `PerceptionSettings` 嵌套在 `DesktopSettings` 中，推荐在 `ControllerProfile` 上加性挂 3 个可选字段：`ObservationMode` 默认 `"privileged"`、`CameraPreset` 默认 `"off"`、`LocalMotionMode` 默认 `"none"`；在 `DesktopSettings` 顶层加 `DomainRandomizationPreset` 默认 `"off"`）：
  - 旧配置文件反序列化时缺失字段自动取默认值，100% 向后兼容；
  - `DesktopSettings.ApplyToScenario` 把双方观测模式/相机/里程计写入 `Scenario.Vehicles`，并当 `DomainRandomizationPreset != "off"` 时调用 `DomainRandomizer.Apply(scenario, preset, scenario.Seed, matchIndex: 0)`（把 DR 摘要同步显示在 HUD/日志中）；
  - `ControllerPreflight.BuildProbeObservation(ControllerProfile profile, string role)` 按 `profile.ObservationMode`/`CameraPreset`/`LocalMotionMode` 生成对应探测帧，使纯感知控制器在 F10 点「预检」和应用设置时均一次通过。
- **F10 UI 布局**：
  - 「小车控制器」页：在「我方·BLUE」与「对手·RED」各自卡片内增加紧凑一行「观测 / 相机 / 里程计」三联下拉（保持 1280×720 下不产生多余横向溢出，利用既有垂直滚动区干净排布）；
  - 「仿真参数」页顶部增加「领域随机化（DR）」档位选择器（`关闭 / 轻度 / 严酷`）与一行简明说明。
  - 更新 `SettingsUiText.cs` 与 `SettingsInteractionTests.cs` 覆盖新字段校验、序列化往返与默认值不变量。

### 5.2 `F3` 3D 相机视锥与检测叠加层（`DebugOverlayProjection.cs` / `ArenaVisualizer.cs` / `HudPanel.cs`）
- `DebugOverlayProjection.cs`（保持纯 C# 无 Godot 依赖，链入 `Sim.Tests`）：
  - 新增 `DebugCameraDetectionVisual`（标签、置信度、`offset_x`、估计方向射线终点）与 `DebugCameraOverlay`（视锥原点、左右边界射线、分段扇弧点、`Sequence`、`Status`、`AgeMs`、`FovDeg`、`Detections`）；
  - `DebugRobotOverlay` 追加 `Camera`（`DebugCameraOverlay?`）与 `LocalMotion`（`LocalMotionView?`）；
  - `FormatChannelTableBbcode` 仅当 `Camera != null` 或 `LocalMotion != null` 时追加对应摘要行，默认配置下 F3 表格与包 1/包 2 布局完全一致。
- `ArenaVisualizer.cs`：
  - 复用既有 `F3` 调试 `ImmediateMesh` 管线，在启用模拟相机时绘制：
    - 相机水平 FOV 视锥（左右边界 + `maxRange` 处 12 段圆弧，我方淡青、对手淡粉，`stale` 帧灰显）；
    - 检测方向标线与小菱形标记（从相机原点按 `offset_x` 反推的观测方位角 + `estimated_range` 绘制，绿=`buff`、红=`debuff`、黄=`opponent`——只画**相机所认为的检测位置**，直观对比“相机看到的位置 vs 3D 场地里块的真实位置”，噪声与延迟一目了然！）。
- `DesktopFastReplay.cs`：无需绕路，因为 `DesktopSettings.ApplyToScenario` 已把感知配置与 DR 写入 `Scenario`，一键「推演回放」自动执行并把完整 `Snapshot.CameraFrames` + DR `Scenario` + `ReplayHeader` 保留到时间轴与「保存」文件。

---

## 6. 风险与防护清单

| 风险点 | 防护措施 |
| --- | --- |
| `RobotView` 字段改为可空影响既有测试或旧序列化形状 | `privileged` 路径始终显式赋值非空；新增专门的序列化逐字节对照单测 |
| 模拟相机或里程计误消费主 `Mulberry32` 导致基线漂移 | 所有新随机抽样严格走独立 `Mix32` 函数；新增“开相机 vs 关相机下主事件流/块布局逐位一致”单测 |
| MuJoCo DR 改了轮地摩擦但回放 `replay-check` 哈希不匹配 | 摩擦缩放持久化进 `PhysicsSpec` 并直接参与 `MujocoModel.Generate` 哈希；端到端单测覆盖 MuJoCo v2 DR 录回放 + `replay-check` |
| DR 起跑位姿微扰越出 `StartZone` 导致 `Scenario.Validate()` 失败 | `DomainRandomizer` 严格按 `StartZone` 四边留 `0.02 m` 钳位并在返回前执行 `Validate()` 断言 |
| F10 新增控件在 1280×720 截断或重叠 | 复用垂直滚动容器与紧凑 HBox 行；验收阶段实跑真实 GPU 1280×720 窗口截图肉眼逐项检查 |
| 既有 `SettingsInteractionTests` 文案/校验模板计数校验 | 同步维护 `SettingsUiText.cs` 校验模板与测试计数断言 |
