# 技术设计：桌面端 UI 整体视觉与交互统一升级

## 1. 架构总览与职责边界

本次改动严格限定在 `godot/src/` 表现层与关联文档/测试，不触碰 `Sim.Core`、`Sim.Protocol`、`Sim.Mujoco` 或 `Sim.Hosting`。

```text
godot/src/UiTheme.cs  (新建: 唯一设计令牌 + 字体分级 + Godot Theme 与组件工厂)
   ├── godot/src/HudPanel.cs            (主界面顶中赛况条 + 双车遥测卡 + 按钮化操作台 + 可折叠事件流 + 回放条 + 编辑器顶栏/底胶囊 + 复盘模式顶条)
   ├── godot/src/LayoutEditor.cs        (新增薄封装动作方法供编辑器按钮复用，不改 LayoutDraft 逻辑)
   ├── godot/src/SettingsPanel.cs       (左侧分组导航 + 窄屏顶栏自适应 + 统一控件主题 + 页脚分层)
   ├── godot/src/RealMatchReviewPanel.cs(抽屉/控件接入 UiTheme + ReviewChart/ReviewMap 可视增强)
   └── godot/src/Main.cs                (字体初始化委托 UiTheme + 接线 HUD/编辑器按钮回调 + 复盘模式隐藏/恢复主 HUD)
```

### 核心设计原则

1. **单一视觉真值**：颜色、表面层级、圆角、阴影、间距、字号和通用控件 `StyleBoxFlat` 全部收敛到 `UiTheme.cs`，禁止在各面板重复维护私有色板。
2. **表现与规则彻底分离**：HUD 新增按钮全部通过显式回调委托给 `Main.cs` 的既有方法（与快捷键走同一函数），按钮 `FocusMode = FocusModeEnum.None` 避免点击后抢占 `Enter` / `Space`。
3. **兼容与可测性优先**：保留 `SettingsPanel.SelectTab`、`MakeOption` 源扫描约束、`HudPanel` 中心缩放反变换、`RealMatchReviewData` 纯逻辑契约；新增可单测的纯布局/状态辅助逻辑若无 Godot 依赖可按既有模式链接进 `Sim.Tests`。

---

## 2. 共享主题与设计令牌系统（`godot/src/UiTheme.cs`）

### 2.1 色彩与三阶表面体系（深色精密赛控台）

| 令牌 | 建议 RGBA | 用途 |
| --- | --- | --- |
| `SurfaceBackdrop` | `(0.025, 0.040, 0.068, 0.72)` | 模态弹窗全屏暗化遮罩 |
| `SurfaceBase` | `(0.055, 0.078, 0.115, 0.84)` | 主 HUD 卡片 / 编辑器条 / 复盘抽屉主底面 |
| `SurfaceModal` | `(0.062, 0.086, 0.128, 0.94)` | 系统设置模态主体（更高不透明度保阅读清晰） |
| `SurfaceRaised` | `(0.095, 0.128, 0.184, 0.90)` | 子卡片（双方小车、表单分组卡）、输入框、次级按钮常规态 |
| `SurfaceHover` | `(0.135, 0.180, 0.252, 0.96)` | 按钮/导航悬停底色 |
| `SurfaceInputDisabled` | `(0.048, 0.066, 0.096, 0.78)` | 只读/禁用输入与禁用按钮 |
| `BorderSubtle` | `(0.26, 0.36, 0.50, 0.42)` | 常规 1px 微边框、分割线 |
| `BorderStrong` | `(0.36, 0.52, 0.72, 0.72)` | 悬停/聚焦/模态外框 |
| `TextPrimary` | `(0.93, 0.95, 0.98, 1.0)` | 标题、正文、主数值 |
| `TextSecondary` | `(0.69, 0.75, 0.83, 1.0)` | 字段标签、次要说明、快捷键角标 |
| `TextMuted` | `(0.49, 0.56, 0.65, 1.0)` | 禁用文案、非当前来源提示 |
| `AccentBlue` | `(0.34, 0.67, 0.98, 1.0)` | 我方/蓝方阵营、聚焦态、主交互强调 |
| `AccentRed` | `(0.95, 0.44, 0.44, 1.0)` | 对手/红方阵营、故障告警、危险/终止 |
| `AccentGreen` | `(0.30, 0.82, 0.64, 1.0)` | 运行中/在线、主确认操作（应用/发令） |
| `AccentAmber` | `(0.95, 0.74, 0.32, 1.0)` | 暂停/读秒/布局编辑/实车复盘模式/实验性标记 |

