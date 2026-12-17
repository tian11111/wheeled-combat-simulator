# 桌面端 UI 整体视觉与交互统一升级

## Goal

将 Godot 4.7.2 .NET 桌面端全部四块核心界面（比赛主界面 HUD、布局编辑器、系统设置弹窗、实车复盘面板）统一升级为 **深色精密赛控台（Tactical Telemetry Glass）** 设计语言，建立单一共享主题与控件体系，提升赛况扫视效率、鼠标操作可达性与整体视觉质感，同时保持 `Sim.Core` 确定性、既有快捷键、协议与全部无头回归零破坏。

## Background & Confirmed Constraints

- **现状断层**：`godot/src/HudPanel.cs`、`godot/src/SettingsPanel.cs`、`godot/src/RealMatchReviewPanel.cs` 各自硬编码配色、圆角（`8px / 14px / 0px`）与 `StyleBoxFlat`；`TabContainer`、`HSlider`、`ScrollBar`、`CheckBox`/`CheckButton`、`TextEdit`、`PopupMenu` 大量保留 Godot 默认灰底外观。
- **字体现状**：`godot/src/Main.cs:2009` 仅配置一套 `SystemFont`（`Microsoft YaHei`, `Noto Sans CJK SC`, `Segoe UI`），仓库无内置字体文件，计时/比分/坐标/日志无等宽数字排版。
- **既有契约**：
  - UI 纯消费 `RenderFrame` / 发出裁判指令，不修改 `Sim.Core`、协议 DTO、回放格式或 `fidelity.json`。
  - `SettingsPanel.SelectTab` 保持 7 个稳定页键（`display/simulation/controller/vehicle/vision/blocks/match`）、中文页名与下标 `0–6` 全兼容；`MakeOption` 继续走 `(label, id)` 元组与 `GetSelectedId`（受 `SettingsInteractionTests` 源码扫描保护）；`AddNoteLabel` 禁止 `Autowrap + ClipText=true`；文件对话框保持 `UseNativeDialog = true`。
  - `HudPanel` 保持中心缩放视口坐标反变换、事件区 `MouseFilter.Pass` + `MouseForcePassScrollEvents=false` + 底部智能跟随、以及 `compact` 回退宽度防抖动契约；全部输入映射保持与 `GodotInputMapTests` 一致。
  - `RealMatchReviewPanel` 严格遵守 `real-match-v1` / `real-match-references-v1` 契约：只读查看、原列名保留、缺失值显示未记录、位姿不插值不外推、曲线按相对时间绘制且不跨缺测连线。
  - `--camera-smoke`、`--edit-smoke`、`--settings-smoke`、`--parity-check` 不绑定具体 HUD 像素位置，但依赖空白区域指针透传与编辑器/相机输入所有权切换。

## Requirements

### R1. 统一深色精密赛控台视觉与主题系统（D1, D7）

- 建立单一共享主题与设计令牌层（`godot/src/UiTheme.cs`），四块界面全部消费统一令牌，不再各自硬编码配色与控件 `StyleBoxFlat`：
  - **三阶表面明度**：深炭蓝底层遮罩/面板、半透明卡片层、抬升控件/子卡片层，辅以 `1px` 低饱和微边框与克制圆角层次（主面板 / 卡片 / 控件三阶圆角）。
  - **克制语义色**：蓝方（我方）、红方（对手）、青绿（在线/正常/确认）、琥珀（读秒/提示/编辑/复盘模式）、绯红（告警/故障/危险操作），去除当前高饱和亮蓝粗框感。
  - **按钮层级**：清晰区分主操作按钮（实心强调态）、次级按钮（描边抬升态）、幽灵/低干扰按钮、危险/退出按钮与选中开关态，统一 hover / pressed / disabled / focus 反馈。
  - **全控件覆盖**：统一美化 `PanelContainer`、`Button`、`OptionButton`（含弹出 `PopupMenu`）、`LineEdit`、`SpinBox`、`CheckButton`、`CheckBox`、`HSlider`、`TabContainer`、`ScrollBar`、`TextEdit`、`RichTextLabel` 与分隔线。
  - **字体分级（零外置字体包）**：正文与标题沿用系统无衬线字体并通过 Godot 4 `SystemFont` 字重区分（标题/比分加粗、标签半粗、正文常规）；计时、比分、tick、坐标、事件流与复盘日志使用系统等宽字体（`Cascadia Mono / Consolas / DejaVu Sans Mono` 等回退链）消除数字跳动抖动。

### R2. 比赛主界面 HUD 信息架构重构与回放条修正（D2）

