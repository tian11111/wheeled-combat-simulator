# 验收记录：桌面端 UI 整体视觉与交互统一升级

## 交付内容

按规划与决策 D1–D8 分两段完成 Godot 4.7.2 .NET 桌面端全部四块界面的视觉与交互统一升级，零改动 `Sim.Core` 规则、协议 DTO、回放格式与 `fidelity.json`：

1. **共享主题与设计令牌层（`godot/src/UiTheme.cs`）**
   - 建立深色精密赛控台（Tactical Telemetry Glass）三阶表面体系、1px 微边框、三阶圆角、克制语义色与六种按钮变体（`Primary / Secondary / Ghost / Danger / NavItem / ToggleChip`）。
   - 保持零外置字体包：按 Godot 4 `SystemFont` 区分无衬线字重（400/600/700）并配置等宽数字字体（`Cascadia Mono / JetBrains Mono / Consolas / DejaVu Sans Mono`）。
   - 提供统一共享 `Theme`，美化 `ScrollBar`、抗锯齿圆形抓手 `HSlider`、`LineEdit`、`TextEdit`、`OptionButton`（含 `PopupMenu`）、`CheckBox`/`CheckButton`、`TabContainer`、`TooltipPanel`。
2. **比赛主界面 HUD（`godot/src/HudPanel.cs` + `godot/src/Main.cs`）**
   - 改为顶部居中精简赛况条（模式、阶段胶囊、等宽比分与倒计时、条件通知细条）+ 左上收紧双车遥测与明细卡 + 右上全按钮化赛事控制台 + 左下可折叠实时事件流。
   - 高频裁判与模式操作（发令/暂停/继续、重置、蓝红重启、切镜头、布局编辑、打开回放、设置、实车复盘）全面按钮化并附快捷键角标，按钮全部 `FocusModeEnum.None`，原快捷键 100% 保留。
   - 回放条修正了原播放与下一步同为 `▶` 的冲突，并将易触发 Windows 彩色 emoji 替换的符号统一为单色几何符号（`|◀ ‹ ▶ 播放 › ▶|`、`❚❚`）。
3. **布局编辑器（`godot/src/LayoutEditor.cs` + `godot/src/HudPanel.cs`）**
   - 顶栏从 152px 压缩至单行 ~56px，精简 1.4× 下重复的 `吸附=` 显示（不改 `LayoutEditor.InspectorLine` 冒烟语义）。
   - 新增底部居中浮动上下文工具胶囊，补齐 `+ 添加块 B`、`切类型 K`、`删除块 Del`、`吸附: 开/关 S`、`↺ -5° [`、`↻ +5° ]` 可点按钮，全部复用 `LayoutEditor` 原逻辑。
4. **系统设置弹窗（`godot/src/SettingsPanel.cs`）**
   - 改为左侧三分组导航栏 + 右侧内容区（有效宽 `< 680px` 自动回退顶部横条），内部 `TabContainer` 保持原 0–6 顺序与 `TabsVisible = false`，`SelectTab` 7 个稳定键/中文页名/下标 100% 兼容。
   - 优化导航项行高，在 `1280×720 @ 1.4×` 下 7 个入口一屏全览无需滚动；合并底部重复生效时机提示为单行状态栏；错误横幅独立置顶不挤占页脚 5 按钮；各页表单卡片化并补全“实验性”胶囊标与传感器 6 列网格横向滚动保护。
5. **实车复盘面板与主界面联动（`godot/src/RealMatchReviewPanel.cs` + `godot/src/Main.cs` + `docs/REAL_MATCH_REVIEW.md`）**
   - 抽屉、自定义分段页签、播放条、滑块与等宽日志/详情框全面接入 `UiTheme`。
   - 升级 `ReviewChart`（参考网格、纵轴极值/横轴时间刻度、自适应防重叠图例，保持时间轴与缺测断线契约）与 `ReviewMap`（0.5m 网格、台沿高对比轮廓、点击选中高亮环）。
   - 打开实车复盘时临时隐藏冻结的原比赛 HUD，仅在左侧 3D 视口顶部居中显示“实车复盘模式 · 比赛已挂起 · 仅展示记录投影”状态条（含镜头切换与退出按钮），关闭后原样恢复 HUD 与相机。

## 构建、测试与冒烟验证

- **Godot C# 构建**：`dotnet build godot/GodotSim.csproj --no-restore -m:1`（portable .NET 8 SDK）— **0 警告、0 错误**。
- **完整单元测试**：`dotnet test src/Sim.Tests/Sim.Tests.csproj --no-restore -m:1` — **865 通过 / 0 失败 / 1 既有跳过**（覆盖 `SettingsInteractionTests` 源扫描、`GodotInputMapTests`、`RealMatchReviewTests`、`DesktopSettingsTests`、`EditorGateTests`、`TrainingResetPerformanceTests` 等）。
- **无头跨端与交互冒烟**（真实 Godot 4.7.2 Mono EXE + 隔离 `APPDATA`）：
  - `--parity-check ../replays/godot-parity-seed42.json`：PASS（3:9、2400/2400 tick、211/211 事件逐位一致）
  - `--camera-smoke`：PASS
  - `--edit-smoke`：PASS
  - `--settings-smoke --settings-tab <key>`（遍历全部 7 个稳定键 `display/simulation/controller/vehicle/vision/blocks/match`）：7/7 PASS
- **卫生校验**：`git diff --check` 无输出通过。

## 真实渲染视觉证据

在隔离 `APPDATA` 下同时使用 **Forward+**（NVIDIA RTX 5070 Ti Laptop）与 **OpenGL Compatibility** 真渲染验证并逐张目检（临时截图存 git 忽略目录 `tmp/ui-unification-stage1/` 与 `tmp/ui-unification-stage2/`，不覆盖历史证据图）：

- **第一段视觉校色（已获用户确认）**：`1920×1080` 对局中、`1280×720` 实况/回放、`1280×720 @ 1.4×` 实况、`1280×720` 与 `1.4×` 布局编辑器。
- **第二段全量验证**：
  - Forward+：`1920×1080` 设置页控制器与实车复盘（双合成位姿 + 采样参考页）、`1280×720 @ 1.4×` 设置页（仿真参数/小车/7 项侧栏一屏全览）、实车复盘、精简后布局编辑器、`640×360 @ 1.4×` 设置页与主界面；
  - GL Compatibility：`1280×720` 运行中主界面、实车复盘、`1280×720 @ 1.4×` 设置页显示页。
- 自检过程中捕获并修复了 4 处真渲染问题：Windows 媒体符号彩色 emoji 替换、布局编辑器底部 `ScrollContainer` 宽度坍缩、1.4× 编辑器顶栏末尾 `吸附=开` 贴边、以及复盘顶部模式条文案末尾裁剪。

## 已知边界与规范更新

- `640×360 @ 1.4×` 维持 `canvas_items` 拉伸策略与可滚动触达底线，物理字号仍偏小（与既定决策 D7 一致）。
- 本轮未做人工实体键鼠与原生 OS 文件对话框手工操作；实车复盘展示使用的是合成位姿样例 `godot/test-data/real-match-example.json`，不构成真车位姿端到端证据。
- 已更新 `.trellis/spec/frontend/{directory-structure,settings-ui,quality-guidelines}.md` 与 `docs/REAL_MATCH_REVIEW.md`。
