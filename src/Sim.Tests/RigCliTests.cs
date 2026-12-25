using System.Text.Json;
using Sim.Cli;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

[Collection("cli-console")]
public sealed class RigCliTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Sim.Cli", "Sim.Cli.csproj"))
                && Directory.Exists(Path.Combine(dir.FullName, "rigs")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot locate repository root.");
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string[] args, string? stdin = null)
    {
        var prevIn = Console.In;
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var inReader = new StringReader(stdin ?? "");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        if (stdin is not null)
        {
            Console.SetIn(inReader);
        }
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            var code = Program.Main(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetIn(prevIn);
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public void PerceptionCliOptions_AppliesRigUsAndRigThem()
    {
        var opts = new PerceptionCliOptions
        {
            RigUs = "wheeled-combat-11",
            RigThem = "legacy-14",
        };
        Assert.Null(opts.ValidateAndResolve(out var dr));
        Assert.Null(dr);

        var applied = opts.ApplyPerceptionOverrides(Program.DefaultScenario());
        var us = applied.Vehicles[RoleNames.Us];
        var them = applied.Vehicles[RoleNames.Them];

        Assert.Equal("rig:wheeled-combat-11", us.Sensors!.Id);
        Assert.Equal(11, us.Sensors.Channels.Count);
        Assert.NotNull(us.Camera);
        Assert.Equal(CameraPresets.MbriYolo8, us.Camera!.Preset);

        Assert.Equal("rig:legacy-14", them.Sensors!.Id);
        Assert.Equal(14, them.Sensors.Channels.Count);
        Assert.Null(them.Camera);
    }

    [Fact]
    public void PerceptionCliOptions_InvalidRigPathFailsFast()
    {
        var missing = new PerceptionCliOptions { RigUs = "does-not-exist-rig" };
        var missingErr = missing.ValidateAndResolve(out _);
        Assert.NotNull(missingErr);
        Assert.Contains("--rig-us", missingErr, StringComparison.Ordinal);

        var tmp = Path.Combine(Path.GetTempPath(), $"bad-rig-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmp, "{\"schema\":\"wrong\",\"id\":\"x\",\"name\":\"X\",\"sensors\":[]}");
            var invalid = new PerceptionCliOptions { RigThem = tmp };
            var invalidErr = invalid.ValidateAndResolve(out _);
            Assert.NotNull(invalidErr);
            Assert.Contains("--rig-them", invalidErr, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void PerceptionCliOptions_ExplicitCameraOverridesRigCamera()
    {
        var opts = new PerceptionCliOptions
        {
            RigUs = "wheeled-combat-11",
            CameraUs = CameraPresets.IdealPinhole,
        };
        Assert.Null(opts.ValidateAndResolve(out _));

        var applied = opts.ApplyPerceptionOverrides(Program.DefaultScenario());
        var us = applied.Vehicles[RoleNames.Us];
        Assert.Equal("rig:wheeled-combat-11", us.Sensors!.Id);
        Assert.Equal(11, us.Sensors.Channels.Count);
        Assert.NotNull(us.Camera);
        Assert.Equal(CameraPresets.IdealPinhole, us.Camera!.Preset);

        var offOpts = new PerceptionCliOptions
        {
            RigUs = "wheeled-combat-11",
            CameraUs = CameraPresets.Off,
        };
        Assert.Null(offOpts.ValidateAndResolve(out _));
        var appliedOff = offOpts.ApplyPerceptionOverrides(Program.DefaultScenario());
        Assert.Equal(11, appliedOff.Vehicles[RoleNames.Us].Sensors!.Channels.Count);
        Assert.Null(appliedOff.Vehicles[RoleNames.Us].Camera);
    }

    [Fact]
    public void Match_WithRigUs_PopulatesCameraMountAndRawSensorsMatchingRig()
    {
        var root = RepoRoot();
        var rig = VehicleRigHost.Load("wheeled-combat-11", root);
        var opts = new PerceptionCliOptions { RigUs = "wheeled-combat-11", RigThem = "legacy-14" };
        Assert.Null(opts.ValidateAndResolve(out _));

        var scenario = opts.ApplyPerceptionOverrides(Program.DefaultScenario());
        using var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        _ = engine.Tick(null, null);

        var obsUs = engine.BuildObservation(engine.Us);
        Assert.NotNull(obsUs.CameraMount);
        Assert.Equal(rig.Camera!.Preset, obsUs.CameraMount!.Preset);
        Assert.Equal(rig.Camera.MountForward!.Value, obsUs.CameraMount.MountForward, 6);
        Assert.Equal(rig.Camera.MountPitch!.Value, obsUs.CameraMount.MountPitch, 6);
        Assert.NotNull(obsUs.RawSensors);
        Assert.Equal(rig.Sensors.Select(s => s.Id).OrderBy(x => x), obsUs.RawSensors!.Keys.OrderBy(x => x));

        var obsThem = engine.BuildObservation(engine.Them);
        Assert.Null(obsThem.CameraMount);
        Assert.Equal(14, obsThem.RawSensors!.Count);

        var (code, stdout, stderr) = RunCli([
            "match", "--seed", "42", "--duration", "2",
            "--rig-us", "wheeled-combat-11",
            "--rig-them", "legacy-14",
        ]);
        Assert.True(code == 0, $"match failed: {stderr}");
        Assert.Contains("seed=42", stdout, StringComparison.Ordinal);

        var (badCode, _, badErr) = RunCli([
            "batch", "--seed", "42", "--duration", "2",
            "--rig-us", "missing-rig-id",
        ]);
        Assert.Equal(2, badCode);
        Assert.Contains("--rig-us", badErr, StringComparison.Ordinal);
    }

    [Fact]
    public void RlEnv_WithRigUs_RunsAndRejectsInvalidRig()
    {
        var scenarioPath = Path.Combine(RepoRoot(), "scenarios", "wushu-ring-2026-mujoco.json");
        var requests = string.Join('\n',
            "{\"op\":\"reset\",\"seed\":42}",
            "{\"op\":\"step\",\"v\":0.0,\"w\":0.0}",
            "{\"op\":\"close\"}") + "\n";

        var (code, stdout, stderr) = RunRlEnv([
            "--scenario", scenarioPath,
            "--duration", "5",
            "--rig-us", "wheeled-combat-11",
            "--obs-profile", "v4_e2e",
            "--start-phase", "t0",
        ], requests);
        Assert.True(code == 0, $"rl-env failed: {stderr}\n{stdout}");

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);
        using var resetDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("reset", resetDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal(42, resetDoc.RootElement.GetProperty("obs").GetArrayLength());

        var (badCode, badOut, _) = RunRlEnv([
            "--scenario", scenarioPath,
            "--rig-us", "missing-rig-id",
        ], "{\"op\":\"close\"}\n");
        Assert.Equal(2, badCode);
        Assert.Contains("invalid --rig-us", badOut, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunRlEnv(string[] args, string stdin)
    {
        // Program.Main mutates Console.InputEncoding, which resets Console.SetIn back to the OS stdin pipe.
        var prevIn = Console.In;
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var inReader = new StringReader(stdin);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        Console.SetIn(inReader);
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            var code = RlEnvCommand.Run(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetIn(prevIn);
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }
}
