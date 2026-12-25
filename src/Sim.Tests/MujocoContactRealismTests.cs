using Sim.Core;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;
using Xunit.Abstractions;

namespace Sim.Tests;

/// <summary>
/// MuJoCo v2 与碰撞包接触真实性升级（12-22-mujoco-contact-realism）验收门禁：
/// 覆盖 3 级 priority 摩擦隔离、轮 solref=0.005 刚度与低铲净空、对撞穿透、
/// 运行时哈希完整性、低速 smoothstep 转向平滑、BLOCK_MU_K 单调性、7 种子 FSM 与 12 块容量压力。
/// </summary>
public class MujocoContactRealismTests(ITestOutputHelper output)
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

    private static Scenario LoadV2()
        => ProtocolJson.Deserialize<Scenario>(
               File.ReadAllText(RepoFile("scenarios", "wushu-ring-2026-mujoco-v2.json")))
           ?? throw new InvalidOperationException("wushu-ring-2026-mujoco-v2.json did not deserialize");

    private static Scenario WithStarts(Scenario s, params (string Role, Pose2 Pose)[] starts)
        => s with
        {
            Field = s.Field with
            {
                Starts = starts.ToDictionary(e => e.Role, e => e.Pose, StringComparer.Ordinal),
            },
        };

    private static Scenario WithPacks(Scenario s, string usPack, string themPack)
        => s with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(s.Vehicles)
            {
                [RoleNames.Us] = s.Vehicles[RoleNames.Us] with { CollisionPack = usPack },
                [RoleNames.Them] = s.Vehicles[RoleNames.Them] with { CollisionPack = themPack },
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

    private static HashSet<int> GeomIds(IntPtr model, params string[] names)
        => names.Select(n => MujocoNative.NameToId(model, MujocoNative.ObjectGeom, n)).ToHashSet();

    private static double YawDeg(IntPtr model, IntPtr data)
    {
        var qp = MujocoNative.ReadQpos(model, data);
        return Math.Atan2(2 * (qp[3] * qp[6] + qp[4] * qp[5]), 1 - 2 * (qp[5] * qp[5] + qp[6] * qp[6])) * 180.0 / Math.PI;
    }

    private static double MeasureSteadyYawRate(Scenario v2, double deg)
    {
        var sc = WithStarts(v2,
            (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = deg * Math.PI / 180.0 }),
            (RoleNames.Them, new Pose2 { X = 0.2, Y = 0.2, Th = 0 }));
        var ctx = Context(sc);
        using var backend = new MujocoPhysicsBackend(ctx);
        for (var i = 0; i < 20; i++)
        {
            ctx.Us.V = 0; ctx.Us.W = 0;
            backend.Step(MujocoModel.TickSeconds);
        }
        var prev = YawDeg(backend.ExposedModel, backend.ExposedData);
        var deltas = new List<double>(80);
        for (var i = 0; i < 80; i++)
        {
            ctx.Us.V = 0; ctx.Us.W = 2.0;
            backend.Step(MujocoModel.TickSeconds);
            var yaw = YawDeg(backend.ExposedModel, backend.ExposedData);
            deltas.Add(Math.Abs(((yaw - prev) % 360 + 540) % 360 - 180));
            prev = yaw;
        }
        deltas.Sort();
        return deltas[deltas.Count / 2] / 180.0 * Math.PI / MujocoModel.TickSeconds;
    }

    private static double MeasurePushDistance(Scenario baseV2, double blockMuK)
    {
        var parameters = new Dictionary<string, double>(baseV2.Parameters ?? new Dictionary<string, double>())
        {
            ["BLOCK_MU_K"] = blockMuK,
        };
        var sc = WithStarts(baseV2 with { Blocks = OfficialLayout.Blocks, Parameters = parameters },
            (RoleNames.Us, new Pose2 { X = 1.35, Y = 1.07, Th = Math.PI / 2 }),
            (RoleNames.Them, new Pose2 { X = 0.3, Y = 3.5, Th = 0 }));
        var ctx = Context(sc);
        using var backend = new MujocoPhysicsBackend(ctx);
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

    [Fact]
    public void FrictionIsolation_WheelVsOpponentAndFence_NeverUsesDriveSuperFriction()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2() with { Blocks = [] };
        var ctx = Context(WithStarts(v2,
            (RoleNames.Us, new Pose2 { X = 1.65, Y = 1.9, Th = 0 }),
            (RoleNames.Them, new Pose2 { X = 2.15, Y = 1.9, Th = Math.PI })));
        using var backend = new MujocoPhysicsBackend(ctx);
        var model = backend.ExposedModel;
        var usWheels = GeomIds(model, "wheel_geom_us_front_left", "wheel_geom_us_front_right",
            "wheel_geom_us_rear_left", "wheel_geom_us_rear_right");
        var themWheels = GeomIds(model, "wheel_geom_them_front_left", "wheel_geom_them_front_right",
            "wheel_geom_them_rear_left", "wheel_geom_them_rear_right");
        var allWheels = usWheels.Union(themWheels).ToHashSet();
        var drivable = GeomIds(model, "ground", "platform", "chamfer_s", "chamfer_n", "chamfer_w", "chamfer_e");

        var seenWheelGround = 0;
        var seenWheelNonGround = 0;
        for (var i = 0; i < 60; i++)
        {
            ctx.Us.V = ctx.Us.Vehicle.MaxSpeed; ctx.Us.W = 0;
            ctx.Them.V = ctx.Them.Vehicle.MaxSpeed; ctx.Them.W = 0;
            backend.Step(MujocoModel.TickSeconds);
            foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
            {
                var isWheel = allWheels.Contains(c.Geom0) || allWheels.Contains(c.Geom1);
                if (!isWheel) continue;
                var isDrive = drivable.Contains(c.Geom0) || drivable.Contains(c.Geom1);
                if (isDrive)
                {
                    seenWheelGround++;
                    Assert.Equal(WheelContactOptions.DefaultV2LongSlide, c.F0, 6);
                    Assert.Equal(WheelContactOptions.DefaultV2LateralSlide, c.F1, 6);
                }
                else
                {
                    seenWheelNonGround++;
                    Assert.True(c.F0 <= 1.0, $"轮-非地面接触不得沿用高驱动摩擦: F0={c.F0}");
                    Assert.Equal(WheelContactOptions.DefaultV2WheelGeomSlide, c.F0, 6);
                }
            }
        }
        Assert.True(seenWheelGround > 0, "期望检测到轮-可行驶面接触");
        Assert.True(seenWheelNonGround > 0, "期望在双车正碰中检测到轮-非地面接触");

        // 额外核对轮-围栏接触同样不超过 1.0。
        var fenceCtx = Context(WithStarts(v2,
            (RoleNames.Us, new Pose2 { X = 0.25, Y = 1.9, Th = Math.PI }),
            (RoleNames.Them, new Pose2 { X = 3.5, Y = 3.5, Th = 0 })));
        using var fenceBackend = new MujocoPhysicsBackend(fenceCtx);
        var fWheels = GeomIds(fenceBackend.ExposedModel, "wheel_geom_us_front_left", "wheel_geom_us_front_right",
            "wheel_geom_us_rear_left", "wheel_geom_us_rear_right");
        var fences = GeomIds(fenceBackend.ExposedModel, "fence_s", "fence_n", "fence_w", "fence_e");
        var seenFence = 0;
        for (var i = 0; i < 40; i++)
        {
            fenceCtx.Us.V = fenceCtx.Us.Vehicle.MaxSpeed; fenceCtx.Us.W = 0;
            fenceBackend.Step(MujocoModel.TickSeconds);
            foreach (var c in MujocoContacts.ReadContacts(fenceBackend.ExposedData))
            {
                if ((fWheels.Contains(c.Geom0) && fences.Contains(c.Geom1))
                    || (fWheels.Contains(c.Geom1) && fences.Contains(c.Geom0)))
                {
                    seenFence++;
                    Assert.True(c.F0 <= 1.0, $"轮-围栏接触不得沿用高驱动摩擦: F0={c.F0}");
                    Assert.Equal(WheelContactOptions.DefaultV2WheelGeomSlide, c.F0, 6);
                }
            }
        }
        output.WriteLine($"wheelGroundHits={seenWheelGround}, wheelNonGroundHits={seenWheelNonGround}, wheelFenceHits={seenFence}");
        Assert.True(seenFence > 0, "期望检测到轮-围栏接触");
    }

    [Fact]
    public void PriorityHierarchy_LowFrictionShovelAndBlocks_AreNotSwallowedByMaxMixing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2();
        var v2Xml = MujocoModel.Generate(Context(v2)).Xml;
        Assert.DoesNotContain("cone=\"elliptic\"", v2Xml);
        Assert.Contains("armature=\"0.0005\"", v2Xml);
        Assert.Contains("solref=\"0.005 1\"/>", v2Xml);
        Assert.Contains("condim=\"4\" priority=\"1\" friction=\"0.5 0.01 0.002\"", v2Xml);

        // 1. 能量块落在台面(1.0)上，实际 F0 应为默认 BLOCK_MU_K=0.5 而非 max(0.5, 1.0)=1.0。
        var blockCtx = Context(WithStarts(v2 with { Blocks = OfficialLayout.Blocks },
            (RoleNames.Us, new Pose2 { X = 0.25, Y = 0.25, Th = 0 }),
            (RoleNames.Them, new Pose2 { X = 3.5, Y = 3.5, Th = 0 })));
        using (var backend = new MujocoPhysicsBackend(blockCtx))
        {
            for (var i = 0; i < 15; i++) backend.Step(MujocoModel.TickSeconds);
            var platformId = MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, "platform");
            var blockId = MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, "block_geom_0");
            var blockContacts = MujocoContacts.ReadContacts(backend.ExposedData)
                .Where(c => (c.Geom0 == blockId && c.Geom1 == platformId)
                    || (c.Geom1 == blockId && c.Geom0 == platformId)).ToList();
            Assert.NotEmpty(blockContacts);
            Assert.All(blockContacts, c => Assert.Equal(0.5, c.F0, 6));
        }

        // 2. 低摩擦铲面(wedge-low=0.25, 2027-v3=0.30)撞击对手底盘(0.85) / 能量块(0.5) / 台面(1.0)。
        foreach (var (packId, expectedMu, shovelNames) in new[]
        {
            ("wedge-low", 0.25, new[] { "robot_hull_us_1" }),
            ("2027-v3", 0.30, new[] { "robot_hull_us_5", "robot_hull_us_6", "robot_hull_us_7", "robot_hull_us_8" }),
        })
        {
            var packXml = MujocoModel.Generate(Context(WithPacks(v2, packId, "v2-real"))).Xml;
            Assert.Contains("priority=\"2\" friction=\"", packXml);

            // 撞能量块(priority=1, mu=0.5)与对手底盘(priority=0, mu=0.85)
            var sc = WithStarts(
                WithPacks(v2, packId, "v2-real") with
                {
                    Blocks = [new BlockSpec { Kind = BlockKind.Buff, X = 1.78, Y = 1.9 }],
                },
                (RoleNames.Us, new Pose2 { X = 1.45, Y = 1.9, Th = 0 }),
                (RoleNames.Them, new Pose2 { X = 2.08, Y = 1.9, Th = Math.PI }));
            var ctx = Context(sc);
            using var backend = new MujocoPhysicsBackend(ctx);
            var shovelIds = GeomIds(backend.ExposedModel, shovelNames);
            var blockId = MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, "block_geom_0");
            var themChassis = MujocoNative.NameToId(backend.ExposedModel, MujocoNative.ObjectGeom, "robot_hull_them_0");
            var seenBlock = 0;
            var seenChassis = 0;
            for (var i = 0; i < 60; i++)
            {
                ctx.Us.V = ctx.Us.Vehicle.MaxSpeed; ctx.Us.W = 0;
                ctx.Them.V = 0; ctx.Them.W = 0;
                backend.Step(MujocoModel.TickSeconds);
                foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
                {
                    var isShovel = shovelIds.Contains(c.Geom0) || shovelIds.Contains(c.Geom1);
                    if (!isShovel) continue;
                    var other = shovelIds.Contains(c.Geom0) ? c.Geom1 : c.Geom0;
                    if (other == blockId)
                    {
                        seenBlock++;
                        Assert.Equal(expectedMu, c.F0, 6);
                    }
                    else if (other == themChassis)
                    {
                        seenChassis++;
                        Assert.Equal(expectedMu, c.F0, 6);
                    }
                }
            }
            output.WriteLine($"{packId}: shovel-block hits={seenBlock}, shovel-chassis hits={seenChassis}, expectedMu={expectedMu}");
            Assert.True(seenBlock + seenChassis > 0, $"{packId} 应至少捕获铲-块或铲-底盘接触");
        }
    }

    [Fact]
    public void WheelSolrefAndClearance_LowShovelAndWheelSagStayWithinGate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2() with { Blocks = [] };
        foreach (var (packId, shovelNames, requireZeroShovelHits) in new[]
        {
            ("wedge-low", new[] { "robot_hull_us_1" }, true),
            ("2027-v3", new[] { "robot_hull_us_5", "robot_hull_us_6", "robot_hull_us_7", "robot_hull_us_8" }, false),
        })
        {
            var sc = WithStarts(WithPacks(v2, packId, "v2-real"),
                (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = 0 }),
                (RoleNames.Them, new Pose2 { X = 0.25, Y = 0.25, Th = 0 }));
            var ctx = Context(sc);
            using var backend = new MujocoPhysicsBackend(ctx);
            var model = backend.ExposedModel;
            var platformId = MujocoNative.NameToId(model, MujocoNative.ObjectGeom, "platform");
            var groundId = MujocoNative.NameToId(model, MujocoNative.ObjectGeom, "ground");
            var shovelIds = GeomIds(model, shovelNames);
            var wheelIds = GeomIds(model, "wheel_geom_us_front_left", "wheel_geom_us_front_right",
                "wheel_geom_us_rear_left", "wheel_geom_us_rear_right");

            var shovelHits = 0;
            double maxWheelPenMm = 0;
            double maxShovelPenMm = 0;
            for (var i = 0; i < 80; i++)
            {
                ctx.Us.V = i < 40 ? 0.0 : 0.3;
                ctx.Us.W = 0.0;
                backend.Step(MujocoModel.TickSeconds);
                foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
                {
                    var isShovelGround = (shovelIds.Contains(c.Geom0) && (c.Geom1 == platformId || c.Geom1 == groundId))
                        || (shovelIds.Contains(c.Geom1) && (c.Geom0 == platformId || c.Geom0 == groundId));
                    if (isShovelGround)
                    {
                        shovelHits++;
                        maxShovelPenMm = Math.Max(maxShovelPenMm, -c.Dist * 1000.0);
                    }
                    var isWheelGround = (wheelIds.Contains(c.Geom0) && (c.Geom1 == platformId || c.Geom1 == groundId))
                        || (wheelIds.Contains(c.Geom1) && (c.Geom0 == platformId || c.Geom0 == groundId));
                    if (isWheelGround)
                    {
                        maxWheelPenMm = Math.Max(maxWheelPenMm, -c.Dist * 1000.0);
                    }
                }
            }
            output.WriteLine($"{packId}: maxWheelPen={maxWheelPenMm:F3}mm, shovelGroundHits={shovelHits}, maxShovelPen={maxShovelPenMm:F3}mm");
            Assert.True(maxWheelPenMm <= 0.5, $"{packId} 轮静置/巡航压入 {maxWheelPenMm:F3}mm > 0.5mm");
            if (requireZeroShovelHits)
            {
                Assert.Equal(0, shovelHits);
            }
            else
            {
                // 2027-v3 因前轴偏后且配重在 x=0 存在 +0.585° 物理静态前倾，铲刃轻触台面而非轮子下沉；
                // 守卫其压入深度 ≤ 0.5 mm（实际 ~0.001 mm 轻触）。
                Assert.True(maxShovelPenMm <= 0.5, $"2027-v3 铲-地压入 {maxShovelPenMm:F3}mm > 0.5mm");
            }
        }
    }

    [Fact]
    public void PenetrationBounds_StandardFsmAndHeadOnCollisionStayWithinGate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2();

        // 1. 双车满速正碰 (v2-vs-v2 & 2027-v3 vs wedge-low) ≤ 25 mm。
        foreach (var label in new[] { "v2-vs-v2", "2027v3-vs-wedge" })
        {
            var sc = label == "v2-vs-v2" ? v2 : WithPacks(v2, "2027-v3", "wedge-low");
            sc = WithStarts(sc with { Blocks = [] },
                (RoleNames.Us, new Pose2 { X = 1.4, Y = 1.9, Th = 0 }),
                (RoleNames.Them, new Pose2 { X = 2.4, Y = 1.9, Th = Math.PI }));
            var ctx = Context(sc);
            using var backend = new MujocoPhysicsBackend(ctx);
            double maxPenMm = 0;
            for (var i = 0; i < 60; i++)
            {
                ctx.Us.V = ctx.Us.Vehicle.MaxSpeed; ctx.Us.W = 0;
                ctx.Them.V = ctx.Them.Vehicle.MaxSpeed; ctx.Them.W = 0;
                backend.Step(MujocoModel.TickSeconds);
                foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
                {
                    maxPenMm = Math.Max(maxPenMm, -c.Dist * 1000.0);
                }
            }
            output.WriteLine($"head-on {label}: maxPen={maxPenMm:F2}mm");
            Assert.True(maxPenMm <= 25.0, $"{label} 正碰压入 {maxPenMm:F2}mm > 25.0mm");
        }

        // 2. 常规 v2 登台 + 推块运动阶段轮类残余压入 ≤ 8 mm。
        {
            var ctx = Context(v2);
            using var backend = new MujocoPhysicsBackend(ctx);
            var wheelIds = GeomIds(backend.ExposedModel, "wheel_geom_us_front_left", "wheel_geom_us_front_right",
                "wheel_geom_us_rear_left", "wheel_geom_us_rear_right",
                "wheel_geom_them_front_left", "wheel_geom_them_front_right",
                "wheel_geom_them_rear_left", "wheel_geom_them_rear_right");
            double maxWheelPenMm = 0;
            for (var i = 0; i < 200; i++)
            {
                // 倒车登台后正转切向推挤
                ctx.Us.V = i < 100 ? -ctx.Us.Vehicle.MaxSpeed : ctx.Us.Vehicle.MaxSpeed;
                ctx.Us.W = i is >= 100 and < 120 ? 1.5 : 0.0;
                ctx.Them.V = i < 100 ? -ctx.Them.Vehicle.MaxSpeed : 0.0;
                ctx.Them.W = 0.0;
                backend.Step(MujocoModel.TickSeconds);
                foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
                {
                    if (wheelIds.Contains(c.Geom0) || wheelIds.Contains(c.Geom1))
                    {
                        maxWheelPenMm = Math.Max(maxWheelPenMm, -c.Dist * 1000.0);
                    }
                }
            }
            output.WriteLine($"v2 climb+drive maxWheelPen={maxWheelPenMm:F2}mm");
            Assert.True(maxWheelPenMm <= 8.0, $"常规登台/行车轮类压入 {maxWheelPenMm:F2}mm > 8.0mm");
        }
    }

    [Fact]
    public void ModelHash_TracksRuntimeLongAndLatFrictionChanges()
    {
        var v2 = LoadV2();
        var baseCtx = Context(v2);
        var defaultGen = MujocoModel.Generate(baseCtx, MujocoMeshAssets.Load());
        var longChanged = MujocoModel.Generate(baseCtx, MujocoMeshAssets.Load(),
            new WheelContactOptions { Condim = 3, Slide = 1.9, Spin = 0.02, Roll = 0.002 });
        var latChanged = MujocoModel.Generate(baseCtx, MujocoMeshAssets.Load(),
            new WheelContactOptions { LateralSlide = 0.50 });

        // 轮 XML 本体仍只写非地面摩擦 0.9，但运行时 long/lat 改变必须反映在 ModelSha256 上。
        Assert.Equal(defaultGen.Xml, longChanged.Xml);
        Assert.Equal(defaultGen.Xml, latChanged.Xml);
        Assert.NotEqual(defaultGen.Sha256, longChanged.Sha256);
        Assert.NotEqual(defaultGen.Sha256, latChanged.Sha256);
        Assert.NotEqual(longChanged.Sha256, latChanged.Sha256);
    }

    [Fact]
    public void LowSpeedTurnCompensation_V2IsSmoothAndMonotonicAcrossZeroToBand_V1Unchanged()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2() with { Blocks = [] };
        var cmdVs = new[] { 0.00, 0.01, 0.02, 0.021, 0.03, 0.06 };
        var ctrlMag = new List<double>();
        foreach (var v in cmdVs)
        {
            var ctx = Context(WithStarts(v2,
                (RoleNames.Us, new Pose2 { X = 1.9, Y = 1.9, Th = 0 }),
                (RoleNames.Them, new Pose2 { X = 0.2, Y = 0.2, Th = 0 })));
            using var backend = new MujocoPhysicsBackend(ctx);
            ctx.Us.V = v;
            ctx.Us.W = 0.2; // 避免在 cmdV=0 处直接打满 duty，完整观测 smoothstep 曲线
            backend.Step(MujocoModel.TickSeconds);
            var ctrl = MujocoNative.ReadCtrl(backend.ExposedModel, backend.ExposedData);
            var diff = Math.Abs(ctrl[1] - ctrl[0]) / 2.0; // 提取差速角速度分量
            ctrlMag.Add(diff);
            output.WriteLine($"v2 cmdV={v:F3} -> diffCtrl={diff:F4} rad/s");
        }
        for (var i = 0; i < ctrlMag.Count - 1; i++)
        {
            Assert.True(ctrlMag[i] >= ctrlMag[i + 1] - 1e-6,
                $"v2 转向补偿应随 |cmdV| 单调非增: [{i}]={ctrlMag[i]:F4} < [{i + 1}]={ctrlMag[i + 1]:F4}");
        }
        // 在 0.02 -> 0.021 之间不得再出现 10× 悬崖跳变。
        var ratioAt02 = ctrlMag[2] / Math.Max(1e-9, ctrlMag[3]);
        Assert.True(ratioAt02 < 1.10, $"v2 在 cmdV=0.02->0.021 处出现跳变: ratio={ratioAt02:F3}");

        // v1 仍保留历史 |cmdV| <= 0.02 硬阶跃。
        var v1 = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 42,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV1 },
            Field = FieldParams.Default,
            Blocks = [],
        };
        double DiffV1(double v)
        {
            var ctx = Context(v1);
            using var backend = new MujocoPhysicsBackend(ctx);
            ctx.Us.V = v;
            ctx.Us.W = 0.2;
            ctx.Us.CmdV = v; // 对齐指令已收敛状态，跳过 accelK 首拍斜坡
            ctx.Us.CmdW = 0.2;
            for (var i = 0; i < 20; i++) backend.Step(MujocoModel.TickSeconds);
            var ctrl = MujocoNative.ReadCtrl(backend.ExposedModel, backend.ExposedData);
            return Math.Abs(ctrl[1] - ctrl[0]) / 2.0;
        }
        Assert.True(DiffV1(0.02) > DiffV1(0.021) * 5.0, "v1 必须保留历史 |cmdV|<=0.02 逻辑");

        // 4 航向极差 ≤ 0.05 rad/s。
        var rates = new[] { 0.0, 45.0, 90.0, 135.0 }.Select(d => MeasureSteadyYawRate(v2, d)).ToArray();
        var spread = rates.Max() - rates.Min();
        output.WriteLine($"v2 4-heading yaw=({string.Join(", ", rates.Select(r => r.ToString("F3")))}) spread={spread:F4}");
        Assert.All(rates, r => Assert.InRange(r, 2.0, 2.8));
        Assert.True(spread <= 0.05, $"4 航向偏航极差 {spread:F4} > 0.05 rad/s");
    }

    [Fact]
    public void BlockMuK_ControlsMujocoBlockPushDistanceMonotonically()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v2 = LoadV2();
        var d03 = MeasurePushDistance(v2, 0.3);
        var d05 = MeasurePushDistance(v2, 0.5);
        var d08 = MeasurePushDistance(v2, 0.8);
        output.WriteLine($"2s push distance: mu=0.3 -> {d03:F3}m, mu=0.5 -> {d05:F3}m, mu=0.8 -> {d08:F3}m");
        Assert.True(d05 >= 0.30, $"默认 BLOCK_MU_K=0.5 推块位移 {d05:F3}m < 0.30m");
        Assert.True(d03 > d05 && d05 > d08, $"期望推块位移随 BLOCK_MU_K 严格递减: {d03:F3} > {d05:F3} > {d08:F3}");
    }

    [Fact]
    public void SevenSeedV2Fsm_AllSeedsMountAndMajorityScoreRealBlock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseV2 = LoadV2();
        var seeds = new[] { 42, 1, 7, 13, 29, 99, 123 };
        var scoredCount = 0;
        foreach (var seed in seeds)
        {
            using var engine = MatchEngineHost.Create(baseV2 with { Seed = seed });
            engine.RunToEnd();
            var mounts = engine.Events.Events.Count(e => e.Kind == EventKind.Mount);
            var bs = engine.Events.Events.Count(e => e.Kind == EventKind.BlockScore);
            output.WriteLine($"seed={seed}: score={engine.Scores.Us}:{engine.Scores.Them}, mounts={mounts}, blockScores={bs}");
            Assert.True(mounts >= 2, $"seed={seed} 登台数 {mounts} < 2");
            if (seed == 42)
            {
                Assert.True(bs >= 1, $"seed=42 期望至少 1 次 BlockScore，实际 {bs}");
            }
            if (bs >= 1) scoredCount++;
        }
        // 注: seed=7 在现行 FSM 近台沿回中守卫下将两块推至距台沿 9-12 cm (y=2.98/0.79) 即停止推进；不改 FSM。
        Assert.True(scoredCount >= 5, $"7 种子中出分种子数 {scoredCount} < 5");
    }

    [Fact]
    public void Stress_Dual2027V3WithTwelveBlocksCornerCluster_StaysBelowCapacityLimits()
    {
        if (!OperatingSystem.IsWindows()) return;
        var blocks = new List<BlockSpec>(12);
        for (var i = 0; i < 12; i++)
        {
            var col = i % 4;
            var row = i / 4;
            blocks.Add(new BlockSpec
            {
                Kind = i < 8 ? BlockKind.Buff : BlockKind.Debuff,
                X = 2.40 + col * 0.16,
                Y = 2.40 + row * 0.16,
            });
        }
        var sc = WithStarts(WithPacks(LoadV2(), "2027-v3", "2027-v3") with { Blocks = blocks },
            (RoleNames.Us, new Pose2 { X = 2.15, Y = 2.15, Th = Math.PI / 4 }),
            (RoleNames.Them, new Pose2 { X = 2.15, Y = 2.75, Th = -Math.PI / 4 }));
        var ctx = Context(sc);
        var xml = MujocoModel.Generate(ctx).Xml;
        Assert.Contains("<size njmax=\"4000\" nconmax=\"1000\"/>", xml);

        using var backend = new MujocoPhysicsBackend(ctx);
        for (var i = 0; i < 100; i++)
        {
            ctx.Us.V = ctx.Us.Vehicle.MaxSpeed; ctx.Us.W = 0;
            ctx.Them.V = ctx.Them.Vehicle.MaxSpeed; ctx.Them.W = 0;
            backend.Step(MujocoModel.TickSeconds);
        }
        var (maxCon, maxEfc) = MujocoContacts.ReadContactPeakUsage(backend.ExposedData);
        output.WriteLine($"2x 2027-v3 + 12 blocks peak: MaxuseCon={maxCon}/1000, MaxuseEfc={maxEfc}/4000");
        Assert.InRange(maxCon, 1, 999);
        Assert.InRange(maxEfc, 1, 3999);
    }

    [Fact]
    public void RobotPairContact_2027V3VsGlb2026_NoCatapultLaunchOrWheelPinchFlip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseV2 = LoadV2() with { Blocks = [] };
        var usPackScenario = baseV2 with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(baseV2.Vehicles)
            {
                [RoleNames.Us] = baseV2.Vehicles[RoleNames.Us] with { CollisionPack = "2027-v3" },
            },
        };
        var encounters = new (string Label, Pose2 Us, Pose2 Them)[]
        {
            ("flank-pinch-1", new() { X = 1.90, Y = 2.25, Th = -Math.PI / 2 }, new() { X = 1.78, Y = 1.85, Th = 2.4 }),
            ("flank-pinch-2", new() { X = 2.70, Y = 2.08, Th = -Math.PI / 2 }, new() { X = 2.58, Y = 1.72, Th = 2.45 }),
        };
        var totalSeenWheelOpponent = 0;
        foreach (var (label, usStart, themStart) in encounters)
        {
            var ctx = Context(WithStarts(usPackScenario,
                (RoleNames.Us, usStart),
                (RoleNames.Them, themStart)));
            using var backend = new MujocoPhysicsBackend(ctx);
            var model = backend.ExposedModel;
            var usWheels = GeomIds(model, "wheel_geom_us_front_left", "wheel_geom_us_front_right",
                "wheel_geom_us_rear_left", "wheel_geom_us_rear_right");
            var themWheels = GeomIds(model, "wheel_geom_them_front_left", "wheel_geom_them_front_right",
                "wheel_geom_them_rear_left", "wheel_geom_them_rear_right");
            var allWheels = usWheels.Union(themWheels).ToHashSet();
            var usGeoms = GeomIds(model, Enumerable.Range(0, 9).Select(i => $"robot_hull_us_{i}").ToArray())
                .Union(usWheels).ToHashSet();
            var themGeoms = GeomIds(model, "robot_chassis_them", "robot_shovel_them")
                .Union(themWheels).ToHashSet();

            double maxThemZg = 0;
            double maxPenMm = 0;
            var flipped = false;
            var seenWheelOpponent = 0;
            for (var i = 0; i < 80; i++)
            {
                ctx.Us.V = ctx.Us.Vehicle.MaxSpeed;
                ctx.Us.W = 0.0;
                ctx.Them.V = 0.0;
                ctx.Them.W = 2.0;
                backend.Step(MujocoModel.TickSeconds);
                if (ctx.Them.ZG > maxThemZg) maxThemZg = ctx.Them.ZG;
                if (backend.IsFlipped(ctx.Them)) flipped = true;
                foreach (var c in MujocoContacts.ReadContacts(backend.ExposedData))
                {
                    maxPenMm = Math.Max(maxPenMm, -c.Dist * 1000.0);
                    var isRobotPair = (usGeoms.Contains(c.Geom0) && themGeoms.Contains(c.Geom1))
                        || (usGeoms.Contains(c.Geom1) && themGeoms.Contains(c.Geom0));
                    if (isRobotPair && (allWheels.Contains(c.Geom0) || allWheels.Contains(c.Geom1)))
                    {
                        seenWheelOpponent++;
                        Assert.Equal(WheelContactOptions.DefaultV2WheelOpponentSlide, c.F0, 6);
                        Assert.True(c.Solref0 >= WheelContactOptions.DefaultV2WheelOpponentSolrefTimeconst - 1e-9,
                            $"{label}: 轮-对手接触 solref[0] 过硬: {c.Solref0}");
                        Assert.True(c.Solref1 >= WheelContactOptions.DefaultV2WheelOpponentSolrefDampRatio - 1e-9,
                            $"{label}: 轮-对手接触 solref[1] 阻尼不足: {c.Solref1}");
                    }
                }
            }
            totalSeenWheelOpponent += seenWheelOpponent;
            output.WriteLine($"{label}: maxThemZg={maxThemZg:F4}m flipped={flipped} maxPen={maxPenMm:F2}mm wheelOppHits={seenWheelOpponent}");
            Assert.True(maxThemZg <= 0.14, $"{label}: glb-2026 被弹飞至 zG={maxThemZg:F4}m > 0.14m");
            Assert.False(flipped, $"{label}: glb-2026 被轮缝夹挤翻覆");
            Assert.True(maxPenMm <= 25.0, $"{label}: 碰撞穿透 {maxPenMm:F2}mm > 25.0mm");
        }
        Assert.True(totalSeenWheelOpponent > 0, "期望在侧向碰撞中检测到轮-对手接触并验证降摩擦/过阻尼生效");
    }
}
