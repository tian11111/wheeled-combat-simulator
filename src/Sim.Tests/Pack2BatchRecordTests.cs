using Sim.Cli;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// 包 2 阶段 C1 测试：`Sim.Cli batch --record-on <loss|fault|drop|all> --replay-dir <dir>`
/// - 参数校验与预检退出 2（未给 --replay-dir、只给 --replay-dir、未知触发器、目录是文件）；
/// - 启用后按条件原子落盘标准 sim-replay-v1 文件并填充加性 replayPath，且落盘回放逐位通过 replay-check；
/// - 未启用时 stdout JSONL 不含 replayPath 字段（与既有线型逐位一致）。
/// </summary>
[Collection("cli-console")]
public class Pack2BatchRecordTests
{
    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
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
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    [Theory]
    [InlineData("batch", "--seed", "1", "--record-on", "loss")]
    [InlineData("batch", "--seed", "1", "--replay-dir", "tmp-replays")]
    [InlineData("batch", "--seed", "1", "--record-on", "bogus", "--replay-dir", "tmp-replays")]
    [InlineData("batch", "--seed", "1", "--record-on", " , ", "--replay-dir", "tmp-replays")]
    public void BatchRecordOn_InvalidOptions_Exit2WithZeroStdout(params string[] args)
    {
        var (code, stdout, stderr) = RunCli(args);
        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains("batch:", stderr);
    }

    [Fact]
    public void BatchRecordOn_Disabled_OmitsReplayPathFromJsonl()
    {
        var (code, stdout, _) = RunCli("batch", "--seed", "42", "--duration", "5");
        Assert.Equal(0, code);
        Assert.DoesNotContain("replayPath", stdout);
    }

    [Fact]
    public void BatchRecordOnAll_WritesValidReplaysThatPassReplayCheck()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wushu-batch-rec-{Guid.NewGuid():N}");
        try
        {
            var (code, stdout, _) = RunCli(
                "batch", "--seeds", "42,1", "--duration", "15",
                "--builtin-us", "rusher", "--builtin-them", "guardian",
                "--record-on", "all", "--replay-dir", tempDir);
            Assert.Equal(0, code);

            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines.Length);

            foreach (var line in lines)
            {
                var row = ProtocolJson.Deserialize<BatchMatchResult>(line);
                Assert.Empty(row.Validate());
                Assert.Equal(BatchMatchResult.StatusCompleted, row.Status);
                Assert.False(string.IsNullOrWhiteSpace(row.ReplayPath));
                Assert.True(File.Exists(row.ReplayPath), $"落盘回放文件不存在: {row.ReplayPath}");

                var (checkCode, checkOut, _) = RunCli("replay-check", row.ReplayPath!);
                Assert.Equal(0, checkCode);
                Assert.Contains("PASS:", checkOut);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BatchRecordOnLoss_OnlyWritesLosingSeeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wushu-batch-loss-{Guid.NewGuid():N}");
        try
        {
            // seed 42 (builtin vs builtin) 官方结果 3:9 (我方输), seed 1 为 9:3 (我方赢)
            var (code, stdout, _) = RunCli(
                "batch", "--seeds", "42,1",
                "--record-on", "loss", "--replay-dir", tempDir);
            Assert.Equal(0, code);

            var rows = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ProtocolJson.Deserialize<BatchMatchResult>)
                .ToList();
            Assert.Equal(2, rows.Count);

            var seed42 = rows.Single(r => r.Seed == 42);
            var seed1 = rows.Single(r => r.Seed == 1);
            Assert.True(seed42.Scores!.Us < seed42.Scores.Them);
            Assert.NotNull(seed42.ReplayPath);
            Assert.Contains("-loss.json", seed42.ReplayPath);
            Assert.True(File.Exists(seed42.ReplayPath));

            Assert.True(seed1.Scores!.Us > seed1.Scores.Them);
            Assert.Null(seed1.ReplayPath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BatchRecordOn_ReplayDirIsExistingFile_Exits2()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"wushu-not-dir-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tempFile, "occupied");
        try
        {
            var (code, stdout, stderr) = RunCli(
                "batch", "--seed", "1", "--duration", "5",
                "--record-on", "all", "--replay-dir", tempFile);
            Assert.Equal(2, code);
            Assert.Empty(stdout);
            Assert.Contains("existing file", stderr);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
