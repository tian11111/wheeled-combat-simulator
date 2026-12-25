using System.Text.Json;
using Sim.Core;
using Sim.GodotShell;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

public sealed class RigDesktopSettingsTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "rigs"))
                && File.Exists(Path.Combine(dir.FullName, "replays", "seed-42.json")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("repo root not found");
    }

    [Fact]
    public void LegacyJson_OmitsRigPathKeys_AndRoundTripsDefaultUnchanged()
    {
        var json = ProtocolJson.Serialize(DesktopSettings.Default);
        Assert.DoesNotContain("usRigPath", json, StringComparison.Ordinal);
        Assert.DoesNotContain("themRigPath", json, StringComparison.Ordinal);

        var loaded = ProtocolJson.Deserialize<DesktopSettings>(json);
        Assert.Null(loaded.Vehicle.UsRigPath);
        Assert.Null(loaded.Vehicle.ThemRigPath);
        Assert.True(loaded.IsValid);
    }

    [Fact]
    public void MatchRelevantEqual_DetectsRigPathChanges()
    {
        var baseSettings = DesktopSettings.Default;
        var usRig = baseSettings with
        {
            Vehicle = baseSettings.Vehicle with { UsRigPath = "wheeled-combat-11" },
        };
        var themRig = baseSettings with
        {
            Vehicle = baseSettings.Vehicle with { ThemRigPath = "legacy-14" },
        };

        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(baseSettings, usRig));
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(baseSettings, themRig));
        Assert.False(DesktopSettingsDiff.MatchRelevantEqual(usRig, themRig));
        Assert.True(DesktopSettingsDiff.MatchRelevantEqual(usRig, usRig with
        {
            UiScale = 1.2,
            Window = new WindowSettings { Width = 1600, Height = 900, Mode = DisplayModes.Fullscreen },
        }));
    }

    [Fact]
    public void SettingsBundle_RoundTripsRigPaths()
    {
        var settings = DesktopSettings.Default with
        {
            Vehicle = DesktopSettings.Default.Vehicle with
            {
                UsRigPath = "wheeled-combat-11",
                ThemRigPath = "rigs/legacy-14.json",
            },
        };
        var bundle = SettingsBundle.Create(settings, null, null, null);
        var json = ProtocolJson.Serialize(bundle);
        var loaded = ProtocolJson.Deserialize<SettingsBundle>(json);

        Assert.Empty(loaded.Validate());
        Assert.Equal("wheeled-combat-11", loaded.Settings!.Vehicle.UsRigPath);
        Assert.Equal("rigs/legacy-14.json", loaded.Settings.Vehicle.ThemRigPath);
    }

    [Fact]
    public void ApplyRigOverrides_PreservesLegacyRoleWithoutRigPath()
    {
        var root = FindRepoRoot();
        var scenario = new Scenario
        {
            Seed = 7,
            Blocks = OfficialLayout.Blocks,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile { Id = "us", Sensors = SensorProfiles.Legacy14 },
                [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.Legacy14 },
            },
        };
        var settings = DesktopSettings.Default with
        {
            Vehicle = new VehicleSettings
            {
                SensorProfileId = SensorProfiles.Legacy14.Id,
                SensorDisabled = ["gF"],
                SensorOffsets = new Dictionary<string, SensorOffset> { ["uL"] = new(0.01, 0, 0, 0) },
                UsRigPath = "wheeled-combat-11",
            },
        };

        var afterVehicle = settings.ApplyVehicleOverrides(scenario);
        var afterRig = settings.ApplyRigOverrides(afterVehicle, root);

        Assert.Equal("rig:wheeled-combat-11", afterRig.Vehicles[RoleNames.Us].Sensors!.Id);
        Assert.NotNull(afterRig.Vehicles[RoleNames.Us].Camera);

        // Role without rig path must keep its legacy SensorOffsets/SensorDisabled untouched.
        var themSensors = afterRig.Vehicles[RoleNames.Them].Sensors!;
        Assert.Equal("custom:legacy14", themSensors.Id);
        Assert.True(themSensors.Channels.Single(c => c.Id == "gF").Disabled);
        Assert.Equal(0.15, themSensors.Channels.Single(c => c.Id == "uL").Forward, 6);
        Assert.Null(afterRig.Vehicles[RoleNames.Them].Camera);
    }

    [Fact]
    public void SensorRigDraft_CrudMirrorUndoRedoAndPythonConstants()
    {
        var rig = SensorRigDraft.LoadFromPreset(
            SensorProfiles.WheeledCombat11,
            new SimulatedCameraSpec
            {
                Preset = CameraPresets.MbriYolo8,
                MountForward = 0.09,
                MountLateral = 0.01,
                MountHeight = 0.13,
                MountYaw = 0.0,
                MountPitch = -0.2,
                Hardware = new Dictionary<string, JsonElement>
                {
                    ["device"] = JsonDocument.Parse("\"/dev/video0\"").RootElement.Clone(),
                },
            },
            id: "test-rig",
            name: "Test Rig");
        var draft = new SensorRigDraft(rig);

        // Add + uniqueness
        var id1 = draft.AddSensor(new SensorChannel
        {
            Id = "side_left",
            Label = "侧向·左",
            Type = SensorType.IrDistance,
            Forward = 0.05,
            Lateral = 0.08,
            Height = 0.06,
            Angle = 0.6,
            Range = 1.4,
            Fov = 0.4,
            Max = 1.2,
        });
        Assert.Equal("side_left", id1);
        var dupId = draft.AddSensor(new SensorChannel { Id = "side_left", Type = SensorType.Gray, Range = 0, Fov = 0, Max = 1000 });
        Assert.NotEqual(id1, dupId);

        // Mirror sensor
        var mirrorId = draft.MirrorSensor(id1);
        Assert.Equal("side_right", mirrorId);
        var mirrored = draft.FindSensor(mirrorId!)!;
        Assert.Equal(-0.08, mirrored.Lateral, 6);
        Assert.Equal(-0.6, mirrored.Angle, 6);

        // Rename updates logical ref
        draft.SetLogical("testAlias", LogicalSensorMap.FromChannel(id1));
        var renameRes = draft.RenameSensor(id1, "wing_left", updateLogicalRefs: true);
        Assert.True(renameRes.Ok);
        Assert.Equal("wing_left", draft.Current.Logical!["testAlias"].Channel);

        // Hardware metadata
        draft.SetSensorHardware("wing_left", new Dictionary<string, JsonElement>
        {
            ["bus"] = JsonDocument.Parse("\"gpio\"").RootElement.Clone(),
            ["pin"] = JsonDocument.Parse("17").RootElement.Clone(),
        });
        Assert.Equal(17, draft.FindSensor("wing_left")!.Hardware!["pin"].GetInt32());

        // Python constant export matches contract
        var py = draft.GeneratePythonConstants();
        Assert.Contains("RIG_ID = \"test-rig\"", py, StringComparison.Ordinal);
        Assert.Contains("SENSOR_IDS = (", py, StringComparison.Ordinal);
        Assert.Contains("class Sensors:", py, StringComparison.Ordinal);
        Assert.Contains("WING_LEFT = \"wing_left\"", py, StringComparison.Ordinal);
        Assert.Contains("SENSOR_HARDWARE = {", py, StringComparison.Ordinal);
        Assert.Contains("\"pin\": 17", py, StringComparison.Ordinal);
        Assert.Contains("CAMERA_MOUNT = {", py, StringComparison.Ordinal);
        Assert.Contains("\"mountPitch\": -0.2", py, StringComparison.Ordinal);

        // Undo / Redo + cap 64
        Assert.True(draft.Undo()); // undo hardware
        Assert.Null(draft.FindSensor("wing_left")!.Hardware);
        Assert.True(draft.Redo());
        Assert.NotNull(draft.FindSensor("wing_left")!.Hardware);

        for (var i = 0; i < 80; i++)
        {
            draft.SetMeta(name: $"Rig {i}");
        }
        Assert.Equal(SensorRigDraft.MaxHistory, draft.UndoCount);

        // Unit helpers
        Assert.Equal(125.0, SensorRigDraft.MetersToMm(0.125), 6);
        Assert.Equal(0.125, SensorRigDraft.MmToMeters(125.0), 6);
        Assert.Equal(90.0, SensorRigDraft.RadToDeg(Math.PI / 2), 6);
        Assert.Equal(-Math.PI / 2, SensorRigDraft.DegToRad(-90.0), 6);
        Assert.Equal(-Math.PI / 2, SensorRigDraft.NormAngle(1.5 * Math.PI), 6);
    }

    [Fact]
    public void DebugOverlayProjection_Uses5DoFCameraPose()
    {
        var snapshot = new Snapshot
        {
            Tick = 1,
            Robots = new Dictionary<string, RobotState>
            {
                [RoleNames.Us] = new RobotState
                {
                    X = 1.9,
                    Y = 1.9,
                    Th = 0.0,
                    OnPlatform = true,
                    Vehicle = new VehicleProfile
                    {
                        Camera = new SimulatedCameraSpec
                        {
                            Preset = CameraPresets.MbriYolo8,
                            MountForward = 0.10,
                            MountLateral = 0.05,
                            MountHeight = 0.20,
                            MountYaw = Math.PI / 2,
                            MountPitch = -0.4,
                            FovDeg = 80,
                            MaxRange = 2.0,
                        },
                    },
                },
                [RoleNames.Them] = new RobotState { X = 1.0, Y = 1.0, Th = 0.0, OnPlatform = true },
            },
            CameraFrames = new Dictionary<string, CameraFrame>
            {
                [RoleNames.Us] = new CameraFrame
                {
                    Sequence = 1,
                    Status = CameraFrame.StatusNoTarget,
                    FovDeg = 80,
                    MaxRange = 2.0,
                    FrameWidth = 320,
                    FrameHeight = 240,
                    Detections = [],
                },
            },
        };

        var overlay = DebugOverlayProjection.From(snapshot, 0.06);
        var cam = overlay.Us!.Camera!;
        Assert.Equal(2.00, cam.Origin.X, 6);
        Assert.Equal(1.95, cam.Origin.Z, 6);
        Assert.Equal(0.26, cam.Origin.Up, 6);
        Assert.True(cam.LeftBoundaryEnd.Up < cam.Origin.Up);
        // Facing +Y (left => Godot Z > origin.Z) due to MountYaw = +π/2.
        Assert.True(cam.LeftBoundaryEnd.Z > cam.Origin.Z);
        Assert.True(cam.RightBoundaryEnd.Z > cam.Origin.Z);
    }

    [Fact]
    public void ControllerPreflight_PopulatesCameraMountWhenCameraEnabled()
    {
        var obsOff = ControllerPreflight.BuildProbeObservation(
            new ControllerProfile { Mode = ControllerModes.External, ObservationMode = ObservationModes.Realistic });
        Assert.Null(obsOff.CameraMount);

        var obsOn = ControllerPreflight.BuildProbeObservation(
            new ControllerProfile
            {
                Mode = ControllerModes.External,
                ObservationMode = ObservationModes.Realistic,
                CameraPreset = CameraPresets.MbriYolo8,
            });
        Assert.NotNull(obsOn.CameraMount);
        Assert.Equal(CameraPresets.MbriYolo8, obsOn.CameraMount!.Preset);
        Assert.Equal(90.0, obsOn.CameraMount.FovDeg, 6);
        Assert.Equal(320, obsOn.CameraMount.FrameWidth);
        Assert.Equal(240, obsOn.CameraMount.FrameHeight);
    }
}
