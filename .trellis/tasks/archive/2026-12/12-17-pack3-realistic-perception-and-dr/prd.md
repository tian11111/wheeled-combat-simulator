# 包 3：非特权模拟感知与领域随机化压测（12-17-pack3-realistic-perception-and-dr）

## 背景与目标

包 1 打通了外部策略全赛程可视化调试闭环（4 档控制器、`note`、`F3` 传感器叠加层），包 2 修复了 MuJoCo v2 各向异性轮地摩擦并建立了 3 档纯 C# 陪练池、条件录回放、Gauntlet 轮巡与桌面确定性推演。

但当前距离「在未拿到实车前就能开发可直接迁移到实车的策略」仍存在两个核心缺口：
1. **观测特权泄漏**：`MatchEngine.BuildObservation` 始终向下游发送全局上帝真值（`robot.x/y/th/onPlatform/hang`、`opponent.x/y/th/state`、`objects.buffs/debuffs`），外部策略容易在无意间依赖真车不存在的坐标，且缺少与真车 YOLO 视觉流同口径的确定性模拟相机和可选本地里程计/IMU；
2. **参数漂移与硬件选型缺压测工具**：缺少跨局确定性领域随机化（摩擦/质量/电机极速/左右轮跑偏/指令延迟/灰度红外灯光漂移/开局微扰/相机退化），无法定量评估策略抗参数漂移能力或对比不同相机/码盘/IMU 硬件选型对胜率的影响。

包 3 聚焦「非特权模拟感知 + 领域随机化压测 + 全链路 CLI/Gauntlet/桌面可视化」，为 Sim-to-Real 策略研发与硬件选型奠定可复现、可审计的工程底座。

---

## 核心需求（R1–R8）

### R1. 分角色非特权观测隔离（`privileged` vs `realistic`）
- 协议层（`VehicleProfile` / `Observation` / `ReplayHeader`）加性新增 `observationMode`（`privileged` | `realistic`，默认 `null` 等价 `privileged`）。
- 默认 `privileged` 路径下，所有既有 `Scenario`、`Observation`、`Snapshot`、`ReplayHeader` 与基线 `replays/seed-42.json` **逐字节不变**。
- 当任一角色启用 `realistic` 模式时，`BuildObservation` 严格剥离全部全局真值与裁判特权字段：
  - `opponent = null`、`objects = null`（JSON 中省略）；
  - `robot` 仅保留自车静态配置 `vehicle`，剥离 `x/y/th/v/w/onPlatform/hang/state/action`；
  - 保留 `requestId`、`tick`、`t`、`role`、`timer`、`scores`、`rawSensors`、`sensorLayout`、`sensors`（仅由 `rawSensors` 派生的兼容别名）、`perception`（仅元数据）、可选 `camera`（模拟车载相机帧）与可选 `localMotion`（带打滑/漂移的本地里程计/IMU）。
- 允许分角色独立配置（如我方 `realistic` 对战对手 `aggressor` / `rusher` / `guardian` / `mbri`）。
- 桌面外部控制器预检（`ControllerPreflight`）按角色配置的 `observationMode` / `camera` / `localMotion` 发送对应形态的探测帧，确保纯感知策略也能正常通过预检。

### R2. 确定性模拟车载相机（对齐 `VisionStreamFrame` 词表 + 3 档硬件预设）
- 在 `Sim.Core` 实现纯确定性、零 IO、零墙钟的 `SimulatedCamera`，独立随机流基于 `Mix32`/`HashString32` 派生，**绝不位移主 `Mulberry32` 序列**。
- 输出 DTO `CameraFrame` 字段语义与既有 `VisionStreamFrame` / `tools/yolo-bridge` 保持对齐：`sequence`、`vision_status`（`target|no_target|stale|error`）、`capture_t`、`sim_t`、`age_ms`、`frame_width`、`frame_height`、`fov_deg`、`max_range`、`selected_target`、`detection_count`、`detections[]`（含 `class_id`、`target_type`、`label`、`confidence`、`bbox_x1..y2`、`center_x/y`、`offset_x/y`、`estimated_range`）及选中目标扁平副本 `label`/`confidence`。
- 完整建模能力（均支持参数化覆盖）：
  - 水平 FOV、最远有效距离、前向安装偏移；
  - 2D 视线角区间遮挡（近处能量块与对手车会遮挡后方目标，部分遮挡按可见比例衰减置信度，legacy 与 MuJoCo 后端语义一致）；
  - 固定帧率采样周期 + 流水线延迟队列（真实 `age_ms` 与超窗 `stale` 判定）；
  - 距离相关置信度衰减、`offset_x/y` 与 bbox 像素抖动、距离相关漏检（FN）与小概率 `buff↔debuff` 误分类；
  - 可配置是否检出对手车（`detectOpponent`）以及是否包含台下/已出台能量块。
