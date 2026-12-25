# godot/ — Godot 4 .NET 桌面端（已验证）

本目录是 2026 武术擂台模拟器的 3D 桌面客户端。**仿真权威在 `src/Sim.Core`**；
本客户端只消费 `Snapshot`（经 `SnapshotView` 投影）并发出裁判指令
（arm/pause/resume/restart/加载回放），不复刻规则、不跑自己的物理判分
（`Godot` 物理仅做可视摆放与截图 QA）。

## 状态

- ✅ 已编译验证：Godot 4.7.2 Mono（`Godot.NET.Sdk/4.7.2`）下 `--headless --editor --quit`
  与 `--build-solutions` 均通过，无脚本/场景解析错误。
- ✅ 桌面可运行：实况、回放、布局编辑三种模式在 1280×720 / 1920×1080 窗口冒烟通过
  （证据截图见 `docs/*.png`：标准场地、旋转/平移场地、glTF 模型导入、坏模型回退、回放）。
- ✅ 跨端一致性：`--parity-check` 与 `Sim.Cli replay-check` 语义一致；对
  `replays/seed-42.json` 得到最终比分 3:9、结束原因、末帧 2400、211 条事件指纹逐位一致（见 `docs/ARCHITECTURE.md` 2026-10-14 基线重录）；
  对旋转/平移后的场地回放 `replays/rotated-seed42.json` 两端同样逐位一致。
- ✅ 场地几何单一来源：`ArenaVisualizer`/`MatchCamera`/`SnapshotView` 全部从 `Scenario` 读取
  尺寸与位姿（无第二份官方常量）；台面灰度纹理由内核同一 `FieldGray` 手绘模型生成。
- ✅ 布局编辑 + glTF 外观导入已交付（见下文“布局编辑模式”“外观模型导入”）。
- ✅ 赛事视觉真实感第一轮已交付：概览取景占视口约 52%×54%（PRD R1 目标 45–65%×45–75%）、
  程序化深色赛事天空、三点灯光、一次更新反射探针、Filmic tonemap + SSAO、MSAA 3D 4×、
  统一 PBR 材质策略与 primitive 机器人分件（见下文“视觉栈”）；台面灰度 Unshaded 契约、
  HUD 层级、镜头三模式与交互语义不变，`--camera-smoke`/`--edit-smoke`/`--parity-check` 全通过。
- ✅ 二轮视觉校正已交付（2026-08-29 实机反馈）：左键拖拽四方向按"反向修正契约"反转
  （右拖减小偏航 −0.3°/px、下拖抬高俯仰 +0.25°/px、俯视自旋同规则, `--camera-smoke`
  对右/左/下/上分别断言）; 台面显示改为官方"四角纯黑→中心纯白"归一化欧氏径向渐变
  （消除 L∞ 方形显示的白色对角亮带; 传感器 0–1000 语义与 Sim.Core 一字不动）;
  机器人接触阴影略增强。SSAO/反射探针 A/B capture 证明台面灰度逐像素不受全局渲染影响。
- ✅ 全屏显示校正已交付：HUD 以 1280×720 为设计基准，Godot `canvas_items` 拉伸模式随窗口
  等比放大，字体启用超采样；能量块按规则 PDF 第 11 页示意图使用黄绿色闪电圆环（增益）
  与紫色警示圆环叠红叉（减益），自定义六面 UV 保证立方体六个面都显示同一张完整图案。
  该改动只影响表现层，不改变仿真快照或能量块坐标。
- ✅ 三轮视觉增强已交付：Forward+ 默认开启 SDFGI、低密度体积雾、阈值 Glow、远景 DoF，
  并加入程序化表面微噪声、能量块倒角、机器人细分件与出发区描边；所有增强均有
  独立 QA 开关。RTX 5070 Ti Laptop 在 1920×1080 的热缓存进程帧间隔回归约 14.8%，未超过 30% 门槛，
  台面仍保持独立 Unshaded 灰度契约。
- ✅ 玻璃控制台、桌面设置与自定义控制器入口已交付：F10 或右上角设置按钮打开设置页；
  显示项即时应用，其余设置（仿真参数/控制器/小车/视觉/能量块/比赛场景）应用后自动重开
  当前对局生效（回放/布局编辑中为下一场或 F5）；外部控制器沿用 JSONL stdio，
  每个角色在独立后台线程/进程中运行，渲染线程不等待策略响应。
