# 调研记录：MuJoCo 四轮差速各向异性摩擦与社区参考

- 日期：2026-12-17
- 服务任务：`12-17-pack2-mujoco-and-sparring`

---

## 1. 第一性原理诊断：为何 v2 在各向同性摩擦下死锁在 ~1.17 rad/s

基于 [MujocoModel.cs](../../../../src/Sim.Mujoco/MujocoModel.cs) 实测参数（`v2` 真车几何与 2342 电机真值）：

- 驱动轮半径 $r = 0.0325\text{ m}$，半轮距 $y_w \approx 0.1145\text{ m}$，半轴距 $x_w \approx 0.075\text{ m}$；
- 2342 电机空载转速 $\omega_{\text{noload}} = 4\pi \approx 12.566\text{ rad/s}$（轮面空载线速 $v_{\text{noload}} = 0.4084\text{ m/s}$），堵转扭矩 $\tau_{\text{stall}} = 1.72\text{ N}\cdot\text{m}$；
- 整车质量 $m = 3.5\text{ kg}$，单轮法向载荷 $N \approx 8.6\text{ N}$。

在纯原地转向角速度 $\omega$ 稳态平衡下，四轮力矩平衡要求：
$$F_{\text{long}} \cdot y_w = F_{\text{lat}} \cdot x_w \implies \frac{F_{\text{long}}}{F_{\text{lat}}} = \frac{x_w}{y_w} \approx 0.655$$

在**各向同性库仑摩擦**下，接触力与总滑移方向反向，导致：
1. 纵向滑移与横向擦滑成固定比值：$(v_{\text{wheel}} - y_w \omega) / (x_w \omega) = x_w / y_w$，仅运动学本身就把上限压低到 $v_{\text{wheel}} / (y_w + x_w^2/y_w) = v_{\text{wheel}} / 0.1636$（相较理想 $v_{\text{wheel}}/0.1145$ 损失 ~30%）；
2. 当为维持爬坡/抗滑而把各向同性摩擦抬到 $\mu = 6.0$ 时，单轮横向擦滑力高达 $F_{\text{lat}} \approx 0.836 \mu N \approx 43\text{ N}$，对应所需驱动扭矩 $\tau \approx 0.92\text{ N}\cdot\text{m}$（吃掉 >53% 堵转扭矩），按直流电机线性曲线 $\omega_w = \omega_{\text{noload}}(1 - \tau/\tau_{\text{stall}})$ 把轮速拉低一半，最终稳态偏航率恰好落在 **~1.16–1.17 rad/s**（与 `10-02` 实测 `1.165 rad/s` 吻合到三位有效数字）。

若引入**各向异性胎面摩擦**（高滚动抓地 $\mu_{\text{long}} \approx 4.0\text{--}6.0$、较低轮轴侧滑阻尼 $\mu_{\text{lat}} \approx 0.35\text{--}0.65$）：
- $F_{\text{lat}} \le \mu_{\text{lat}} N \approx 3\text{--}5.5\text{ N}$，所需驱动扭矩降至 $< 0.12\text{ N}\cdot\text{m}$（<7% 堵转扭矩）；
- 椭圆摩擦锥下纵向几乎不打滑，原地稳态偏航率自然进入 **2.0–2.8 rad/s**（直接覆盖实车锚点 ~2.4 rad/s），同时直线推块与 20° 爬坡仍保有完整纵向抓地力。

---

## 2. GitHub / MuJoCo 社区参考与关键陷阱

调研来源：`google-deepmind/mujoco` Discussions `#2517`、`#2749`、PR `#2751`、`Issue #67`、`google-deepmind/mujoco_menagerie`、`octavioaguila/rl_nav`（MuJoCo + SB3 四轮滑移转向机器人导航）以及 MuJoCo 官方文档。

### 关键发现 1：纯 `<contact><pair>` 对圆柱轮无法自动跟随车体航向
- MuJoCo 单个 `<geom>` 只支持各向同性摩擦（3 元组），各向异性 5 元组必须在 `<contact><pair>` 或接触实例 `mjContact.friction[5]` 上指定。
- **核心陷阱（Discussion `#2517` & `#2749`）**：对于 `cylinder`（圆柱轮）碰撞 `box`/`plane`，MuJoCo 碰撞器生成的接触切向轴 `mjContact.frame[3..5]`（`t1`）**并不自动对齐轮子滚动方向**，常退化为世界系固定轴。若仅在 XML 写 `<pair friction="6.0 0.5 ..."/>`，车头朝 0° 与朝 90° 的转向特性会完全不同，破坏航向不变性。