### 2.2 几何与间距节奏

- **圆角三阶**：模态/大抽屉 `12px`、HUD/分组卡片 `8px`、按钮/输入框/徽章 `6px`（胶囊标 `999px` 或 `10px`）。
- **阴影**：克制低扩散软阴影（HUD 卡片 `ShadowSize=8, alpha=0.28`，模态框 `ShadowSize=18, alpha=0.45`）。
- **间距基准**：4px 网格（`4 / 6 / 8 / 12 / 16`）。

### 2.3 字体分级（零外置字体包）

`UiTheme.InitializeFonts()`（在 `Main._Ready()` 调用，替代原 `SetupDefaultFont()`）：
- `SansRegular`：`SystemFont` (`Microsoft YaHei`, `Noto Sans CJK SC`, `Segoe UI`), `FontWeight = 400` → 设为 `ThemeDB.FallbackFont`；
- `SansSemiBold`：同族 `FontWeight = 600`（小标题、卡片标头、主按钮、阵营标签）；
- `SansBold`：同族 `FontWeight = 700`（模态大标题、阶段主状态）；
- `MonoRegular` / `MonoBold`：`SystemFont` (`Cascadia Mono`, `JetBrains Mono`, `Consolas`, `DejaVu Sans Mono`, `Microsoft YaHei`), `FontWeight = 400 / 700`（比分、倒计时、tick、坐标、事件流、复盘详情与独立日志）。

### 2.4 共享 Godot `Theme` 与按钮变体

`UiTheme.BuildBaseTheme()` 生成可挂在 `HudPanel`、`SettingsPanel`、`RealMatchReviewPanel` 根节点的 `Theme` 资源，统一覆盖：
- `ScrollBar`（细 8px 深色半透明滑槽 + 圆角滑块，消除 Godot 默认宽灰滚动条）；
- `HSlider`（4px 深槽 + 青蓝已填充进度 + 精致圆形抓手）；
- `LineEdit` / `TextEdit`（统一圆角边框、聚焦高亮、只读底色与选区色）；
- `PopupMenu`（`OptionButton` 展开菜单不再是系统默认暗灰，与深炭蓝主题无缝衔接）；
- `CheckBox` / `CheckButton` / `HSeparator` / `TooltipPanel`。

按钮变体助手 `UiTheme.StyleButton(Button, UiButtonVariant, Color? accent = null)`：
- `Primary`：低饱和实心强调底（如蓝/绿高对比）+ 亮白粗体文字（用于“发令”“应用设置”“应用布局”）；
- `Secondary`：`SurfaceRaised` 底 + `BorderSubtle` 边框（用于一般工具按钮）；
- `Ghost`：透明底 + 悬停微亮底（用于“取消”“关闭”“折叠”“次级工具”）；
- `Danger`：暗红描边/悬停暗红强调底（用于“退出编辑”“重启判罚”类谨慎动作）；
- `NavItem` / `ToggleChip`：左侧导航项（选中带 3px 左侧亮条与抬升底）与开关态（吸附、折叠、播放）。

---

## 3. 四块界面具体设计

### 3.1 比赛主界面 HUD（`godot/src/HudPanel.cs` + `Main.cs`）

#### 常规视口布局（`!compact`）

