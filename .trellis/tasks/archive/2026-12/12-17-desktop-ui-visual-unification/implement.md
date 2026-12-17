# 实施计划：桌面端 UI 整体视觉与交互统一升级

> 按决策 D8 采用**单任务两段式推进**，在第一段完成后产出实机真渲染截图供用户确认风格与密度，再推进第二段收口与全量验收。

---

## 第一段：共享主题层 + 主界面 HUD + 布局编辑器（视觉校准里程碑）

### 清单

1. **新建共享主题与设计令牌层 `godot/src/UiTheme.cs`**
   - 定义三阶深炭蓝表面色、1px 微边框、克制语义色、三阶圆角与间距常数；
   - 实现 `InitializeFonts()`（系统无衬线多字重 + 系统等宽字体，零外置字体包）；
   - 实现 `BuildBaseTheme()`（覆盖 `ScrollBar`、`HSlider`、`LineEdit`、`TextEdit`、`PopupMenu`、`CheckBox`、`CheckButton`、`HSeparator`、`TooltipPanel`）与 `StyleCard` / `StyleButton`（Primary / Secondary / Ghost / Danger / NavItem / ToggleChip）/ `CreateNoteLabel` / `CreateBadge` 工厂。
2. **扩展 `godot/src/LayoutEditor.cs` 动作薄接口**
   - 暴露 `HasSelectedBlock`、`SnapEnabled`、`RequestAddBlock()`、`RequestToggleBlockKind()`、`RequestRemoveBlock()`、`RequestToggleSnap()`、`RequestRotate(double deltaDeg)`，直接复用现有逻辑；零改动 `LayoutDraft`。
3. **重构 `godot/src/HudPanel.cs` 与 `godot/src/Main.cs` 接线**
   - `Main.cs`：`SetupDefaultFont()` 委托至 `UiTheme.InitializeFonts()`；抽出共享的 `TogglePauseLive()` 供快捷键 `P` 与 HUD 按钮共用；绑定 `ConfigureMatchActions(...)` 与 `ConfigureEditorContext(...)`；
   - `HudPanel.cs`：
     - 接入 `UiTheme`；
     - 实现顶部居中精简赛况条（阶段徽章 + 等宽比分 + 等宽倒计时 + 条件通知细条）；
     - 收紧左上双车遥测与明细卡；
     - 右上操作台全面按钮化（动态发令/暂停主按钮、重置/我方重启/对手重启、镜头/编辑/回放、控制器来源与告警、设置与实车复盘，全 `FocusModeEnum.None`）；
     - 左下事件流增加折叠/展开按钮，保持 `MouseFilter.Pass` + `MouseForcePassScrollEvents=false` + 底部智能跟随；
     - 统一回放控制条并修复 `▶` 符号撞车；
     - 布局编辑器改为单行顶栏（≤72px）+ 底部浮动上下文工具胶囊，改用显式按钮引用替代 `CollectButtons`；
     - 预留 `SetRealReviewMode(bool active, float rightDrawerWidth)` 顶部复盘模式状态条；
     - 更新 `compact` 回退布局确保宽度一致防抖动与小窗可达。
4. **第一段验证与视觉校色截图**
   - 编译与测试：
     - `dotnet build godot/GodotSim.csproj --no-restore -m:1`
     - `dotnet test`（确保全绿）
   - Godot 冒烟与真渲染截图（隔离 `APPDATA`，使用真实 Mono EXE，截图存 `tmp/ui-unification-stage1/`）：
     - `--parity-check ../replays/godot-parity-seed42.json`
     - `--camera-smoke`、`--edit-smoke`
     - 实机截图：`1280×720`、`1920×1080`、`1280×720 @ 1.4×`（实况、回放、布局编辑状态）
   - **⏸ 暂停并向用户展示第一段实机截图**，确认配色、透明度、字号密度与操作台排版，按反馈微调后再进入第二段。

---

## 第二段：系统设置弹窗 + 实车复盘面板 + 全量回归收口

### 清单

