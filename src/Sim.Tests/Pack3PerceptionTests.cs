using System.Text.Json;
using Sim.Core;
using Sim.Protocol;
using Xunit;

namespace Sim.Tests;

public sealed class Pack3PerceptionTests
{
    private static Scenario BaseOfficialScenario(long seed = 42) => new()
    {
        Id = "wushu-ring-2026",
        Seed = seed,
        Blocks = OfficialLayout.Blocks,
        Vehicles = new Dictionary<string, VehicleProfile>
        {
            [RoleNames.Us] = new VehicleProfile { Id = "us", Sensors = SensorProfiles.WheeledCombat11 },
            [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.WheeledCombat11 },
        },
    };

    [Fact]
    public void DefaultPrivilegedMode_WireFormatOmitsAllNewOptionalFields()
    {
        using var engine = new MatchEngine(BaseOfficialScenario());
        var obs = engine.BuildObservation(engine.Us);
        Assert.Empty(obs.Validate());

        var obsJson = ProtocolJson.Serialize(obs);
        using (var doc = JsonDocument.Parse(obsJson))
        {
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("observationMode", out _));
            Assert.False(root.TryGetProperty("camera", out _));
            Assert.False(root.TryGetProperty("localMotion", out _));
            Assert.True(root.TryGetProperty("opponent", out _));
            Assert.True(root.TryGetProperty("objects", out _));
            var robot = root.GetProperty("robot");
            Assert.True(robot.TryGetProperty("x", out _));
            Assert.True(robot.TryGetProperty("y", out _));
            Assert.True(robot.TryGetProperty("th", out _));
            Assert.True(robot.TryGetProperty("onPlatform", out _));
            Assert.True(robot.TryGetProperty("hang", out _));
        }

        var snapJson = ProtocolJson.Serialize(engine.BuildSnapshot());
        using (var doc = JsonDocument.Parse(snapJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("cameraFrames", out _));
            Assert.False(doc.RootElement.TryGetProperty("localMotions", out _));
        }