- ✅ 桌面端 UI 视觉与交互统一升级已交付（2026-12-17）：抽离共享深色精密赛控台主题层 `UiTheme.cs`
  （三阶表面、1px 微边框、系统字重分级与等宽数字、自定义滚动条/滑块/下拉菜单）；主界面升级为
  顶部居中赛况条 + 双车遥测卡 + 全按钮化操作台 + 可折叠事件流 + 单色回放条；布局编辑器压缩为
  单行顶栏 + 底部 6 按钮浮动上下文胶囊；系统设置改用左侧三分组导航（窄屏自动回退顶部横条）与
  分层页脚；实车复盘面板统一深色玻璃抽屉并升级采样曲线/参考地图，复盘期间临时隐藏原比赛 HUD
  改显顶部复盘模式条（新版展示图见根仓库 `docs/images/desktop-*.png`，历史 `godot/docs/*.png`
  保持原样不覆盖）。
- ✅ 桌面策略调试闭环与开箱卫生已交付（2026-12-17）：F10 控制器拆分为四档（内置 FSM / 内置 MBri /
  外部全赛程 Manual / 我方专属 MuJoCo SCORE_BLOCK RL 展演），双方外部全赛程在 legacy 与 mujoco 场景下对称可用并对称预检；
  协议加性支持外部策略可选 `note` 字段并在 HUD 与回放中可见；新增 `F3` 3D 传感器/速度矢量调试叠加层与可折叠通道数值表（实况与回放通用）；
  桌面外部子进程与视觉路径统一锚定到仓库根（兼容旧版 `../` 写法并提示），并附一键启动自检脚本 `scripts/run-desktop.ps1`。
- ✅ MuJoCo v2 结构修复、内置陪练池与桌面一键推演回放已交付（2026-12-17）：MuJoCo 后端放开 0–12 块能量块布局支持，
  v2 启用每子步航向不变的轮-地各向异性接触（满 duty 稳态偏航 ~2.56 rad/s，双默认 FSM 稳定推块得分）；
  F10 控制器来源新增 3 档纯 C# 内置陪练（`陪练·激进推人` / `陪练·极速清块` / `陪练·稳健守台`）；
  主界面操作台新增「推演回放」按钮，后台线程确定性跑完当前配置直接切入时间轴回放（按契约拒绝 RL 展演与实时视觉源），
  回放条新增「保存」按钮可将当前时间轴回放原子另存为 `sim-replay-v1` JSON。
- ✅ 非特权模拟感知与领域随机化已交付（2026-12-18）：F10「小车控制器」页支持分角色配置观测隔离（`特权真值` / `非特权 realistic`）、
  模拟车载相机预设（`关闭` / `MBri 8fps` / `快机 15fps` / `理想针孔`）与相对里程计/IMU（`关闭` / `轮式里程计` / `里程计+IMU`），
  手动预检与应用设置自动按对应形态发送探测帧；F10「仿真参数」页新增「领域随机化（DR）」档位（`关闭 / 轻度 / 严酷`），
  推演回放与保存完整保留 DR 派生场景与审计摘要；`F3` 调试叠加层同步扩展 3D 相机 FOV 视锥、观测检测方向标线与 `CAM`/`ODOM` 读数行（实况与回放通用）。
- ✅ **多车型 3D 物理碰撞资产包（`vehicle-pack-v1`）已交付（2026-12-18）**：F10「小车与传感器」页新增分角色（我方/对手）「车型 3D 物理碰撞资产包」选择器（自动枚举 `vehicles/` 内置 `v2-real`/`wedge-low`/`scoop-wide` 并支持自定义包目录）；未手动在 `robot-models.json` 绑 `.glb` 时自动加载包配套 `visualGlb` 或将 `hull_*.stl` + 四圆柱轮按队伍配色拼装渲染（所见即所撞），手动 `.glb` 仍优先覆盖；`F3` 调试叠加层同步绘制双方碰撞凸块锐边线框与四轮轮廓，实况与回放均可用于肉眼核对外观与 MuJoCo 实际碰撞对齐。
- ✅ `src/SnapshotView.cs`、`src/MatchSession.cs`、`src/ParityCheck.cs`、`src/LayoutDraft.cs`、
  `src/DesktopPathResolver.cs`、`src/DebugOverlayProjection.cs`、`src/DesktopFastReplay.cs` 为无 Godot 依赖的纯 C# 层，经 `Sim.Tests` 编译链接纳入回归。

## 布局编辑模式（E 键）

仅在实况、比赛未开始时进入（`F5` 重置后进入）；回放模式与比赛进行中禁止编辑。
编辑器只能修改**起始布局**（场地位姿/出发区/车辆出生点/能量块布局: 数量、类型与固定坐标），
不向运行中的仿真注入瞬移或外力；应用后由新 `Scenario` 重建会话。
能量块数量上限 12（`Scenario.MaxBlocks`, 性能护栏）, 允许 0 块纯对抗与任意增益/减益混排。

