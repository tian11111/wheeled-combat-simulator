using System.Text.Json;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

public class VehicleRigTests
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
    public void BuiltInRigTemplates_LoadValidateAndMatchBuiltInProfiles()
    {
        var root = FindRepoRoot();
        var builtins = VehicleRigHost.DiscoverBuiltins(root);
        Assert.Contains(builtins, b => b.Id == "wheeled-combat-11");
        Assert.Contains(builtins, b => b.Id == "legacy-14");

        var wc = VehicleRigHost.Load("wheeled-combat-11", root);
        Assert.Equal(VehicleRigConstants.SchemaV1, wc.Schema);
        Assert.Equal(SensorProfiles.WheeledCombat11.Channels.Count, wc.Sensors.Count);
        for (var i = 0; i < wc.Sensors.Count; i++)
        {
            var expected = SensorProfiles.WheeledCombat11.Channels[i];
            var actual = wc.Sensors[i];
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Type, actual.Type);
            Assert.Equal(expected.Forward, actual.Forward, 6);
            Assert.Equal(expected.Lateral, actual.Lateral, 6);
            Assert.Equal(expected.Height, actual.Height);
            Assert.Equal(expected.Angle, actual.Angle, 6);
            Assert.Equal(expected.Range, actual.Range, 6);
            Assert.Equal(expected.Fov, actual.Fov, 6);
        }
        Assert.NotNull(wc.Camera);
        Assert.True(wc.Camera!.Enabled);
        Assert.True(wc.Logical!["r"].IsNull);
        Assert.Equal("gray_front", wc.Logical["gF"].Channel);

        var leg = VehicleRigHost.Load("legacy-14", root);
        Assert.Equal(SensorProfiles.Legacy14.Channels.Count, leg.Sensors.Count);
        Assert.Null(leg.ToCameraSpec());
    }

    [Fact]
    public void VehicleRig_HardwareMetadataRoundTrips_AndDefaultChannelOmitsHardware()
    {
        var defaultCh = new SensorChannel { Id = "plain", Type = SensorType.Gray, Range = 0, Fov = 0, Max = 1000 };
        Assert.DoesNotContain("\"hardware\"", ProtocolJson.Serialize(defaultCh));

        var rig = new VehicleRig
        {
            Id = "hw-test",
            Name = "Hardware Test",
            Sensors =
            [
                new SensorChannel
                {
                    Id = "ir_l",
                    Label = "Left IR",
                    Type = SensorType.Digital,
                    Forward = 0.08,
                    Lateral = 0.07,
                    Height = 0.05,
                    Angle = 0.5,
                    Range = 1.5,
                    Fov = 0.4,
                    Max = 1,
                    Hardware = new Dictionary<string, JsonElement>
                    {
                        ["bus"] = JsonDocument.Parse("\"gpio\"").RootElement.Clone(),
                        ["pin"] = JsonDocument.Parse("17").RootElement.Clone(),
                    },
                },
            ],
            Camera = new VehicleRigCamera
            {
                Enabled = true,
                Preset = CameraPresets.MbriYolo8,
                MountForward = 0.1,
                MountLateral = 0.01,
                MountHeight = 0.13,
                MountYaw = 0.0,
                MountPitch = -0.2,
                Hardware = new Dictionary<string, JsonElement>
                {
                    ["device"] = JsonDocument.Parse("\"/dev/video0\"").RootElement.Clone(),
                },
            },
        };
        Assert.Empty(rig.Validate());

        var roundTrip = VehicleRig.FromJson(rig.ToJson());
        Assert.Equal("gpio", roundTrip.Sensors[0].Hardware!["bus"].GetString());
        Assert.Equal(17, roundTrip.Sensors[0].Hardware!["pin"].GetInt32());
        Assert.Equal("/dev/video0", roundTrip.Camera!.Hardware!["device"].GetString());

        var tmp = Path.Combine(Path.GetTempPath(), $"rig-test-{Guid.NewGuid():N}.json");
        try
        {
            VehicleRigHost.Save(rig, tmp);
            var loaded = VehicleRigHost.Load(tmp);
            Assert.Equal("hw-test", loaded.Id);
            Assert.Equal(17, loaded.Sensors[0].Hardware!["pin"].GetInt32());
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void VehicleRig_ValidationRejectsInvalidSpecsAndAllowsCameraOnly()
    {
        var empty = new VehicleRig { Id = "empty", Name = "Empty" };
        Assert.NotEmpty(empty.Validate());

        var camOnly = new VehicleRig
        {
            Id = "cam-only",
            Name = "Cam Only",
            Camera = new VehicleRigCamera { Enabled = true, Preset = CameraPresets.MbriYolo8 },
        };
        Assert.Empty(camOnly.Validate());
        Assert.Null(camOnly.ToSensorProfile());
        Assert.NotNull(camOnly.ToCameraSpec());

        var dup = new VehicleRig
        {
            Id = "dup",
            Name = "Dup",
            Sensors =
            [
                new SensorChannel { Id = "s1", Type = SensorType.Gray, Range = 0, Fov = 0, Max = 1000 },
                new SensorChannel { Id = "s1", Type = SensorType.Gray, Range = 0, Fov = 0, Max = 1000 },
            ],
        };
        Assert.Contains(dup.Validate(), e => e.Contains("duplicate sensor id"));

        var badCam = new SimulatedCameraSpec { Preset = CameraPresets.MbriYolo8, MountPitch = 2.5 };
        Assert.Contains(badCam.Validate(), e => e.Contains("mountPitch"));
    }

    [Fact]
    public void SimulatedCamera5DoF_YawPitchAndVerticalBlindSpotWorkAccurately()
    {
        var field = new FieldModel(new FieldParams());
        var vehicle = VehicleProfile.Default;
        var cx = 1.9;
        var cy = 1.9;
        var self = new RobotRuntime { Role = RoleNames.Us, Name = "Us", X = cx, Y = cy, Th = 0, ZG = 0.06, Vehicle = vehicle };
        var opponent = new RobotRuntime { Role = RoleNames.Them, Name = "Them", X = cx - 1.0, Y = cy, Th = 0, ZG = 0.06, Vehicle = vehicle };
        var frontBlock = new BlockRuntime { Kind = BlockKind.Buff, Name = "Buff", X = cx + 0.8, Y = cy, R = 0.075 };
        var leftBlock = new BlockRuntime { Kind = BlockKind.Debuff, Name = "Debuff", X = cx, Y = cy + 0.8, R = 0.075 };

        // 1. Yaw +90 deg (left): sees leftBlock near center, misses frontBlock.
        var yawLeftSpec = new SimulatedCameraSpec
        {
            Preset = CameraPresets.IdealPinhole,
            MountForward = 0.0,
            MountLateral = 0.0,
            MountHeight = 0.12,
            MountYaw = Math.PI / 2,
            MountPitch = 0.0,
            FovDeg = 70,
            MaxRange = 2.5,
        };
        var camYawLeft = new SimulatedCameraRuntime(seed: 1, isUs: true, tickSeconds: 0.05, yawLeftSpec, vehicle);
        camYawLeft.Update(0, 0.0, self, opponent, [frontBlock, leftBlock], field);
        var yawFrame = camYawLeft.CurrentFrame(0.0);
        Assert.Single(yawFrame.Detections, d => d.Label == "debuff");
        Assert.InRange(yawFrame.Detections.Single(d => d.Label == "debuff").OffsetX, -0.05, 0.05);

        // 2. Pitch steeply upward (+55 deg): ground-level block at 0.8m falls below vertical FOV -> blind spot!
        var pitchUpSpec = yawLeftSpec with { MountYaw = 0.0, MountPitch = 55.0 * Math.PI / 180.0 };
        var camPitchUp = new SimulatedCameraRuntime(seed: 1, isUs: true, tickSeconds: 0.05, pitchUpSpec, vehicle);
        camPitchUp.Update(0, 0.0, self, opponent, [frontBlock], field);
        Assert.Empty(camPitchUp.CurrentFrame(0.0).Detections);

        // 3. High camera pitched steeply downward (-70 deg): sees close block at 0.18m, misses far block at 1.1m.
        var closeBlock = new BlockRuntime { Kind = BlockKind.Buff, Name = "Close", X = cx + 0.18, Y = cy, R = 0.075 };
        var farBlock = new BlockRuntime { Kind = BlockKind.Buff, Name = "Far", X = cx + 1.1, Y = cy, R = 0.075 };
        var pitchDownSpec = yawLeftSpec with
        {
            MountHeight = 0.40,
            MountYaw = 0.0,
            MountPitch = -70.0 * Math.PI / 180.0,
            FovDeg = 60,
        };
        var camPitchDown = new SimulatedCameraRuntime(seed: 1, isUs: true, tickSeconds: 0.05, pitchDownSpec, vehicle);
        camPitchDown.Update(0, 0.0, self, opponent, [closeBlock, farBlock], field);
        var downFrame = camPitchDown.CurrentFrame(0.0);
        Assert.Single(downFrame.Detections);
        Assert.True(downFrame.Detections[0].EstimatedRange < 0.8);

        // 4. Pitch down sign check: target below lens moves upward toward center (smaller offset_y) when pitched down.
        var levelSpec = yawLeftSpec with { MountHeight = 0.25, MountYaw = 0.0, MountPitch = 0.0, FovDeg = 80 };
        var slightDownSpec = levelSpec with { MountPitch = -0.25 };
        var camLevel = new SimulatedCameraRuntime(seed: 1, isUs: true, tickSeconds: 0.05, levelSpec, vehicle);
        var camSlightDown = new SimulatedCameraRuntime(seed: 1, isUs: true, tickSeconds: 0.05, slightDownSpec, vehicle);
        camLevel.Update(0, 0.0, self, opponent, [frontBlock], field);
        camSlightDown.Update(0, 0.0, self, opponent, [frontBlock], field);
        var offYLevel = camLevel.CurrentFrame(0.0).Detections[0].OffsetY;
        var offYDown = camSlightDown.CurrentFrame(0.0).Detections[0].OffsetY;
        Assert.True(offYDown < offYLevel, $"Expected pitching down to move target up in frame: level={offYLevel}, down={offYDown}");
    }

    [Fact]
    public void MatchEngine_PopulatesCameraMountOnlyWhenCameraEnabled()
    {
        var baseScenario = new Scenario
        {
            Id = "wushu-ring-2026",
            Seed = 7,
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>
            {
                [RoleNames.Us] = new VehicleProfile { Id = "us", Sensors = SensorProfiles.WheeledCombat11 },
                [RoleNames.Them] = new VehicleProfile { Id = "them", Sensors = SensorProfiles.WheeledCombat11 },
            },
        };
        var engineOff = MatchEngineHost.Create(baseScenario);
        var obsOff = engineOff.BuildObservation(engineOff.Us);
        Assert.Null(obsOff.CameraMount);
        Assert.DoesNotContain("\"cameraMount\"", ProtocolJson.Serialize(obsOff));

        var rig = VehicleRigHost.Load("wheeled-combat-11", FindRepoRoot());
        var riggedScenario = VehicleRigHost.ApplyRig(baseScenario, RoleNames.Us, rig);
        var engineOn = MatchEngineHost.Create(riggedScenario);
        var obsOn = engineOn.BuildObservation(engineOn.Us);
        Assert.NotNull(obsOn.CameraMount);
        Assert.Equal(rig.Camera!.Preset, obsOn.CameraMount!.Preset);
        Assert.Equal(rig.Camera.MountForward!.Value, obsOn.CameraMount.MountForward, 6);
        Assert.Equal(rig.Camera.MountPitch!.Value, obsOn.CameraMount.MountPitch, 6);
        Assert.Equal(rig.Sensors.Count, obsOn.RawSensors!.Count);
        Assert.All(rig.Sensors, s => Assert.Contains(s.Id, obsOn.RawSensors.Keys));
        Assert.Null(engineOn.BuildObservation(engineOn.Them).CameraMount);
    }

    [Fact]
    public void SimulatedCamera_LegacyMountForwardOnly_HasPose3DFalse()
    {
        var spec = new SimulatedCameraSpec { Preset = CameraPresets.MbriYolo8, MountForward = 0.08 };
        var cfg = SimulatedCameraDefaults.Resolve(spec, VehicleProfile.Default);
        Assert.False(cfg.HasPose3D);
        Assert.Equal(0.08, cfg.MountForward, 6);
    }
}