5. **重构 `godot/src/SettingsPanel.cs`**
   - 接入 `UiTheme` 全量替换私有颜色与 `StyleBoxFlat`；
   - 改为左侧分组导航栏 + 右侧内容区（有效宽 `< 680px` 自动切换顶部横向滚动条）；内部 `TabContainer` 设 `TabsVisible = false`，严格保留原 0–6 下标与 `SelectTab` 7 稳定键/中文名/下标兼容；
   - 合并页内底部说明与外层 `_pendingNote` 为单行清晰状态条；
   - 整理页内分组子卡片与“实验性”胶囊徽章；
   - 页脚按钮按左侧次级工具（导出/导入配置包、恢复默认）与右侧主操作（取消 + 实心应用设置）分层；
   - 严守 `MakeOption` 源码扫描约束与 `AddNoteLabel` 换行规则。
6. **重构 `godot/src/RealMatchReviewPanel.cs` 与 `Main.cs` 联动**
   - 抽屉容器、分段页签、播放条、滑块、等宽详情/日志框、参考点表单全面接入 `UiTheme`；
   - 升级 `ReviewChart`（参考网格、min/max 纵轴刻度、起止时间刻度、自适应防重叠图例）与 `ReviewMap`（米制网格、选中高亮环）；
   - `Main.cs` 在打开/关闭复盘时调用 `_hud.SetRealReviewMode(...)` 隐藏/恢复原比赛 HUD，顶部居中于左侧 3D 区域显示琥珀色复盘模式条（附镜头切换与退出按钮），不再把 `_hud.ProcessMode` 设为 Disabled；
   - 同步更新 `docs/REAL_MATCH_REVIEW.md`。
7. **全量质量门禁与多端真渲染验证**
   - `dotnet build godot/GodotSim.csproj --no-restore -m:1`（0 警告 0 错误）
   - `dotnet test`（完整测试套件，含全部 UI/设置/复盘/输入映射/内核回归）
   - `dotnet format whitespace godot/GodotSim.csproj --verify-no-changes` 与 `git diff --check`
   - 真实 Godot Mono EXE 全门禁（隔离 `APPDATA`）：
     - `--parity-check ../replays/godot-parity-seed42.json`
     - `--camera-smoke`
     - `--edit-smoke`
     - `--settings-smoke`（遍历全部 7 个稳定 `--settings-tab` 键）
   - 真渲染截图证据（存 `tmp/ui-unification-stage2/`，不入 Git）：
     - Forward+ 与 GL Compatibility 下覆检 `1280×720`、`1920×1080`、`1280×720 @ 1.4×`、`640×360 @ 1.4×`：主界面实况、事件流折叠、回放、布局编辑、设置页各关键页签（含窄窗顶栏回退）、实车复盘（含合成位姿与采样图表/参考点高亮）。
   - 程序化输入验证：主界面按钮动作一致性、事件流滚轮/拖拽透传与历史位置保持、编辑器上下文按钮、复盘打开/关闭 HUD 与相机恢复。
8. **收尾与规范回写**
   - 补写本任务 `report.md`，按 Phase 3 更新 `.trellis/spec/frontend/`（记录共享 `UiTheme` 规范与复盘 HUD 联动契约），最后按用户确认执行提交。

---

## 核心验证命令参考

```powershell
# 真实 Godot Mono EXE (避免 WinGet Links 符号链接破坏 Mono 程序集解析)
$GODOT = "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\GodotEngine.GodotEngine.Mono_Microsoft.Winget.Source_8wekyb3d8bbwe\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe"

dotnet build godot/GodotSim.csproj --no-restore -m:1
dotnet test

& $GODOT --headless --path godot -- --parity-check ../replays/godot-parity-seed42.json
& $GODOT --headless --path godot -- --camera-smoke
& $GODOT --headless --path godot -- --edit-smoke
& $GODOT --headless --path godot -- --settings-smoke --settings-tab match
```

## 风险文件与回滚点

- 高改动文件：`godot/src/HudPanel.cs`、`godot/src/SettingsPanel.cs`、`godot/src/RealMatchReviewPanel.cs`、`godot/src/Main.cs`。
- 回滚策略：第一段与第二段彼此解耦，任何阶段若视觉或回归未达标，可单独回退该阶段改动而不影响 `Sim.Core` 或已完成阶段。
