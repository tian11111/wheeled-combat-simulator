# robot-simulator — RoboCup 武术擂台轮式对抗模拟器

可维护、可复现、可替换控制器的桌面仿真：**.NET 8 确定性内核** + **Godot 4 .NET 3D 桌面壳** +
**Python 策略桥**，共享同一套比赛状态协议与规则。

![WushuRingSim 桌面端实况——深色精密赛控台（顶中赛况条 / 双车遥测 / 全按钮操作台 / 3D 碰撞包 / 可折叠事件流）](docs/images/desktop-lobby.png)

## 快速开始

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```bash
dotnet build                                   # 构建
dotnet test                                    # 运行回归测试

# 无头比赛(内置 FSM)
dotnet run --project src/Sim.Cli -- match --seed 42

# AI agent 无头批量仿真(多种子并行, JSONL 机器可读, 支持条件自动录回放)
dotnet run --project src/Sim.Cli -- batch --seeds 1,2,3,4 --parallelism 4 \
  --builtin-us rusher --builtin-them guardian --record-on loss,fault --replay-dir tmp/replays
# → stdout 每个输入种子一行 sim-batch-result-v1 JSON(输入顺序), 退出码 0/1/2
#   一键多陪练对手 × 红蓝换边轮巡见 tools/gauntlet/run_gauntlet.py (docs/CLI.md)

# 接入外部 Python 策略(我方: 示例特权策略 / 纯感知标杆策略)
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --controller-us "python controllers/example_controller.py"
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --controller-us "python -X utf8 controllers/realistic_example_controller.py" \
  --builtin-them guardian --obs-mode-us realistic --camera-us mbri_yolo8 --dr mild

# 指定默认参考 3D 物理碰撞包与传感器装配清单(vehicle-pack-v1 / vehicle-rig-v1)
dotnet run --project src/Sim.Cli -- match --seed 42 \
  --scenario scenarios/wushu-ring-2026-mujoco-v2.json \
  --vehicle-pack-us scoop-wide --rig-us rigs/wheeled-combat-11.json

# 录制并校验回放(确定性证据)
dotnet run --project src/Sim.Cli -- replay-record --seed 42 --out replays/seed-42.json
dotnet run --project src/Sim.Cli -- replay-check replays/seed-42.json

# 离线标定真机遥测(telemetry-v1 → 参数报告/新场景; 采集规范见 telemetry/README.md)
dotnet run --project src/Sim.Cli -- calibrate --input telemetry/data/<export>.json --out calibration/report.json

# MBri 传感器标定证据导入(sensor-calibration-v1; 与物理标定分线, 不影响运行时)
dotnet run --project src/Sim.Cli -- sensor-calibration import --data-dir <MBri/data> --manifest selection.json --out calibration/sensor-report.json
```

物理/裁判参数可经场景 `parameters` 覆盖（键与默认值见 `src/Sim.Core/SimParameters.cs`），
如反僵局铲刃微调：正面顶牛的同型机器人由种子派生初相的慢速正弦铲刃微调周期性触发楔入
（`antiStallBladeAmp` 默认 0.006 m，**0=关闭逐位恢复旧行为**，周期 2.1/2.7 s；有意偏差，
见 `docs/PORTING_NOTES.md`）。

## 强化学习（SCORE_BLOCK / 端到端全赛程，离线）

`controllers/score_block_rl/` 与 `tools/rl-bridge/` 提供基于官方 MuJoCo 场景的 Gymnasium 训练环境、Stable-Baselines3 PPO 训练、配对评测与桌面端推理桥接，完整复现命令见[训练与评测说明](controllers/score_block_rl/README.md)。