- 预置 3 档硬件预设：
  - `mbri_yolo8`（90° FOV、~8 FPS、2 tick/100 ms 延迟、320×240、仅能量块，贴近树莓派 4B INT8 YOLO）；
  - `fast_cam15`（80° FOV、~15 FPS、1 tick/50 ms 延迟、640×480、含对手检测，贴近 Jetson/高算力前视相机）；
  - `ideal_pinhole`（90° FOV、20 FPS、0 延迟、0 噪声/0 漏检/0 误分类，保留视场与遮挡，用于消融定位「几何受限 vs 感知噪声」）。
- **内置 `mbri` 联动**：当 `vehicles[].controller == "mbri"` 且该车配置了模拟相机时，`MatchEngine` 将 `MbriFsmController.VisionSource` 切到消费 `SimulatedCamera`，事件流如实标注 `vision="simulated-camera"`（未配相机时保持既有 `MbriVisionProjector` + `vision="privileged-truth"` 逐位不变）。

### R3. 可选本地运动传感（里程计 / IMU，3 档预设）
- 在 `VehicleProfile` 加性新增 `localMotion` 配置（默认 `null` / `none`），面向硬件选型对比提供 3 档预设：
  - `none`（默认最严苛：不提供任何速度/姿态估计，对齐当前 MBri 纯灰度+红外+相机）；
  - `wheel_odom`（带轮滑衰减、高斯/均匀噪声的局部线速度 `vx`、角速度 `wz` 与相对出发/复位点的航位推算 `odomX`/`odomY`/`odomTh`，碰撞或打滑后真实累积漂移）；
  - `wheel_odom_imu`（在 `wheel_odom` 基础上增加带慢漂零偏与白噪声的 `gyroZ` 与相对积分航向 `yawDelta`）。
- 铁律：`odomX`/`odomY`/`odomTh`/`yawDelta` 严格以本车出发/重启位姿为 `(0, 0, 0)` 原点，**绝不泄漏全局场地绝对坐标或绝对朝向**；随机流独立派生，不触碰主 `Mulberry32`。

### R4. 确定性领域随机化（Domain Randomization）与底盘跑偏建模
- 在 `Sim.Core` 实现确定性 `DomainRandomizer`（`Scenario → (DerivedScenario, DomainRandomizationSummary)`），按 `(drConfig, seed, matchIndex)` 在开局前派生出具体扰动场景。
- **底盘直线跑偏与传感偏置（协议加性，默认 0 位不变）**：
  - `VehicleProfile.TurnBias`（rad/s，范围 `[-1.0, 1.0]`，默认 `null`）：行驶时按 `cmdV / maxSpeed` 比例叠加等效偏航偏置（静止 `cmdV=0` 时恒为 0，零漂移），`PhysicsWorld` 与 `MujocoPhysicsBackend` 统一生效；
  - `VehicleProfile.GrayBias`（`[-200, 200]`）与 `VehicleProfile.IrBias`（`[-0.25, 0.25]`）：模拟现场灯光与表面反射率漂移，叠加在噪声前后经限幅/迟滞输出；
  - `PhysicsSpec.WheelSlideFrictionScale` 与 `PhysicsSpec.WheelLateralFrictionScale`（仅 MuJoCo 合法，范围 `(0.1, 3.0]`，默认 `null`）：使 MuJoCo v2 的 DR 轮地摩擦扰动随 `ReplayFile.Scenario` 持久化并进入 `PhysicsModelSha256`，确保 DR 录制的 MuJoCo 败局回放可 100% 通过 `replay-check`。
