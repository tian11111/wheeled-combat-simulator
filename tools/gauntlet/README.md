# Gauntlet — 一键多陪练轮巡压测与硬件对比工具

`tools/gauntlet/run_gauntlet.py` 封装 `Sim.Cli batch`，用一条命令对内置策略或外部 Python 策略执行「红蓝换边 × 多风格陪练对手 × 多 seed × 领域随机化（DR）× 硬件方案对比矩阵」压测，自动生成 `report.md`、`report.json` 与命中条件的 `sim-replay-v1` 回放清单。

## 常用示例

```bash
# 1. 对外部纯感知策略在 realistic + mbri_yolo8 + mild DR 下跑全陪练池（红蓝换边 + 自动保存败局与 fault）
python -X utf8 tools/gauntlet/run_gauntlet.py \
  --us-cmd "python -X utf8 controllers/realistic_example_controller.py" \
  --opponents builtin,aggressor,rusher,guardian,mbri \
  --seeds 42,1,2,3 \
  --obs-mode-us realistic \
  --camera-us mbri_yolo8 \
  --dr mild \
  --swap-sides \
  --record-on loss,fault \
  --out-dir tmp/gauntlet-realistic

# 2. 硬件选型对比矩阵：在相同种子/对手/DR 下对比不同相机与码盘/IMU 组合
python -X utf8 tools/gauntlet/run_gauntlet.py \
  --us-cmd "python -X utf8 controllers/realistic_example_controller.py" \
  --opponents builtin,guardian,rusher \
  --seeds 42,1,2 \
  --obs-mode-us realistic \
  --dr mild \
  --swap-sides \
  --hardware-matrix "mbri8:camera=mbri_yolo8,odom=none;cam15_imu:camera=fast_cam15,odom=wheel_odom_imu;ideal:camera=ideal_pinhole,odom=none" \
  --out-dir tmp/gauntlet-hw-compare

# 3. 压测 MuJoCo v2 场景下的策略抗扰与异型车对攻（--swap-sides 自动镜像双方车型包）
python -X utf8 tools/gauntlet/run_gauntlet.py \
  --us-cmd "python -X utf8 controllers/realistic_example_controller.py" \
  --scenario scenarios/wushu-ring-2026-mujoco-v2.json \
  --vehicle-pack-us wedge-low \
  --vehicle-pack-them scoop-wide \
  --swap-sides \
  --seeds 42,7 \
  --obs-mode-us realistic \
  --camera-us mbri_yolo8 \
  --dr mild \
  --record-on loss \
  --out-dir tmp/gauntlet-v2
```

## 参数说明

| 参数 | 说明 |
| --- | --- |
| `--us-cmd <cmd>` / `--us-builtin <id>` | 被测策略：外部命令或内置档位（`builtin`/`aggressor`/`rusher`/`guardian`/`mbri`），二选一 |
| `--scenario <path>` | 场景 JSON（缺省官方 2026 legacy；支持 `scenarios/wushu-ring-2026-mujoco-v2.json` 或 `scenarios/sparring/*.json`） |
| `--seeds <a,b,c>` | 逗号分隔种子列表（默认 `1,2,3,4`） |
| `--opponents <list>` | 陪练对手池（默认 `builtin,aggressor,rusher,guardian,mbri`） |
| `--swap-sides` | 同时跑红蓝换边；换边局自动将受测方 `--obs-mode-us`/`--camera-us`/`--odom-us` 镜像到 `them` 侧，胜负/净胜分按我方归一化 |
| `--obs-mode-us <mode>` | 受测方观测模式：`privileged` 或 `realistic`（严格剥离全局真值） |
| `--camera-us <preset>` | 受测方模拟车载相机：`off` / `mbri_yolo8` / `fast_cam15` / `ideal_pinhole` |
| `--odom-us <mode>` | 受测方相对里程计/IMU：`none` / `wheel_odom` / `wheel_odom_imu` |
| `--vehicle-pack-us <id\|dir>` | 我方车型 3D 碰撞包（内置 ID 或目录路径；`--swap-sides` 时自动镜像到 `them` 侧） |
| `--vehicle-pack-them <id\|dir>` | 对手车型 3D 碰撞包（内置 ID 或目录路径；`--swap-sides` 时自动镜像到 `us` 侧） |
| `--dr <preset>` / `--dr-config <json>` | 确定性领域随机化：`off`/`mild`/`heavy` 或自定义区间 JSON（二选一） |
| `--hardware-matrix <spec>` | 多组硬件配置对比（分号分隔，如 `a:camera=mbri_yolo8,odom=none;b:camera=fast_cam15,odom=wheel_odom_imu`），报告输出横向对比总表 |
| `--record-on <triggers>` | 命中条件自动保存标准 `sim-replay-v1` 回放（`loss,fault,drop,all`） |
| `--out-dir <dir>` | 输出目录，写入 `report.md`、`report.json` 及 `replays/` |

## 自测

```bash
python -X utf8 tools/gauntlet/selftest.py
```
