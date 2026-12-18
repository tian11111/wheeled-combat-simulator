using System.Buffers.Binary;
using Sim.Core;
using Sim.GodotShell;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.Tests;

public class VehicleCollisionPackTests
{
    private static byte[] MakeBoxStl(float minX, float maxX, float minY, float maxY, float minZ, float maxZ)
    {
        (float x, float y, float z)[] v =
        [
            (minX, minY, minZ), (maxX, minY, minZ), (maxX, maxY, minZ), (minX, maxY, minZ),
            (minX, minY, maxZ), (maxX, minY, maxZ), (maxX, maxY, maxZ), (minX, maxY, maxZ),
        ];
        int[][] tris =
        [
            [0, 2, 1], [0, 3, 2], // -Z
            [4, 5, 6], [4, 6, 7], // +Z
            [0, 1, 5], [0, 5, 4], // -Y
            [2, 3, 7], [2, 7, 6], // +Y
            [0, 4, 7], [0, 7, 3], // -X
            [1, 2, 6], [1, 6, 5], // +X
        ];
        var bytes = new byte[84 + tris.Length * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80, 4), (uint)tris.Length);
        for (var i = 0; i < tris.Length; i++)
        {
            var offset = 84 + i * 50;
            void WriteVec(int slot, (float x, float y, float z) p)
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + slot * 4, 4), BitConverter.SingleToInt32Bits(p.x));
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + (slot + 1) * 4, 4), BitConverter.SingleToInt32Bits(p.y));
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + (slot + 2) * 4, 4), BitConverter.SingleToInt32Bits(p.z));
            }
            WriteVec(3, v[tris[i][0]]);
            WriteVec(6, v[tris[i][1]]);
            WriteVec(9, v[tris[i][2]]);
        }
        return bytes;
    }

    private static VehicleCollisionPackManifest SampleManifest() => new()
    {
        Id = "test-pack",
        Name = "测试车包",
        Hulls =
        [
            new CollisionHullSpec { Name = "chassis", File = "hull_chassis.stl", MassFraction = 1.0, Role = "chassis" },
        ],
        Wheels =
        [
            new WheelSpec { Name = "front_left", X = 0.07, Y = 0.11, Z = 0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
            new WheelSpec { Name = "front_right", X = 0.07, Y = -0.11, Z = 0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
            new WheelSpec { Name = "rear_left", X = -0.07, Y = 0.11, Z = 0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
            new WheelSpec { Name = "rear_right", X = -0.07, Y = -0.11, Z = 0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
        ],
        Ballast = new BallastSpec { X = 0, Y = 0, Z = -0.005, HalfSize = [0.05, 0.06, 0.002], Mass = 0.9 },
        Footprint2d = new Footprint2DSpec
        {
            Length = 0.20, Width = 0.22, Height = 0.08, FrontExtent = 0.12, RearExtent = 0.12, SideExtent = 0.125,
            CollisionRadius = 0.16, ShovelLength = 0.02, ShovelWidth = 0.20, ShovelHeight = 0.005,
            WheelBase = 0.14, TrackWidth = 0.22,
        },
        DefaultMass = 3.5,
    };

    private static Scenario LoadV2Scenario()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "scenarios", "wushu-ring-2026-mujoco-v2.json")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return ProtocolJson.Deserialize<Scenario>(
            File.ReadAllText(Path.Combine(dir!.FullName, "scenarios", "wushu-ring-2026-mujoco-v2.json")));
    }

    private static string CopyPackToTemp(string packId)
    {
        var source = VehiclePackLoader.ResolveDirectory(packId);
        var temp = Path.Combine(Path.GetTempPath(), $"vpack-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(temp, Path.GetFileName(file)), overwrite: true);
        }
        return temp;
    }

    [Fact]
    public void BinaryStlReader_ParsesBoxEdgesAndRejectsCorruptStreams()
    {
        var stlBytes = MakeBoxStl(-0.1f, 0.12f, -0.08f, 0.08f, -0.02f, 0.06f);
        var parsed = BinaryStlReader.Parse(stlBytes);
        Assert.Equal(12, parsed.Triangles.Length);
        Assert.Equal(-0.1f, parsed.Bounds.MinX, 5);
        Assert.Equal(0.12f, parsed.Bounds.MaxX, 5);
        Assert.Equal(-0.02f, parsed.Bounds.MinZ, 5);
        Assert.Equal(0.06f, parsed.Bounds.MaxZ, 5);

        // 长方体恰好有 12 条 90° 锐边 (6 个面的对角线被过滤)。
        var edges = BinaryStlReader.ExtractWireframeEdges(parsed, creaseAngleDeg: 18.0, maxEdges: 100);
        Assert.Equal(12, edges.Count);

        Assert.Throws<InvalidDataException>(() => BinaryStlReader.Parse(new byte[10]));
        var truncated = stlBytes[..^1];
        Assert.Throws<InvalidDataException>(() => BinaryStlReader.Parse(truncated));

        var zeroTris = new byte[84];
        Assert.Throws<InvalidDataException>(() => BinaryStlReader.Parse(zeroTris));

        var nanBytes = (byte[])stlBytes.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(nanBytes.AsSpan(84 + 3 * 4, 4), BitConverter.SingleToInt32Bits(float.NaN));
        Assert.Throws<InvalidDataException>(() => BinaryStlReader.Parse(nanBytes));
    }

    [Fact]
    public void ManifestValidation_RejectsInvalidPathsSlotsBoundsAndTooManyHulls()
    {
        var valid = SampleManifest();
        Assert.Empty(valid.Validate());

        Assert.NotEmpty((valid with { Hulls = [] }).Validate());
        var seventeen = Enumerable.Range(0, 17)
            .Select(i => new CollisionHullSpec { Name = $"h{i}", File = $"hull_{i}.stl", MassFraction = 1 })
            .ToList();
        Assert.NotEmpty((valid with { Hulls = seventeen }).Validate());
        Assert.NotEmpty((valid with { Hulls = [valid.Hulls[0] with { File = "../escape.stl" }] }).Validate());
        foreach (var unsafeFile in new[] { "hull_a&b.stl", "hull_\"x\".stl", "hull_<x>.stl", "hull_'x'.stl", "hull\n.stl" })
        {
            Assert.NotEmpty((valid with { Hulls = [valid.Hulls[0] with { File = unsafeFile }] }).Validate());
        }
        Assert.NotEmpty((valid with { Wheels = valid.Wheels.Take(3).ToList() }).Validate());
        Assert.NotEmpty((valid with { Wheels = [valid.Wheels[0] with { Radius = 0.002 }, .. valid.Wheels.Skip(1)] }).Validate());
        Assert.NotEmpty((valid with { Ballast = valid.Ballast with { HalfSize = [0.05, 0.06] } }).Validate());
        Assert.NotEmpty((valid with { Motor = new MotorSpec { StallTorque = 1.72, NoLoadSpeed = 0 } }).Validate());
        Assert.NotEmpty((valid with { VisualGlb = "../outside.glb" }).Validate());
    }

    [Fact]
    public void BuiltInPacks_DiscoverAndLoadCleanlyWithPositiveClearance()
    {
        var discovered = VehiclePackHost.DiscoverBuiltInPacks();
        var ids = discovered.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("v2-real", ids);
        Assert.Contains("wedge-low", ids);
        Assert.Contains("scoop-wide", ids);

        foreach (var id in new[] { "v2-real", "wedge-low", "scoop-wide" })
        {
            var pack = VehiclePackLoader.Load(id);
            Assert.NotEmpty(pack.Hulls);
            var minHullZ = pack.Hulls.Min(h => (double)h.Parsed.Bounds.MinZ);
            var wheelBottomZ = pack.Manifest.ComputeWheelBottomZ();
            Assert.True(minHullZ - wheelBottomZ >= VehicleCollisionPackConstants.RecommendedMinClearanceMeters,
                $"{id} clearance below 1mm: {(minHullZ - wheelBottomZ) * 1000:0.2} mm");
        }
    }

    [Fact]
    public void AsymmetricMujocoMatch_CompilesRunsCleanlyAndHasDistinctHashes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseScenario = LoadV2Scenario();
        var usWedge = baseScenario with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
            {
                [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = "wedge-low" },
                [RoleNames.Them] = baseScenario.Vehicles[RoleNames.Them] with { CollisionPack = "scoop-wide" },
            },
        };
        var swapped = baseScenario with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
            {
                [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = "scoop-wide" },
                [RoleNames.Them] = baseScenario.Vehicles[RoleNames.Them] with { CollisionPack = "wedge-low" },
            },
        };

        using var defaultEngine = MatchEngineHost.Create(baseScenario);
        using var asymEngine = MatchEngineHost.Create(usWedge);
        using var swapEngine = MatchEngineHost.Create(swapped);

        var defaultSha = defaultEngine.BuildReplayHeader().PhysicsModelSha256;
        var asymSha = asymEngine.BuildReplayHeader().PhysicsModelSha256;
        var swapSha = swapEngine.BuildReplayHeader().PhysicsModelSha256;

        Assert.NotEqual(defaultSha, asymSha);
        Assert.NotEqual(asymSha, swapSha);

        asymEngine.Arm();
        for (var i = 0; i < 200 && !asymEngine.Done; i++)
        {
            var snap = asymEngine.Tick();
            Assert.True(double.IsFinite(snap.Robots[RoleNames.Us].X));
            Assert.True(double.IsFinite(snap.Robots[RoleNames.Them].X));
            Assert.NotNull(snap.PhysicsPoses);
        }
    }

    [Fact]
    public void MixedMatchup_OnePackOneDefaultV2_AndMotorOverrideWork()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = CopyPackToTemp("wedge-low");
        try
        {
            var baseScenario = LoadV2Scenario();
            var mixed = baseScenario with
            {
                Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
                {
                    [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = "wedge-low" },
                },
            };
            using var mixedEngine = MatchEngineHost.Create(mixed);
            mixedEngine.Arm();
            for (var i = 0; i < 60 && !mixedEngine.Done; i++)
            {
                var snap = mixedEngine.Tick();
                Assert.True(double.IsFinite(snap.Robots[RoleNames.Us].X));
            }

            // 自定义电机参数改写必须反映到 ModelSha256。
            var manifestPath = Path.Combine(temp, VehicleCollisionPackConstants.ManifestFileName);
            var manifest = ProtocolJson.Deserialize<VehicleCollisionPackManifest>(File.ReadAllText(manifestPath)) with
            {
                Motor = new MotorSpec { StallTorque = 2.4, NoLoadSpeed = 16.0 },
            };
            File.WriteAllText(manifestPath, ProtocolJson.Serialize(manifest));
            var customMotorScenario = baseScenario with
            {
                Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
                {
                    [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = temp },
                },
            };
            using var motorEngine = MatchEngineHost.Create(customMotorScenario);
            Assert.NotEqual(mixedEngine.BuildReplayHeader().PhysicsModelSha256,
                motorEngine.BuildReplayHeader().PhysicsModelSha256);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ProbeRay3D_HitsCustomCollisionPackHulls()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenario = LoadV2Scenario() with
        {
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 1.5, Y = 1.9, Th = 0 },
                    [RoleNames.Them] = new() { X = 1.95, Y = 1.9, Th = Math.PI },
                },
            },
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = LoadV2Scenario().Vehicles[RoleNames.Us] with { CollisionPack = "wedge-low" },
                [RoleNames.Them] = LoadV2Scenario().Vehicles[RoleNames.Them] with { CollisionPack = "scoop-wide" },
            },
        };
        var prepared = VehiclePackHost.PrepareScenario(scenario, out _);
        var field = new FieldModel(prepared.Field);
        var usRobot = new RobotRuntime
        {
            Role = RoleNames.Us, Name = "我方", X = 1.5, Y = 1.9, Th = 0,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Us]),
            R = prepared.Vehicles[RoleNames.Us].CollisionRadius,
        };
        var themRobot = new RobotRuntime
        {
            Role = RoleNames.Them, Name = "对手", X = 1.95, Y = 1.9, Th = Math.PI,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Them]),
            R = prepared.Vehicles[RoleNames.Them].CollisionRadius,
        };
        var ctx = new PhysicsBackendContext(prepared, field, SimParameters.FromDictionary(prepared.Parameters),
            usRobot, themRobot, [], new EventBus(), 0, 0);
        using var backend = new MujocoPhysicsBackend(ctx);

        var hit = backend.ProbeRay(new ProbeQuery
        {
            Robot = usRobot,
            X = usRobot.X + 0.17,
            Y = usRobot.Y,
            Z = usRobot.ZG + 0.04,
            Angle = 0.0,
            HalfFov = 0.35,
            Range = 1.2,
            IncludeEdge = false,
            IncludeFence = true,
            Planar = false,
        });
        Assert.NotNull(hit);
        Assert.Same(themRobot, hit!.Obj);
    }

    [Fact]
    public void ReplayIntegrity_RejectsStlTamperingAndMissingPackWithoutSilentFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = CopyPackToTemp("wedge-low");
        try
        {
            var baseScenario = LoadV2Scenario();
            var scenario = baseScenario with
            {
                Field = baseScenario.Field with { MatchDuration = 1.0 },
                Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
                {
                    [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = temp },
                },
            };

            ReplayFile replay;
            using (var engine = MatchEngineHost.Create(scenario))
            {
                engine.Arm();
                while (!engine.Done) engine.Tick();
                replay = new ReplayFile
                {
                    Scenario = scenario,
                    Header = engine.BuildReplayHeader(),
                    Ticks = engine.TickIndex,
                    FinalScores = engine.Scores,
                    DoneReason = "done",
                    EventFingerprints = [],
                };
            }

            using (var ok = MatchEngineHost.CreateForReplay(replay))
            {
                Assert.NotNull(ok);
            }

            // 改动单个 STL 字节 => 必须因 ModelSha256 失配被 CreateForReplay 拒绝。
            var wedgeStl = Path.Combine(temp, "hull_wedge.stl");
            var stl = File.ReadAllBytes(wedgeStl);
            stl[^1] ^= 0x01;
            File.WriteAllBytes(wedgeStl, stl);
            var mismatch = Assert.Throws<InvalidOperationException>(() => MatchEngineHost.CreateForReplay(replay));
            Assert.Contains("identity mismatch", mismatch.Message);

            // 删除包目录 => 绝不静默回退默认车, 直接报 FileNotFoundException。
            Directory.Delete(temp, recursive: true);
            Assert.Throws<FileNotFoundException>(() => MatchEngineHost.CreateForReplay(replay));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Fact]
    public void ShovelLengthZero_InManifest_ProjectsSafelyAndStartsEngine()
    {
        var temp = CopyPackToTemp("wedge-low");
        try
        {
            var manifestPath = Path.Combine(temp, VehicleCollisionPackConstants.ManifestFileName);
            var manifest = ProtocolJson.Deserialize<VehicleCollisionPackManifest>(File.ReadAllText(manifestPath));
            var zeroShovel = manifest with
            {
                Footprint2d = manifest.Footprint2d with { ShovelLength = 0.0 },
            };
            Assert.Empty(zeroShovel.Validate());
            File.WriteAllText(manifestPath, ProtocolJson.Serialize(zeroShovel));

            var scenario = new Scenario
            {
                Seed = 42,
                Blocks = OfficialLayout.Blocks,
                Vehicles = new Dictionary<string, VehicleProfile>
                {
                    [RoleNames.Us] = VehicleProfile.Default with { CollisionPack = temp },
                    [RoleNames.Them] = VehicleProfile.Default,
                },
            };
            var prepared = VehiclePackHost.PrepareScenario(scenario, out _);
            Assert.Empty(prepared.Validate());
            Assert.True(prepared.Vehicles[RoleNames.Us].ShovelLength > 0);

            using var engine = MatchEngineHost.Create(scenario);
            engine.Arm();
            engine.Tick();
            Assert.Equal(1, engine.TickIndex);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Fact]
    public void VehiclePackLoader_RejectsOversizedStlFileBeforeReading()
    {
        var temp = CopyPackToTemp("wedge-low");
        try
        {
            var wedgeStl = Path.Combine(temp, "hull_wedge.stl");
            File.WriteAllBytes(wedgeStl, new byte[VehicleCollisionPackConstants.MaxStlFileBytes + 1]);
            var ex = Assert.Throws<InvalidDataException>(() => VehiclePackLoader.Load(temp));
            Assert.Contains("file limit", ex.Message);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Fact]
    public void MixedV1AndPack_KeepsDefaultV1RoleIsotropic()
    {
        if (!OperatingSystem.IsWindows()) return;
        var v1Scenario = new Scenario
        {
            Seed = 42,
            Blocks = OfficialLayout.Blocks,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV1 },
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = VehicleProfile.Default with { CollisionPack = "wedge-low" },
                [RoleNames.Them] = VehicleProfile.Default,
            },
        };
        var prepared = VehiclePackHost.PrepareScenario(v1Scenario, out _);
        var field = new FieldModel(prepared.Field);
        var usRobot = new RobotRuntime
        {
            Role = RoleNames.Us, Name = "我方", X = 1.5, Y = 1.5, Th = 0,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Us]),
            R = prepared.Vehicles[RoleNames.Us].CollisionRadius,
        };
        var themRobot = new RobotRuntime
        {
            Role = RoleNames.Them, Name = "对手", X = 2.0, Y = 1.5, Th = Math.PI,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Them]),
            R = prepared.Vehicles[RoleNames.Them].CollisionRadius,
        };
        var ctx = new PhysicsBackendContext(prepared, field, SimParameters.FromDictionary(prepared.Parameters),
            usRobot, themRobot, [], new EventBus(), 0, 0);
        var generated = MujocoModel.GenerateDetailed(ctx);
        Assert.True(generated.Us.UseAnisotropicWheelContact);
        Assert.False(generated.Them.UseAnisotropicWheelContact);

        using var engine = MatchEngineHost.Create(v1Scenario);
        engine.Arm();
        for (var i = 0; i < 20 && !engine.Done; i++)
        {
            engine.Tick();
        }
        Assert.Equal(20, engine.TickIndex);
    }

    [Fact]
    public void ScoopWide_AppliesDefaultMassOnV2Scenario_AndRespectsExplicitOverride()
    {
        var baseScenario = LoadV2Scenario();
        var baselineMass = baseScenario with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
            {
                [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = "scoop-wide" },
            },
        };
        var prepared = VehiclePackHost.PrepareScenario(baselineMass, out _);
        Assert.Equal(4.2, prepared.Vehicles[RoleNames.Us].Mass, 6);

        var explicitMass = baseScenario with
        {
            Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles)
            {
                [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { Mass = 5.0, CollisionPack = "scoop-wide" },
            },
        };
        var preparedOverride = VehiclePackHost.PrepareScenario(explicitMass, out _);
        Assert.Equal(5.0, preparedOverride.Vehicles[RoleNames.Us].Mass, 6);
    }

    [Fact]
    public void Legacy2D_ProjectsFootprintAndEmitsNotice()
    {
        var legacy = new Scenario
        {
            Seed = 42,
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = VehicleProfile.Default with { CollisionPack = "wedge-low" },
                [RoleNames.Them] = VehicleProfile.Default with { CollisionPack = "scoop-wide" },
            },
        };
        var prepared = VehiclePackHost.PrepareScenario(legacy, out var notices);
        Assert.Single(notices);
        Assert.Contains("Legacy 2D", notices[0]);
        Assert.Equal(0.168, prepared.Vehicles[RoleNames.Us].FrontExtent, 6);
        Assert.Equal(4.2, prepared.Vehicles[RoleNames.Them].Mass, 6);

        using var engine = MatchEngineHost.Create(legacy);
        engine.Arm();
        for (var i = 0; i < 40 && !engine.Done; i++)
        {
            engine.Tick();
        }
        Assert.Equal(40, engine.TickIndex);
    }

    [Fact]
    public void DesktopSettings_AppliesCollisionPackOverridesOnlyWhenSpecified()
    {
        var baseScenario = LoadV2Scenario();
        Assert.Same(baseScenario, DesktopSettings.Default.ApplyCollisionPackOverrides(baseScenario));

        var overridden = DesktopSettings.Default with
        {
            Vehicle = new VehicleSettings { UsCollisionPack = "wedge-low", ThemCollisionPack = "scoop-wide" },
        };
        var updated = overridden.ApplyCollisionPackOverrides(baseScenario);
        Assert.Equal("wedge-low", updated.Vehicles[RoleNames.Us].CollisionPack);
        Assert.Equal("scoop-wide", updated.Vehicles[RoleNames.Them].CollisionPack);
    }
}
