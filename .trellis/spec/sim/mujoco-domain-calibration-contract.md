# MuJoCo 域标定契约（domain-calib-v1）

> 来源：任务 10-02-mujoco-domain-calibration。改轮-地接触参数、原地转向补偿、
> MuJoCo 模型几何/执行器、或任何"MuJoCo 域行为钉值"测试之前，先读本文件。

## 1. Scope / Trigger

- 触发：`Sim.Mujoco` 中 `WheelContactOptions` / `DefaultInPlaceTurnCompensation` /
  `MujocoModel` 几何与执行器常量的任何改动；任何依赖 MuJoCo 轨迹的测试钉值重录。
- 与 legacy 的边界：全部定值只落在 `Sim.Mujoco`（模型/驱动层），legacy 物理零改动。
  每轮收尾必须 `replay-check replays/seed-42.json` 逐位 PASS。

## 2. 定值与锚点等级（改值前先确认等级）

| 量 | 值 | 锚点等级 | 位置 |
|---|---|---|---|
| 轮-地滑动摩擦 | v1 **5.0** / v2 纵向 **6.0** + 侧向 **0.60**（condim 3 / spin 0.02 / roll 0.002；v2 每子步轮-地接触帧对齐，原生 pyramidal 锥） | **工程初值**（v1 沿用 10-02 扫描峰 2.54 rad/s；v2 2026-12-17 包 2 各向异性对齐实测 **2.557 rad/s**、四航向极差 0.000 rad/s、2 s 推块 0.544 m） | `MotorDriveOptions.WheelContactOptions` + `MujocoContacts.AlignAnisotropicWheelContacts` |
| 原地转向补偿 | **10.0**（原 4.0） | 工程初值（duty 饱和所需） | `MujocoPhysicsBackend.DefaultInPlaceTurnCompensation` |
| 电机真值 | τ_stall 1.72 / ω_noload 4π / kv 0.136873 | **真车锚点**（2342 datasheet，不得改） | `MujocoModel.Mjc*` |
| v2 几何/质量 | 轮径 0.0325 / 轮距 0.229 / 整车 3.5 kg 等 | **真车锚点**（mesh 实测，不得改） | `MujocoModel.*V2` |
| v2 转向带 | 稳态偏航带 **[2.0, 2.8] rad/s**（各向同性对照 `LateralSlide=-1` 维持 [1.0, 1.35]） | 工程初值贴近真车锚点（~2.4 rad/s） | `MujocoDomainCalibrationTests` / `Pack2MujocoTests` |

- **物理机理（2026-12-17 包 2 解决各向同性缺口）**：四轮固定朝向滑移转向在各向同性摩擦下是过约束系统
  （10-02 实测 v2 上限 1.17 rad/s）。包 2 在 **v2 专属**子步管线中通过 `mj_step1` →
  `MujocoContacts.AlignAnisotropicWheelContacts`（将轮-可行驶面接触切向帧实时投影到车体滚动轴 `+X`
  与轮轴侧向并写 `(6.0, 0.60)`）→ `mj_makeConstraint` + `mj_island` + `mj_projectConstraint` +
  `mj_fwdVelocity` → `mj_step2` 实现 100% 航向不变的各向异性轮地接触；**不动 2342 电机真值与实测几何**，
  **v1 路径与 `V1ModelSha256` 逐位零改动**。同时 `MujocoPhysicsBackend` 放开至 `0..Scenario.MaxBlocks`（12 块）。
- 注入语义：`WheelContactOptions.Condim==0`（default）＝"未设置 ⇒ 取每模型标定默认"；
  `LateralSlide==0`＝"v1 禁用 / v2 取 `DefaultV2LateralSlide=0.60`"，`>0` 显式注入，`<0` 显式回退各向同性对照。
  C# `default` 对 struct 是全零，禁止用属性初始值表达默认。

## 3. 模型身份连带（每次 MJCF 字节变化都会触发）

