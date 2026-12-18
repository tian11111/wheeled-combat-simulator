using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;
using Xunit;

namespace Sim.Tests;

public sealed class Pack3DomainRandomizationTests
{
    private static Scenario LegacyScenario(long seed = 42) => new()
    {
        Id = "wushu-ring-2026",
        Seed = seed,
        Blocks = OfficialLayout.Blocks,
        Vehicles = new Dictionary<string, VehicleProfile>
        {
            [RoleNames.Us] = new VehicleProfile
            {
                Id = "us",
                Sensors = SensorProfiles.WheeledCombat11,
                Camera = new SimulatedCameraSpec { Preset = CameraPresets.MbriYolo8 },
            },
            [RoleNames.Them] = new VehicleProfile
            {
                Id = "them",
                Sensors = SensorProfiles.WheeledCombat11,
            },
        },
    };

    private static Scenario MujocoV2Scenario(long seed = 42) => new()
    {
        Id = "wushu-ring-2026",
        Seed = seed,
        Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
        Blocks = OfficialLayout.Blocks,
        Vehicles = new Dictionary<string, VehicleProfile>
        {
            [RoleNames.Us] = new VehicleProfile { Id = "us", Mass = 3.5, MaxSpeed = 0.408, Sensors = SensorProfiles.WheeledCombat11 },
            [RoleNames.Them] = new VehicleProfile { Id = "them", Mass = 3.5, MaxSpeed = 0.408, Sensors = SensorProfiles.WheeledCombat11 },
        },
    };

    [Fact]
    public void PresetOff_ReturnsExactSameScenarioReferenceAndNullSummary()
    {
        var sc = LegacyScenario();
        var (derived, summary) = DomainRandomizer.Apply(sc, DomainRandomizationPresets.Off, seed: 42, matchIndex: 0);
        Assert.Same(sc, derived);
        Assert.Null(summary);
    }

    [Fact]
    public void MildAndHeavy_AreDeterministicPerSeedAndIndexAndStayWithinStartZone()
    {
        var sc = LegacyScenario();
        var (d1, s1) = DomainRandomizer.Apply(sc, DomainRandomizationPresets.Mild, seed: 42, matchIndex: 0);
        var (d2, s2) = DomainRandomizer.Apply(sc, DomainRandomizationPresets.Mild, seed: 42, matchIndex: 0);
        var (d3, s3) = DomainRandomizer.Apply(sc, DomainRandomizationPresets.Mild, seed: 42, matchIndex: 1);

        Assert.NotNull(s1);
        Assert.Equal(ProtocolJson.Serialize(d1), ProtocolJson.Serialize(d2));
        Assert.Equal(ProtocolJson.Serialize(s1), ProtocolJson.Serialize(s2));
        Assert.NotEqual(ProtocolJson.Serialize(d1), ProtocolJson.Serialize(d3));

        // Perturbed starts stay strictly inside declared StartZones.
        foreach (var role in new[] { RoleNames.Us, RoleNames.Them })
        {
            var zone = sc.Field.StartZones[role];
            var pose = d1.Field.Starts[role];
            Assert.InRange(pose.X, zone.MinX, zone.MaxX);
            Assert.InRange(pose.Y, zone.MinY, zone.MaxY);
        }

        // Camera degradation scales applied for us (enabled) and not added for them (disabled).
        Assert.NotNull(d1.Vehicles[RoleNames.Us].Camera);
        Assert.Null(d1.Vehicles[RoleNames.Them].Camera);
        Assert.True(s1!.Applied.ContainsKey("us.cameraDropRateScale"));
        Assert.False(s1.Applied.ContainsKey("them.cameraDropRateScale"));

        // Heavy validates cleanly too.
        var (heavy, sHeavy) = DomainRandomizer.Apply(sc, DomainRandomizationPresets.Heavy, seed: 99, matchIndex: 3);
        Assert.Empty(heavy.Validate());
        Assert.Equal(DomainRandomizationPresets.Heavy, sHeavy!.Preset);
    }

