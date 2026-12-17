# Design：包 2 — MuJoCo 动力学结构修复与强对抗陪练体系

---

## 1. 总体分层与变更边界

```text
Sim.Protocol (纯 DTO/常量，只加不改)
  ├── Profiles.cs          VehicleControllers 新增 aggressor / rusher / guardian
  └── BatchMatchResult.cs  保持 sim-batch-result-v1 既有字段零破坏

Sim.Core (纯确定性内核，零 IO/引擎)
  ├── SparringProfiles.cs  [新增] 3 档内置陪练策略参数与决策分发（零影响 builtin/mbri）
  ├── Fsm.cs               读取可选行为配置（默认 null = builtin 逐位不变）；
  │                        仅在实测需要且 BackendId == Mujoco 时补最小 SEARCH 收敛修补
  └── MatchEngine.cs       按 vehicles[role].controller 派发 builtin/mbri/aggressor/rusher/guardian

Sim.Mujoco (仅改 v2 物理，v1 逐位不变)
  ├── MujocoNative.cs      新增 mj_step1 / mj_step2 / mj_makeConstraint / mj_fwdVelocity
  ├── MujocoContacts.cs    新增 ReadContacts (ABI 自检) 与 AlignAnisotropicContacts
  ├── MotorDriveOptions.cs WheelContactOptions 新增 LateralSlide（0=v2默认/v1禁用，-1=显式禁用）
  ├── MujocoModel.cs       v2 <option> 加 cone="elliptic"（v1 逐字节不变）；配合出生稳态修复
  └── MujocoPhysicsBackend.cs
                           0..Scenario.MaxBlocks 支持；v2 子步走 Step1 → 对齐轮地接触帧 →
                           MakeConstraint + FwdVelocity → Step2

Sim.Cli & tools/gauntlet/
  ├── Program.cs / MatchRunner.cs   新增 --builtin-us / --builtin-them 快捷覆写
  ├── BatchCommand.cs               新增 --record-on <loss|fault|drop|all> 与 --replay-dir <dir>
  └── tools/gauntlet/run_gauntlet.py [新增] 红蓝换边 × 多 seed 一键轮巡脚本

godot/ (纯表现与交互编排)
  ├── DesktopSettings.cs / ControllerWiring.cs / SettingsUiText.cs / SettingsPanel.cs
  │                        ControllerModes 接入 aggressor / rusher / guardian（双方对称）
  ├── DesktopFastReplay.cs [新增, 无 Godot 依赖, 链进 Sim.Tests] 确定性推演资格判定与回放装配
  └── HudPanel.cs / Main.cs 后台线程「推演回放」入口 + 载入时间轴回放

scenarios/sparring/        [新增] 4 套非对称对手/干扰阵场景模板
```

---

## 2. 模块一：Sim.Mujoco 结构性三件套（v2 专属 + 0–12 块通用）

### 2.1 航向不变的各向异性轮地摩擦（v2）

- **MJCF 层**：`MujocoModel.Header(sb, isV2)` 仅当 `isV2 == true` 时在 `<option>` 追加 `cone="elliptic"`，`v1` 生成 XML 逐字节不变。
- **接触帧对齐（每子步，仅 v2 默认或显式 `LateralSlide > 0`）**：
  1. `MujocoNative.Step1(_model, _data)`；
  2. 从 `qpos` 读取双车 `freejoint` 四元数，算各自世界系前向单位向量 `fwd = R(q)·(1,0,0)`；
  3. 遍历 `d->contact[0..ncon-1]`，仅匹配「一侧为轮 geom（`_usWheelGeoms`/`_themWheelGeoms`）且另一侧为场地可行驶面（`ground`/`platform`/`chamfer_*`）」的接触；
  4. 读取接触法向 `n = frame[0..2]`，正交投影 `t1 = normalize(fwd - (fwd·n)n)`（精确滚向），`t2 = normalize(n × t1)`（精确轮轴侧向），写回 `frame[3..8]` 并置 `friction[0] = μ_long`、`friction[1] = μ_lat`；
  5. 若本子步至少改写了一条接触，调 `MakeConstraint` + `FwdVelocity` 重建约束雅可比；
  6. `MujocoNative.Step2(_model, _data)`。