- `ModelSha256 = SHA256(xml ‖ assets ‖ optional "|aniso-lat=<lat>")`；v1 默认无资产且无各向异性标签，
  `MujocoVehicleMeshTests.V1ModelSha256` 维持逐位不变；v2 启用各向异性标签后身份哈希有意更新
  （`MujocoWheelSolrefTests.V2ModelSha256 = 2d69e775...59a5cb`），防止旧各向同性 v2 回放静默失配。
- 既有 MuJoCo 回放被 `CreateForReplay` 身份门禁拒绝、RL checkpoint 观测分布失效
  ——属预期代价，政策（用户 2026-10-02 拍板）：**直接改现有 v1/v2，不新增版本**；
  改模型 ⇒ RL 重训。
- `fidelity.json` **不因标定晋升**：工程初值标定不是真机保真度证据。

## 4. MuJoCo 域钉值重录纪律

模型/参数变化 ⇒ 轨迹变 ⇒ 下列钉值按新默认重录，但**重录前逐一复核"是轨迹平移
还是真回归"**（诊断程序放 `tmp/`，不入库）：

| 测试 | 钉什么 |
|---|---|
| `MujocoVehicleMeshTests.V1Scenario_KeepsTheRecordedModelHash` | v1 哈希 |
| `ScoreBlockExhibitionTests.Preroll_Seed42…` / `MatchRunnerExhibition…` / `DesktopLiveDriver…` | score_block 入场 tick（2026-10-02 起 369） |
| `ScoreBlockExhibitionTests.HandoffObservation…` | 11 维交接观测样本（±1e-4） |
| `IncapacitatedTests.MujocoMatch_FlippedRobotStops…` | 会翻覆的种子（当前 seed 5；摩擦越高越稳，需重扫 1..170） |
| `SearchClassificationFlowTests.*` | 场景口径：**目标必须在台上**（FindTargetFor 契约=只追台上目标）；台下目标旧通过依赖出生踢跳伪影 |
| `MujocoDomainCalibrationTests` | v1 偏航 ≥2.0 / v2 上限带 / 推块 ≥0.3 m |

- 临时探针的归宿：**转正**成有断言的测量用例（ITestOutputHelper 输出实测值）或删除，
  不留扫描型无断言测试。

## 5. 已知残余（勿当 bug 重查）

- 出生踢跳澄清（2026-12-17 包 2 实测）：10-02 历史备注的 `~0.45 m` 蠕爬源自 `v1` 在走道角
  `(3.5, 0.3)` 的旧场景观测；`v2` 真车在官方出发区、台面与 `ResetRobot` 后 5 s 零指令静漂实测仅
  **`0.001 m`（1 mm）**，已由 `Pack2MujocoTests.V2ZeroCommandSpawn_StaysStationaryWithinFiveCentimetersOver5s` 固化上限（`≤0.05 m`）。
- v2 双默认 FSM（2026-12-17 包 2 收口 `10-02`）：各向异性摩擦落地后，v2 官方场景 7/7 种子（含 seed 42 的 6:6、2 次 `BlockScore`）
  均可稳定倒车登台并产出真实 `BlockScore`，无需改动 `Fsm.cs` 默认分支。
- 6 cm 台沿仍保留 20° 工程倒角（待实车高速爬台录像与遥测后评估直角台阶）；最坏对撞残余压入（~27 mm）与
  mbri REMOUNT 台角/围栏卡位残例维持已披露状态。

## 6. 环境陷阱（Windows 专有）

- CLI 控制台输出重定向后是 GBK：grep 前先 `iconv -f GBK -t UTF-8 -c`。
- Git Bash 管道会把 git 输出 **CRLF 化**：`git show X | grep -c $'\r'` 判 blob 行尾是
  假象；验 blob 用 `git cat-file blob <rev>:<path> | od -c`。本仓库 blob 以 LF 存储
  （个别历史文件例外，如 `MujocoVehicleMeshTests.cs` 为 CRLF）——改文件前先 `od -c`
  看原状，**保持每个文件自己的行尾**，否则 diff 全文件翻转污染 blame。
