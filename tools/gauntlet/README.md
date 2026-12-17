# Gauntlet — 一键多对手 × 红蓝换边轮巡压测工具

`tools/gauntlet/run_gauntlet.py` 封装 `Sim.Cli batch`，用单条命令把我方策略（内置档或外部进程）对全部内置陪练池（`builtin`、`aggressor`、`rusher`、`guardian`、`mbri`）执行多 seed、可选红蓝换边的并行轮巡压测，并按条件自动保存失败/异常回放以便复盘。

## 快速上手

### 1. 压测外部策略（含红蓝换边与败局/Fault 自动录回放）

```bash
py -3.12 -X utf8 tools/gauntlet/run_gauntlet.py \
  --us-cmd "py -3.12 -X utf8 controllers/example_controller.py" \
  --seeds 1,2,3,4,5,6,7,8 \
  --opponents builtin,aggressor,rusher,guardian,mbri \
  --swap-sides \
  --record-on loss,fault \
  --out-dir tmp/gauntlet-run
```

### 2. 在 MuJoCo v2 真车场景上对比内置陪练档位

```bash
py -3.12 -X utf8 tools/gauntlet/run_gauntlet.py \
  --us-builtin rusher \
  --scenario scenarios/wushu-ring-2026-mujoco-v2.json \
  --seeds 42,1,2,3 \
  --opponents builtin,aggressor,guardian \
  --swap-sides \
  --record-on loss \
  --out-dir tmp/gauntlet-v2
```

### 3. 产物与复盘

运行结束后在 `--out-dir` 下生成：
- `report.md`：按对手与红蓝边汇总的胜/平/负、胜率、均净胜分、我方 Fault 与失败回放索引；
- `report.json`：机器可读的 `gauntlet-report-v1` 汇总与逐场明细；
- `replays/vs-<opponent>-<side>/seed-*-idx-*-<reason>.json`：标准 `sim-replay-v1` 文件，可直接：
  - `dotnet src/Sim.Cli/bin/Debug/net8.0/Sim.Cli.dll replay-check <path>` 校验逐位复现；
  - 在 Godot 桌面端按 `L` 载入时间轴并按 `F3` 查看传感器/速度叠加层与 `note` 调试备注。

## 自测

```bash
py -3.12 -X utf8 tools/gauntlet/selftest.py
```
