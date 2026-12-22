using Sim.Core;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;
using Xunit.Abstractions;

namespace Sim.Tests;

/// <summary>
/// 包 2（MuJoCo 结构修复）单元测试：
/// - mjContact 3.14.0 frame/friction 偏移 ABI 自校验；
/// - 拆步重建约束管线与原生 mj_step 逐位等价 + arena 安全校验；
/// - 0..12 能量块可配置布局支持（v1/v2）。
/// </summary>
public class Pack2MujocoTests(ITestOutputHelper output)
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, parts[0], parts[1])))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine([dir!.FullName, .. parts]);
    }

    private static Scenario LoadV2Scenario()
        => ProtocolJson.Deserialize<Scenario>(
               File.ReadAllText(RepoFile("scenarios", "wushu-ring-2026-mujoco-v2.json")))
           ?? throw new InvalidOperationException("wushu-ring-2026-mujoco-v2.json did not deserialize");

    private static Scenario LoadV1Scenario()
        => ProtocolJson.Deserialize<Scenario>(
               File.ReadAllText(RepoFile("scenarios", "wushu-ring-2026-mujoco.json")))
           ?? throw new InvalidOperationException("wushu-ring-2026-mujoco.json did not deserialize");

    private static Scenario WithStarts(Scenario s, params (string Role, Pose2 Pose)[] starts)
        => s with
        {
            Field = s.Field with
            {
                Starts = starts.ToDictionary(e => e.Role, e => e.Pose, StringComparer.Ordinal),
            },
        };

    private static PhysicsBackendContext Context(Scenario scenario)
    {
        var field = new FieldModel(scenario.Field);
        var usProfile = VehicleNormalizer.Normalize(
            scenario.Vehicles.TryGetValue(RoleNames.Us, out var us) ? us : new VehicleProfile());
        var themProfile = VehicleNormalizer.Normalize(
            scenario.Vehicles.TryGetValue(RoleNames.Them, out var them) ? them : new VehicleProfile());
        var usStart = scenario.Field.Starts[RoleNames.Us];
        var themStart = scenario.Field.Starts[RoleNames.Them];
        var usRobot = new RobotRuntime
        {
            Role = RoleNames.Us, Name = "我方",
            X = usStart.X, Y = usStart.Y, Th = usStart.Th,
            Vehicle = usProfile, R = usProfile.CollisionRadius,
        };
        var themRobot = new RobotRuntime
        {
            Role = RoleNames.Them, Name = "对手",
            X = themStart.X, Y = themStart.Y, Th = themStart.Th,
            Vehicle = themProfile, R = themProfile.CollisionRadius,
        };
        var blocks = scenario.Blocks
            .Select(b => new BlockRuntime { Kind = b.Kind, X = b.X ?? 0, Y = b.Y ?? 0 })
            .ToList();
        return new PhysicsBackendContext(scenario, field, SimParameters.FromDictionary(scenario.Parameters),
            usRobot, themRobot, blocks, new EventBus(), AntiStallPhaseUs: 0, AntiStallPhaseThem: 0);
    }

    [Fact]
    public void ContactAbi_FrameAndFrictionOffsetsMatchMujoco314()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenario = WithStarts(LoadV2Scenario(),
            (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = 0 }),
            (RoleNames.Them, new Pose2 { X = 0.2, Y = 0.2, Th = 0 }));
        var ctx = Context(scenario);
        using var backend = new MujocoPhysicsBackend(ctx,
            wheelContact: new WheelContactOptions { LateralSlide = -1 });

        for (var i = 0; i < 10; i++)
        {
            ctx.Us.V = 0;
            ctx.Us.W = 0;
            backend.Step(MujocoModel.TickSeconds);
        }

        var platformId = MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, "platform");
        var wheelIds = new[] { "front_left", "front_right", "rear_left", "rear_right" }
            .Select(s => MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, $"wheel_geom_us_{s}"))
            .ToHashSet();

        var contacts = MujocoContacts.ReadContacts(backend.ExposedData);
        var wheelPlatform = contacts.Where(c =>
            (wheelIds.Contains(c.Geom0) && c.Geom1 == platformId)
            || (wheelIds.Contains(c.Geom1) && c.Geom0 == platformId)).ToList();

        output.WriteLine($"检测到 us 轮-台面接触数 = {wheelPlatform.Count}");
        Assert.True(wheelPlatform.Count >= 4, $"期望至少 4 条轮-台面接触，实际 {wheelPlatform.Count}");

        foreach (var c in wheelPlatform)
        {
            output.WriteLine($"  g=({c.Geom0},{c.Geom1}) n=({c.Nx:F4},{c.Ny:F4},{c.Nz:F4}) "
                + $"t1=({c.T1x:F3},{c.T1y:F3},{c.T1z:F3}) f=({c.F0:F3},{c.F1:F3},{c.F2:F4})");
            Assert.True(Math.Abs(c.Nz) > 0.98, $"法向应垂直台面，实际 Nz={c.Nz}");
            Assert.Equal(WheelContactOptions.DefaultV2LongSlide, c.F0, 6);
            Assert.Equal(WheelContactOptions.DefaultV2LongSlide, c.F1, 6);
            Assert.Equal(0.02, c.F2, 6);
            var nt1 = c.Nx * c.T1x + c.Ny * c.T1y + c.Nz * c.T1z;
            var nt2 = c.Nx * c.T2x + c.Ny * c.T2y + c.Nz * c.T2z;
            var t12 = c.T1x * c.T2x + c.T1y * c.T2y + c.T1z * c.T2z;
            Assert.True(Math.Abs(nt1) < 1e-6 && Math.Abs(nt2) < 1e-6 && Math.Abs(t12) < 1e-6,
                "接触帧 (n, t1, t2) 必须正交");
        }
    }

    [Fact]
    public void SplitStep_WithoutContactModification_MatchesNativeStepAndStaysArenaSafe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenario = WithStarts(LoadV2Scenario(),
            (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = 0.4 }),
            (RoleNames.Them, new Pose2 { X = 0.3, Y = 0.3, Th = 0 }));

        using var refBackend = new MujocoPhysicsBackend(Context(scenario),
            wheelContact: new WheelContactOptions { LateralSlide = -1 });
        using var splitBackend = new MujocoPhysicsBackend(Context(scenario),
            wheelContact: new WheelContactOptions { LateralSlide = -1 });

        var ctrl = new double[] { -12.0, 12.0, -12.0, 12.0, 0, 0, 0, 0 };
        MujocoNative.WriteCtrl(refBackend.ExposedModel, refBackend.ExposedData, ctrl);
        MujocoNative.WriteCtrl(splitBackend.ExposedModel, splitBackend.ExposedData, ctrl);

        for (var step = 0; step < 250; step++)
        {
            MujocoNative.Step(refBackend.ExposedModel, refBackend.ExposedData);

            MujocoNative.Step1(splitBackend.ExposedModel, splitBackend.ExposedData);
            MujocoNative.MakeConstraint(splitBackend.ExposedModel, splitBackend.ExposedData);
            MujocoNative.Island(splitBackend.ExposedModel, splitBackend.ExposedData);
            MujocoNative.ProjectConstraint(splitBackend.ExposedModel, splitBackend.ExposedData);
            MujocoNative.FwdVelocity(splitBackend.ExposedModel, splitBackend.ExposedData);
            MujocoNative.Step2(splitBackend.ExposedModel, splitBackend.ExposedData);
        }

        var refQpos = MujocoNative.ReadQpos(refBackend.ExposedModel, refBackend.ExposedData);
        var splitQpos = MujocoNative.ReadQpos(splitBackend.ExposedModel, splitBackend.ExposedData);
        var refQvel = MujocoNative.ReadQvel(refBackend.ExposedModel, refBackend.ExposedData);
        var splitQvel = MujocoNative.ReadQvel(splitBackend.ExposedModel, splitBackend.ExposedData);

        Assert.Equal(refQpos, splitQpos);
        Assert.Equal(refQvel, splitQvel);

        var (narena, maxuse) = MujocoContacts.ReadArenaUsage(splitBackend.ExposedData);
        output.WriteLine($"arena usage: maxuse={maxuse} / narena={narena} ({100.0 * maxuse / Math.Max(1, narena):F2}%)");
        Assert.True(narena > 0 && maxuse < narena / 4,
            $"重复重建约束不应逼近 arena 上限: maxuse={maxuse}, narena={narena}");
    }

    [Theory]
    [InlineData(PhysicsSpec.MujocoModelV1, 0, 0)]
    [InlineData(PhysicsSpec.MujocoModelV1, 2, 1)]
    [InlineData(PhysicsSpec.MujocoModelV1, 4, 2)]
    [InlineData(PhysicsSpec.MujocoModelV1, 8, 4)]
    [InlineData(PhysicsSpec.MujocoModelV2, 0, 0)]
    [InlineData(PhysicsSpec.MujocoModelV2, 2, 1)]
    [InlineData(PhysicsSpec.MujocoModelV2, 4, 2)]
    [InlineData(PhysicsSpec.MujocoModelV2, 8, 4)]
    public void Mujoco_SupportsConfigurableBlockCountsFromZeroToTwelve(string modelVersion, int buffs, int debuffs)
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseScenario = modelVersion == PhysicsSpec.MujocoModelV2 ? LoadV2Scenario() : LoadV1Scenario();
        var blocks = new List<BlockSpec>(buffs + debuffs);
        for (var i = 0; i < buffs; i++)
        {
            var col = i % 4;
            var row = i / 4;
            blocks.Add(new BlockSpec { Kind = BlockKind.Buff, X = 1.15 + col * 0.45, Y = 1.25 + row * 0.45 });
        }
        for (var i = 0; i < debuffs; i++)
        {
            blocks.Add(new BlockSpec { Kind = BlockKind.Debuff, X = 1.15 + i * 0.45, Y = 2.45 });
        }

        var scenario = baseScenario with { Blocks = blocks };
        Assert.Empty(scenario.Validate());

        using var engine = MatchEngineHost.Create(scenario);
        for (var t = 0; t < 15; t++)
        {
            engine.Tick();
        }
        var poses = engine.BuildSnapshot().PhysicsPoses;
        Assert.NotNull(poses);
        Assert.Equal(buffs, poses!.Buffs.Count);
        Assert.Equal(debuffs, poses.Debuffs.Count);
        Assert.Equal(debuffs > 0, poses.Debuff is not null);
    }

    [Fact]
    public void Mujoco_RejectsMoreThanMaxBlocks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseScenario = LoadV2Scenario();
        var tooMany = Enumerable.Range(0, Scenario.MaxBlocks + 1)
            .Select(i => new BlockSpec { Kind = BlockKind.Buff, X = 1.0 + (i % 4) * 0.4, Y = 1.0 + (i / 4) * 0.4 })
            .ToList();
        var ctx = Context(baseScenario with { Blocks = tooMany });
        Assert.Throws<ArgumentException>(() => new MujocoPhysicsBackend(ctx));
    }

    [Fact]
    public void V2AnisotropicDefault_IsHeadingInvariantAcrossFourOrientations()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2Scenario() with { Blocks = OfficialLayout.Blocks };
        var headingsDeg = new[] { 0.0, 45.0, 90.0, 135.0 };
        var rates = new List<double>(headingsDeg.Length);
        foreach (var deg in headingsDeg)
        {
            var sc = WithStarts(v2,
                (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = deg * Math.PI / 180.0 }),
                (RoleNames.Them, new Pose2 { X = 0.2, Y = 0.2, Th = 0 }));
            var ctx = Context(sc);
            using var backend = new MujocoPhysicsBackend(ctx);
            rates.Add(MeasureSteadyYawRate(ctx, backend));
        }
        var spread = rates.Max() - rates.Min();
        output.WriteLine($"v2 四航向偏航 = ({string.Join(", ", rates.Select(r => r.ToString("F3")))}) rad/s, spread = {spread:F4} rad/s");
        Assert.All(rates, r => Assert.InRange(r, 2.0, 2.8));
        Assert.True(spread < 0.15, $"v2 四航向极差 {spread:F4} rad/s >= 0.15 rad/s");
    }

    [Fact]
    public void V2AnisotropicDefault_MovesBuffBlockAtLeast30CmIn2s()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2Scenario() with { Blocks = OfficialLayout.Blocks };
        var dist = MeasurePushDist(v2, default);
        output.WriteLine($"v2 2s 推块位移 = {dist:F3} m");
        Assert.True(dist >= 0.30, $"v2 2s 推块位移 {dist:F3} m < 0.30 m");
    }

    [Fact]
    public void V2ZeroCommandSpawn_StaysStationaryWithinFiveCentimetersOver5s()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2Scenario() with { Blocks = OfficialLayout.Blocks };
        foreach (var doReset in new[] { false, true })
        {
            var ctx = Context(v2);
            using var backend = new MujocoPhysicsBackend(ctx);
            if (doReset)
            {
                backend.ResetRobot(ctx.Us);
                backend.ResetRobot(ctx.Them);
            }
            var (usX, usY, usTh) = (ctx.Us.X, ctx.Us.Y, ctx.Us.Th);
            var (themX, themY) = (ctx.Them.X, ctx.Them.Y);
            double maxUs = 0, maxThem = 0;
            for (var tick = 0; tick < 100; tick++)
            {
                ctx.Us.V = 0; ctx.Us.W = 0;
                ctx.Them.V = 0; ctx.Them.W = 0;
                backend.Step(MujocoModel.TickSeconds);
                maxUs = Math.Max(maxUs, Js.Hypot(ctx.Us.X - usX, ctx.Us.Y - usY));
                maxThem = Math.Max(maxThem, Js.Hypot(ctx.Them.X - themX, ctx.Them.Y - themY));
            }
            var dYaw = Math.Abs(ctx.Us.Th - usTh);
            output.WriteLine($"v2 零指令 5s 静漂 (reset={doReset}): maxUs={maxUs:F4}m maxThem={maxThem:F4}m dYaw={dYaw:F4}rad");
            Assert.True(maxUs <= 0.05, $"us 5s 静漂 {maxUs:F4}m > 0.05m");
            Assert.True(maxThem <= 0.05, $"them 5s 静漂 {maxThem:F4}m > 0.05m");
            Assert.True(dYaw <= 0.05, $"us 5s 航向漂移 {dYaw:F4}rad > 0.05rad");
        }
    }

    [Fact]
    public void V2OfficialScenario_DefaultFsmMountsAndScoresBlockOnSeed42()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenario = LoadV2Scenario();
        using var engine = MatchEngineHost.Create(scenario);
        var snaps = engine.RunToEnd();
        var events = engine.Events.Events;
        var mounts = events.Count(e => e.Kind == EventKind.Mount);
        var blockScores = events.Count(e => e.Kind == EventKind.BlockScore);
        output.WriteLine($"v2 seed42 默认双 FSM: score={engine.Scores.Us}:{engine.Scores.Them}, ticks={snaps.Count}, mounts={mounts}, blockScores={blockScores}");
        Assert.True(mounts >= 2, $"期望双方均可完成倒车登台，实际 mounts={mounts}");
        Assert.True(blockScores >= 1, $"期望 v2 seed42 至少产生 1 次 BlockScore，实际 {blockScores}");
    }

    private static double MeasureSteadyYawRate(PhysicsBackendContext context, MujocoPhysicsBackend backend)
    {
        for (var i = 0; i < 20; i++)
        {
            context.Us.V = 0; context.Us.W = 0;
            backend.Step(MujocoModel.TickSeconds);
        }
        var prev = YawDeg(backend);
        var deltas = new List<double>(80);
        for (var i = 0; i < 80; i++)
        {
            context.Us.V = 0; context.Us.W = 2.0;
            backend.Step(MujocoModel.TickSeconds);
            var yaw = YawDeg(backend);
            var d = ((yaw - prev) % 360 + 540) % 360 - 180;
            deltas.Add(Math.Abs(d));
            prev = yaw;
        }
        deltas.Sort();
        return deltas[deltas.Count / 2] / 180.0 * Math.PI / MujocoModel.TickSeconds;
    }

    private static double MeasurePushDist(Scenario v2, WheelContactOptions opt)
    {
        var sc = WithStarts(v2,
            (RoleNames.Us, new Pose2 { X = 1.35, Y = 1.07, Th = Math.PI / 2 }),
            (RoleNames.Them, new Pose2 { X = 0.3, Y = 3.5, Th = 0 }));
        var ctx = Context(sc);
        using var backend = new MujocoPhysicsBackend(ctx, wheelContact: opt);
        for (var i = 0; i < 20; i++)
        {
            ctx.Us.V = 0; ctx.Us.W = 0;
            backend.Step(MujocoModel.TickSeconds);
        }
        var block = ctx.Blocks[0];
        var (sx, sy) = (block.X, block.Y);
        ctx.Us.V = ctx.Us.Vehicle.MaxSpeed;
        ctx.Us.W = 0;
        for (var i = 0; i < 40; i++)
        {
            backend.Step(MujocoModel.TickSeconds);
        }
        return Js.Hypot(block.X - sx, block.Y - sy);
    }

    private static double YawDeg(MujocoPhysicsBackend backend)
    {
        var p = backend.BuildPhysicsPoses()!.Robots[RoleNames.Us];
        var yaw = Math.Atan2(2 * (p.Qw * p.Qz + p.Qx * p.Qy), 1 - 2 * (p.Qy * p.Qy + p.Qz * p.Qz));
        return yaw * 180.0 / Math.PI;
    }
}
