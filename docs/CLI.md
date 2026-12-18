# Sim.Cli 命令参考

无头评测、固定种子批量评估、回放录制/校验。全部在仓库根目录运行。

## 公共选项

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--seed N` / `--seeds a,b,c` | `42` | 确定性种子（可多个做批量评估） |
| `--scenario <path>` | 官方默认布局 | `scenarios/*.json` 场景文件 |
| `--duration <s>` | 120 | 覆盖比赛时长；有限正数，上限 500s（10000 ticks），超限/非法值报错而非截断或回退 |
| `--controller-us <cmd>` | 内置 FSM | 我方外部策略进程命令 |
| `--controller-them <cmd>` | 内置 FSM | 对手外部策略进程命令 |
| `--builtin-us <id>` | 跟随场景 | 覆盖我方场景内置策略（`builtin\|mbri\|aggressor\|rusher\|guardian`），与 `--controller-us` 互斥 |
| `--builtin-them <id>` | 跟随场景 | 覆盖对手场景内置策略（`builtin\|mbri\|aggressor\|rusher\|guardian`），与 `--controller-them` 互斥 |
| `--vehicle-pack-us <id\|dir>` | 跟随场景 | 分角色指定我方 3D 物理碰撞资产包（内置 `vehicles/<id>` 如 `v2-real`/`wedge-low`/`scoop-wide` 或包目录路径） |
| `--vehicle-pack-them <id\|dir>` | 跟随场景 | 分角色指定对手 3D 物理碰撞资产包 |
| `--obs-mode-us` / `--obs-mode-them` | `privileged` | 分角色观测隔离：`privileged`（默认全真值）或 `realistic`（严格剥离 `opponent`/`objects` 与自车绝对坐标） |
| `--camera-us` / `--camera-them` | `off` | 分角色确定性模拟车载相机：`off\|mbri_yolo8\|fast_cam15\|ideal_pinhole`（含 2D 遮挡、帧率延迟与噪声） |
| `--odom-us` / `--odom-them` | `none` | 分角色相对本地运动传感：`none\|wheel_odom\|wheel_odom_imu`（相对出发/重启原点，不泄全局坐标） |
| `--dr <preset>` | `off` | 确定性领域随机化档位：`off\|mild\|heavy`（与 `--dr-config` 互斥；非法值退出 2） |
| `--dr-config <json>` | — | 自定义领域随机化区间配置文件（含摩擦/质量/跑偏/传感偏置/延迟/开局微扰，与 `--dr` 互斥） |
| `--timeout-ms <ms>` | 100 | 策略单帧响应截止时间 |
| `--events` | 关 | 逐条打印事件日志（`batch` 不支持，其 stdout 固定为 JSONL） |
| `--out <path>` | — | `replay-record` 输出文件；`batch` 的结果文件（原子替换） |

### `--duration` 契约（match / batch 同口径）

- 取值必须是**有限正数**（秒）；`abc` / `12x` / 空串 / `0` / 负数 / `NaN` / `Infinity`
  一律**显式报错**（`error: invalid --duration '<raw>' ...`），不再静默回退默认 120s。
- 上限 **500s = 10000 ticks**（官方 0.05s tick；上限按场景 `tickSeconds` 换算）：
  超过即**报错**（`error: --duration '<raw>' exceeds the 10000-tick replay/match cap ...`），
  不再静默截到 10000 tick 后以 `doneReason=(未结束)` 收场。
- 退出码：`match` 为 `1`；`batch` 沿用"非法输入返回 2"的预检约定（零 JSONL、零部分文件）。
- 需要更长赛时请用 `batch`/多段拼接自行组合；提高上限属内核 API 变更，另行立任务。

### 物理模式（场景字段 `physics.backend`）

物理后端由场景 JSON 的 `physics.backend` 选择，不是 CLI 参数：未写该字段的场景
走默认二维物理（行为与基线逐位一致）；`"mujoco"` 启用 Windows x64 三维接触物理
（例：`scenarios/wushu-ring-2026-mujoco.json`）。其它取值在场景预检时报
`unsupported backend`（batch 零 JSONL、exit 2）。新模式回放头部携带
`mujoco/<原生版本>/<模型内容哈希>` 身份，`replay-check` 在版本/模型不匹配时
明确拒绝；`batch` 结果行加性携带 `physicsBackend`/`physicsModelSha256`。
通过 `--vehicle-pack-us` / `--vehicle-pack-them` 或场景 `vehicles[].collisionPack` 挂载自定义碰撞包时：
- **MuJoCo 后端**：按角色加载各自多凸块 STL、四轮圆柱、配重与可选电机覆写，并将全部 STL 字节纳入 `physicsModelSha256`；缺失或被篡改在加载/`replay-check` 时明确拒绝（绝不静默回退默认车）。
- **Legacy 2D 后端**：自动投影包内 `footprint2d` 覆盖二维尺寸/轮距并向 `stderr` 打印显式提示。
内置 FSM 从官方出生位姿可在 MuJoCo v1/v2 模式完成倒车登台、进入 SEARCH 并推出增益块得分
（v2 自 2026-12-17 包 2 起启用每子步轮-地各向异性接触帧对齐，满 duty 转向率 ~2.56 rad/s 且四航向不变，
同时支持 `0..12` 块可配置能量块布局；台沿仍保留 20° 工程倒角，`fidelity.json` 保持未晋升）。

部署：`dotnet publish src/Sim.Cli -c Release -r win-x64 --self-contained true`
会把锁定的 `mujoco.dll` 与许可放在产物 `runtimes/win-x64/native/`（运行时按
该路径加载并校验 SHA-256，缺失/被篡改/版本不符都清晰报错）。目标机需要
VC++ 2015-2022 运行库（.NET Windows 应用通用前置）；如需完全免安装依赖，
可把 `vcruntime140(_1).dll`、`msvcp140.dll` 随应用目录分发（应用本地部署）。

Godot 桌面端的 F10 设置页使用同一组外部控制器 JSONL 协议，但配置保存在桌面用户目录，
不写入 CLI 参数、场景或回放；桌面端每场独立启动角色进程。窗口/界面设置即时生效，
仿真参数和控制器绑定在下一场或 F5 重置后生效。需要给 AI agent 做多场并行评测时，继续使用
下面的 `batch` 入口，它不启动 Godot。

## match — 无头比赛

```bash
dotnet run --project src/Sim.Cli -- match --seed 42
dotnet run --project src/Sim.Cli -- match --seeds 1,2,3,4,5 --events
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --controller-us "python controllers/example_controller.py"

# 纯感知外部策略（非特权观测 + 模拟车载相机 + 相对里程计/IMU + 轻度 DR）
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --controller-us "python -X utf8 controllers/realistic_example_controller.py" \
  --builtin-them guardian \
  --obs-mode-us realistic --camera-us mbri_yolo8 --odom-us wheel_odom_imu --dr mild
```

输出每种子一行（步数、比分、结束原因、fault、判罚），多种子时附胜负汇总。
未指定 `--controller-*` 的角色使用内置 FSM。

`--stats`（追加式，缺省关）：每个种子在人类摘要后追加一行机器可读在台迁移统计
`stats seed=<S> us_falls=.. them_falls=.. us_mounts=.. them_mounts=..`（掉台 = 提交快照
`OnPlatform` true→false，与裁判 `Drop` 判定同源；双方同帧掉台时裁判归并为中性事件而
`--stats` 仍按物理迁移对两侧各计 1）。仅 `match` 接受该旗标。

### 场景 `vehicles[].controller` — 内置控制器与陪练风格选择（协议加法）

- 省略 / `"builtin"` = 既有内置 FSM（默认，行为逐位不变）；`"mbri"` = MBri 移植控制器；
  `"aggressor"`（激进推人）/ `"rusher"`（极速清块）/ `"guardian"`（稳健守台）= 3 档纯 C# 内置陪练风格。
  CLI `match`/`batch`/`replay-record` 可用 `--builtin-us` / `--builtin-them` 快捷覆盖（与同角色 `--controller-*`
  混用时报错退出 2）；桌面设置页同一档位会把非默认内置选择写入本场场景。
- 配套非对称陪练场景模板位于 `scenarios/sparring/`（`heavy-rammer-them.json`、`agile-rusher-them.json`、
  `debuff-minefield.json`、`rotated-guardian-them.json`）。
- 外部进程控制器仍走 `--controller-us/--controller-them` 与桌面进程桥，不占用该字段；
  显式外部动作对相应角色优先于场景选择。

### `--start-at score_block` — SCORE_BLOCK 展演（RL 策略，非门禁）

```bash
# 先用双方内置 FSM 预推进到我方 SCORE_BLOCK, 再把「我方」交给外部策略;
# obs 追加 11 维 rlObservation（与 rl-env 训练入口同一投影）, 对手仍走内置 FSM。
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --scenario scenarios/wushu-ring-2026-mujoco.json --events --timeout-ms 5000 \
  --start-at score_block \
  --controller-us "py -3.12 -X utf8 tools/rl-bridge/rl_desktop_runner.py --checkpoint <zip>"
```

- 摘要追加 `exhibition=true gateEvidenceEligible=false handoff=... entryTick=... target=...`；
  `--events` 另打一行 `[handoff] ...`。默认（不带该旗标）输出与行为逐字节不变；
  `replay-record`/`batch` 不接受该旗标（整场动作流才能形成回放身份）。
- 预推进 4800 tick 内未进入 SCORE_BLOCK ⇒ 返回 `reason=no_score_block` 摘要、**不调用策略**。
- 交接后我方进入 Manual 语义（FSM 不再产生决策事件）；策略故障按超时/坏行统一零动作 + faults。
- 展演不是门禁证据：不得据此晋升 `fidelity.json`、不得写入 v4 盲集索引。

## rl-env — 强化学习训练环境（JSONL stdio 持久进程）

`controllers/score_block_rl/train.py` 的引擎侧入口：一个 CLI 会话就是一个持久环境进程，
stdin 逐行收 `reset` / `step` 请求，stdout 逐行回同类型响应（**固定 UTF-8**，不依赖 Windows
控制台代码页）。仅 `physics.backend=mujoco` 场景可用；对手恒为内置 FSM，只有我方交给策略。

```bash
dotnet run --project src/Sim.Cli -- rl-env \
  --scenario scenarios/wushu-ring-2026-mujoco.json --reward v4
```

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--scenario <path>` | `scenarios/wushu-ring-2026-mujoco.json` | 训练场景（须为 MuJoCo 后端） |
| `--reward <variant>` | `v4` | `v4`（逐位不变基线）/ `aggression-v1` / `aggression-v2` / `aggression-v3`；未知取值报错、退出 2 |
| `--duration <s>` | `120` | 单 episode 比赛时长 |

- 每个 episode 新建 `MatchEngine` 与 `mjData`；只读 `mjModel` 可按模型内容哈希跨 episode
  复用（普通比赛仍每场独立模型与数据）。
- 观测前 9 项顺序冻结，末尾为我方相对平台中心、按半边长归一化的 x/y；**改维度后旧 PPO
  模型必须重训**，不得静默加载。
- 奖励变体只改训练信号：不写回放、不晋升 `fidelity.json`。split 与门禁契约见
  `.trellis/spec/sim/rl-split-contract.md`，训练/评测命令见
  [controllers/score_block_rl/README.md](../controllers/score_block_rl/README.md)。

## batch — AI agent 无头并行批量仿真 (JSONL)

面向 AI agent / 脚本的批量入口：**不启动 Godot、不依赖任何桌面组件**，多个独立
种子并行运行，完成后按输入顺序一次性输出机器可读结果。stdout 只有 JSONL，
人类诊断与错误全部走 stderr；不支持 `--events`（需要事件文本用 `match --events`）。

```bash
dotnet run --project src/Sim.Cli -- batch --seeds 1,2,3,4 --parallelism 4 --duration 3

# 接外部控制器 + 结果落盘 (AI agent 一条命令即用):
dotnet run --project src/Sim.Cli -- batch --seeds 1,2,3,4 --parallelism 4 \
  --controller-us "python controllers/example_controller.py" --out artifacts/batch.jsonl
```

选项（与 `match` 相同含义的不再重复）：

| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--seed N` / `--seeds a,b,c` | `42` | 输入种子列表（1..4096 个；**允许重复**，按 `inputIndex` 区分） |
| `--parallelism <k>` | `min(CPU 核数, 8)` | 同时运行的场次数，整数 `1..32` |
| `--out <path>` | — | 结果文件；父目录按需创建，**同目录临时文件 + 原子替换**，缺省写 stdout |
| `--record-on <triggers>` | 关 | 条件自动录回放（逗号组合：`loss,fault,drop,all`；必须配套 `--replay-dir`） |
| `--replay-dir <dir>` | — | 自动落盘 `sim-replay-v1` 的目录；触发时原子写入 `seed-<S>-idx-<I>-<reason>.json`，并在该行结果附加加性字段 `replayPath`（未启用时不输出） |

需要一键对比“我方策略 vs 全部内置陪练池 × 红蓝换边 × 多 seed × DR × 多硬件选型矩阵（`--hardware-matrix`）”并汇总 Markdown/JSON 报告时，可直接使用仓库配套脚本 `tools/gauntlet/run_gauntlet.py`（见 `tools/gauntlet/README.md`）。当启用 `--dr` / `--dr-config` 时，每个完成行会加性附带 `drPreset` 与 `drSummary`，且 `--record-on` 落盘的 `sim-replay-v1` 包含派生后的完整场景（含 MuJoCo 轮地摩擦缩放），可直接 100% 通过 `replay-check`。

预检在**任何 worker/controller 启动之前**完成（seeds、scenario 读取 + `Validate()`、
duration/timeout/parallelism 数值、`--out` 可写性）；任何非法输入返回 `2`、只写
stderr、不产出 JSONL 也不留临时文件。

### 输出 schema（`sim-batch-result-v1`，每输入种子一行，按输入顺序）

```json
{"schemaVersion":"sim-batch-result-v1","inputIndex":0,"seed":1,"status":"completed","scenarioId":"wushu-ring-2026","ticks":60,"scores":{"us":0,"them":0},"penalties":{"us":0,"them":0},"doneReason":"比赛时间结束","faults":{"us":0,"them":0},"eventCount":20,"eventFingerprint":"<sha256>","resultFingerprint":"<sha256>"}
```

- `inputIndex`：输入列表中的零基位置（并行乱序完成也不影响输出顺序）。
- `status`：`completed` 或 `failed`。失败行保留 `inputIndex`、`seed`、`status`、
  `faults` 并填充 `failure.kind`（如 `controller_start_failed` / `match_error` /
  `batch_scheduler`）与 `failure.message`；ticks/scores/penalties/doneReason/指纹
  全为 null，**不伪造部分成功**。
- `eventFingerprint`：按事件顺序拼接 `seq|tick|type|cls|message` 行（每行含尾部
  换行）后的 SHA-256；`resultFingerprint` 再纳入 seed/ticks/比分/判罚/结束原因。
  均为 UTF-8、InvariantCulture、小写 hex；**不含时间戳、路径、线程或调度信息**，
  同输入重复运行逐位一致。
- 序列化对非 ASCII 转义（`\uXXXX`），解析后即中文原文。

### 控制器生命周期与隔离

外部控制器**每场独立启动/回收**（`PythonBridge` 进程、stdout reader、fault 计数
均属于该场，绝不跨场复用）；超时、坏 JSONL、requestId 错配、死进程沿用既有
zero-action 回退语义，fault 计入该场该角色的结果。单场异常转为该场的 `failed`
行，不影响其他场次，也不会静默丢 seed。

### 退出码

- `0` 全部场次 completed
- `1` 至少一条 `failed` 行或输出写失败（仍输出完整 N 行 JSONL）
- `2` 参数/场景预检失败（零 JSONL、零部分文件）

## replay-record — 录制回放

```bash
dotnet run --project src/Sim.Cli -- replay-record --seed 42 --out replays/seed-42.json
dotnet run --project src/Sim.Cli -- replay-record --seed 42 \
  --controller-us "python controllers/example_controller.py" --out replays/seed-42-pyus.json
```

生成 `sim-replay-v1` 文件：场景 + 每步被接受的真实动作流 + 最终比分与事件指纹。
只记录**实际被接受**的动作（request-id 匹配与钳位之后）；超时/坏行不落盘。

## replay-check — 校验回放

```bash
dotnet run --project src/Sim.Cli -- replay-check replays/seed-42.json
```

用文件里的场景重建内核，逐步重放记录的动作流，逐位比对**比分与事件序列**。
`PASS`（exit 0）= 完全复现；`FAIL`（exit 1）打印首个分叉事件。这是确定性的持续证据。

## calibrate — 离线真机标定（遥测 → 参数报告 → 场景/保真度）

```bash
dotnet run --project src/Sim.Cli -- calibrate --input telemetry/data/robot-01.json \
  --out calibration/robot-01-report.json \
  --emit-scenario scenarios/calibrated-robot-01.json   # 可选：直接生成可加载场景
# 复核报告后才登记保真度晋升（只晋升留出达标且 source=real 的子系统）：
dotnet run --project src/Sim.Cli -- calibrate --input telemetry/data/robot-01.json \
  --out calibration/robot-01-report.json --force --update-fidelity
```

消费 `telemetry-v1` 契约（见 `telemetry/README.md`）：入口一次性校验 SI 单位、时间戳、
kind 必填字段；**任何校验失败都不会产出报告或 patch**。

| 选项 | 说明 |
| --- | --- |
| `--input <path>` | 真机遥测 JSON（telemetry-v1，必填） |
| `--out <path>` | 报告输出路径 |
| `--vehicle-id <id>` | 指定标定目标车辆（多车数据集的角色/车辆选择） |
| `--base-scenario <path>` | 生成新场景时的基座场景（默认官方场景） |
| `--emit-scenario <path>` | 直接产出可加载的标定后场景 |
| `--fidelity <path>` | `fidelity.json` 路径（配合 `--update-fidelity`） |
| `--update-fidelity` | 显式登记保真度晋升（只晋升留出达标且 `source=real` 的子系统） |
| `--force` | 覆盖已存在的输出 |

拟合算法数值等价迁移自遗留
`sim_calibrate.js`（指数衰减/块摩擦一维搜索/恢复系数最小二乘/堵转阈值分类）；
每个参数分列**拟合集与留出集**指标，晋升要求留出达标且数据为真机
（合成自测数据永不晋升）。登台门控只验证不拟合：误判率/覆盖不足时如实报告模型不足。
报告带输入 SHA-256 与内容指纹（排除生成时间，重跑逐字节一致）；结果应用为新场景
文件 + `--update-fidelity` 显式登记，官方场景与旧回放逐位不变。

## sensor-calibration import — MBri 传感器标定证据导入（离线，另一条标定线）

与 `calibrate`（物理遥测 telemetry-v1）不同，本命令导入 **MBri 真车传感器判定模型**
（灰度四路、前头双路 ADC、铲下双路），产出 `sensor-calibration-v1` 证据报告。
采集规范与选择规则见 `telemetry/README.md` 的传感器章节；仓库不复制原始数据。

```bash
dotnet run --project src/Sim.Cli -- sensor-calibration import   --data-dir "D:/project/robocup/MBri/data" --manifest selection.json   --out calibration/sensor-report.json [--config config.py] [--force]
```

要点：
- 只消费选择清单点名的文件（表头精确匹配），其余文件**全部列入 ignored**，
  被拒文件带原因；绝不按列名猜测导入 187 个文件。
- 对导入模型回放对应原始 CSV：灰度 zone/white 迟滞、前差带 left/forward/right、
  铲子悬空/收回；输出就绪/无效样本数、决策分布、误判与失败文件、运行时候选标志。
- stored 模型 / 全量重算 / config.py 快照三者差异全部进 comparison 表，
  **只报告不合并**；任何不一致把状态压回 `evidence_only`/`rejected`。
- 灰度数据无坐标 → 报告恒含 `coordinateData=false` 与不能构造 GrayGridMap 的限制。
- 不触碰 FieldModel/SensorSampler/FSM/官方场景/fidelity.json/回放；纯离线产物。
- 退出码：0 报告已写（允许 evidence_only）；1 校验/IO 错误（零输出）；2 用法。

## vision import / vision evaluate — 真实视觉回放证据（vision-replay-v1，evidence_only）

把 MBri 真车 YOLO 视觉 CSV 规范化为**哈希锁定的回放证据包**，并注入
`MatchEngine(Scenario, IVisionAdapter)` 做两层离线评估：链路质量（无真值即可算）
+ 策略消费（证明 视觉→FSM 数据流）。与 sensor-calibration / telemetry **分线**：
新 schema、新命令、互不扩用。

```bash
# 1) 导入: 选择清单点名 + SHA-256 校验; 方言按表头列集精确匹配 (完整 hunt 方言可导入)
dotnet run --project src/Sim.Cli -- vision import \
  --manifest src/Sim.Tests/fixtures/mbri-vision-mini/selection.manifest.json \
  --data-dir "D:/project/robocup/MBri/data" \
  --evidence-out vision/evidence-mini \
  --out calibration/vision-import.json [--force]

# 2) 评估: 链路质量 + 注入引擎整场策略消费回放 (--json 输出全量报告)
dotnet run --project src/Sim.Cli -- vision evaluate \
  --evidence vision/evidence-mini \
  --scenario scenarios/wushu-ring-2026.json \
  --out calibration/vision-eval.json [--max-age-ms 500] [--session <file>] [--json] [--force]
```

要点：
- 清单必须**显式**给出 `good→buff / bad→debuff` 类别映射与帧尺寸；禁止从
  `good_*`/`bad_*` 文件名推断真值；`label` 列是实验名，报告恒 `groundTruth=false`。
- 校验矩阵：sequence 严格递增且唯一（重收帧聚合进首次接收）、时间戳单调非降、
  数值有限、帧尺寸与清单一致、状态枚举、类别映射一致性、置信度 [0,1]、bbox 在帧内、
  offset ∈ [-1,1]、同接收组 selected_target 至多一个。任一违规 → 非零退出、**零产出**。
- `main_*` 简化方言（无逐检测明细）与未知表头 → 列入 `rejectedFiles` 并给出缺列清单，
  不静默降级；数据根（`--data-dir`，缺省为清单所在目录）下未被点名的 CSV 一律列入
  `ignoredFiles`。
- `evaluate` 输出：有效/过期/错误率、sequence 缺口直方图、FPS/推理延迟分布、目标保持、
  选中抖动、首次有效检测延迟；逐帧被消费/跳过原因、FSM 标准化检测、状态转移与
  `policyFingerprint`（同证据同场景重放逐位一致）。
- `--session` 未指定时回放**清单第一个文件**（按文件名序），多 session 证据请显式点名；
  链路质量层始终统计整个证据包的全部 session。时间映射固定 SimT 0 = 该 session 首帧，
  证据时长短于比赛时长时，之后的 classify 调用按过期（`stale`）计入 unknown 并如实报告。
- 回放路径经 `VisionReplayAdapter` 提供：不读模拟器世界真值、不消费共享随机流；
  回放头写入 `visionMode="visionReplay"` 与加性 `visionEvidenceId/Sha256`。
- **保真度诚实性**：回放的是模型自身输出，只证明链路与策略消费，不证明识别准确率；
  结论恒 `vision=random_stub (evidence_only)`，Phase A 不触碰 `fidelity.json`，
  报告内含 Phase B 补采/补标清单。
- 退出码：0 报告已写（evidence_only）；1 校验/IO 错误（零输出）；2 用法。

## vision live — 活源桥场次（真车检测流注入引擎，vision-live-bridge-report-v1）

`vision live` 是第三条视觉入口：检测流按**时间轴**释放给 `LiveVisionBridge`，
桥在 FSM 的 classify 阶段取"时间窗内最新帧"（与 `VisionReplayAdapter` 共用同一选帧器），
跑完整场比赛后产出报告并**自动写出 sidecar 证据包**。与 `import`/`evaluate` 的分工：
`import`/`evaluate` 回放的是**整包**证据（离线哈希锁定），`live` 模拟的是**流在时间里
逐帧到达**的现场（源时长以外按 stale 计），两者共用同一套归一化与选帧语义。
源二选一：`--source <csv>`（SimT 缩放）或 `--process "<命令行>"`（外部进程，墙钟到达）。

```bash
# 1) CSV 模拟流（SimT 缩放: 到达 =（vision_timestamp_ms − 首帧）/1000 s）
dotnet run --project src/Sim.Cli -- vision live \
  --source src/Sim.Tests/fixtures/mbri-vision-mini/hunt_drive_20260817_095205.csv \
  --scenario scenarios/wushu-ring-2026.json \
  --max-age-ms 500 --out calibration/vision-live.json [--json] [--force]

# 2) 外部进程源（真 YOLO 桥/stub 逐行输出 JSONL；帧按墙钟到达 ⇒ 必须 1x 对齐）
dotnet run --project src/Sim.Cli -- vision live \
  --process "python -u tools/yolo-bridge/mbri_yolo_bridge.py --stub src/Sim.Tests/fixtures/mbri-vision-mini/hunt_drive_20260817_095205.csv" \
  --realtime 1x --scenario scenarios/wushu-ring-2026.json \
  --max-age-ms 500 --out calibration/vision-live-process.json [--json] [--force]
```

要点：
- **SimT 缩放语义**（`--source`）：源会话首帧 = SimT 0；帧到达时刻 =（`vision_timestamp_ms` − 首帧）/1000 s；
  `PumpUntil(simT)` 释放所有到达时刻 ≤ simT 的帧。因此源时长（fixture 18.2 s）短于比赛时长
  （120 s）时，其后的 classify 调用按**过期（stale）**计入 unknown，报告如实给出 stale 率，
  **不静默造帧、不循环**。帧龄由 SimT 自算，服务自报的 `received_age_ms` 只作审计。
- **外部进程源**（`--process`）：启动子进程并逐行读 stdout 的 JSONL 帧（字段与真车 CSV 列名
  对齐，见 `Sim.Core.VisionStreamFrame` 与 `tools/yolo-bridge/README.md`）。子进程必须
  **逐帧 flush**（`python -u` / `flush=True`），stdout 只放帧、诊断走 stderr。
  `PumpUntil` 非阻塞（只排空已缓冲的完整行，Windows 管道语义见 `ExternalProcessStreamSource`
  文档注释）：**子进程卡住/退出一律不会阻塞或炸掉引擎**；坏行记为流故障（报告的 `process`
  分区：状态/退出码/故障数/最近故障），已缓冲行继续交付，之后的 classify 按 `stale`/`no_frame`
  记账。进程源没有源文件 ⇒ `source.sha256=""`、`source.bytes=0`，会话标签为
  `yolo-bridge-process`（完整命令行进 `source.path`）。
  已知口径：报告 `source.session`/`process.session` 恒为 `yolo-bridge-process`（帧流
  契约不含会话名），而 Python 桥在 stderr 播报的 session 是 CSV 的 `label` 列 —— 同一
  场次两个名字需人工对齐，可追溯身份以 `source.path` 的完整命令行为准。
  另：同 `(timestampMs, sequence)` 但内容不同的重复帧由桥保留首次交付并计入
  `process.conflictingDuplicates`（import 路径对同一输入硬拒绝；流路径降级为计数 +
  stderr 高声告警，不炸场次）。
- **`--realtime 1x`**：把引擎步进按墙钟 1x 对齐（绝对目标时刻，sleep 粒度不累积漂移）。
  外部流按真实时间到达，**未加时引擎快跑 ⇒ 窗内无新帧 ⇒ 全 stale，那是假阴性而不是实时结果**
  （CLI 会高声告警但继续跑，报告如实呈现）。只接受显式 `1x`，其它取值明确报错退出 1。
  `--source` 也可用 `--realtime 1x`（按墙钟播放 SimT 缩放流），不加时按既有快跑语义。
- **等价确认的成立条件**（进程源）：帧的到达时刻必须不晚于其时间戳对应的 SimT
  （stub 用 `--lead-ms` 补偿进程启动/管道延迟；真推理源按墙钟推帧）。满足时与 CSV 源一样
  逐位一致；迟到的边界帧会如实分叉（报告 `equivalence.firstDivergence` 指名第一条，
  绝不静默放过）。
- 桥**不抽共享随机流、不读模拟世界真值**，因此与 `VisionReplayAdapter` 对同一帧集逐位一致：
  报告 `equivalence` 分区用 **sidecar 重读 + 同场景重放**验证消费台账逐条一致、事件指纹与比分相同
  （不成立时仍写出报告供诊断，并在 stderr 高声告警）。
- **sidecar**：默认目录 `<--out 同目录>/<--out 去扩展名>-sidecar/`，含 `frames.jsonl` +
  `import-report.json`（vision-replay-v1），包内是本场次源**实际交付**的帧流且**必含会话首帧**
  作为 SimT 0 基准锚点。报告写绝对路径与 `evidenceId`/`evidenceSha256`；可用既有命令直接复跑：
  `vision evaluate --evidence <sidecar 目录> --scenario <json> --out <report.json>`。
  live 桥场次**不可**作为普通 `replay-record`/`replay-check` 复现（帧到达依赖时序），门禁会指路 sidecar。
  进程源若一帧未交付（不 flush/命令起不来/权重缺失）⇒ 没有 SimT 0 基准，**显式失败零产出**。
- **基线对比（摘要级）**：报告 `live` / `baseline` / `diff` 分区给出 live 场次与**同 seed、同场景、
  默认 `classifyRate=100` 桩场次**（不注入 adapter）的比分/ticks/结束原因/关键事件计数差。
  唯一受控变量是视觉源；两场 **RNG 消费天然不同**（只有 classifyRate 桩抽 `VisionContext.Random`），
  故 `diff` **只做摘要级、不做位对位**（`note` 字段明写）。
- 报告分区：`source`（种类 csv/process、路径或命令行/SHA-256/会话/帧数/类别映射/时基）/`process`（仅进程源：
  命令/状态 running·exited·faulted/退出码/故障数/坏行数/最近故障/realtime 倍率）/`link`（帧龄 p50/p95/max、
  stale 率、消费统计与 unknown 原因分布、FSM 检测分布、自报 fps/推理延迟）/`equivalence`/`sidecar`/`live`/
  `baseline`/`diff`；恒 `groundTruth=false`、`grade=evidence_only`（证明策略在真视觉质量下的行为，
  不证明识别准确率、不触碰 `fidelity.json`）。同输入重跑内容指纹逐位一致（`generatedAt` 不入哈希）。
- 真 YOLO 桥（外部进程）脚本与真权重接入点：`tools/yolo-bridge/README.md`；
  stub 自测 `py -3.12 tools/yolo-bridge/selftest.py`。
- 退出码：0 报告已写（等价确认不成立时照写报告并在 stderr 高声告警）；1 校验/IO/进程启动错误或非法
  `--realtime` 取值（零输出）；2 用法（缺参/`--source` 与 `--process` 同给或都没给）。

## 退出码

- `0` 成功 / 回放一致
- `1` 运行错误或回放分叉
- `2` 参数错误