- 扰动覆盖维度：
  - 动力学：最大速度、加速度 `accelK`、质量、轮地摩擦（legacy `latFrictionK` + MuJoCo 纵/侧向摩擦）、角阻尼 `angDamping`、块摩擦 `BLOCK_MU_K`、碰撞恢复 `COLLISION_RESTITUTION`、左右轮跑偏 `turnBias`；
  - 控制与传感：`cmdLatencyFrames`（0–2 帧）、灰度/红外噪声倍率与偏置漂移、模拟相机延迟与漏检倍率（若启用相机）；
  - 初始条件：起跑区约束内的位置/航向微扰。
- 预置档位：`off`（默认，零影响）、`mild`（比赛日轻扰动）、`heavy`（严酷压测），以及自定义 JSON 配置文件（`--dr-config <path>`，非法区间退出码 2）。
- 任何经 DR 跑出的局，若由 `batch --record-on` 或桌面推演落盘为 `sim-replay-v1`，其 `Scenario` 保存派生后参数、`ReplayHeader` 记录 `domainRandomization` 摘要与 `observationModes`，`Sim.Cli replay-check` 与 Godot `--parity-check` 必须 100% 复现。

### R5. 纯感知标杆示例策略
- 保留既有 `controllers/example_controller.py` 原封不动。
- 新增 `controllers/realistic_example_controller.py`：
  - 严格只消费非特权观测（`rawSensors`、`camera`、可选 `localMotion`、`timer`、`scores`），绝不访问 `opponent`、`objects` 或 `robot.x/y/th`；
  - 完成全流程闭环：灰度/红外辅助倒车登台 → 灰度避边巡台 → 依据模拟相机 `detections`（`offset_x` / 面积）追击 `buff` 块、避让近距 `debuff` 块 → 输出可读 `note` 调试状态；
  - 作为外部策略开发模板与端到端回归基线，在 `legacy` 与 `mujoco-v2` 场景下零 fault 跑完全场并具备真实登台与得分能力。

### R6. CLI 与 Gauntlet 多硬件对比压测
- `Sim.Cli`（`match` / `replay-record` / `batch`）新增：
  - `--obs-mode-us` / `--obs-mode-them`（`privileged|realistic`）
  - `--camera-us` / `--camera-them`（`off|mbri_yolo8|fast_cam15|ideal_pinhole`）
  - `--odom-us` / `--odom-them`（`none|wheel_odom|wheel_odom_imu`）
  - `--dr`（`off|mild|heavy`）与 `--dr-config <path>`
- `tools/gauntlet/run_gauntlet.py` 扩展：
  - 透传上述参数；开启 `--swap-sides` 时，换边局自动将受测策略的观测/相机/里程计配置映射到 `them` 侧，保证红蓝评测严格对称；
  - 支持 `--hardware-matrix`（多组 `name:camera=...,odom=...` 预设批量对比），在 `report.md` / `report.json` 中汇总各硬件配置在相同种子、对手与 DR 条件下的胜率、平均净胜分、掉台率与 fault 统计；
  - 报告显式记录 `observationMode`、相机/里程计预设、DR 档位与每场落盘回放路径。

### R7. Godot 桌面端设置与 `F3` 模拟相机 3D 可视化
- `DesktopSettings` 与 F10 设置面板扩展（向后兼容旧 `wushu-ring-settings.json`）：
  - 在「小车控制器」页按角色增加「观测模式」「模拟相机」「里程计 / IMU」下拉选择；
  - 在「仿真参数」页增加「领域随机化（DR）」档位下拉（`关闭 / 轻度 / 严酷`），支持本地一键复现单局 DR；
  - 桌面「推演回放」与「保存」完整兼容 `realistic` + 模拟相机 + DR 场景。