- **ABI 自校验门禁**：单测 `ContactAbi_FrameAndFrictionOffsetsMatchMujoco314` 在关闭各向异性改写（`LateralSlide = -1`）下读取静置车轮接触，强制断言法向 `|nz| > 0.98` 且 `friction == (6.0, 6.0, 0.02)`，防止任何偏移错位静默生效。
- **标定扫描与选值**：在实施步 2 实测 `LateralSlide ∈ {0.35, 0.45, 0.50, 0.60, 0.75}` 与 `μ_long ∈ {4.0, 6.0}`，按四项联合判据定初值：① 四航向稳态偏航 ∈ `[2.0, 2.7] rad/s`（贴近 2.4 锚点，不过快）；② 航向极差 `< 0.15 rad/s`；③ 2 s 推块 ≥ 0.30 m；④ 倒车登台与 v2 seed42 对局稳定无异常翻覆。数值标注为**工程初值**，不晋升 `fidelity.json`。

### 2.2 v2 零指令出生漂移诊断与收敛

- **诊断优先**（不盲猜）：先在 `tmp/` 或单测探针中采集 v2 零指令静置 5 s 的逐 tick `X/Y/Z/Pitch/Roll/WheelQvel` 与接触列表，区分根因：
  - A. `solref="0.02 1"` 轮软接触与前后/左右轮心不对称（`+0.073 / -0.077`, `+0.11635 / -0.11265`）引发的初始俯仰回弹滑动；
  - B. 起始 `z = ground + WheelRadiusV2` 与实测网格/球面接触的初始微小穿透冲量；
  - C. 轮铰链 `velocity` 执行器 `ctrl=0` 在低 `kv=0.136873` 下的微小溜车。
- **修复策略**：按诊断结论选最小物理合法修法（例如初始化时调用有界静置收敛或微调 v2 `solref` / spawn 贴地高度，但**绝不**用瞬移/人为锁速度伪造静止），并以 5 s 零指令静漂测试钉住回归上限。

### 2.3 MuJoCo 0–12 块放开

- `MujocoPhysicsBackend.Validate`：`context.Blocks.Count is < 0 or > Scenario.MaxBlocks` 才报错（替代 `!= 3`）。
- `MujocoPhysicsBackend.CheckStateShape`：`expectedNq = 22 + _context.Blocks.Count * 7`，`expectedNv = 20 + _context.Blocks.Count * 6`（3 块时仍为 `43 / 38`）。
- `MujocoModel.Blocks` / `RegisterGeoms` / `CopyStateToRuntime` / `BuildPhysicsPoses` 原本就按 `_context.Blocks.Count` 循环，天然支持 0–12 块且 3 块时生成字节完全一致。

### 2.4 v2 FSM 索敌兜底（条件触发）

- 完成 2.1–2.3 后先实测 `scenarios/wushu-ring-2026-mujoco-v2.json` 多 seed（42, 1..8）双默认 FSM 对局。
- 若因转向权限恢复已能稳定完成 `SEARCH -> SCORE_BLOCK` 并产出 `BlockScore`，则**零改动 `Fsm.cs` 默认分支**；
- 若仍有目标丢失振荡导致推块为 0，仅在 `_physics.BackendId == PhysicsSpec.Mujoco` 分支调整搜索对准容差/锁定滞回（严禁影响 `legacy` 分支，验证 `replay-check replays/seed-42.json` 逐位 PASS）。

---

## 3. 模块二：3 档纯 C# 内置陪练池与非对称场景模板

### 3.1 协议与控制器选择（纯增量）

在 [Profiles.cs](../../../../src/Sim.Protocol/Profiles.cs) `VehicleControllers` 增量追加：