        var headerJson = ProtocolJson.Serialize(engine.BuildReplayHeader());
        using (var doc = JsonDocument.Parse(headerJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("observationModes", out _));
            Assert.False(doc.RootElement.TryGetProperty("domainRandomization", out _));
        }
    }

    [Fact]
    public void RealisticMode_StrictlyStripsAllPrivilegedFieldsPerRole()
    {
        var sc = BaseOfficialScenario();
        sc.Vehicles[RoleNames.Us] = sc.Vehicles[RoleNames.Us] with
        {
            ObservationMode = ObservationModes.Realistic,
            Camera = new SimulatedCameraSpec { Preset = CameraPresets.IdealPinhole },
            LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdomImu },
        };

        using var engine = new MatchEngine(sc);
        var usObs = engine.BuildObservation(engine.Us);
        var themObs = engine.BuildObservation(engine.Them);

        Assert.Empty(usObs.Validate());
        Assert.Empty(themObs.Validate());

        var usJson = ProtocolJson.Serialize(usObs);
        using (var doc = JsonDocument.Parse(usJson))
        {
            var root = doc.RootElement;
            Assert.Equal("realistic", root.GetProperty("observationMode").GetString());
            Assert.False(root.TryGetProperty("opponent", out _), "realistic obs must strip opponent");
            Assert.False(root.TryGetProperty("objects", out _), "realistic obs must strip objects");
            Assert.True(root.TryGetProperty("rawSensors", out _));
            Assert.True(root.TryGetProperty("sensorLayout", out _));
            Assert.True(root.TryGetProperty("camera", out _));
            Assert.True(root.TryGetProperty("localMotion", out _));

            var robot = root.GetProperty("robot");
            foreach (var forbidden in new[] { "x", "y", "th", "v", "w", "onPlatform", "hang", "state", "action" })
            {
                Assert.False(robot.TryGetProperty(forbidden, out _), $"realistic obs robot must strip '{forbidden}'");
            }
            Assert.True(robot.TryGetProperty("vehicle", out _));
        }

        // Them stays privileged in per-role isolation.
        Assert.NotNull(themObs.Opponent);
        Assert.NotNull(themObs.Objects);
        Assert.NotNull(themObs.Robot.X);
        Assert.Null(themObs.ObservationMode);

        var header = engine.BuildReplayHeader();
        Assert.NotNull(header.ObservationModes);
        Assert.Equal(ObservationModes.Realistic, header.ObservationModes![RoleNames.Us]);
        Assert.Equal(ObservationModes.Privileged, header.ObservationModes[RoleNames.Them]);
        Assert.Empty(header.Validate());
    }

    [Fact]
    public void SimulatedCamera_OffsetSignFovAnd2DOcclusionByBlockAndOpponent()
    {
        // Place us at platform center facing +X (th = 0).
        // Front block at (2.4, 1.9) occludes far block directly behind it at (2.9, 1.9).
        // Right block at (2.4, 1.55) => negative bearing => positive offset_x (right of image).
        // Left block at (2.4, 2.25) => positive bearing => negative offset_x (left of image).
        // Behind block at (1.2, 1.9) => outside FOV.
        var field = FieldParams.Default with
        {
            Starts = new Dictionary<string, Pose2>
            {
                [RoleNames.Us] = new() { X = 1.9, Y = 1.9, Th = 0.0 },
                [RoleNames.Them] = new() { X = 1.0, Y = 1.0, Th = Math.PI },
            },
        };
        var sc = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 7,
            Field = field,
            Blocks =
            [
                new BlockSpec { Kind = BlockKind.Buff, X = 2.4, Y = 1.9 },   // near center
                new BlockSpec { Kind = BlockKind.Debuff, X = 2.9, Y = 1.9 }, // occluded behind near center
                new BlockSpec { Kind = BlockKind.Buff, X = 2.4, Y = 1.55 },  // right of heading
                new BlockSpec { Kind = BlockKind.Debuff, X = 2.4, Y = 2.25 },// left of heading
                new BlockSpec { Kind = BlockKind.Buff, X = 1.2, Y = 1.9 },   // behind robot
            ],
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile
                {
                    Id = "us",
                    Sensors = SensorProfiles.WheeledCombat11,
                    Camera = new SimulatedCameraSpec { Preset = CameraPresets.IdealPinhole, DetectOpponent = false },
                },
                [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.WheeledCombat11 },
            },
        };

        using var engine = new MatchEngine(sc);
        var frame = engine.BuildObservation(engine.Us).Camera;
        Assert.NotNull(frame);
        Assert.Equal(CameraFrame.StatusTarget, frame!.Status);
        // Should see exactly 3 blocks: near center, right, left (far behind near is occluded; rear block out of FOV).
        Assert.Equal(3, frame.DetectionCount);
        Assert.Contains(frame.Detections, d => d.Label == "buff" && Math.Abs(d.OffsetX) < 0.05);
        Assert.Contains(frame.Detections, d => d.Label == "buff" && d.OffsetX > 0.3);
        Assert.Contains(frame.Detections, d => d.Label == "debuff" && d.OffsetX < -0.3);

        // Opponent occludes a block directly behind it even when DetectOpponent == false.
        var occField = FieldParams.Default with
        {
            Starts = new Dictionary<string, Pose2>
            {
                [RoleNames.Us] = new() { X = 1.2, Y = 1.9, Th = 0.0 },
                [RoleNames.Them] = new() { X = 1.9, Y = 1.9, Th = Math.PI },
            },
        };
        var occSc = sc with
        {
            Field = occField,
            Blocks = [new BlockSpec { Kind = BlockKind.Buff, X = 2.5, Y = 1.9 }],
        };
        using var occEngine = new MatchEngine(occSc);
        var occFrame = occEngine.BuildObservation(occEngine.Us).Camera!;
        Assert.Equal(CameraFrame.StatusNoTarget, occFrame.Status);
        Assert.Equal(0, occFrame.DetectionCount);
    }

    [Fact]
    public void SimulatedCamera_LatencyPipelineAndStaleTimingAreDeterministic()
    {
        var sc = BaseOfficialScenario(seed: 19);
        sc.Vehicles[RoleNames.Us] = sc.Vehicles[RoleNames.Us] with
        {
            Camera = new SimulatedCameraSpec { Preset = CameraPresets.MbriYolo8 }, // latencyTicks = 2, fps = 8
        };

        using var engine = new MatchEngine(sc);
        // Before tick 2, latencyTicks=2 means no frame has been delivered yet => stale.
        var initial = engine.BuildObservation(engine.Us).Camera!;
        Assert.Equal(CameraFrame.StatusStale, initial.Status);

        engine.Arm();
        engine.Tick(); // SimStepIndex = 1
        Assert.Equal(CameraFrame.StatusStale, engine.BuildObservation(engine.Us).Camera!.Status);

        engine.Tick(); // SimStepIndex = 2 => tick-0 capture delivered!
        var delivered = engine.BuildObservation(engine.Us).Camera!;
        Assert.NotEqual(CameraFrame.StatusStale, delivered.Status);
        Assert.Equal(0, delivered.Sequence);
        Assert.True(delivered.AgeMs >= 99.0 && delivered.AgeMs <= 101.0, $"Expected ~100ms age, got {delivered.AgeMs}");

        // Snapshot carries matching CameraFrames.
        var snap = engine.BuildSnapshot();
        Assert.NotNull(snap.CameraFrames);
        Assert.True(snap.CameraFrames!.ContainsKey(RoleNames.Us));
        Assert.False(snap.CameraFrames.ContainsKey(RoleNames.Them));
    }

    [Fact]
    public void EnablingSimulatedCameraAndLocalMotion_DoesNotShiftMulberry32Baseline()
    {
        var baseSc = BaseOfficialScenario(seed: 42);
        var augSc = BaseOfficialScenario(seed: 42);
        augSc.Vehicles[RoleNames.Us] = augSc.Vehicles[RoleNames.Us] with
        {
            Camera = new SimulatedCameraSpec { Preset = CameraPresets.MbriYolo8 },
            LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdomImu },
        };
        augSc.Vehicles[RoleNames.Them] = augSc.Vehicles[RoleNames.Them] with
        {
            Camera = new SimulatedCameraSpec { Preset = CameraPresets.FastCam15 },
            LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdom },
        };

        using var e1 = new MatchEngine(baseSc);
        using var e2 = new MatchEngine(augSc);
        e1.Arm();
        e2.Arm();
        for (var i = 0; i < 400 && !e1.Done && !e2.Done; i++)
        {
            e1.Tick();
            e2.Tick();
        }

        Assert.Equal(e1.Scores, e2.Scores);
        Assert.Equal(e1.Events.Events.Count, e2.Events.Events.Count);
        for (var i = 0; i < e1.Events.Events.Count; i++)
        {
            Assert.Equal(e1.Events.Events[i].Msg, e2.Events.Events[i].Msg);
            Assert.Equal(e1.Events.Events[i].Tick, e2.Events.Events[i].Tick);
        }
    }

    [Fact]
    public void MbriWithSimulatedCamera_DisclosesSimulatedCameraVisionTag()
    {
        var field = new FieldParams
        {
            MatchDuration = 40,
            Starts = new Dictionary<string, Pose2>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = new() { X = 1.9, Y = 1.2, Th = -Math.PI / 2 },
                [RoleNames.Them] = new() { X = 2.85, Y = 3.5, Th = Math.PI / 2 },
            },
        };
        var sc = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 42,
            Field = field,
            Blocks =
            [
                new BlockSpec { Kind = BlockKind.Buff, X = 1.9, Y = 0.95 },
                new BlockSpec { Kind = BlockKind.Buff, X = 2.5, Y = 2.6 },
                new BlockSpec { Kind = BlockKind.Debuff, X = 1.0, Y = 2.9 },
            ],
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile
                {
                    Id = "mbri-cam",
                    Controller = VehicleControllers.Mbri,
                    Camera = new SimulatedCameraSpec { Preset = CameraPresets.IdealPinhole },
                },
                [RoleNames.Them] = new VehicleProfile { Id = "them" },
            },
        };

        using var engine = new MatchEngine(sc);
        engine.Arm();
        for (var i = 0; i < 600 && !engine.Done; i++)
        {
            engine.Tick();
        }

        var disclosure = engine.Events.Events.FirstOrDefault(e => e.Msg.Contains("[mbri] 视觉输入披露"));
        Assert.NotNull(disclosure);
        Assert.Contains("确定性模拟车载相机", disclosure!.Msg);
        Assert.Contains(engine.Events.Events, e => e.Msg.Contains("[mbri-hunt]", StringComparison.Ordinal));
    }

    [Fact]
    public void LocalMotion_StartsAtZeroRelativeOriginAndResetsOnRestart()
    {
        var sc = BaseOfficialScenario(seed: 11);
        sc.Vehicles[RoleNames.Us] = sc.Vehicles[RoleNames.Us] with
        {
            LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdomImu },
        };
        sc.Vehicles[RoleNames.Them] = sc.Vehicles[RoleNames.Them] with
        {
            LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdom },
        };

        using var engine = new MatchEngine(sc);
        // Spawn is at (0.95, 0.3, -pi/2), yet localMotion MUST start at (0, 0, 0) without leaking global coords.
        var us0 = engine.BuildObservation(engine.Us).LocalMotion!;
        var them0 = engine.BuildObservation(engine.Them).LocalMotion!;
        Assert.Equal(0, us0.OdomX);
        Assert.Equal(0, us0.OdomY);
        Assert.Equal(0, us0.OdomTh);
        Assert.Equal(0, us0.YawDelta);
        Assert.NotNull(us0.GyroZ);
        Assert.Null(them0.GyroZ);
        Assert.Null(them0.YawDelta);

        engine.Arm();
        for (var i = 0; i < 40; i++)
        {
            engine.Tick(new RobotAction { V = 0.5, W = 0.4 }, null);
        }
        var moved = engine.BuildObservation(engine.Us).LocalMotion!;
        Assert.True(Math.Abs(moved.OdomX) + Math.Abs(moved.OdomY) > 0.1);
        Assert.True(Math.Abs(moved.YawDelta!.Value) > 0.1);

        // Referee restart re-anchors relative odometry & gyro delta to (0, 0, 0).
        Assert.True(engine.RestartRobot(RoleNames.Us));
        var resetView = engine.BuildObservation(engine.Us).LocalMotion!;
        Assert.Equal(0, resetView.OdomX);
        Assert.Equal(0, resetView.OdomY);
        Assert.Equal(0, resetView.OdomTh);
        Assert.Equal(0, resetView.YawDelta);
    }

    [Fact]
    public void TurnBiasAndSensorBiases_ZeroStandstillDriftAndDeterministicEffect()
    {
        var field = FieldParams.Default with
        {
            Starts = new Dictionary<string, Pose2>
            {
                [RoleNames.Us] = new() { X = 1.9, Y = 1.9, Th = 0.0 },
                [RoleNames.Them] = new() { X = 2.85, Y = 3.5, Th = Math.PI / 2 },
            },
        };
        var sc = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 3,
            Field = field,
            Blocks = [],
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile
                {
                    Id = "biased",
                    Sensors = SensorProfiles.WheeledCombat11,
                    TurnBias = 0.35,
                    GrayBias = -120,
                    IrBias = 0.12,
                },
                [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.WheeledCombat11 },
            },
        };

        using var engine = new MatchEngine(sc);
        engine.Arm();

        // Standstill (v=0, w=0): TurnBias must cause ZERO heading drift.
        for (var i = 0; i < 20; i++)
        {
            engine.Tick(RobotAction.Zero, RobotAction.Zero);
        }
        Assert.Equal(0.0, engine.Us.Th, 10);

        // Straight forward command (v=0.8, w=0): TurnBias > 0 curves heading positively.
        for (var i = 0; i < 20; i++)
        {
            engine.Tick(new RobotAction { V = 0.8, W = 0.0 }, RobotAction.Zero);
        }
        Assert.True(engine.Us.Th > 0.15, $"Expected positive heading drift from TurnBias, got {engine.Us.Th}");

        // Compare GrayBias=-120 against unbiased baseline on same pose.
        var unbiasedSc = sc with
        {
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = sc.Vehicles[RoleNames.Us] with { GrayBias = null, IrBias = null, TurnBias = null },
                [RoleNames.Them] = sc.Vehicles[RoleNames.Them],
            },
        };
        using var eBiased = new MatchEngine(sc);
        using var eClean = new MatchEngine(unbiasedSc);
        var gBiased = eBiased.Us.RawSens["gray_front"];
        var gClean = eClean.Us.RawSens["gray_front"];
        Assert.True(gBiased < gClean - 50, $"Expected GrayBias=-120 to reduce gray reading ({gBiased} vs {gClean})");
    }
}