### 关键发现 2：椭圆摩擦锥 `cone="elliptic"`
- MuJoCo 默认 `cone="pyramidal"` 是四棱锥近似，各向异性在斜向存在棱角偏差；在 `<option cone="elliptic"/>` 下摩擦锥是精确椭圆 $(f_1/\mu_{\text{long}})^2 + (f_2/\mu_{\text{lat}})^2 \le f_n^2$，滑移转向更平滑且无方向棱角。

### 关键发现 3：利用 MuJoCo C API 管线实现 100% 航向不变的各向异性接触
- 本仓库已直接 P/Invoke 锁定哈希的 `mujoco.dll` 3.14.0（[MujocoNative.cs](../../../../src/Sim.Mujoco/MujocoNative.cs)），并已通过官方头文件验证 `mjData->contact` ABI（[MujocoContacts.cs](../../../../src/Sim.Mujoco/MujocoContacts.cs)：`ContactBytes = 584`、`ContactPosOffset = 8`、`ContactGeom0Offset = 540`、`ContactGeom1Offset = 544`）。
- 查阅 `google-deepmind/mujoco` 源码 `struct mjContact_` 定义，前段字段布局为：
  - `0`: `double dist`（8 B）
  - `8`: `double pos[3]`（24 B，已验证）
  - `32`: `double frame[9]`（72 B：`n[0..2]`、`t1[3..5]`、`t2[6..8]`）
  - `104`: `double includemargin`（8 B）
  - `112`: `double friction[5]`（40 B：`t1`、`t2`、`spin`、`roll1`、`roll2`）
- 查阅 `engine_forward.c` 管线：`mj_step(m, d)` = `mj_step1(m, d)` → `mj_step2(m, d)`。其中 `mj_step1` 内部执行 `mj_collision` 填充 `d->contact` 后再建约束；若在 `mj_step1` 之后把轮-地接触的 `frame[3..8]` 实时对齐到车体当前前向向量（投影到接触法面）与轮轴横向向量并写入 `(μ_long, μ_lat)`，随后重调 `mj_makeConstraint(m, d)` + `mj_fwdVelocity(m, d)` 再执行 `mj_step2(m, d)`，即可实现：
  1. **严格航向不变**（任意 yaw、爬坡 pitch/roll 均精确投影到接触切面）；
  2. **零网格改造**（保留实测 `WheelRadiusV2 = 0.0325` / `WheelHalfWidthV2 = 0.0145` 圆柱轮与 2342 电机真值）；
  3. **完全隔离 v1**（v1 仍直接走 `mj_step`，哈希与行为逐位不变）。

---

## 3. 仓库内既有限制点核对

| 位置 | 现状 | 包 2 处置 |
| :--- | :--- | :--- |
| [MujocoPhysicsBackend.cs:126](../../../../src/Sim.Mujoco/MujocoPhysicsBackend.cs#L126) | `if (context.Blocks.Count != 3) throw ...` | 放宽为 `0..Scenario.MaxBlocks`（12） |
| [MujocoPhysicsBackend.cs:607](../../../../src/Sim.Mujoco/MujocoPhysicsBackend.cs#L607) | `if (nq != 43 \|\| nv != 38) throw ...` | 改为 `expectedNq = 22 + blocks*7`, `expectedNv = 20 + blocks*6` |
| [MujocoWheelSolrefTests.cs:28](../../../../src/Sim.Tests/MujocoWheelSolrefTests.cs#L28) | 钉住 `V2ModelSha256` | v2 `<option cone="elliptic"/>` 上线后按契约重钉并留变更史注释 |
| [MujocoDomainCalibrationTests.cs:44](../../../../src/Sim.Tests/MujocoDomainCalibrationTests.cs#L44) | 钉住旧 v2 天花板 `[1.0, 1.35]` | 升级为 `>= 2.0` + 4 航向一致性断言（保留 `LateralSlide = -1` 各向同性对照组对照） |
| [BatchCommand.cs:105-112](../../../../src/Sim.Cli/BatchCommand.cs#L105-L112) | `MatchRunner.Run` 已返回完整 `ReplayHeader` 与 `EventFingerprints` | 直接按条件包装为 `ReplayFile` 原子写盘，几乎零额外开销 |
| [SettingsInteractionTests.cs:374](../../../../src/Sim.Tests/SettingsInteractionTests.cs#L374) | 源扫描校验 `DesktopSettings.Validate` 模板数与 `MakeOption` id 唯一性 | 同步更新 `SettingsUiText.cs` 映射与 `SettingsInteractionTests.cs` |