1. **顶部居中赛况条（`_scoreboard`）**：
   - 锚定于可见视口顶部居中，宽约 `430–500px`（按视口宽度自适应上限），单行主体 + 条件显隐底部通知细条：
     - 左段：模式标签（`LIVE` / `REPLAY`）+ 阶段胶囊徽章（`发令准备` / `进行中` / `暂停` / `已结束`）；
     - 中段：蓝方标识 + 大号等宽比分 `0 : 0` + 红方标识；
     - 右段：大号等宽倒计时 `120.0 s` + 内核版本微标（极淡小字或放 tooltip）；
     - 底部细条（仅在读秒、终局或瞬时 `_notice` 激活时展开）：琥珀/红色清晰提示文本，平时不占高度。
2. **左上双车遥测与计分明细卡（`_telemetryCard`）**：
   - 宽约 `276px`（比旧版 `330px` 收紧 54px），位于左上角：
     - 上下或双列紧凑蓝/红状态子卡（左侧 2px 阵营色竖条 + 状态徽章 `[SEARCH]` + 动作文本）；
     - 底部紧凑两行：重启判罚计数、非零得分明细（自动换行，防裁剪）。
3. **右上可视化操作台（`_operatorCard`）**：
   - 宽约 `284px`，位于右上角：
     - 头部：操作台标题 + 当前镜头/方位角徽章（点击可直接切镜头 `C`）；
     - **主控区**：全宽主按钮（`▶ 发令  [Enter]` / `⏸ 暂停  [P]` / `▶ 继续  [P]`，按阶段切换配色与文案，回放态禁用）；
     - **裁判动作行**（3 等分紧凑按钮）：`重置 F5`、`我方重启 R`、`对手重启 T`（仅在合法阶段启用，带 tooltip 说明 +3 判罚规则）；
     - **工具行**（2 等分）：`布局编辑 E`、`打开回放 L`；
     - **控制器状态区**：来源胶囊 + 运行/故障提示（正常单行紧凑，故障自动红底微框高亮，避免静默忽略）；
     - **底部双入口**：`设置 F10`、`实车复盘`。
   - **回调接线**：`HudPanel.ConfigureMatchActions(Action onPrimaryToggle, Action onReset, Action onRestartUs, Action onRestartThem, Action onCycleCamera, Action onToggleEditor, Action onOpenReplay)`，在 `Main._Ready()` 绑定到 `Main` 已有方法（同步抽出 `TogglePauseLive()` 供键盘 `P` 与按钮复用）。
4. **左下可折叠实时事件流（`_events`）**：
   - 宽约 `310px`，锚定左下（回放条可见时自动位于回放条上方 `gap=10px` 处）；
   - 标题栏右侧提供折叠按钮（`▾` / `▸`）与未读计数微标：折叠后高度压至约 `36px`，彻底释放左下 3D 视野；
   - 展开时保留 `RichTextLabel` 等宽字体、`MouseFilter.Pass`、`MouseForcePassScrollEvents=false` 与底部智能跟随逻辑。
5. **底部回放控制条（`_replayBar`）**：
   - 仅在 `SessionMode.Replay && !_editorActive` 时显示，居中或通栏紧凑条（高 `54px`）：
     - 修正原播放/下一步符号撞车：`⏮`（首帧）、`⏪`（上一步）、`▶ / ⏸`（播放/暂停，主强调态）、`⏩`（下一步）、`⏭`（末帧）+ 定制 `HSlider` + 等宽 `tick 0042 / 2400`。
6. **顶部复盘模式状态条（`_reviewBanner`）**：
   - 由 `Main.cs` 在实车复盘打开时切换：`HudPanel.SetRealReviewMode(bool active)` —— 激活时隐藏赛况条/双车卡/操作台/事件流/回放条，仅在顶部居中显示紧凑琥珀色徽标条：`实车复盘模式 · 比赛已挂起（高度为显示投影，非实测）`，右侧附快捷 `镜头 [C]` 与 `退出复盘 [Esc]` 按钮（不遮挡右侧复盘抽屉，按可见宽度避让右侧抽屉宽度居中于左侧 3D 视口区域！）。
7. **紧凑回退布局（`compact`）**：
   - 当视口局部宽度 `< 860px`（如 `640×360 @ 1.4×`）或高度不足导致上下卡片间距不足时，平滑切入左侧 `ScrollContainer` 堆叠排布；所有卡片统一使用固定 `compactWidth`，避免 `quality-guidelines.md` 中记录的临界换行高度抖动问题。