| 操作 | 方式 |
| --- | --- |
| 进入 / 退出编辑 | E（未应用的修改退出后不生效） |
| 选择对象 | 鼠标点击场地整体 / 黄蓝出发区 / 能量块 / 双方小车（顶部检视栏显示选中文本: 我方小车、对手小车等） |
| 拖动 | 按住左键拖动（出发区/能量块/小车为场局部坐标, 场地为世界平移; 小车只改出生位置, 朝向与出发区保持不动） |
| 微调 / 旋转 | ← → ↑ ↓ 微调 0.05m · `[` `]` 旋转场地 ±5° |
| 添加能量块 | B 或底部工具胶囊 `+ 添加块 B`（新块默认增益, 自动落第一个空位: 避既有块 0.35m / 避双方出生点 0.5m / 避边 0.3m） |
| 切换能量块类型 | K 或底部工具胶囊 `切类型 K`（选中块 增益 ↔ 减益） |
| 删除能量块 | Delete 或底部工具胶囊 `删除块 Del`（删除选中块） |
| 网格吸附 | S 或底部工具胶囊 `吸附: 开/关 S`（默认开: 平移 0.01m · 旋转 5°） |
| 旋转场地 | `[` / `]` 或底部工具胶囊 `↺ -5° [` / `↻ +5° ]` |
| 撤销 / 重做 | Ctrl+Z / Ctrl+Y（一次连续拖动算一步；加块/删块/切类型各算一步） |
| 恢复官方布局 | 顶栏按钮 |
| 打开 / 另存为 | 顶栏按钮（场景 JSON, `arena-layout-v1`；保存原子写入且先过校验） |
| 应用布局 | Enter 或顶栏按钮——重建 `MatchSession`（新引擎/新场地，旧比赛作废） |

实体点选走解析命中代理（能量块 = 世界对齐盒, 小车 = 以该角色碰撞半径 + 少量输入
容差的直立代理）, 不依赖"把鼠标射线投到 y=0 再猜目标", 低视角点击可见的方块/小车
同样命中; 点空白处取消选择。没有实体命中时才回退到出发区/场地的地面拾取。编辑器
激活期间相机让出全部指针处理, 拖动事件标记为已处理。

编辑只写 `LayoutDraft`（纯 C#，无 Godot 依赖，`Sim.Tests` 可回归），预览帧经临时
`MatchEngine` 快照走与比赛同一渲染管线；非法布局（越界等）会拒绝保存/应用并显示原因。

## 外观模型导入（`.glb` / `.gltf`，仅渲染层）

机器人外观可加载 glTF 模型替换 primitive 圆柱；权威碰撞/质量/铲子参数仍来自 `VehicleProfile`，
模型永不进入 `Scenario`/`Snapshot`/回放。配置在本地偏好 JSON（`--robot-models <file>`，
或项目根 `res://robot-models.json`）：

```json
{
  "us":   { "path": "test-data/robot-cube.gltf", "scale": 0.22, "yawOffset": 0.0, "heightOffset": 0.0 },
  "them": { "path": "" }
}
```

- `res://`/`user://` 路径走资源导入快速路径；文件系统路径走运行时 `GltfDocument`。
- 校验扩展名/存在性/文件大小(≤32MB)/节点数(≤5000)；缺失/损坏模型打印错误并回退 primitive，
  仿真结果不变。登台指示环始终保留为诊断层。
- `test-data/robot-cube.gltf` 是仓库自带的品红测试立方体（视觉 QA 用）。

## 布局