- **顶部居中精简赛况条**：展示模式与内核版本微标、比赛阶段徽章、高可读等宽 `蓝方比分 : 红方比分`、等宽倒计时，以及紧邻下方的读秒/终局/瞬时系统提示条，视觉居中对齐 3D 擂台。
- **左上收紧双车遥测与明细卡**：紧凑展示蓝/红双方 FSM 状态徽章与当前动作、重启判罚次数及得分来源明细，降低横向与纵向占屏，扩大 3D 场地通透度。
- **左下可折叠实时事件流**：支持一键折叠/展开（折叠后仅保留标题栏，不遮挡场景）；展开时保留 `MouseFilter.Pass`、`MouseForcePassScrollEvents=false` 与滚轮/镜头拖拽隔离及底部自动跟随契约；回放条显示时自动上移留出间距。
- **底部回放控制条**：统一深色赛控台风格，修复当前播放（`▶`）与下一步（`▶`）符号撞车问题（`HudPanel.cs:555-556`），清晰区分首帧/上一步/播放暂停/下一步/末帧与等宽 tick 读数。
- **多分辨率与缩放底线**：主视觉聚焦 `1280×720` 与 `1920×1080`（`1.0×` / `1.4×`），保持 `canvas_items` 拉伸策略不变；`640×360 @ 1.4×` 或极限长告警下进入 `compact` 滚动布局，确保全部卡片与操作按钮完整可达且无临界宽度抖动。

### R3. 主界面高频操作全面按钮化（D3）

- 右上角操作台移除原 6–7 行纯文本快捷键清单，改为清晰分组的可视化动作面板（按钮附带快捷键角标，同时保留全部既有键盘快捷键 100% 原样生效）：
  - **裁判主控**：动态主按钮（准备态显示 `发令 [Enter]`，运行/暂停态切换为 `暂停/继续 [P]`，结束态禁用并提示重置）+ 紧凑次级行 `重置 [F5]`、`我方重启 [R]`、`对手重启 [T]`（按实况/回放/阶段自动启用或禁用）。
  - **视角与模式**：显示当前镜头模式与方位角，提供可点按钮 `切换镜头 [C]`、`布局编辑 [E]`、`打开回放 [L]`。
  - **控制器状态与系统入口**：清晰展示双方控制器来源与运行/故障状态（异常显红色告警），底部并列 `设置 [F10]` 与 `实车复盘` 按钮。
- 所有新增按钮通过显式回调接至 `Main.cs` 的既有裁判/视角/会话方法，不复制规则逻辑、不引入第二套状态机。

### R4. 布局编辑器界面精简与可视化工具补全（D5）

- **顶部单行工具栏**：高度由 `152px` 压缩至约 `56–64px`，释放 3D 擂台上方空间；左侧展示“布局编辑”状态徽章、当前选中对象与位姿/校验信息，右侧分组排布 `撤销` / `重做`、`打开` / `另存` / `恢复官方`、`退出 [E]` 与实心高亮主按钮 `应用布局 [Enter]`（不可用时禁用并说明原因）。
- **底部居中浮动上下文操作胶囊**：补全当前仅靠键盘触发的编辑操作按钮——`+ 增益块 [B]`、`切换类型 [K]`、`删除块 [Del]`（仅选中能量块时启用）、`吸附: 开/关 [S]`、`左转 -5° [[]`、`右转 +5° []]`。
- 全部按钮复用 `LayoutEditor.cs` 既有编辑路径，不改变 `LayoutDraft` 校验/撤销分组/原子保存语义与原快捷键绑定。

### R5. 系统设置弹窗左侧导航重构与全控件统一（D4）

- **导航结构**：在宽视口下由顶部 7 页签改为 **左侧分组导航栏 + 右侧内容区**（按语义分组，如：界面与显示 / 比赛与物理 / 控制与感知），在窄视口（如 `640×360 @ 1.4×`）自动切换为紧凑顶部横条避免挤压表单；内部仍由 `TabsVisible = false` 的 `TabContainer` 托管，100% 兼容 `SelectTab` 的 7 个稳定键、中文页名、下标与 `--settings-tab` 冒烟参数。
- **信息精简与层级**：将当前页脚重复的“生效时机”说明与全局“待生效”提示合并为单条清晰状态提示；每页内用统一卡片分组与清晰小标题/徽章（如 `实验性` 胶囊标签）组织表单。
- **页脚按钮分层**：左侧放置低干扰次级操作（`导出配置包…`、`导入配置包…`、`恢复默认`），右侧放置主操作组（幽灵态 `取消` + 实心强调态 `应用设置`），确保 `1280×720 @ 1.4×` 下页头、导航与页脚完整可见且可滚动到底。
- **全控件换肤与契约保护**：接入 `UiTheme` 定制全部输入控件与弹出菜单；零改动 `DesktopSettings` schema、`SettingsBundle`、`SettingsValidationMessages` 与 `MakeOption` id 映射。

### R6. 实车复盘面板统一化与主界面联动（D6）

- **抽屉与控件统一**：右侧抽屉接入 `UiTheme` 圆角玻璃容器、分区卡片、定制按钮/分段页签/滑块/输入框/等宽只读详情与日志框，保留 `Esc` 关闭与比例自适应。
- **图表与地图增强**：
  - `ReviewChart` 增加淡色参考网格、纵轴 min/max 数值标注、横轴起止时间标注以及不重叠的自适应图例，严格保持“横轴相对时间、降采样不跨缺失连线”契约。
  - `ReviewMap` 增加场局部米制网格辅助线、台沿高对比轮廓与当前选中参考点高亮外环，严格保持原坐标映射、越界不绘制提示与人工点击选择语义。