### 3.2 布局编辑器 UI（`godot/src/HudPanel.cs` + `godot/src/LayoutEditor.cs`）

- **顶栏（`_editorBar`）**：压缩为约 `58px` 单行浮动条（带水平滚动兜底以防极窄视口截断）：
  - 左侧：琥珀色 `布局编辑` 徽章 + 当前选中对象与位姿/状态文本（等宽坐标读数，错误态转红/琥珀提示）；
  - 右侧三组按钮：`撤销` / `重做` | `打开` / `另存` / `恢复官方` | `退出 [E]`（Danger/Ghost）+ `应用布局 [Enter]`（Primary 绿）。
- **底部居中上下文浮动工具胶囊（`_editorContextBar`）**：高约 `48px`，仅在 `_editorActive` 时可见：
  - `+ 添加块 [B]`、`切换类型 [K]`、`删除块 [Del]`（`canMutateBlock` 为 false 时禁用）、分隔线、`吸附: 开/关 [S]`（ToggleChip 状态同步）、`左转 -5° [[]`、`右转 +5° []]`。
- **`LayoutEditor.cs` 新增薄接口**（全部复用现有私有实现，不改变 `LayoutDraft`）：
  - `public bool HasSelectedBlock => _selected == Selection.Block && _selectedBlock >= 0;`
  - `public bool SnapEnabled => _snap;`
  - `public void RequestAddBlock()` / `RequestToggleBlockKind()` / `RequestRemoveBlock()` / `RequestToggleSnap()` / `RequestRotate(double deltaDeg)`。
- **`HudPanel.ConfigureEditor`**：扩展显式回调或追加 `ConfigureEditorContext(...)`（同时保留原 7 按钮直接引用字段，消除原先靠 `CollectButtons` 按遍历顺序猜测按钮的脆弱写法）。

### 3.3 系统设置弹窗（`godot/src/SettingsPanel.cs`）

- **弹窗框架**：
  - 保留缩放自适应尺寸计算 `min(DialogDesignWidth, viewport.X * 0.9 / scale)` × `min(DialogDesignHeight, viewport.Y * 0.9 / scale)` 与外层 `ScrollContainer` 兜底；
  - 宽屏（有效宽 `>= 680px`）采用 `HBoxContainer`：**左侧 168px 分组导航栏** + **右侧内容栈**；
  - 窄屏（有效宽 `< 680px`，如 `640×360 @ 1.4×`）自动将导航按钮区切为顶部横向可滚动胶囊条（同一套导航按钮动态重排，零状态丢失）。
- **左侧分组与 `SelectTab` 100% 兼容**：
  - 组 1「界面与比赛」：`显示与窗口` (`display`)、`比赛/场景` (`match`)；
  - 组 2「仿真与策略」：`仿真参数` (`simulation`)、`小车控制器` (`controller`)；
  - 组 3「车体与环境」：`小车` (`vehicle`)、`视觉` (`vision`)、`能量块` (`blocks`)；
  - 注意：内部 `TabContainer`（`TabsVisible = false`）的子页注册顺序**严格维持原下标 0–6**（`display, simulation, controller, vehicle, vision, blocks, match`），左侧导航点击时映射到对应下标并同步高亮；`SelectTab(string/int)` 同步更新 `_tabs.CurrentTab` 和导航项选中态，确保 `--settings-tab` 全部稳定键、中文标题与数字下标行为逐字不变！
- **页内排版与底部合并**：
  - 页内各功能区使用统一 `SurfaceRaised` 圆角子卡片，仿真参数页的 `实验性` 使用琥珀色微胶囊标签；
  - 去掉每页底部的重复生效说明与外层 `_pendingNote` 的双重叠加，合并为页脚上方单行清晰的上下文状态栏（显示当前页生效时机 + 是否有未生效的比赛变更）；
  - 页脚左右分组：左侧 `导出配置包…` / `导入配置包…`（Ghost）+ `恢复默认`（Danger/Ghost）；右侧 `取消`（Ghost）+ `应用设置`（Primary 绿）。