```
godot/
├─ project.godot           # 输入映射 (比赛/回放/编辑三组 actions, 编辑见上节)
├─ GodotSim.csproj         # Godot.NET.Sdk (4.7.2), 依赖 Sim.Core + Sim.Protocol + Sim.Controller
├─ scenes/Main.tscn        # 相机/灯光/环境/可视化器/HUD 场景树
├─ docs/*.png              # 桌面冒烟截图证据 (标准/旋转/模型/坏模型回退/回放)
└─ src/
   ├─ SnapshotView.cs      # 纯快照→RenderFrame 投影与插值（可单测）
   ├─ MatchSession.cs      # 纯会话门面: 固定步长实况 + 回放重构/缓存/导航（可单测）
   ├─ ParityCheck.cs       # 纯跨端一致性校验（可单测, 与 CLI replay-check 同语义）
   ├─ LayoutDraft.cs       # 纯布局编辑模型: 快照式撤销重做 + 拖拽分组 + 原子保存（可单测）
   ├─ FieldGrayTextureMap.cs # 纯灰度纹理像素↔场局部映射（无 Godot 依赖, 可单测）
   ├─ Main.cs              # 壳入口: 指令路由 + 设置/驱动编排 + parity-check / 截图 QA / 冒烟
   ├─ LayoutEditor.cs      # 编辑交互层: 拾取/拖动/旋转/吸附/对话框/预览
   ├─ ArenaVisualizer.cs   # Scenario 驱动的程序化场地(灰度纹理/出发区/围栏/武)+机器人/能量块
   ├─ RobotModelLoader.cs  # glTF 外观导入 (上限/校验/primitive 回退, 仅渲染层)
   ├─ UiTheme.cs           # 共享深色精密赛控台设计令牌、系统字重/等宽字体与 Godot Theme 工厂
   ├─ HudPanel.cs          # 深色赛控台 HUD: 顶中赛况条/双车遥测/全按钮化操作台/可折叠事件流/回放条/编辑器双条/复盘顶条
   ├─ DesktopSettings.cs   # Godot-free 桌面配置、参数白名单/校验、user:// 持久化
   ├─ SettingsPanel.cs     # 模态设置页: 左侧三分组导航(窄屏顶栏自适应)/7 页签/配置包/预检
   ├─ RealMatchReviewData.cs  # 纯 C# 实车记录与采样参考点解析/校验/原子保存（可单测）
   ├─ RealMatchReviewPanel.cs # 独立实车复盘右侧抽屉: 位姿投影回放/独立日志/采样曲线/参考点地图
   ├─ DesktopLiveDriver.cs # 外部控制器后台驱动: 有界队列/固定步长/状态回传
   ├─ DesktopFastReplay.cs # 纯逻辑: 确定性推演进回放的资格门禁、后台运行与原子保存（可单测）
   └─ MatchCamera.cs       # 概览/跟随/俯视 三模式相机 (按场地位姿/尺寸取景)
```

## 操作

| 键 | 实况模式 | 回放模式 |
| --- | --- | --- |
| Enter | 发令 (arm) | — |
| P | 暂停 / 继续 | — |
| R / T | 真实重启我方 / 对手（回出发点、清理瞬态, 对手 +3；仅 RUNNING/PAUSED。2026 规则: 裁判同意的重启 +3, +4 是未经同意的违规判罚, 仅存于 legacy restart 命令） | — |
| F5 | 重置为同 seed 新比赛 | 回到实况 |
| F10 / 设置按钮 | 打开桌面设置（Esc 关闭） | 同左 |
| C | 切换镜头 (概览→跟随→俯视) | 同左 |
| L | 打开回放文件对话框 | 同左 |
| E | 进入/退出布局编辑（仅比赛未开始的实况模式） | 提示先回实况 |
| F3 | 切换 3D 传感器/速度/模拟相机视锥与检出调试叠加层及通道数值表 | 同左（实况与回放通用） |
| 空格 / ← / → / Home / End | — | 播放暂停 / 单步 / 到首尾帧 |
| 时间轴滑块 | — | 跳转到任意 tick |

窗口底部回放条仅在回放模式显示；时间轴滑块把回放缓存中每个 tick 快照
（由内核按 CLI 录制的动作/指令流重构）直接呈现，**不重写任何规则**。

### 镜头操作（非编辑模式）

| 操作 | 行为 |
| --- | --- |
| 左键拖动 | 转动视角（反向修正契约: 右拖减小偏航 −0.3°/px, 下拖抬高俯仰 +0.25°/px, 限幅 10°–85°; 即"抓住场景随光标转动"的手感）, 概览/跟随绕焦点环绕; 俯视绕视线轴自旋（右拖 −0.3°/px, 俯仰固定 -90°）; F5/场地重建时回默认角 |
| 右键拖动 | 画面平移（抓取语义: 被抓住的地面点跟随光标, 射线投到 y=0 地面取世界位移; 跟随模式焦点由渲染帧驱动, 不支持平移） |
| 滚轮 | 缩放: 概览距离 ×0.3–3 / 俯视高度 ×0.5–3 按基准取景限幅, 跟随模式缩放跟拍距离 ×0.5–2.5 |
| C | 概览 → 跟随 → 俯视循环；俯视绕 X 轴 -90° 正视向下, 完整场地可见 |

布局编辑器激活时相机让出全部指针处理（`MatchCamera.PointerInputEnabled` 由 `Main` 镜像
`LayoutEditor.Active`），编辑器的选择/拖拽不受影响；被相机消费的事件一律标记已处理。
旋转/自旋/平移/焦点的确定性证据由 `--camera-smoke` 无人值守校验。

### 桌面设置与自定义小车控制器

设置文件保存在 Godot 用户目录的 `user://wushu-ring-settings.json`（Windows 默认位于
`%APPDATA%/Godot/app_userdata/WushuRingSim/`）。首次启动或配置损坏时自动回退默认值，并在
日志输出 `[settings]` 诊断。窗口宽高、窗口化/全屏和 UI 缩放即时生效；仿真参数与控制器来源
只在下一场比赛或按 F5 重置后生效，当前比赛不会被静默改写。