| 常量 / JSON 值 | 中文名 | 行为特征（相对 `builtin` 默认 FSM 的差异化策略） |
| :--- | :--- | :--- |
| `builtin`（省略默认） | 内置 FSM | **一字不动**，逐位兼容全部既有基线与回放 |
| `mbri` | 内置 MBri | **一字不动**，既有真车移植状态机 |
| `aggressor` | 陪练·激进推人 | 登台后主动优先追击对手（发现对手提高冲撞速度与持续追击权重；推块次之；允许更靠近台沿完成补刀） |
| `rusher` | 陪练·极速清块 | 登台后以最快节奏扫描并锁定增益块、缩短确认停顿并全速直推、绕开对手纠缠（降低无效对顶） |
| `guardian` | 陪练·稳健守台 | 高安全台沿留白（提前转向防自掉台）、偏向占据台心附近利用读秒与反击，只在安全角度推近身增益块 |

实现策略：
- 新增纯类 `src/Sim.Core/SparringStyle.cs`（不可变参数包：`EdgeSafetyMargin`、`PreferOpponent`、`AttackCommitBias`、`ScanTurnSpeedScale`、`ClassifyConfirmTicks`、`CenterHoldBias` 等），`builtin` 对应 `SparringStyle.Default`（全恒等值，分支短路，**不改变 `builtin` 任何一次浮点运算与 RNG 消费**！）；
- `MatchEngine` 在 `FsmController` 构造或按角色查表时传入各角色对应的 `SparringStyle`（双边独立，可 `aggressor vs guardian` 互殴）；
- `VehicleProfile.Validate()` 允许 `null` 或 `VehicleControllers.IsKnown(Controller)`；
- `DesktopSettings.cs` 的 `ControllerModes` 同步新增 `Aggressor` / `Rusher` / `Guardian`（与 `Mbri` 同语义：写入 `vehicles[role].controller`，不启动子进程，无需预检）；`SettingsPanel.cs` 双方下拉新增对应项（id 唯一，满足 `SettingsInteractionTests` 源扫描）。

### 3.2 CLI 快捷覆写

- `Sim.Cli` 的 `match`、`batch`、`replay-record` 新增可选 `--builtin-us <id>` 与 `--builtin-them <id>`（取值 `builtin|mbri|aggressor|rusher|guardian`），把对应角色写入本场场景副本的 `vehicles[role].controller`；
- 校验规则：若同角色同时指定 `--controller-us`（外部进程）与 `--builtin-us`（非默认），显式报错退出 2，杜绝静默覆盖。

### 3.3 非对称陪练场景模板（`scenarios/sparring/`）

在 `scenarios/sparring/` 新增 4 套合法 `arena-layout-v1` 场景 JSON（均纳入单测 `Validate()` + 短期试跑冒烟）：
1. `heavy-rammer-them.json`：对手为大质量高惯量 `aggressor` 推土机（如 `mass=5.0 kg`、`maxSpeed=1.1 m/s`），测试我方抗顶与侧闪反击；
2. `agile-rusher-them.json`：对手为高速敏捷 `rusher`（`maxSpeed=1.8 m/s`、`maxTurnRate=5.0 rad/s`），测试我方抢块节奏；
3. `debuff-minefield.json`：台面 3 增益 + 3 减益混合干扰布局（6 块，legacy & MuJoCo 均可跑），测试防误推减益块；
4. `rotated-guardian-them.json`：场地旋转 30° + 平移 + `guardian` 守台对手，测试坐标变换与稳健破防。

---

## 4. 模块三：批量扫雷、Gauntlet 轮巡与桌面一键推演进回放

### 4.1 `Sim.Cli batch` 条件自动录回放

- 新增可选参数（默认关，不改变任何既有输出与退出码）：
  - `--record-on <triggers>`：逗号分隔集合，允许值 `loss`（`scores.us < scores.them`）、`fault`（`faults.us > 0 || faults.them > 0`）、`drop`（我方发生 `Drop` 事件）、`all`（全部完成场次）；
  - `--replay-dir <dir>`：保存目录（指定 `--record-on` 时必填，预检阶段检查目录可创建/可写；未指定 `--record-on` 而只给 `--replay-dir` 报用法错退出 2）。