- **观测与动作档位**：支持 11 维 v1、26 维 v2 以及 v4 端到端全赛程档位（`v4_e2e`：42 维 × `FrameStack(4)` = 168 维输入、`normalized_v2` 归一化动作空间与台沿护盾）。
- **训练与评测链路**：支持行为克隆（BC）热启动 + PPO 精调、领域随机化（`--dr`）、自动配对评测、回放导出，以及共用 `vehicle-rig-v1` 装配清单（`--rig-us` / `--rig-them`）。
- **桌面端联调**：`tools/rl-bridge/rl_desktop_runner.py` 支持 `t=0` 端到端 RL 接管，并可配置增益块清空后的回退策略（保持 RL 或交回 FSM）。
- **约束说明**：本地训练产物与权重存放在 `.sim_runs/`（已 `.gitignore`，不入库）；当前策略输入含仿真侧观测状态，**不能直接部署到真机**，且变更物理参数或车辆模型后需要重新训练或微调。

## 桌面端(Godot 4 .NET)

需要安装 [Godot 4.x .NET (Mono)](https://godotengine.org/download)（当前按 4.7.2 验证，
SDK 为 `Godot.NET.Sdk/4.7.2`）。启动窗口版：

```bash
godot --path godot                          # 实况: Enter 发令, P 暂停, R/T 真实重启 (对手 +3)
godot --path godot -- --replay-path ../replays/godot-parity-seed42.json   # 打开回放
godot --path godot -- --scenario-path scenarios/wushu-ring-2026.json      # 加载指定布局场景
```

桌面端采用统一深色精密赛控台（`UiTheme.cs`）视觉体系，覆盖四块核心界面：

- **比赛主界面与回放**：顶部居中赛况条（模式、阶段胶囊、等宽比分与倒计时）、左上双车遥测与明细卡、右上全按钮化操作台（发令/暂停/重置/蓝红重启/镜头/编辑/调试 F3/打开回放/一键后台确定性「推演回放」/设置/复盘，同时保留全部快捷键）、左下可折叠实时事件流、右下可折叠传感器调试表与底部单色回放控制条（含一键保存回放）。
- **布局编辑模式（`E` 键）**：单行纤细顶栏 + 底部居中浮动上下文工具胶囊（`+ 添加块 B`、`切类型 K`、`删除块 Del`、`吸附 S`、`±5° 旋转`），支持鼠标点选拖动、网格吸附、Ctrl+Z/Y 撤销重做以及保存/重载 `arena-layout-v1` JSON；机器人可导入 `.glb/.gltf` 外观模型（仅渲染层）。
- **系统设置弹窗（`F10`）**：宽屏左侧三分组导航栏（7 个配置页签，窄屏自动切回顶部横条），支持显示与窗口、全部已登记仿真参数、外部 Python/C# JSONL 控制器、小车/传感器/外观、视觉源、能量块及比赛场景覆盖；显示设置即时生效，其余设置应用后自动重开当前对局（回放/布局编辑中挂到下一场或 F5）。
- **实车记录复盘**：独立只读查看多格式实车日志与 `real-match-v1` JSON，支持 3D 战术轨迹投影、时间轴同步灰度/铲下波形曲线及人工静止区间参考点；打开期间临时隐藏冻结的原比赛 HUD 并在顶部居中显示复盘模式条，绝不驱动仿真内核（详见 [`docs/REAL_MATCH_REVIEW.md`](docs/REAL_MATCH_REVIEW.md)）。
- **3D 传感器装配与碰撞体微调工作台**：独立全屏 3D 转台摄影棚，顶部可一键切换两种模式，直接从 `F10` 小车页入口打开：
  - **传感器装配（`vehicle-rig-v1`）**：可视化增删、表面吸附、3D Gizmo 拖拽与左右镜像 11/14 路传感器，实时预览 5DoF 模拟相机视锥与台面交线，支持一键复制 Python 常量；与 `Sim.Cli` 和 RL 训练共用 `rigs/*.json` 与 `tools/rig/sim_rig.py`。
  - **碰撞体微调（`vehicle-pack-v1`）**：对凸块 STL 做平移/旋转/缩放、四轮左右对称联动与车底配重微调，带实时最低离地间隙三级校验与 64 步撤销/重做；保存或应用时烘焙二进制 STL 并重算 `footprint2d` 到独立目录（不覆盖内置参考包）。
- **多车型 3D 物理碰撞包（`vehicle-pack-v1`）与 `F3` 调试**：`F10` 支持分角色选择内置默认参考包（`v2-real` / `wedge-low` / `scoop-wide`）或本地自定义目录，以及观测隔离、5DoF 相机预设与 DR 档位；`F3` 调试叠加层同步绘制双方碰撞凸块锐边线框、四轮轮廓、5DoF 相机视锥与实时传感器读数表。

| 3D 传感器装配工作台（`vehicle-rig-v1`） | 3D 碰撞体微调工作台（`vehicle-pack-v1`） |
| :---: | :---: |
| ![3D 传感器装配工作台](docs/images/desktop-rig-workbench.png) | ![3D 碰撞体微调工作台](docs/images/desktop-collision-workbench.png) |

| F3 调试叠加层（碰撞线框 / 5DoF 相机视锥 / 读数表） | 系统设置（左侧分组导航 / 感知预设） |
| :---: | :---: |
| ![F3 调试叠加层与传感器数值表](docs/images/desktop-debug-f3.png) | ![桌面控制台系统设置](docs/images/desktop-settings.png) |

| 布局编辑器（单行顶栏 + 底部工具胶囊） | 实车记录复盘（3D 轨迹投影 + 同步波形） |
| :---: | :---: |
| ![桌面布局编辑模式](docs/images/desktop-editor.png) | ![桌面实车记录复盘](docs/images/desktop-real-review.png) |

详见 `godot/README.md`。

## 快速运行

Windows 桌面端一键环境自检与启动（自动定位便携 `.NET 8 SDK`、绕过 WinGet 软链找到真实 Godot 4 .NET 可执行文件并检测 Python UTF-8）：

```powershell
.\scripts\run-desktop.ps1 -Check
.\scripts\run-desktop.ps1 -Build
```

无头跨端一致性校验（与 Sim.Cli `replay-check` 语义一致，比对最终比分/结束原因/末帧/事件指纹）：

```bash
godot --headless --path godot -- --parity-check ../replays/godot-parity-seed42.json
```

Windows 绿色便携版打包（`scripts/package-windows.ps1` 会生成带 .NET 8 运行时与 `mujoco.dll` 的便携分发目录 `dist/WushuRingSim/` 和/或 `dist/Sim.Cli/`，目标机无需安装 Godot 或 .NET 即可运行内置 FSM/陪练/MuJoCo 物理/回放与 3D 工作台）：

```powershell
.\scripts\package-windows.ps1 -Check
.\scripts\package-windows.ps1 -Target Cli -Zip
.\scripts\package-windows.ps1 -DownloadTemplates -Target Desktop -Zip
```

- 默认仅打包白名单内的 3 套公开参考碰撞包（`v2-real` / `wedge-low` / `scoop-wide`）、公开场景（跳过 `scenarios/tmp/`）与 `rigs/`；桌面端首次下载 Godot 导出模板（约 1 GB）后即可导出 `WushuRingSim.exe`。
- 桌面端系统设置、外观模型偏好（`robot-models.json`）及工作台另存的自定义装配/碰撞包默认落盘在 `%APPDATA%\Godot\app_userdata\WushuRingSim\`。
- 外部 Python 策略与 RL 推理脚本不在便携包内，仍需目标机自备 Python 3 环境。

操作、架构与保真度边界见 `godot/README.md` 与 `docs/ARCHITECTURE.md`。

## 目录

| 路径 | 内容 |
| --- | --- |
| `src/Sim.Core` | 确定性比赛内核（规则/物理/传感器/事件/快照），无引擎依赖 |
| `src/Sim.Mujoco` | MuJoCo 3D 物理后端、碰撞包加载/保存与内置默认几何资产 |
| `src/Sim.Protocol` | 版本化协议 DTO 与 JSON 校验（含 `telemetry-v1` / `vehicle-rig-v1` / `vehicle-pack-v1` 契约） |
| `src/Sim.Hosting` | CLI/Godot 共用的场景、碰撞包与装配清单发现/持久化服务 |
| `src/Sim.VisionReplay` | 视觉回放证据包与多格式日志方言解析 |
| `src/Sim.Controller` | CLI/Godot 共用的外部控制器 JSONL stdio 桥（每角色/每场独立进程） |
| `src/Sim.Cli` | 无头评测/回放/RL 环境宿主 + Python 进程适配器 + `calibrate` 离线标定 |
| `src/Sim.Calibration` | 纯标定库（物理拟合器/mount 门控评估/传感器回放评估器/报告指纹），无 IO 副作用于内核 |
| `src/Sim.Tests` | xUnit 回归 |
| `godot/` | Godot 4 .NET 桌面壳（含 3D 传感器装配与碰撞体微调工作台，见 `godot/README.md`） |
| `vehicles/` | 3 套默认参考 3D 物理碰撞包（`v2-real` / `wedge-low` / `scoop-wide`）；本地自定义包已 gitignore |
| `rigs/` | 内置传感器装配模板（`wheeled-combat-11.json` / `legacy-14.json`） |
| `controllers/` | 示例外部策略（`example_controller.py` / `realistic_example_controller.py`）与 `score_block_rl/` |
| `scripts/` | 桌面端一键启动自检（`run-desktop.ps1`）与 Windows 便携包打包脚本（`package-windows.ps1`） |
| `scenarios/` | 固定布局回归场景与 `scenarios/sparring/` 非对称陪练模板 |
| `tools/rig/` | `vehicle-rig-v1` Python SDK 与自测（`sim_rig.py` / `selftest.py`） |
| `tools/rl-bridge/` | 桌面端与 CLI 共用的 RL 推理桥接脚本（`rl_desktop_runner.py`） |
| `tools/mesh/` | 碰撞包 STL 切片构建与自测工具 |
| `tools/gauntlet/` | 一键多对手 × 红蓝换边 × DR × 多硬件对比矩阵轮巡压测与失败回放聚合脚本 |
| `telemetry/` | 真机遥测实验规范与模板（数据在 `telemetry/data/`，不入库） |
| `replays/` | 回放文件（不入库） |
| `tools/legacy-baseline.js` | 从旧原型再生成回归基线 |
| `fidelity.json` | 保真度声明 |

## 文档

- [AI / 外部程序接入指南（把用户程序接进模拟器）](docs/AGENT_GUIDE.md)
- [架构与确定性契约](docs/ARCHITECTURE.md)
- [控制器协议 decide(obs)→{v,w}](docs/CONTROLLER_PROTOCOL.md)
- [Sim.Cli 命令参考](docs/CLI.md)
- [实车记录复盘数据格式（real-match-v1）](docs/REAL_MATCH_REVIEW.md)
- [移植决策记录](docs/PORTING_NOTES.md)
- [从旧原型迁移](docs/MIGRATION.md)

## 已知局限

以下是项目的真实能力边界（2026-12-25 核对），按对用户的影响排序：

**强化学习**

- 已实现行为克隆（BC）热启动、台沿护盾、端到端全赛程训练（`v4_e2e`、`FrameStack(4)`）与桌面端联调，但与物理参数和车辆几何强耦合：物理标定或车型变化后旧 checkpoint 需要重新训练或微调。
- 当前 RL 输入仍包含仿真侧观测状态，训练出的策略**不能直接部署到真机**。

**上台与运动保真度**

- MuJoCo 后端已启用每子步航向不变的轮-地各向异性接触、3 级接触优先级、多凸块跨车接触过阻尼、块-块间接接触归属传播与翻车门控（支持 0–12 块布局）；但登台仍依赖 20° 工程缓坡而非 6 cm 直角台阶真实爬沿机构，且所有 MuJoCo 接触参数、模拟车载相机预设、里程计漂移系数与领域随机化（DR）区间均为工程参数化模型，尚未经真机留出遥测晋升 `fidelity.json`。
- legacy（默认）是 2D 简化物理：无翻覆/侧倾自由度；其"倒车登台"是脚本化平移上台，不是真实爬沿动力学。

**控制器**

- 内置 MBri 控制器（可选档）已接入倾覆门控与尾进回台逻辑，但在复杂台角/围栏卡位场景下仍可能存在残例。

**车辆建模与传感器适配（每车不同，机制已参数化）**

- 仓库内置 3 套默认参考 3D 物理碰撞包（`v2-real` / `wedge-low` / `scoop-wide`），也支持通过 `vehicle-pack-v1` 加载本地自定义碰撞包目录（本地自定义包不入库）；桌面端工作台支持对凸块 STL、四轮和配重进行可视化微调并烘焙导出到独立目录。
- 传感器按 `vehicle-rig-v1` 参数化（内置 `legacy-14` / `wheeled-combat-11` 及自定义 JSON），每个通道带安装位置（纵向/横向/离地高度/朝向/视场角/量程）；观测中的 `sensorLayout` + `rawSensors` 即按车给出。
- 读数本身仍是解析投影近似（非物理光学仿真）：遮挡、散射与光学噪声暂不建模。

**感知与保真度等级**

- **真机保真度未晋升**：`fidelity.json` 只到"场地布局已验证；摩擦/碰撞/堵转/登台未标定"，真机遥测采集尚未执行——模拟成绩不能当真机成绩引用。
- **视觉仍为几何/回放模拟**：5DoF 模拟车载相机已支持视锥与台面交线投影，桌面 vision live 支持 CSV 帧回放/投影桥，但真实相机 + YOLO 推理的桌面端 1× 实况闭环尚待接入（见 GitHub Issue `#22`）。

**确定性契约**

- legacy 物理默认行为已于 2026-10-03 有意变更（接触修复 L1+L2+L3 默认全开），**旧 legacy 回放文件在新默认下不可复现**；`replays/seed-42.json` 基线已重录（5:10 / 302 事件），同默认下逐位确定性不变。
- **2026-10-14 基线行为修复**（CoreVersion 1.0.5 → 1.0.7）：掉台判据由 footprint 四角改为车体中心越界（消除贴沿旋转被误判掉台导致的台沿抖动死循环送分）、ATTACK 增加 5 s 超时兜底（消除双方互推的永久僵持）、`Js.ToFixed` 按 ECMAScript 语义修正（原 digits>0 时放大 10^digits 倍，是事件行 `t=` 显示值 = 10× 秒的根源）。**以上修复改变事件流与比分，全部旧回放/基线随之失配并已重录**（`replays/seed-42.json` 现为 3:9 / 211 事件）；详见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) 的"基线行为修复"节。

**基线行为有效性（2026-10-14 起）**

- 此前项目只有三类门禁：单元测试（代码对不对）、`replay-check`（可复现）、`--parity-check`（跨端一致）——**都不覆盖"这场比赛看起来像真比赛吗"**。上述两个 P0 缺陷因此存活 49 天未被发现（项目首次提交即引入）。
- 现已补行为判据回归（`BaselineP0RegressionTests`：无同 tick Mount∩Drop 对、计分掉台 0、僵持静默 ≤60 s）。
  修复后实测：8 种子掉台送分占对手总分 97%/82%/74% → 0%/0%/10%；8 场合计比分 123:211 → 49:31。

其余口径见下方 [保真度边界](#保真度边界) 与 [`fidelity.json`](fidelity.json)。

## 保真度边界

规则与场地布局(图纸尺寸/位姿一致性)已验证；场地灰度为手绘、视觉为随机桩、摩擦/碰撞/堵转/登台未标定。
见 [`fidelity.json`](fidelity.json)。**模拟结果不能直接宣称为真机成绩。**