仿真页展示 `Sim.Core` 当前登记的全部 24 个可覆盖键，按“常用/高级”分组，带单位、范围、默认值
和实验性标记；“自动”表示省略覆盖并沿用内核默认值。设置不会写入场景、回放或 `fidelity.json`。

控制器页可分别为我方/对手选择“内置 FSM”、“内置 MBri”、3 档内置陪练（“陪练·激进推人”/“陪练·极速清块”/“陪练·稳健守台”）以及“外部全赛程（Manual）”，我方额外可选“外部 RL 展演（SCORE_BLOCK）”（非默认内置档仅在显式选择时写入本场场景的 `vehicles[].controller`，省略即内置 FSM、行为逐位不变）。通用外部全赛程在 **legacy 与 mujoco 场景下对双方完全对称可用**，例如：

```text
python controllers/example_controller.py
```

外部命令必须遵循 [`docs/CONTROLLER_PROTOCOL.md`](../docs/CONTROLLER_PROTOCOL.md) 的 JSONL stdio
协议（支持可选 `note` 调试备注，实时显示在 HUD 遥测卡并保留在回放动作流中）。桌面端每场为每个外部角色独立启动进程，**子进程默认以仓库根为工作目录**（与 CLI 写法完全一致；若沿用旧版 `../` 相对路径会自动按 `godot/` 兼容并提示迁移）；应用设置时对双方外部进程对称预检，启动失败、超时、坏行或退出会安全回退为零动作，
并在右侧控制器状态与日志显示 fault。外部命令拥有本机进程权限，请只运行可信脚本；设置页不提供
内嵌代码编辑器或代码沙箱。回放模式不启动外部控制器。

#### 我方外部 RL 展演（`external_exhibition`，SCORE_BLOCK 交接，非门禁）

我方显式选择“外部 RL 展演（SCORE_BLOCK）”且场景是 **mujoco 后端**（如 `scenarios/wushu-ring-2026-mujoco.json`）时，
driver 按 CLI `match --start-at score_block` 的同一口径交接（`Sim.Hosting.ScoreBlockExhibition`）：

1. 发令后先用**双方内置 FSM 预推进**到我方首次 `SCORE_BLOCK` 并锁定目标块（上限 4800 tick）；
   交接前我方 `Tick(null)`，绝不喂外部动作（否则角色会被切 Manual，预推进永不发生）。
2. 交接后每个 tick 把我方观测交给外部进程，obs 追加与训练同源的 11 维 `rlObservation`
   （唯一投影在 C#，Python 侧只消费不重算）；对手保持其自身所选控制器。
3. HUD 控制台“控制器”显示当前来源（`内置 FSM` / `外部进程 · <脚本名>`），交接完成显示
   `展演交接 tick=… 目标=…`；预推进未进入 `SCORE_BLOCK`、进程早退或进程中途退出都会
   **红色告警**（`展演未交接（回退内置 FSM）` / `外部·已退出 → 停车`），不静默假装展演成功。

推荐命令（`TimeoutMs` 建议 ≥ 5000，先加载 checkpoint 再服务；工作目录已统一为**仓库根**）：

```text
py -3.12 -X utf8 tools/rl-bridge/rl_desktop_runner.py --checkpoint <zip>
```

（若旧配置文件里仍写 `../tools/rl-bridge/...`，桌面路径解析器会自动按 `godot/` 兼容并弹出迁移提示。）

边界与纪律：

- **仅 `external_exhibition` 档在 legacy 场景被拒绝**（`external` 全赛程档在 legacy 与 mujoco 下均可直跑）：RL 训练线是 mujoco，
  legacy 轨迹不同分布；此时本场回退内置 FSM 并响亮报错，设置本身仍保存（换回 mujoco 场景
  重应用即恢复）。该决策在 `godot/src/ControllerWiring.cs`（纯逻辑，`Sim.Tests` 无头回归）。
- 应用设置时会对双方外部控制器自动预检一次（启动→合法最小帧握手→立刻释放，与视觉源 liveProcess 同模式）：
  启动失败/坏应答 → 单边拒绝并回退；**应答超时**（首帧模型加载可能慢于 `TimeoutMs`）→ 保留
  外部控制器并告警。
- 展演是**非门禁证据**：`gate_evidence_eligible=false`，不写回放、不晋升 `fidelity.json`、
  不触碰 v4 盲集；桌面实时驱动按墙钟推进，**不可位对位复现**。视觉源默认 classifyRate
  （与训练一致），换 live 源只能标“不同条件探索”。

### 台面灰度显示（官方外观渐变, 与传感器语义分离）

