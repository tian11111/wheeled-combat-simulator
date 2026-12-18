using Sim.Core;
using Sim.GodotShell;
using Sim.Hosting;
using Sim.Protocol;
using Xunit;

namespace Sim.Tests;

public sealed class Pack3DesktopTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Sim.Cli", "Sim.Cli.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot locate repository root.");
    }

    [Fact]
    public void DesktopSettings_PerceptionAndDrValidationAndDiff()
    {
        var def = DesktopSettings.Default;
        Assert.Empty(def.Validate());
        Assert.True(DesktopSettingsDiff.MatchRelevantEqual(def, def with
        {
            DomainRandomizationPreset = DomainRandomizationPresets.Off,
            UsController = def.UsController with
            {
                ObservationMode = ObservationModes.Privileged,
                CameraPreset = CameraPresets.Off,
                LocalMotionMode = LocalMotionModes.None,
            },
        }));

        var changedObs = def with { UsController = def.UsController with { ObservationMode = ObservationModes.Realistic } };
        var changedCam = def with { UsController = def.UsController with { CameraPreset = CameraPresets.MbriYolo8 } };
        var changedOdom = def with { UsController = def.UsController with { LocalMotionMode = LocalMotionModes.WheelOdomImu } };
        var changedDr = def with { DomainRandomizationPreset = DomainRandomizationPresets.Mild };
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(def, changedObs));
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(def, changedCam));
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(def, changedOdom));
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(def, changedDr));

        var invalid = def with
        {
            DomainRandomizationPreset = "wild",
            UsController = def.UsController with
            {
                ObservationMode = "xray",
                CameraPreset = "stereo",
                LocalMotionMode = "gps",
            },
        };
        var errors = invalid.Validate().ToList();
        Assert.Equal(4, errors.Count);
        foreach (var err in errors)
        {
            var cn = SettingsValidationMessages.Localize(err);
            Assert.False(cn.StartsWith("settings:", StringComparison.Ordinal), $"Unlocalized error: {err}");
        }
    }

    [Fact]
    public void ControllerPreflight_BuildsRealisticProbeAndHandshakesRealisticExampleController()
    {
        var profile = new ControllerProfile
        {
            Mode = ControllerModes.External,
            Command = "python -X utf8 controllers/realistic_example_controller.py",
            TimeoutMs = 2000,
            ObservationMode = ObservationModes.Realistic,
            CameraPreset = CameraPresets.MbriYolo8,
            LocalMotionMode = LocalMotionModes.WheelOdomImu,
        };

        var probe = ControllerPreflight.BuildProbeObservation(profile, RoleNames.Us);
        Assert.Empty(probe.Validate());
        Assert.Equal(ObservationModes.Realistic, probe.ObservationMode);
        Assert.Null(probe.Opponent);
        Assert.Null(probe.Objects);
        Assert.Null(probe.Robot.X);
        Assert.NotNull(probe.Camera);
        Assert.NotNull(probe.LocalMotion);

        var res = ControllerPreflight.Run(profile, RoleNames.Us, RepoRoot());
        Assert.True(res.Ok, $"Preflight failed: {res.Message}");
    }

    [Fact]
    public void DebugOverlayProjection_ProjectsCameraFrustumDetectionsAndLocalMotion()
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
            Seed = 42,
            Field = field,
            Blocks = [new BlockSpec { Kind = BlockKind.Buff, X = 2.5, Y = 1.9 }],
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile
                {
                    Id = "us",
                    Sensors = SensorProfiles.WheeledCombat11,
                    Camera = new SimulatedCameraSpec { Preset = CameraPresets.IdealPinhole },
                    LocalMotion = new LocalMotionSpec { Mode = LocalMotionModes.WheelOdomImu },
                },
                [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.WheeledCombat11 },
            },
        };

        using var engine = new MatchEngine(sc);
        var frame = DebugOverlayProjection.From(engine.BuildSnapshot());
        Assert.NotNull(frame.Us?.Camera);
        Assert.Null(frame.Them?.Camera);
        Assert.Equal(13, frame.Us!.Camera!.ArcPoints.Count);
        Assert.Single(frame.Us.Camera.Detections);
        Assert.Equal("buff", frame.Us.Camera.Detections[0].Label);
        Assert.NotNull(frame.Us.LocalMotion);

        var bbcode = DebugOverlayProjection.FormatChannelTableBbcode(frame);
        Assert.Contains("CAM", bbcode);
        Assert.Contains("buff(", bbcode);
        Assert.Contains("ODOM", bbcode);
        Assert.Contains("imuΔ=", bbcode);
    }

    [Fact]
    public void DesktopFastReplay_WithRealisticCameraAndDr_ProducesReplayableFile()
    {
        var settings = DesktopSettings.Default with
        {
            DomainRandomizationPreset = DomainRandomizationPresets.Mild,
            UsController = new ControllerProfile
            {
                Mode = ControllerModes.External,
                Command = "python -X utf8 controllers/realistic_example_controller.py",
                TimeoutMs = 1000,
                ObservationMode = ObservationModes.Realistic,
                CameraPreset = CameraPresets.MbriYolo8,
                LocalMotionMode = LocalMotionModes.WheelOdom,
            },
            ThemController = new ControllerProfile { Mode = ControllerModes.Guardian },
        };

        var baseScenario = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 42,
            Field = FieldParams.Default with { MatchDuration = 10 },
            Blocks = OfficialLayout.Blocks,
        };
        var configured = settings.ApplyPerceptionSelection(settings.ApplyControllerSelection(baseScenario));
        var derived = settings.ApplyDomainRandomization(configured, out var drSummary);
        Assert.NotNull(drSummary);

        var assignment = ControllerWiring.Resolve(
            derived, settings.UsController, settings.ThemController,
            usPreflight: new ControllerPreflightResult(true, "ok"), themPreflight: null);
        var outcome = DesktopFastReplay.RunDeterministic(
            derived, assignment, repoRoot: RepoRoot(), domainRandomization: drSummary);

        Assert.Equal(0, outcome.UsFaults);
        Assert.Equal(0, outcome.ThemFaults);
        Assert.Equal("mild", outcome.Replay.Header.DomainRandomization?.Preset);
        Assert.Equal("realistic", outcome.Replay.Header.ObservationModes?[RoleNames.Us]);

        using var checkEngine = MatchEngineHost.CreateForReplay(outcome.Replay);
        Assert.NotNull(checkEngine);
    }
}