- 命名与原子写入：`<replay-dir>/seed-<seed>-idx-<inputIndex>-<reason>.json`，先写 `.tmp` 再原子替换，文件格式为标准 `sim-replay-v1`（`ReplayFile`），可直接被 `Sim.Cli replay-check` 与 Godot `L` 打开。
- JSONL 兼容性：默认不新增/修改 `sim-batch-result-v1` 既有字段；若触发落盘，可在加性可选字段 `replayPath`（`WhenWritingNull`，未落盘时不序列化，老消费方零破坏）写出落盘路径，供 Gauntlet 脚本直接索引！

### 4.2 一键轮巡压测脚本（`tools/gauntlet/run_gauntlet.py`）

- 命令行接口示例：
  ```bash
  py -3.12 -X utf8 tools/gauntlet/run_gauntlet.py \
    --us-cmd "python -X utf8 controllers/example_controller.py" \
    --seeds 1,2,3,4,5,6,7,8 \
    --opponents builtin,aggressor,rusher,guardian,mbri \
    --swap-sides \
    --record-on loss,fault \
    --out-dir tmp/gauntlet-run
  ```
- 同时支持 `--us-builtin <id>`（测内置档）与 `--scenario <path>`（支持 legacy 或 MuJoCo v2）；
- 内部调用 `Sim.Cli batch` 并行执行，红蓝换边时自动把我方放进 `--controller-them`/`--builtin-them` 并翻转胜负/净胜分归属；
- 产出 `<out-dir>/report.md`（分对手、分红蓝边汇总表：胜/平/负、胜率、均净胜分、总 fault、自动保存的失败回放清单）与 `<out-dir>/report.json`（机器可读）。

### 4.3 桌面端「确定性推演当前配置并进入回放」

- **纯资格判定模块**（`godot/src/DesktopFastReplay.cs`，无 Godot 依赖，链进 `Sim.Tests`）：
  - 放行：任意内置控制器（`builtin`/`mbri`/`aggressor`/`rusher`/`guardian`）与全赛程外部控制器（`external`），且视觉源为 `classifyRate` 或 `visionReplay`；
  - 明确拒绝并给出中文原因：`external_exhibition`（RL 展演按契约不可录回放）、`liveBridge`/`liveProcess`（活源流依赖到达时序，不可录普通确定性回放）、正在布局编辑或实车复盘中。
- **执行链路**（`Main.cs` + `HudPanel.cs`）：
  - 在右上操作台（或回放入口旁）提供紧凑按钮「推演回放」；
  - 点击后停止当前实时 driver，在后台 `Task.Run` 中基于当前装配好的确定性 `Scenario` 运行完整对局（与 `MatchRunner.Run` 同源确定性循环，外部控制器使用同一仓库根工作目录与超时语义，保留 `note`），构建内存 `ReplayFile`；
  - 完成后通过 `CallDeferred` 直接调用 `MatchSession.LoadReplay(replayFile)` 切入时间轴回放模式（可立刻拖动进度条、按 `F3` 看全帧传感器叠加层与策略 `note`，亦支持在回放条一键另存为 `.json` 留档）。

---

## 5. 风险与缓解

| 风险 | 缓解措施 |
| :--- | :--- |
| MuJoCo 3.14.0 `mj_makeConstraint` 频繁调用拖慢 v2 步进吞吐 | 仅当本子步有轮地接触被改写时调用；实测 2400 tick（120 s）墙钟耗时写入执行记录，若超标则仅对轮地接触做定向优化。 |
| `v2` 修改后 `MujocoWheelSolrefTests.V2ModelSha256` 等既有测试变红 | 严格执行 `mujoco-domain-calibration-contract.md` §3–4 纪律：确认 `v1` 零变动后，逐一复核 v2 差异并更新 `V2ModelSha256` 与 `MujocoDomainCalibrationTests` 注释。 |
| 3 档新陪练意外改动默认 `builtin` 的 RNG 消费或浮点路径 | `SparringStyle.Default` 走零改写快路径，并用 `replays/seed-42.json` 逐位 `replay-check` 与全量既有测试做铁闸门禁。 |
| 桌面 F10 新增下拉项触碰 `SettingsInteractionTests` 源扫描约束 | 严格沿用单字面量 `Validate()` + `SettingsValidationMessages.Localize` + `MakeOption` 唯一 id 契约。 |