台面显示是 **visual-only 官方外观**（规则 PDF 第 10 页: "擂台表面底色从外侧四角到
中心分别为纯黑到纯白渐变"）: 归一化欧氏径向渐变 `FieldGrayTextureMap.OfficialSurfaceLuminance`
——中心纯白、四角纯黑、边中点中间灰（1−1/√2）、同一欧氏半径任意方向同亮度
（旧 L∞ 方形范数显示会画出白色对角亮带, 已废弃）。中央红区按几何优先覆盖渐变
（红底白"武"为独立 Label3D 层）; 走道在外场地面材质上, 不在台面纹理内。
**传感器 0–1000 语义**（`FieldModel.FieldGrayLocal`: 走道 0、边缘黑带 300、斜坡、
红区 650）保持一字不动, 也永不进入显示纹理——两种灰度语义严格分离, 显示层不
回写仿真。像素↔场局部坐标的轴向契约集中在纯 C# `FieldGrayTextureMap`（图像行 0 =
场地南侧、列 0 = 西侧, `Sim.Tests` 可无头断言），材质为 `Unshaded` + 线性过滤
（无 mipmap）——有向光/SSAO/反射探针不得在台面制造灰度梯度（已用关 SSAO/探针
的 A/B capture 验证分桶逐像素一致）。未标定的坐标无关灰度 CSV 永不进入运行时。

## 无头参数（`godot --path godot -- ...`）

多开：直接再次启动即可（无单实例锁，各窗口独立比赛/回放互不影响）；窗口标题带
seed/模式/场景/pid 便于分辨。注意自定义用户参数（`--scenario-path`/`--replay-path` 等）
必须放在 `--` 分隔符之后，否则会被当作引擎参数丢弃。

| 参数 | 作用 |
| --- | --- |
| `--parity-check <replay.json>` | 跨端一致性校验，按 CLI `replay-check` 语义比对比分/结束原因/末帧/事件指纹；成功退出码 0 |
| `--scenario-path <scenario.json>` | 用指定场景文件开局（布局编辑器保存的文件即用此参数在两端验证） |
| `--vehicle-pack-us` / `--vehicle-pack-them <id\|dir>` | 启动时覆盖我方/对手 3D 物理碰撞资产包（内置包 ID 或目录路径） |
| `--robot-models <prefs.json>` | 机器人外观模型偏好（渲染层, 见上节；缺省读 `res://robot-models.json`） |
| `--replay-path <replay.json>` | 启动即加载回放（也读导出属性 `ReplayPath`） |
| `--replay-tick <n>` | 加载回放后跳到第 n tick |
| `--auto-arm` | 启动即发令（演示/截图用） |
| `--auto-editor` | 启动即进入布局编辑模式（视觉 QA 截图用） |
| `--auto-rig-workbench [rig\|collision]` | 启动即进入 3D 传感器装配 / 碰撞体微调工作台（视觉 QA 截图用；省略模式默认 `rig`，也接受 `pack`） |
| `--auto-rig-role <us\|them>` | 与 `--auto-rig-workbench` 配合指定初始编辑角色（默认 `us`） |
| `--debug-overlay` | 启动即开启 `F3` 3D 碰撞线框 / 传感器 / 5DoF 相机视锥调试叠加层与通道数值表 |
| `--auto-review [path]` | 启动即打开实车复盘面板，可选加载记录并配合 `--auto-review-step <n>` / `--auto-review-tab <0\|1>`（视觉 QA 截图用） |
| `--edit-smoke` | 无人值守编辑器冒烟: 注入真实键盘/鼠标输入 + 拾取/拖动/撤销重做/恢复官方/应用全流程断言 (含能量块/双方小车的实体点选拖动、低视角实体命中、小车拖动只改出生位姿), 并顺带跑一次"应用后布局"的逐位 parity 校验; 全部通过退出码 0 |
| `--camera-smoke` | 无人值守镜头冒烟: 经真实输入管线注入滚轮/左键拖动/动作键, 断言概览取景、缩放限幅、俯视 -90° 姿态与全场地覆盖、抓取语义平移、跟随缩放、编辑器指针所有权, 并校验概览取景占 16:9 视口约 45–65%×45–75% (PRD R1); 全部通过退出码 0 |
| `--settings-smoke` | 无人值守构建并打开设置页；配合 `--capture <png>` 保存真实渲染器截图；`--settings-tab <页>` 无交互切页 (稳定页名 display/simulation/controller/vehicle/vision/blocks/match、TabContainer 中文标题全等如 `比赛/场景`, 或下标 0-6; 未知页打错误行并停留在当前页) |
| `--capture <out.png>` | 渲染 30 帧后保存视口 PNG 并输出分桶像素统计（视觉 QA 证据），随后退出；与 `--edit-smoke`/`--camera-smoke`/`--settings-smoke` 同用时改为冒烟结束后截图, 退出码=冒烟结果。无头 dummy 渲染器无真实视口纹理, 截图跳过但冒烟退出码不变 |
| `--capture-frames <n>` | 覆盖 `--capture` 的默认 30 帧等待（例: 相机阻尼收敛/比赛推进后再截） |
| `--camera-cycle <0-2>` | 启动即切换镜头模式 (0=概览 1=跟随 2=俯视, 仅表现层), 供三种机位的 capture 证据留存 |
| `--camera-orbit <yaw>,<pitch>` | 启动即设置概览环绕角 (度, 同一限幅), 复现"左键拖动后"机位供 capture 证据 (仅表现层, 不注入输入事件) |
| `--visual-baseline` | 关闭本轮全部视觉增强，作为同机位 A/B 基线 |
| `--visual-no-sdfgi` / `--visual-no-fog` | 单独关闭 SDFGI / 体积雾 |
| `--visual-no-glow` / `--visual-no-dof` | 单独关闭 Glow / 远景景深 |
| `--visual-no-material-noise` | 单独关闭材质程序噪声 |
| `--visual-frame-stats <n>` | 记录 n 帧主循环 `delta` 的平均/最小/最大毫秒值（表现进程代理指标，不含 GPU 计时） |

