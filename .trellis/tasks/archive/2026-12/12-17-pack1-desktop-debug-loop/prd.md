# 包 1：桌面策略调试闭环与开箱卫生（12-17-pack1-desktop-debug-loop）

## 背景与目标

面向 RoboCup 2026 武术擂台备赛战队，打通桌面端外部策略全赛程可视化调试闭环，并收口开箱与工程卫生问题：

1. **桌面外部控制器 4 档拆分与对称预检**：
   - `builtin`（内置 FSM）、`mbri`（内置 MBri）、`external`（外部全赛程 Manual，legacy/mujoco 与双方对称可用）、`external_exhibition`（我方专属 MuJoCo `SCORE_BLOCK` RL 展演，保留 MuJoCo 门禁与 11 维观测交接）。
   - 应用设置时对双方外部进程对称预检；探测帧补齐合法最小字段（`opponent`/`sensors`/`objects`，无 `rlObservation`）。
   - `launch`/`protocol` 确定性失败单边回退内置 FSM 并标红告警；`timeout` 保留外部控制器并告警。
2. **外部策略 `note` 调试信息透传与回放保留**：
   - 协议层（`RobotAction` / `ProtocolJson.TryParseActionLine` / `ReplayHeader`）加性解析可选 `note`（trim + 限长 120 字符，空串视同 `null`，`WhenWritingNull` 省略序列化）。
   - `MatchEngine` Manual 分支把非空 `note` 拼入 `st.Action` 展示，并随 accepted action 记入回放动作流。
   - 不改 `eventCount`/`eventFingerprint`/`resultFingerprint`；未发 `note` 的既有控制器与旧回放逐位不变。
3. **Godot 3D 传感器/运动调试叠加层 + HUD 通道数值表**：
   - 快捷键 `F3` + HUD 按钮切换，默认关闭，实况与回放自动通用。
   - 3D 视口消费 `Snapshot.SensorLayout` / `RawSensors` / `Robots`：绘制双车底盘灰度采样点（0–1000 色标）、红外探测线/扇区（按读数高亮，禁用通道灰显）、期望与实际速度向量箭头。
   - HUD 提供可折叠的当前帧双车原始通道读数表。
4. **路径统一、一键启动脚本与工程卫生**：
   - 桌面启动外部控制器与 YOLO 外部进程默认将 `WorkingDirectory` 设为**仓库根**；历史 `../` 相对脚本路径兼容回退并给出明确提示；视觉 `EvidencePath`/`CsvPath` 按 `CWD → 仓库根` 解析。
   - 新增 `scripts/run-desktop.ps1`（自动定位便携 `.NET 8 SDK`、绕过 WinGet 软链定位真实 Godot 可执行文件、检测 Python UTF-8 环境，支持 `-Check`）。
   - 同步 `fidelity.json` 的 `coreVersion` 到 `sim-core-1.0.8` 并在 `Sim.Tests` 增加一致性断言；同步 README / 文档漂移；核查并归档 `.trellis/tasks/` 已合入的历史任务（保留 `08-28-real-telemetry-capture-first-promotion` 与 `10-02-mujoco-domain-calibration`）。

## 显式非目标

- 不改物理仿真算法、不改裁判规则、不晋升 `fidelity.json` 子系统状态；
- 不涉及包 2（MuJoCo 力学结构修复/多风格陪练池）与包 3（非特权模拟相机/车端采数工具）。

## 验收标准

- `dotnet test src/Sim.Tests/Sim.Tests.csproj` 全绿（新增 4 档装配/对称预检、`note` 协议与回放逐位兼容、路径解析、`fidelity.json` 版本一致单测）；
- `dotnet build godot/GodotSim.csproj --no-restore -m:1` 0 警告 0 错误；
- Godot headless `--parity-check`、`--settings-smoke`、`--camera-smoke`、`--edit-smoke` 及 F3 调试叠加层截图验证通过；
- `scripts/run-desktop.ps1 -Check` 通过，实测 `python controllers/example_controller.py` 在默认场景作为我方直跑可见 `note` 与 F3 叠加层。