- **复盘期间主界面联动**：打开实车复盘时临时隐藏原比赛 HUD（避免冻结的模拟比分与事件流干扰或误导），并在顶部居中显示醒目的琥珀色复盘状态条（`实车复盘 · 比赛已挂起 · 高度为显示投影，非实测` + 快捷镜头切换/关闭按钮）；关闭复盘后完整恢复原 HUD 可见性、运行/暂停态与相机视角。同步更新 `docs/REAL_MATCH_REVIEW.md`。

### R7. 分两段实施与中途真机视觉校色（D8）

- **第一段（风格校准里程碑）**：完成 `UiTheme.cs`、主界面 HUD（含回放条/按钮化操作台/可折叠事件流）与布局编辑器重构，通过编译与核心回归后，输出真实渲染器截图提交用户确认视觉基调与密度。
- **第二段（全量收口与验收）**：按确认后的定稿参数完成系统设置弹窗与实车复盘面板改造及文档同步，通过全部自动化测试与双分辨率/双渲染器真渲染视觉回归。

## Acceptance Criteria

- [ ] **AC1 构建与单测全绿**：`dotnet build godot/GodotSim.csproj --no-restore -m:1` 0 警告 0 错误；完整 `dotnet test`（含 `SettingsInteractionTests`、`GodotInputMapTests`、`RealMatchReviewTests`、`DesktopSettingsTests`、`EditorGateTests` 等）全部通过。
- [ ] **AC2 跨端与核心冒烟全绿**：使用真实 Godot 4.7.2 Mono EXE 运行 `--parity-check ../replays/godot-parity-seed42.json`、`--camera-smoke`、`--edit-smoke`、`--settings-smoke`（覆盖全部 7 个 `--settings-tab` 稳定键）均返回退出码 0。
- [ ] **AC3 第一段实机视觉确认通过**：在 `1280×720` 与 `1920×1080` 真渲染下截图验证主界面实况、回放条、布局编辑器（含底部上下文工具条），经用户目检确认视觉质感后再展开第二段。
- [ ] **AC4 主界面交互与防退化**：新增的发令/暂停/重置/重启/镜头/编辑/回放按钮与对应键盘快捷键结果一致；事件流支持折叠/展开，滚轮仅滚事件不缩镜头，左右键拖拽可透传相机，查看历史时不强制跳底。
- [ ] **AC5 布局编辑器工具闭环**：顶部单行工具栏高度 ≤72px；底部上下文工具条可完成加块、切增益/减益、删块、开关吸附与 ±5° 旋转，且全部支持撤销/重做与非法布局禁用应用。
- [ ] **AC6 设置页导航与缩放适配**：7 个页签均可通过左侧导航与 `SelectTab` 稳定键/中文名/下标切换；`1280×720 @ 1.4×` 下标题、导航、内容滚动与页脚按钮完整可见；`640×360 @ 1.4×` 自动回退顶栏并可滚动触达全部控件。
- [ ] **AC7 实车复盘统一化与联动**：打开复盘时原比赛 HUD 隐藏且顶部显示复盘模式条，关闭后原样恢复 HUD 与相机；只读导入真实/合成记录与采样 CSV，曲线/地图网格与选中高亮正常，所有 `real-match-v1` 只读/缺失/无插值契约保持通过。
- [ ] **AC8 视觉质量与文档清洁**：Forward+ 与 GL Compatibility 真渲染截图覆检 `1280×720`、`1920×1080`、`1280×720 @ 1.4×`、`640×360 @ 1.4×`，确认无重叠/裁切/漏字；临时截图仅放 git 忽略目录，不覆盖历史证据图；`docs/REAL_MATCH_REVIEW.md` 与前端 spec 同步更新。

## Out of Scope

- 不修改 `Sim.Core` 物理、裁判、传感器、内置 FSM/MBri 或确定性随机流；不修改 `Sim.Protocol` 协议 DTO、回放格式与 `fidelity.json`。
- 不改动 3D 场地灯光/材质/天空盒/台面官方 Unshaded 灰度纹理与能量块贴图。
- 不引入外部字体二进制文件，不更改 Godot `canvas_items` 全局拉伸模式。
- 布局编辑器不新增坐标 `SpinBox` 直接键入表单；实车复盘不新增录制/摄像头视频能力。

## Risks & Mitigations

- **Godot 4.7 Label `Autowrap + ClipText` 零高度陷阱**：统一封装 `UiTheme.CreateNoteLabel` 强制 `ClipText = false`，禁止裸设组合。
- **主界面 `compact` 临界长度逐帧抖动**：保持紧凑与常规态关键容器同宽并在 `compact` 布局下做长文本/35 档提示稳定性复测。
- **按钮 `FocusMode` 抢占 `Enter`/`Space` 快捷键**：HUD 与编辑器工具按钮统一 `FocusModeEnum.None`，避免点击后 `Space`/`Enter` 重复触发按钮而非比赛/回放快捷键。
- **源码扫描测试约束**：修改 `SettingsPanel.cs` 时保持 `MakeOption` 签名、`(label, id)` 元组与 `GetSelectedId` 读取约定不变，不破坏 `SettingsInteractionTests`。