## 视觉栈（三轮，官方赛事贴图）

Forward+ 默认画面全部由内置能力构成, 每项都经真实 renderer 双分辨率 (1280×720 / 1920×1080)
capture 验证; 不引入第三方 GLB/HDRI/自定义全屏 shader。SDFGI/体积雾/Glow/DoF 仅在支持的
Forward+/Mobile 路径生效，gl_compatibility 自动降级。能量块仅使用仓库内两张由官方规则第 11 页示意图整理的 PNG；
规则原文注明示意图仅供参考，实际标准打印图仍以赛项交流群发布版本为准。
擂台侧立面为有意偏离官方效果图（白色侧板）的黑色基座，回退只需改 `PlatformSideColor`
一个常量；台面中央装饰环已移除。两者均为纯渲染层，不影响判分/传感器/快照。

| 层 | 默认配置 | 说明 |
| --- | --- | --- |
| 背景 | `ProceduralSkyMaterial` 深色赛事空间渐变 | 消除大面积空黑, 天空/地面两半球都保持可辨的蓝灰, 不抢主体 |
| 灯光 | 主光 (暖白 1.2, 带阴影) + 补光 (冷蓝 0.3) + 轮廓光 (冷蓝 0.6) | 三点关系: 方向/接触阴影、暗部抬升、机器人与围栏边缘分离 |
| 反射 | `ReflectionProbe` 一次更新 (`UPDATE_ONCE`), 包围盒 7.5×3.5×7.5 限于擂台+围栏 | 机器人外壳/平台侧面获得稳定环境反射; 非每帧重渲染, 不依赖动态仿真 |
| 后处理 | tonemap = Filmic, SSAO 开 (仅 Forward+; gl_compatibility 自动忽略) | 轻量层次增强; 台面灰度纹理为 `Unshaded`, 不受 SSAO/灯光/反射影响 |
| 全局光照 | SDFGI 开、2 级联、occlusion 开、Y scale 0.75 | 仅 Forward+；`--visual-no-sdfgi` 可独立 A/B，台面仍由 Unshaded 纹理负责 |
| 氛围 | 体积雾 density 0.003、低天空影响；Glow threshold 1.2、低强度；远景 DoF 0.045 | 不改 HUD；`--visual-no-fog` / `--visual-no-glow` / `--visual-no-dof` 可独立关闭 |
| 抗锯齿 | MSAA 3D 4× (`project.godot`) | Forward+/gl_compatibility 都支持, 无运动拖影 |
| 材质 | `ArenaVisualizer` 统一材质策略 + `NoiseTexture2D/FastNoiseLite` 微噪声 | 只作用于走道/围栏/机器人/平台侧面；台面灰度贴图不挂程序噪声；`--visual-no-material-noise` 可关闭 |
| 能量块 | 自定义 chamfered `ArrayMesh` + 六面同图案 UV + 12 条边缘辅助线 | Godot 4.7 未提供 `RoundedBoxMesh`，因此用倒角面保留完整官方贴纸，不改变规则碰撞几何 |
| 机器人 | primitive fallback 含斜切上盖/侧带/四轮暗件/径向胎纹/车头/金属推铲/团队呼吸灯带/天线/接触阴影盘 | 纯渲染层, 尺寸由碰撞半径推导, 打 `primitivePart` meta, glTF 导入成功时整体让位 (登台指示环保留) |
| 标识 | 出发区四边描边 | 从 `Scenario.Field` 推导，纯装饰、不参与拾取/规则 |

### 关闭/否决的高成本实验（可复现配置）

