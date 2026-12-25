using System.Reflection;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

// 2026-09-28 倾覆门控: MuJoCo 下车会底朝天, 轮子朝天无法驱动, 而 2D 语义的
// FSM/RECOVER 都不知道这件事 —— 持续倾覆应进入 INCAPACITATED 停车等待裁判重启;
// legacy 没有 roll/pitch 自由度, 该状态必须永不出现(行为逐位不变)。
public class IncapacitatedTests
{
    // 2026-09-30 时基修正(每 tick 实际积分 0.02 s → 0.05 s, 物理时间流速 0.4× → 1×)
    // 后 seed 19 不再翻覆: 同一场景 1..40 扫描实测其 maxRoll 仅 11.4°, 从未越 60°
    // 倾角门 —— 慢动作时基下每个裁判 tick 只推进 0.02 s, 接触/驱动力序列被 2.5×
    // 拉长, 翻覆轨迹本就不可信。用同一场景与同一判据重扫 1..40 (tmp/timescan)
    // 选定 seed 13: 269 tick 翻覆, 276 tick 宣告 INCAPACITATED(Δ7 ≤ 30), 事件 2 次。
    // 2026-09-30 批 2 电机真值标定(工程执行器 kv=0.25/±3.0 N·m/±80 rad/s →
    // 2342 真值 kv=0.136873/±1.72 N·m/±12.566 rad/s + duty 口径)后 seed 13 不再翻覆:
    // v1 轮径 0.065 下驱动极速被 ω_noload 压到 12.566×0.065 = 0.817 m/s(旧 ctrlrange
    // ±80 rad/s 下 FSM 1.5 m/s 档位可全速达成), 轮端扭矩上限同时 −43%(3.0 → 1.72 N·m)
    // —— 冲台/撞击掀翻所需的驱动能量整体下降。同场景同判据重扫 1..170(timescan,
    // 2400 tick)实测: 1..50 最大 roll 仅 19.7° 无翻覆; 选定 seed 155: 803 tick 翻覆
    // (maxRoll 180°), 809 tick 宣告 INCAPACITATED(Δ6 ≤ 30), 事件 2 次。
    // 2026-10-02 域标定轮(每模型轮地摩擦 v1 f5 + 原地转向补偿 10)后 seed 155 不再
    // 翻覆 —— 方向与历史观察一致: 摩擦越高越稳(降档试验曾使翻覆 84→129)。同场景同
    // 判据重扫 1..170(tmp/calib/flipscan, 2400 tick)选定 seed 5: 318 tick 翻覆,
    // 321 tick 宣告 INCAPACITATED(Δ3 ≤ 30), 事件 1 次。
    private static Scenario MujocoV1Scenario() => new()
    {
        Seed = 5,
        Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV1 },
        Blocks = OfficialLayout.Blocks,
    };

    [Fact]
    public void UprightProjection_MatchesLevelSideAndInvertedPoses()
    {
        _ = typeof(MatchEngineHost); // 触发 Sim.Mujoco 程序集加载
        var type = Type.GetType("Sim.Mujoco.MujocoPhysicsBackend, Sim.Mujoco")!;
        var uprightOf = type.GetMethod("UprightOf", BindingFlags.NonPublic | BindingFlags.Static)!;
        var isFlippedAt = type.GetMethod("IsFlippedAt", BindingFlags.NonPublic | BindingFlags.Static)!;

        double Upright(double qx, double qy, double qw)
            => (double)uprightOf.Invoke(null, [new PhysicsPose3 { Qw = qw, Qx = qx, Qy = qy }])!;
        bool Flipped(double upright) => (bool)isFlippedAt.Invoke(null, [upright])!;

        Assert.Equal(1.0, Upright(0, 0, 1), 12);                        // 直立
        Assert.Equal(0.0, Upright(Math.Sqrt(0.5), 0, Math.Sqrt(0.5)), 12); // 侧躺 90°
        Assert.Equal(-1.0, Upright(1, 0, 0), 12);                       // 底朝天 180°

        Assert.False(Flipped(Upright(0, 0, 1)));
        Assert.True(Flipped(Upright(Math.Sqrt(0.5), 0, Math.Sqrt(0.5))), "90° 侧躺也应判为失去行动能力");
        Assert.True(Flipped(Upright(1, 0, 0)));
        Assert.False(Flipped(0.5), "阈值边界: 恰好 0.5 不算倾覆");
        Assert.True(Flipped(0.4999));
    }

    [Fact]
    public void MujocoMatch_FlippedRobotStopsInIncapacitatedState()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var engine = MatchEngineHost.Create(MujocoV1Scenario());
        engine.Arm();
        long flippedAtTick = -1;
        long declaredTick = -1;
        var incapEntries = 0;
        var wasIncapacitated = (Us: false, Them: false);
        for (var i = 0; i < 1400 && !engine.Done; i++)
        {
            engine.Tick();
            var us = engine.Us;
            if (flippedAtTick < 0 && Math.Abs(us.Roll) > 60 * Math.PI / 180)
            {
                flippedAtTick = engine.TickIndex;
            }
            var incapacitated = us.Fsm.State == FsmState.Incapacitated;
            var themIncapacitated = engine.Them.Fsm.State == FsmState.Incapacitated;
            if (incapacitated && !wasIncapacitated.Us)
            {
                incapEntries++;
            }
            if (themIncapacitated && !wasIncapacitated.Them)
            {
                incapEntries++;
            }
            wasIncapacitated = (incapacitated, themIncapacitated);
            if (incapacitated)
            {
                declaredTick = declaredTick < 0 ? engine.TickIndex : declaredTick;
                Assert.Equal(0.0, us.V);
                Assert.Equal(0.0, us.W);
            }
        }

        Assert.True(flippedAtTick > 0, "seed 155 in MuJoCo v1 geometry is expected to flip; trajectory changed, review needed");
        Assert.True(declaredTick > 0, "a flipped robot must enter INCAPACITATED");
        Assert.True(declaredTick - flippedAtTick <= 30,
            $"flip at tick {flippedAtTick} -> INCAPACITATED at tick {declaredTick} should be within 30 ticks");
        var events = engine.Events.Events.Count(e => e.Kind == EventKind.Incapacitated);
        // 契约: "每次进入 INCAPACITATED 宣告一次"(翻覆→直立→再翻覆会再次宣告), 因此把
        // 事件数与循环里实测的进入次数(双方各计)比对。旧断言上界 2 是 10-14 修复前轨迹
        // 的钉死值; 掉台判据由 footprint 四角改为车体中心越界后, 这条 MuJoCo 轨迹翻覆↔
        // 直立往复次数变化(实测双方合计 5 次, 每段进入各宣告一次, 非重复宣告), 上界随之
        // 失效, 改为轨迹无关的口径。
        Assert.True(incapEntries >= 1, "a flipped robot must enter INCAPACITATED at least once");
        Assert.Equal(incapEntries, events);
    }

    [Fact]
    public void LegacyMatch_NeverEntersIncapacitated()
    {
        var scenario = new Scenario { Seed = 42, Blocks = OfficialLayout.Blocks };
        using var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        for (var i = 0; i < 2400 && !engine.Done; i++)
        {
            engine.Tick();
            Assert.NotEqual(FsmState.Incapacitated, engine.Us.Fsm.State);
            Assert.NotEqual(FsmState.Incapacitated, engine.Them.Fsm.State);
        }

        Assert.DoesNotContain(engine.Events.Events, e => e.Kind == EventKind.Incapacitated);
    }

    [Fact]
    public void MbriFlippedRobot_EntersIncapacitatedAtHalfSecond_AndAutoRestartsWithFreshStartReverse()
    {
        var scenario = new Scenario
        {
            Seed = 11,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = VehicleProfile.Default,
                [RoleNames.Them] = VehicleProfile.Default with { Controller = VehicleControllers.Mbri },
            },
        };
        var backend = new FlipStubBackend();
        using var engine = new MatchEngine(scenario, visionAdapter: null, physicsFactory: new FlipStubFactory(backend));
        engine.Arm();

        // 先直立跑 1 tick，确认 MBri 处于 START_REVERSE。
        engine.Tick();
        Assert.Equal("开局后退上台", engine.Them.Fsm.Action);

        // 连续翻覆 9 tick（0.45s）：尚未触发倾覆门控，仍由 MBri 控制。
        backend.ThemFlipped = true;
        for (var i = 0; i < 9; i++)
        {
            engine.Tick();
            Assert.False(engine.Them.Fsm.FlipLatched);
            Assert.NotEqual(FsmState.Incapacitated, engine.Them.Fsm.State);
        }

        // 第 10–11 tick（0.50s，兼容 IEEE 754 0.05 浮点累加 0.49999999999999994）：进入 INCAPACITATED 并停轮。
        var latched = false;
        for (var i = 0; i < 2; i++)
        {
            engine.Tick();
            if (engine.Them.Fsm.FlipLatched)
            {
                latched = true;
                break;
            }
        }
        Assert.True(latched, "翻覆满 0.5s（≤11 tick）后应进入 INCAPACITATED");
        Assert.Equal(FsmState.Incapacitated, engine.Them.Fsm.State);
        Assert.Equal(0.0, engine.Them.V);
        Assert.Equal(0.0, engine.Them.W);
        Assert.Contains(engine.Events.Events, e => e.Kind == EventKind.Incapacitated && e.Msg.StartsWith("[mbri]"));

        // 继续保持翻覆满 5.5s（FlipEnterSeconds + AutoRestartSeconds = 110 tick，含浮点累积余量至多 +3 tick）。
        var restarted = false;
        for (var i = 0; i < 103; i++)
        {
            engine.Tick();
            if (engine.Events.Events.Any(e => e.Kind == EventKind.Restart && e.Msg.StartsWith("[mbri]")))
            {
                restarted = true;
                break;
            }
        }
        Assert.True(restarted, "翻覆超时后应自动重启并记录 [mbri] Restart 事件");
        Assert.Equal(3.0, engine.Scores.Us);
        Assert.Equal(3.0, engine.RestartPenalties.Them);
        Assert.False(engine.Them.Fsm.FlipLatched);
        Assert.Equal(0.0, engine.Them.Fsm.FlipT);
        Assert.Equal("开局后退上台", engine.Them.Fsm.Action);
        Assert.True(engine.Them.V < 0.0, "重启后的新 MBri 实例应立即执行 START_REVERSE 倒车");
        Assert.Equal(scenario.Field.Starts[RoleNames.Them].X, engine.Them.X, 9);
        Assert.Equal(scenario.Field.Starts[RoleNames.Them].Y, engine.Them.Y, 9);
    }

    [Fact]
    public void MbriFlippedRobot_UprightBeforeAutoRestart_ResumesMbriControlWithoutPenalty()
    {
        var scenario = new Scenario
        {
            Seed = 11,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = VehicleProfile.Default,
                [RoleNames.Them] = VehicleProfile.Default with { Controller = VehicleControllers.Mbri },
            },
        };
        var backend = new FlipStubBackend();
        using var engine = new MatchEngine(scenario, visionAdapter: null, physicsFactory: new FlipStubFactory(backend));
        engine.Arm();

        backend.ThemFlipped = true;
        for (var i = 0; i < 12; i++) // 0.60s → 已进入 INCAPACITATED
        {
            engine.Tick();
        }
        Assert.True(engine.Them.Fsm.FlipLatched);
        Assert.Equal(FsmState.Incapacitated, engine.Them.Fsm.State);

        // 恢复直立满 0.50s（10–11 tick，兼容 0.05 浮点累加）：解除门闩并交还 MBri 控制，无重启判罚。
        backend.ThemFlipped = false;
        for (var i = 0; i < 11; i++)
        {
            engine.Tick();
        }
        Assert.False(engine.Them.Fsm.FlipLatched);
        Assert.Equal(0.0, engine.RestartPenalties.Them);
        Assert.Contains(engine.Events.Events, e => e.Kind == EventKind.Recover && e.Msg == "[mbri] 车体恢复直立 → 恢复控制");
        Assert.Equal("开局后退上台", engine.Them.Fsm.Action);
        Assert.True(engine.Them.V < 0.0);
    }

    private sealed class FlipStubFactory(FlipStubBackend backend) : IPhysicsBackendFactory
    {
        public IPhysicsBackend Create(PhysicsBackendContext context) => backend;
    }

    private sealed class FlipStubBackend : IPhysicsBackend
    {
        public bool ThemFlipped { get; set; }
        public string BackendId => PhysicsSpec.Mujoco;
        public string? EngineVersion => "stub";
        public string? ModelSha256 => "stub";
        public bool Step(double dt) => false;
        public bool OnStage(RobotRuntime robot) => false;
        public bool HangOn(RobotRuntime robot) => false;
        public bool FullOn(RobotRuntime robot) => false;
        public bool IsFlipped(RobotRuntime robot) => !robot.IsUs && ThemFlipped;
        public SensorProbe? ProbeRay(ProbeQuery query) => null;
        public double ProbeGround(GroundQuery query) => 0;
        public void ResetRobot(RobotRuntime robot) { }
        public PhysicsPoses? BuildPhysicsPoses() => null;
        public void Dispose() { }
    }
}