    [Fact]
    public void CustomJsonConfig_LoadsAndRejectsInvalidRanges()
    {
        var goodPath = Path.Combine(Path.GetTempPath(), $"dr-good-{Guid.NewGuid():N}.json");
        var badPath = Path.Combine(Path.GetTempPath(), $"dr-bad-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(goodPath, """
            {
              "preset": "custom",
              "maxSpeedScale": { "min": 0.95, "max": 1.05 },
              "turnBias": { "min": -0.12, "max": 0.12 },
              "cmdLatencyMaxTicks": 2
            }
            """);
            var cfg = DomainRandomizer.LoadConfigFile(goodPath);
            var (derived, summary) = DomainRandomizer.Apply(LegacyScenario(), cfg, seed: 7, matchIndex: 0);
            Assert.Empty(derived.Validate());
            Assert.Equal("custom", summary!.Preset);
            Assert.InRange(derived.Vehicles[RoleNames.Us].TurnBias!.Value, -0.12, 0.12);

            File.WriteAllText(badPath, """
            {
              "preset": "custom",
              "maxSpeedScale": { "min": 1.2, "max": 0.8 }
            }
            """);
            Assert.Throws<InvalidDataException>(() => DomainRandomizer.LoadConfigFile(badPath));
        }
        finally
        {
            if (File.Exists(goodPath)) File.Delete(goodPath);
            if (File.Exists(badPath)) File.Delete(badPath);
        }
    }

    [Fact]
    public void MujocoV2_TurnBiasZeroStandstillAndCurvesWhenDriving()
    {
        var baseSc = MujocoV2Scenario(seed: 5) with
        {
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 1.9, Y = 1.9, Th = 0.0 },
                    [RoleNames.Them] = new() { X = 2.85, Y = 3.5, Th = Math.PI / 2 },
                },
            },
            Blocks = [],
        };
        var biasedSc = baseSc with
        {
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = baseSc.Vehicles[RoleNames.Us] with { TurnBias = 0.45 },
                [RoleNames.Them] = baseSc.Vehicles[RoleNames.Them],
            },
        };

        using var cleanEngine = MatchEngineHost.Create(baseSc);
        using var biasedEngine = MatchEngineHost.Create(biasedSc);
        cleanEngine.Arm();
        biasedEngine.Arm();

        // Zero-command standstill: TurnBias must produce zero heading difference.
        for (var i = 0; i < 20; i++)
        {
            cleanEngine.Tick(RobotAction.Zero, RobotAction.Zero);
            biasedEngine.Tick(RobotAction.Zero, RobotAction.Zero);
        }
        Assert.Equal(cleanEngine.Us.Th, biasedEngine.Us.Th, 6);

        // Straight forward drive: TurnBias > 0 curves heading positively relative to clean baseline.
        for (var i = 0; i < 25; i++)
        {
            cleanEngine.Tick(new RobotAction { V = 0.4, W = 0.0 }, RobotAction.Zero);
            biasedEngine.Tick(new RobotAction { V = 0.4, W = 0.0 }, RobotAction.Zero);
        }
        Assert.True(biasedEngine.Us.Th - cleanEngine.Us.Th > 0.08,
            $"Expected MuJoCo TurnBias heading drift > 0.08 rad, got {biasedEngine.Us.Th - cleanEngine.Us.Th:F4}");
    }

    [Fact]
    public void MujocoV2_DrFrictionScalesAlterModelHashAndReplayReproducesBitIdentically()
    {
        var baseSc = MujocoV2Scenario(seed: 42);
        var (drSc, drSummary) = DomainRandomizer.Apply(baseSc, DomainRandomizationPresets.Mild, seed: 42, matchIndex: 2);
        Assert.NotNull(drSc.Physics?.WheelSlideFrictionScale);
        Assert.NotNull(drSc.Physics?.WheelLateralFrictionScale);

        string baseHash;
        using (var baseEngine = MatchEngineHost.Create(baseSc))
        {
            baseHash = baseEngine.BuildReplayHeader().PhysicsModelSha256!;
        }

        // Run a short DR match on MuJoCo v2 and build a ReplayFile.
        ReplayFile replay;
        using (var drEngine = MatchEngineHost.Create(drSc))
        {
            drEngine.DomainRandomization = drSummary;
            var drHash = drEngine.BuildReplayHeader().PhysicsModelSha256!;
            Assert.NotEqual(baseHash, drHash);

            drEngine.Arm();
            for (var i = 0; i < 120 && !drEngine.Done; i++)
            {
                drEngine.Tick();
            }

            replay = new ReplayFile
            {
                Scenario = drSc,
                Header = drEngine.BuildReplayHeader(),
                Ticks = drEngine.TickIndex,
                FinalScores = drEngine.Scores,
                EventFingerprints = drEngine.Events.Events
                    .Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}")
                    .ToList(),
            };
        }

        // Round-trip through JSON and replay via MatchEngineHost.CreateForReplay (must match PhysicsModelSha256!).
        var json = ProtocolJson.Serialize(replay);
        var loaded = ProtocolJson.Deserialize<ReplayFile>(json)!;
        Assert.NotNull(loaded.Header.DomainRandomization);
        Assert.Equal(DomainRandomizationPresets.Mild, loaded.Header.DomainRandomization!.Preset);

        using var checkEngine = MatchEngineHost.CreateForReplay(loaded);
        checkEngine.Arm();
        for (var i = 0; i < loaded.Ticks && !checkEngine.Done; i++)
        {
            checkEngine.Tick();
        }
        var replayedFingerprints = checkEngine.Events.Events
            .Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}")
            .ToList();

        Assert.Equal(loaded.FinalScores, checkEngine.Scores);
        Assert.Equal(loaded.EventFingerprints, replayedFingerprints);
    }
}