- **契约零改动**：保留全部 `MakeOption` `(label, id)` 调用与 `GetSelectedId`、`AddNoteLabel`、`UseNativeDialog = true`、`DesktopSettings` 序列化/验证、预检流程与确认弹窗。

### 3.4 实车复盘面板（`godot/src/RealMatchReviewPanel.cs` + `Main.cs`）

- **抽屉外观与布局**：
  - 右侧浮动圆角面板（`CornerRadius=12`，距视口右边/上下留 `12px` 间距，宽 `min(430, viewport.X * 0.42 / scale)`），应用 `UiTheme` 共享 `Theme`；
  - 顶部栏：`实车复盘` 标题 + 格式/文件摘要徽章 + 紧凑关闭按钮；
  - 自定义分段页签切换 `记录复盘` / `采样与参考点`（取代原默认灰 `TabContainer` 顶栏）；
  - 播放控制区用统一按钮变体（`上一条`、`播放/暂停` Primary、`下一条`）+ 等宽时间进度读数 + 定制 `HSlider`；
  - 位姿来源与非实测声明放进独立的琥珀微框信息卡；详情与独立日志框使用等宽字体与深色只读框样式。
- **`ReviewChart` 视觉增强**（不改数据映射）：
  - 深色绘图底板 + 1px 圆角边框 + 4 条极淡水平/垂直参考网格线；
  - 左侧标注 `min` / `max` 数值，底部标注起止相对时间（`0.0 s` → `T s`）；
  - 顶部图例改为根据文本实测宽度自动排版（支持换行），修复原先 `8 + c * 95` 在窄面板下可能重叠或裁切的问题；
  - 保持缺失数据断线、降采样不跨空值、纯只读语义。
- **`ReviewMap` 视觉增强**（不改坐标映射）：
  - 场地区域内绘制淡色 `0.5m` 间隔网格辅助线与更清晰的台沿双线轮廓；
  - 增加 `SelectedReference` 状态：被点击选中的参考点绘制高亮外环与标签背景胶囊，提升点选反馈；
  - 越界点继续保持不绘制且在状态栏提示数量。
- **与 `Main.cs` 联动**：
  - `OpenRealReview()` 时调用 `_hud.SetRealReviewMode(true, _realReview.PanelWidth)`（隐藏比赛 HUD、仅保留顶部复盘状态条，不再把 `_hud.ProcessMode` 设为 Disabled 导致顶部复盘条按钮无法点击；取而代之在 `Main.HandleCommands()` 已在 `_realReview.IsOpen` 时短路屏蔽全部比赛快捷键，只保留 `C` 切镜头与 `Esc` 关复盘！）；
  - `_realReview.Closed` 时调用 `_hud.SetRealReviewMode(false)` 完整恢复比赛 HUD 与原相机状态；
  - 同步更新 `docs/REAL_MATCH_REVIEW.md` 中关于“复盘期间主界面仅保留顶部复盘状态条、隐藏原比赛比分与事件流”的说明。

---

## 4. 风险与回滚边界

- **视觉主观偏差风险**：按 D8 采用两段交付——第一段完成 `UiTheme + HudPanel + LayoutEditor` 后即产出真实渲染截图供用户目检，确认配色/透明度/字号密度无误后再展开第二段（`SettingsPanel + RealMatchReviewPanel`），避免四界面同步返工。
- **兼容性回归风险**：
  - `SettingsPanel` 严守 `SettingsInteractionTests` 源码扫描（`MakeOption` 数量 ≥ 6、禁止 `.Selected ==` / `Selected switch`）；
  - `HudPanel` 严守 `quality-guidelines.md` 事件流滚轮/拖拽透传与 `compact` 宽度一致契约；
  - 所有改动独立于 `Sim.Core` 与协议层，如出现异常可按模块级 `git checkout` 单文件回退，不影响仿真内核。