- **Glow/Bloom**: 当前默认开启低强度 Glow，阈值 1.2；1280/1920 A/B 未见台面白心
  外溢晕染。若低端 GPU 或实际官方贴图出现误判，可用 `--visual-no-glow` 回退。
- **TAA**: 默认关闭。仅 Forward+ 可用, 且会在移动机器人后留下拖影 (PRD 明确静态截图
  不能作为选择依据); MSAA 4× 已满足静态与动态清晰度。实验开关:
  `project.godot` → `rendering/anti_aliasing/quality/use_taa`。
- **SSIL/VoxelGI/Lightmap 烘焙**: 仍不进入本轮；SDFGI 已作为 Forward+ 可回退的实时方案启用，
  不引入烘焙资产。
- **ReflectionProbe 每帧更新**: 否决, 一次更新已足够 (静态擂台)。

### 性能回退策略

以同机/同场景/同窗口尺寸/同帧数的改动前测量为基线: 任一后处理造成帧时间退化超过
约 30% 时必须默认关闭并记录为可选实验。RTX 5070 Ti Laptop、Forward+、`--disable-vsync`、
`--visual-frame-stats 180` 热缓存实测：1280×720 全套 4.867 ms/帧、基线 4.276 ms/帧；
1920×1080 全套 5.585 ms/帧、基线 4.866 ms/帧，后者回归约 14.8%，未触发门限。
该指标来自主循环 `delta`，用于同机相对比较，不等同 GPU frame time；低性能 GPU 上可按上节
逐项关闭（先 Glow/DoF/雾，再 SDFGI；必要时 MSAA 降为 2×）。

## 与无头端的一致性承诺

同一 `seed` + 同一动作序列下，客户端渲染的比赛与
`dotnet run --project src/Sim.Cli -- match --seed N` 完全一致——因为两边共用
同一个 `MatchEngine`，客户端不做任何本地仿真。渲染掉帧只影响画面流畅度，
不改变仿真时钟（固定步长累加器）。物理参数同样两端同源：场景 `parameters`
覆盖 `SimParameters`（如反僵局铲刃微调 `antiStallBladeAmp`，默认 0.006 m，
0=关闭逐位恢复旧行为；见 `docs/PORTING_NOTES.md` 第 2 节第 10 条）。

## MuJoCo 三维物理模式（可选，Windows x64）

场景 JSON 写 `"physics": { "backend": "mujoco", ... }`（例
`scenarios/wushu-ring-2026-mujoco.json`）即启用三维接触物理；未写该字段的场景
保持默认二维物理，打开旧回放/旧场景不会切换模式。桌面端与 CLI 走同一后端
（`Sim.Hosting` 装配，`Sim.Mujoco` 官方 3.14.0 原生库随发布包在
`runtimes/win-x64/native/`，DLL 哈希锁定，无需复制到系统目录）。

- 新模式快照带三维姿态：能量块的高度/翻转、车体俯仰/侧倾按真实物理显示；
  旧快照按原方式渲染。传感器仍为解析模型平面投影（边界与场景差异见任务
  `09-24-mujoco-dual-physics-validation/validation-report.md`）；登台为真实接触
  力学——车尾搭沿→翘起→前轮爬，含受阻/换面重试/登台后掉台等失败形态。
  内置 FSM 零改动即可从官方出生位姿完成倒车登台并进入 SEARCH（任务
  `09-25-mujoco-fsm-reverse-mount/report.md`）；已知边界是登台后的 SEARCH
  索敌在新模式下尚不收敛。
- 回放头部携带 `mujoco/<原生版本>/<模型内容哈希>`；版本或模型不匹配的回放
  在加载校验时明确拒绝。
- 新模式 parity 校验流程与下方脚本相同，只是 `replay-record` 加
  `--scenario scenarios/wushu-ring-2026-mujoco.json`。校验必须用真实 Godot
  Mono EXE——WinGet `Links\godot.exe` 符号链接会把 Mono 程序集解析引到
  `WinGet/Links/GodotSharp`，报 `.NET assemblies not found`（见无头参数表
  上方的 parity 脚本与任务记录）。

## 无头校验脚本

```powershell
# 生成基线并验证跨端一致
dotnet run --project src/Sim.Cli --no-build -- replay-record --seed 42 --out replays/godot-parity-seed42.json
dotnet run --project src/Sim.Cli --no-build -- replay-check replays/godot-parity-seed42.json
godot --headless --path godot -- --parity-check ../replays/godot-parity-seed42.json

# 布局编辑后: 保存的场景文件驱动两端一致 (编辑器"另存为"产物)
dotnet run --project src/Sim.Cli --no-build -- replay-record --seed 42 --scenario scenarios/edited.json --out replays/edited-seed42.json
godot --headless --path godot -- --parity-check ../replays/edited-seed42.json
```
