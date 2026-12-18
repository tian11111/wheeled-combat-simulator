using System.Text.Json;
using Sim.Cli;
using Sim.Protocol;
using Xunit;

namespace Sim.Tests;

[Collection("cli-console")]
public sealed class Pack3CliTests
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

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            var code = Program.Main(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [Theory]
    [InlineData("--obs-mode-us", "godmode")]
    [InlineData("--camera-us", "lidar360")]
    [InlineData("--odom-us", "gps")]
    [InlineData("--dr", "extreme")]
    public void Batch_RejectsInvalidPerceptionOrDrFlagsWithExitCode2(string flag, string value)
    {
        var (code, stdout, stderr) = RunCli("batch", "--seed", "42", "--duration", "2", flag, value);
        Assert.Equal(2, code);
        Assert.Equal("", stdout);
        Assert.Contains("invalid", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Batch_RejectsDrAndDrConfigTogetherWithExitCode2()
    {
        var (code, stdout, stderr) = RunCli("batch", "--seed", "42", "--dr", "mild", "--dr-config", "missing.json");
        Assert.Equal(2, code);
        Assert.Equal("", stdout);
        Assert.Contains("not both", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Batch_DrMildWithRecordOnAll_ReplaysPassReplayCheckOnLegacyAndMujocoV2()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pack3-batch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Legacy + DR mild + realistic + mbri_yolo8 + wheel_odom_imu
            var legReplayDir = Path.Combine(tmpDir, "leg-replays");
            var (code1, out1, err1) = RunCli(
                "batch", "--seeds", "42,7", "--duration", "8",
                "--obs-mode-us", "realistic",
                "--camera-us", "mbri_yolo8",
                "--odom-us", "wheel_odom_imu",
                "--dr", "mild",
                "--record-on", "all",
                "--replay-dir", legReplayDir);
            Assert.True(code1 == 0, $"legacy batch failed: {err1}");

            var lines1 = out1.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines1.Length);
            foreach (var line in lines1)
            {
                var row = ProtocolJson.Deserialize<BatchMatchResult>(line)!;
                Assert.Equal(BatchMatchResult.StatusCompleted, row.Status);
                Assert.Equal("mild", row.DrPreset);
                Assert.NotNull(row.DrSummary);
                Assert.NotNull(row.ReplayPath);
                Assert.True(File.Exists(row.ReplayPath));

                var (chkCode, chkOut, chkErr) = RunCli("replay-check", row.ReplayPath!);
                Assert.True(chkCode == 0, $"legacy DR replay-check failed: {chkErr}");
                Assert.Contains("PASS:", chkOut);
            }

            // 2. MuJoCo v2 + DR mild + record-on all -> replay-check MUST match perturbed PhysicsModelSha256!
            var mjScenarioPath = Path.Combine(RepoRoot(), "scenarios", "wushu-ring-2026-mujoco-v2.json");
            var mjReplayDir = Path.Combine(tmpDir, "mj-replays");
            var (code2, out2, err2) = RunCli(
                "batch", "--scenario", mjScenarioPath, "--seed", "42", "--duration", "6",
                "--camera-us", "fast_cam15",
                "--dr", "mild",
                "--record-on", "all",
                "--replay-dir", mjReplayDir);
            Assert.True(code2 == 0, $"mujoco batch failed: {err2}");

            var mjRow = ProtocolJson.Deserialize<BatchMatchResult>(out2.Trim())!;
            Assert.Equal("mujoco", mjRow.PhysicsBackend);
            Assert.Equal("mild", mjRow.DrPreset);
            Assert.NotNull(mjRow.ReplayPath);

            var (mjChkCode, mjChkOut, mjChkErr) = RunCli("replay-check", mjRow.ReplayPath!);
            Assert.True(mjChkCode == 0, $"mujoco DR replay-check failed: {mjChkErr}");
            Assert.Contains("PASS:", mjChkOut);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void RealisticExampleController_RunsZeroFaultsUnderRealisticModeAndDrOnLegacyAndMujocoV2()
    {
        var root = RepoRoot();
        var scriptPath = Path.Combine(root, "controllers", "realistic_example_controller.py");
        Assert.True(File.Exists(scriptPath));
        var cmd = $"python -X utf8 \"{scriptPath}\"";
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pack3-ctrl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Legacy full 30s match: realistic + mbri_yolo8 + mild DR, 0 faults & mounts onto stage.
            var (code1, out1, err1) = RunCli(
                "match", "--seed", "42", "--duration", "30",
                "--controller-us", cmd,
                "--builtin-them", "guardian",
                "--obs-mode-us", "realistic",
                "--camera-us", "mbri_yolo8",
                "--odom-us", "wheel_odom_imu",
                "--dr", "mild",
                "--timeout-ms", "500",
                "--stats");
            Assert.True(code1 == 0, $"legacy realistic match failed: {err1}");
            Assert.Contains("faults(us/them)=0/0", out1);
            Assert.DoesNotContain("us_mounts=0 ", out1);

            // MuJoCo v2 25s match + replay-record + replay-check: realistic + mbri_yolo8 + mild DR, 0 faults.
            var mjScenarioPath = Path.Combine(root, "scenarios", "wushu-ring-2026-mujoco-v2.json");
            var replayPath = Path.Combine(tmpDir, "mj-realistic-replay.json");
            var (code2, out2, err2) = RunCli(
                "replay-record", "--scenario", mjScenarioPath, "--seed", "42", "--duration", "20",
                "--controller-us", cmd,
                "--builtin-them", "guardian",
                "--obs-mode-us", "realistic",
                "--camera-us", "mbri_yolo8",
                "--dr", "mild",
                "--timeout-ms", "500",
                "--out", replayPath);
            Assert.True(code2 == 0, $"mujoco realistic replay-record failed: {err2}");
            Assert.Contains("faults(us/them)=0/0", out2);
            Assert.True(File.Exists(replayPath));

            var (chkCode, chkOut, chkErr) = RunCli("replay-check", replayPath);
            Assert.True(chkCode == 0, $"mujoco realistic replay-check failed: {chkErr}");
            Assert.Contains("PASS:", chkOut);

            // Verify replay metadata recorded realistic observation mode & DR summary.
            using var doc = JsonDocument.Parse(File.ReadAllText(replayPath));
            var header = doc.RootElement.GetProperty("header");
            Assert.Equal("realistic", header.GetProperty("observationModes").GetProperty("us").GetString());
            Assert.Equal("mild", header.GetProperty("domainRandomization").GetProperty("preset").GetString());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