- `Snapshot` 加性新增 `cameraFrames`（`Dictionary<string, CameraFrame>?`，无车启用相机时为 `null`），`DebugOverlayProjection`、`ArenaVisualizer` 与 `HudPanel` 同步扩展：
  - 按 `F3` 开启调试叠加层时，若角色启用了模拟相机，3D 场地实时画出水平 FOV 视锥边界与扇弧、已检测目标高亮与连线（绿=`buff`、红=`debuff`、黄=`opponent`，`stale` 帧虚化/灰显）；
  - F3 数值面板追加紧凑的相机帧摘要行（帧号、`ageMs`、状态与检测列表）及 `localMotion` 读数（未启用时不占空间）；
  - 实况与回放自动共用同一渲染逻辑。

### R8. 文档、规范与诚实性约束
- 同步更新 `.trellis/spec/sim/`（新增非特权感知与 DR 契约文档并更新 `index.md`）、`docs/CLI.md`、`godot/README.md`、`tools/gauntlet/README.md`、`README.md`。
- **保真度诚实性红线**：本包全部模拟相机参数、里程计漂移系数与 DR 范围均为**工程预设/可配模型**，**不晋升 `fidelity.json` 任何子系统等级**；`V1ModelSha256`、`V2ModelSha256`（默认路径）与 `replays/seed-42.json` 保持 100% 逐位不变。

---

## 显式非目标

- 不接入真机实时硬件驱动、不实现具体电控串口/CAN 日志转换器（留待实车日志格式敲定后在 `08-28` 或包 4 专项推进）；
- 不在仿真内核引入真实像素渲染或深度学习推理（图像像素永不进入协议，继续由 `yolo-bridge` 承接外部真实权重）；
- 不修改 `fidelity.json` 任何子系统的保真度等级，不放宽任何既有门禁。

---

## 验收标准

1. **零回归基线**：`dotnet test src/Sim.Tests/Sim.Tests.csproj` 全绿（既有 920 条测试零破坏，`V1ModelSha256` / `V2ModelSha256`、`replays/seed-42.json` 逐位一致，`Sim.Cli replay-check replays/seed-42.json` 通过）。
2. **非特权隔离硬验证**：单测验证 `realistic` 模式下序列化 JSON 绝对不含 `opponent`、`objects`、`robot.x/y/th/v/w/onPlatform/hang`，且 `privileged` 模式 JSON 逐字节不变。
3. **模拟相机 & 里程计语义验证**：单测覆盖 FOV 裁切、`offset_x` 符号、2D 遮挡（含部分遮挡置信度衰减）、延迟队列与 `stale`、确定性可复现（主 `Mulberry32` 零位移）、`mbri` 接入 `simulated-camera` 事件披露、`wheel_odom`/`wheel_odom_imu` 相对原点归零与漂移特性。
4. **DR 与 MuJoCo 回放一致性验证**：单测覆盖 `off`/`mild`/`heavy`/自定义 JSON、起跑区钳位、`turnBias` 静止零漂移与行驶偏航、legacy 与 MuJoCo v2 下的 DR 局通过 `batch --record-on all` 落盘后全部 100% 通过 `Sim.Cli replay-check`（含 MuJoCo 哈希校验）。
5. **纯感知标杆策略与 Gauntlet 端到端验证**：`controllers/realistic_example_controller.py` 在 legacy 与 MuJoCo v2 场景下以 `--obs-mode-us realistic --camera-us mbri_yolo8 --dr mild` 跑完全场 0 fault 且真实登台得分；`tools/gauntlet/selftest.py` 覆盖换边对称参数映射与 `--hardware-matrix` 对比报告生成并全绿。
6. **Godot 构建、无头冒烟与真实窗口视觉复验**：`godot/GodotSim.csproj` 0 警告 0 错误；Godot headless `--parity-check`、`--settings-smoke`、`--camera-smoke`、`--edit-smoke` 全绿；真实 1280×720 窗口下验证 F10 新增配置项（不截断、不重叠）、应用 `realistic + mbri_yolo8 + mild DR`、推演进回放与 `F3` 3D 相机视锥/检测叠加层清晰可见。
