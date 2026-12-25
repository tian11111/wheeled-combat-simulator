using System.Globalization;
using System.Text;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Cli;

/// <summary>
/// `batch` — headless parallel batch simulation for AI agents (no Godot, no
/// desktop shell). Runs one independent match per input seed through the
/// shared <see cref="MatchRunner"/> with a bounded worker pool, then emits
/// exactly one `sim-batch-result-v1` JSON object per input seed on stdout (or
/// an atomically replaced `--out` file), in input order.
///
/// Contract (see docs/CLI.md):
/// - stdout carries ONLY the JSONL stream; diagnostics and errors go to stderr.
/// - Preflight (option values, scenario load + Validate, output writability)
///   happens before any worker/controller starts; failures exit 2 with no
///   JSONL and no partial output file.
/// - Runtime failures still emit the full N rows (completed + failed) and exit 1.
/// - Exit codes: 0 all completed; 1 at least one failed row or output failure;
///   2 preflight/usage failure.
/// </summary>
internal static class BatchCommand
{
    /// <summary>Upper bound for --parallelism (worker pool size).</summary>
    public const int MaxParallelism = 32;

    /// <summary>Upper bound for the number of input seeds.</summary>
    public const int MaxSeeds = 4096;

    /// <summary>Default worker count: bounded by CPU count and 8.</summary>
    public static int DefaultParallelism => Math.Clamp(Environment.ProcessorCount, 1, 8);

    public static int Run(string[] args)
    {
        var (settings, parseError, help) = Parse(args);
        if (help)
        {
            PrintHelp();
            return 0;
        }
        if (settings is null)
        {
            Console.Error.WriteLine($"batch: {parseError}");
            return 2;
        }

        string? preflightError = null;
        string canonicalScenario = "";
        string? outPath = null;
        string? replayDir = null;
        try
        {
            canonicalScenario = BuildCanonicalScenario(settings);
            var prepared = VehiclePackHost.PrepareScenario(
                ProtocolJson.Deserialize<Scenario>(canonicalScenario), out var packNotices);
            foreach (var notice in packNotices)
            {
                Console.Error.WriteLine($"batch: notice: {notice}");
            }
            using (MatchEngineHost.Create(prepared)) { }
            outPath = PreflightOutputPath(settings.Out);
            replayDir = PreflightReplayDir(settings.ReplayDir);
        }
        catch (BatchUsageException ex)
        {
            preflightError = ex.Message;
        }
        catch (Exception ex)
        {
            preflightError = $"physics preflight failed: {ex.Message}";
        }
        if (preflightError is not null)
        {
            Console.Error.WriteLine($"batch: {preflightError}");
            return 2;
        }

        Console.Error.WriteLine($"batch: {settings.Seeds.Count} seed(s), parallelism={settings.Parallelism}");

        var executor = new BatchExecutor(settings.Parallelism);
        var seeds = settings.Seeds;
        var rows = executor.Execute(seeds, index => RunJob(index, seeds[index], canonicalScenario, settings, replayDir));

        // Validate before output: rows are produced by this command, so an
        // invalid row is an internal invariant violation, never partial output.
        foreach (var row in rows)
        {
            var errors = string.Join(" ", row.Validate());
            if (errors.Length > 0)
            {
                Console.Error.WriteLine($"batch: internal error, refusing to emit invalid row: {errors}");
                return 1;
            }
        }

        return WriteOutput(rows, outPath);
    }

    // ---------- job execution ----------

    private static BatchMatchResult RunJob(int index, long seed, string canonicalScenario,
        BatchSettings settings, string? replayDir)
    {
        try
        {
            // Each job deserializes its own scenario copy from the preflight
            // canonical payload (nested dictionaries/lists are never shared
            // across workers) and overrides the seed. Duration is already
            // baked into the canonical payload.
            var scenario = ProtocolJson.Deserialize<Scenario>(canonicalScenario) with { Seed = seed };
            DomainRandomizationSummary? drSummary = null;
            if (settings.ResolvedDrConfig is { } drConfig)
            {
                (scenario, drSummary) = DomainRandomizer.Apply(scenario, drConfig, seed, index);
            }
            var result = MatchRunner.Run(scenario, new MatchRunner.Options
            {
                ControllerUs = settings.ControllerUs,
                ControllerThem = settings.ControllerThem,
                TimeoutMs = settings.TimeoutMs,
                Events = false, // stdout is JSONL-only; full event text stays on match/replay-record
                DomainRandomization = drSummary,
            });
            var replayPath = MaybeWriteReplay(index, scenario, result, settings.RecordTriggers, replayDir);
            return ProjectCompleted(index, scenario.Id, result, replayPath, drSummary);
        }
        catch (MatchRunner.ControllerStartException ex)
        {
            return FailedRow(index, seed, "controller_start_failed", ex.Message);
        }
        catch (Exception ex)
        {
            return FailedRow(index, seed, "match_error", ex.Message);
        }
    }

    private static string? MaybeWriteReplay(int index, Scenario scenario, MatchRunner.MatchRunResult result,
        IReadOnlySet<string> triggers, string? replayDir)
    {
        if (triggers.Count == 0 || replayDir is null)
        {
            return null;
        }
        var reasons = new List<string>(3);
        if (triggers.Contains("loss") && result.Scores.Us < result.Scores.Them)
        {
            reasons.Add("loss");
        }
        if (triggers.Contains("fault") && (result.UsFaults > 0 || result.ThemFaults > 0))
        {
            reasons.Add("fault");
        }
        if (triggers.Contains("drop") && (result.Behavior?.UsFalls ?? 0) > 0)
        {
            reasons.Add("drop");
        }
        if (reasons.Count == 0)
        {
            if (!triggers.Contains("all"))
            {
                return null;
            }
            reasons.Add("all");
        }

        var file = new ReplayFile
        {
            Scenario = scenario,
            Header = result.Header,
            Ticks = result.Ticks,
            FinalScores = result.Scores,
            DoneReason = result.DoneReason,
            EventFingerprints = result.EventFingerprints,
        };
        MatchEngineHost.EnsureRecordable(file.Header);

        var fileName = $"seed-{result.Seed}-idx-{index}-{string.Join("-", reasons)}.json";
        var destPath = Path.Combine(replayDir, fileName);
        var tempPath = Path.Combine(replayDir, $".{fileName}.tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(tempPath, ProtocolJson.Serialize(file));
            File.Move(tempPath, destPath, overwrite: true);
            return destPath;
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    private static BatchMatchResult ProjectCompleted(int index, string scenarioId,
        MatchRunner.MatchRunResult result, string? replayPath, DomainRandomizationSummary? drSummary)
        => new()
        {
            InputIndex = index,
            Seed = result.Seed,
            Status = BatchMatchResult.StatusCompleted,
            ScenarioId = scenarioId,
            Ticks = result.Ticks,
            Scores = result.Scores,
            Penalties = result.Penalties,
            DoneReason = result.DoneReason,
            Faults = new BatchFaults { Us = result.UsFaults, Them = result.ThemFaults },
            EventCount = result.EventFingerprints.Count,
            EventFingerprint = BatchFingerprint.EventFingerprint(result.EventFingerprints),
            ResultFingerprint = BatchFingerprint.ResultFingerprint(
                result.Seed, result.Ticks, result.Scores, result.Penalties,
                result.DoneReason ?? "", result.EventFingerprints,
                result.Header.PhysicsBackend, result.Header.PhysicsModelSha256),
            PhysicsBackend = result.Header.PhysicsBackend,
            PhysicsModelSha256 = result.Header.PhysicsModelSha256,
            ReplayPath = replayPath,
            DrPreset = drSummary?.Preset,
            DrSummary = drSummary,
        };

    private static BatchMatchResult FailedRow(int index, long seed, string kind, string message)
        => new()
        {
            InputIndex = index,
            Seed = seed,
            Status = BatchMatchResult.StatusFailed,
            Faults = new BatchFaults(),
            Failure = new BatchFailure { Kind = kind, Message = message },
        };

    // ---------- preflight ----------

    private sealed class BatchUsageException(string message) : Exception(message);

    /// <summary>
    /// Loads and validates the scenario exactly once and serializes it to a
    /// canonical JSON payload; every worker later deserializes its own copy
    /// from this payload so nested scenario state is never shared.
    /// </summary>
    private static string BuildCanonicalScenario(BatchSettings settings)
    {
        Scenario scenario;
        if (settings.ScenarioPath is null)
        {
            scenario = Program.DefaultScenario();
        }
        else
        {
            string json;
            try
            {
                json = File.ReadAllText(settings.ScenarioPath);
            }
            catch (Exception ex)
            {
                throw new BatchUsageException($"cannot read scenario '{settings.ScenarioPath}': {ex.Message}");
            }
            try
            {
                scenario = ProtocolJson.Deserialize<Scenario>(json);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException)
            {
                throw new BatchUsageException($"invalid scenario '{settings.ScenarioPath}': {ex.Message}");
            }
            Console.Error.WriteLine($"scenario: {settings.ScenarioPath} (id={scenario.Id})");
        }

        if (settings.Duration is { } duration)
        {
            // 上限判定在 CLI 层（与 match 同口径）：超限显式报错 exit 2，
            // 不让 MatchRunner 静默截到 MaxTicks。
            if (duration / scenario.Field.TickSeconds > MatchRunner.MaxTicks)
            {
                throw new BatchUsageException(MatchRunner.DurationCapError(
                    settings.DurationRaw ?? duration.ToString(CultureInfo.InvariantCulture),
                    scenario.Field.TickSeconds));
            }
            scenario = scenario with { Field = scenario.Field with { MatchDuration = duration } };
        }
        scenario = Program.ApplyBuiltinOverrides(scenario, settings.BuiltinUs, settings.BuiltinThem);
        scenario = Program.ApplyVehiclePackOverrides(scenario, settings.VehiclePackUs, settings.VehiclePackThem);
        scenario = settings.Perception.ApplyPerceptionOverrides(scenario);
        var errors = scenario.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new BatchUsageException($"invalid scenario '{settings.ScenarioPath ?? "(default)"}': {string.Join(" ", errors)}");
        }
        return ProtocolJson.Serialize(scenario);
    }

    /// <summary>Resolves and probes the --out path before any worker starts.</summary>
    private static string? PreflightOutputPath(string? outPath)
    {
        if (outPath is null)
        {
            return null;
        }
        var full = Path.GetFullPath(outPath);
        if (Directory.Exists(full))
        {
            throw new BatchUsageException($"output path '{outPath}' is an existing directory");
        }
        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent))
        {
            throw new BatchUsageException($"output path '{outPath}' has no parent directory");
        }
        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex)
        {
            throw new BatchUsageException($"cannot create output directory '{parent}': {ex.Message}");
        }
        var probe = Path.Combine(parent, $".batch-write-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "");
        }
        catch (Exception ex)
        {
            throw new BatchUsageException($"output path '{outPath}' is not writable: {ex.Message}");
        }
        finally
        {
            try { File.Delete(probe); } catch { /* best effort */ }
        }
        return full;
    }

    /// <summary>Resolves and probes the --replay-dir directory before any worker starts.</summary>
    private static string? PreflightReplayDir(string? replayDir)
    {
        if (replayDir is null)
        {
            return null;
        }
        var full = Path.GetFullPath(replayDir);
        if (File.Exists(full))
        {
            throw new BatchUsageException($"replay directory '{replayDir}' is an existing file");
        }
        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex)
        {
            throw new BatchUsageException($"cannot create replay directory '{replayDir}': {ex.Message}");
        }
        var probe = Path.Combine(full, $".batch-replay-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "");
        }
        catch (Exception ex)
        {
            throw new BatchUsageException($"replay directory '{replayDir}' is not writable: {ex.Message}");
        }
        finally
        {
            try { File.Delete(probe); } catch { /* best effort */ }
        }
        return full;
    }

    // ---------- output ----------

    private static int WriteOutput(IReadOnlyList<BatchMatchResult> rows, string? outPath)
    {
        var payload = new StringBuilder();
        foreach (var row in rows)
        {
            payload.Append(ProtocolJson.Serialize(row)).Append('\n');
        }

        var exitCode = rows.Any(r => r.Status == BatchMatchResult.StatusFailed) ? 1 : 0;
        if (outPath is null)
        {
            Console.Out.Write(payload.ToString());
            Console.Out.Flush();
            return exitCode;
        }

        var temp = Path.Combine(
            Path.GetDirectoryName(outPath)!,
            $".{Path.GetFileName(outPath)}.tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(temp, payload.ToString());
            File.Move(temp, outPath, overwrite: true);
            return exitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"batch: failed to write output '{outPath}': {ex.Message}");
            try { File.Delete(temp); } catch { /* best effort cleanup */ }
            return 1;
        }
    }

    // ---------- parsing ----------

    internal sealed record BatchSettings
    {
        public IReadOnlyList<long> Seeds { get; init; } = [];

        public string? ScenarioPath { get; init; }

        public double? Duration { get; init; }

        /// <summary>`--duration` 的原始文本（错误信息回显用；未给该选项时为 null）。</summary>
        public string? DurationRaw { get; init; }

        public string? ControllerUs { get; init; }

        public string? ControllerThem { get; init; }

        public string? BuiltinUs { get; init; }

        public string? BuiltinThem { get; init; }

        public string? VehiclePackUs { get; init; }

        public string? VehiclePackThem { get; init; }

        public PerceptionCliOptions Perception { get; init; } = new();

        public DomainRandomizationConfig? ResolvedDrConfig { get; init; }

        public double TimeoutMs { get; init; } = 100;

        public int Parallelism { get; init; }

        public string? Out { get; init; }

        public IReadOnlySet<string> RecordTriggers { get; init; } = new HashSet<string>(StringComparer.Ordinal);

        public string? ReplayDir { get; init; }
    }

    private static readonly string[] KnownOptions =
    [
        "--seed", "--seeds", "--scenario", "--duration", "--controller-us",
        "--controller-them", "--builtin-us", "--builtin-them",
        "--vehicle-pack-us", "--vehicle-pack-them",
        "--rig-us", "--rig-them",
        "--obs-mode-us", "--obs-mode-them",
        "--camera-us", "--camera-them",
        "--odom-us", "--odom-them",
        "--dr", "--dr-config",
        "--timeout-ms", "--parallelism", "--out",
        "--record-on", "--replay-dir", "--help", "-h",
    ];

    private static readonly HashSet<string> ValidRecordTriggers = new(StringComparer.Ordinal)
    {
        "loss", "fault", "drop", "all",
    };

    private static (BatchSettings? Settings, string? Error, bool Help) Parse(string[] args)
    {
        var values = new Dictionary<string, string>();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--events")
            {
                return (null, "--events is not supported: batch stdout is JSONL only (use match --events for event text)", false);
            }
            if (!KnownOptions.Contains(arg))
            {
                return (null, $"unknown option '{arg}' (accepted: {string.Join(" ", KnownOptions)})", false);
            }
            if (arg is "--help" or "-h")
            {
                return (null, null, true);
            }
            if (values.ContainsKey(arg))
            {
                return (null, $"duplicate option '{arg}'", false);
            }
            if (i + 1 >= args.Length)
            {
                return (null, $"option '{arg}' requires a value", false);
            }
            values[arg] = args[++i];
        }

        List<long> seeds;
        var hasSeed = values.TryGetValue("--seed", out var seedRaw);
        var hasSeeds = values.TryGetValue("--seeds", out var seedsRaw);
        if (hasSeed && hasSeeds)
        {
            return (null, "use --seed or --seeds, not both", false);
        }
        if (hasSeed || hasSeeds)
        {
            var error = ParseSeeds((hasSeed ? seedRaw : seedsRaw)!, out seeds);
            if (error is not null)
            {
                return (null, error, false);
            }
        }
        else
        {
            seeds = [42];
        }

        double? duration = null;
        string? durationRaw = null;
        if (values.TryGetValue("--duration", out var rawDuration))
        {
            var error = ParsePositiveFinite(rawDuration, "--duration", out var parsed);
            if (error is not null)
            {
                return (null, error, false);
            }
            duration = parsed;
            durationRaw = rawDuration;
        }

        double timeoutMs = 100;
        if (values.TryGetValue("--timeout-ms", out var timeoutRaw))
        {
            var error = ParsePositiveFinite(timeoutRaw, "--timeout-ms", out var parsed);
            if (error is not null)
            {
                return (null, error, false);
            }
            timeoutMs = parsed;
        }

        var parallelism = DefaultParallelism;
        if (values.TryGetValue("--parallelism", out var parallelismRaw))
        {
            if (!int.TryParse(parallelismRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < 1 || parsed > MaxParallelism)
            {
                return (null, $"invalid --parallelism '{parallelismRaw}' (expected an integer in 1..{MaxParallelism})", false);
            }
            parallelism = parsed;
        }

        var controllerUs = values.GetValueOrDefault("--controller-us");
        var controllerThem = values.GetValueOrDefault("--controller-them");
        var builtinUs = values.GetValueOrDefault("--builtin-us");
        var builtinThem = values.GetValueOrDefault("--builtin-them");
        if (Program.ValidateBuiltinOverrides(builtinUs, builtinThem, controllerUs, controllerThem) is { } builtinErr)
        {
            return (null, builtinErr, false);
        }

        var perception = PerceptionCliOptions.FromLookup(k => values.GetValueOrDefault(k));
        if (perception.ValidateAndResolve(out var resolvedDr) is { } perceptionErr)
        {
            return (null, perceptionErr, false);
        }

        var recordTriggers = new HashSet<string>(StringComparer.Ordinal);
        var hasRecordOn = values.TryGetValue("--record-on", out var recordOnRaw);
        var hasReplayDir = values.TryGetValue("--replay-dir", out var replayDirRaw);
        if (hasRecordOn)
        {
            foreach (var token in recordOnRaw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!ValidRecordTriggers.Contains(token))
                {
                    return (null, $"invalid --record-on trigger '{token}' (expected comma-separated: loss, fault, drop, all)", false);
                }
                recordTriggers.Add(token);
            }
            if (recordTriggers.Count == 0)
            {
                return (null, "--record-on must specify at least one trigger (loss, fault, drop, all)", false);
            }
            if (!hasReplayDir || string.IsNullOrWhiteSpace(replayDirRaw))
            {
                return (null, "--record-on requires --replay-dir <dir>", false);
            }
        }
        else if (hasReplayDir)
        {
            return (null, "--replay-dir requires --record-on <loss|fault|drop|all>", false);
        }

        return (new BatchSettings
        {
            Seeds = seeds,
            ScenarioPath = values.GetValueOrDefault("--scenario"),
            Duration = duration,
            DurationRaw = durationRaw,
            ControllerUs = controllerUs,
            ControllerThem = controllerThem,
            BuiltinUs = builtinUs,
            BuiltinThem = builtinThem,
            VehiclePackUs = values.GetValueOrDefault("--vehicle-pack-us"),
            VehiclePackThem = values.GetValueOrDefault("--vehicle-pack-them"),
            Perception = perception,
            ResolvedDrConfig = resolvedDr,
            TimeoutMs = timeoutMs,
            Parallelism = parallelism,
            Out = values.GetValueOrDefault("--out"),
            RecordTriggers = recordTriggers,
            ReplayDir = hasReplayDir ? replayDirRaw : null,
        }, null, false);
    }

    private static string? ParseSeeds(string raw, out List<long> seeds)
    {
        seeds = [];
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seed) || seed < 0)
            {
                return $"invalid seed '{part}' (expected a non-negative integer)";
            }
            seeds.Add(seed);
        }
        if (seeds.Count == 0)
        {
            return "--seeds must contain at least one seed";
        }
        if (seeds.Count > MaxSeeds)
        {
            return $"too many seeds ({seeds.Count}); the limit is {MaxSeeds}";
        }
        return null;
    }

    private static string? ParsePositiveFinite(string raw, string option, out double value)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value) || value <= 0)
        {
            return $"invalid {option} '{raw}' (expected a finite positive number)";
        }
        return null;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($$"""
            Sim.Cli batch — AI agent 无头并行批量仿真 (JSONL, 不启动 Godot)

            用法:
              dotnet run --project src/Sim.Cli -- batch [--seed 42 | --seeds 1,2,3,4]
                         [--scenario <path>] [--duration 120]
                         [--builtin-us <id>] [--builtin-them <id>]
                         [--controller-us <cmd>] [--controller-them <cmd>]
                         [--timeout-ms 100] [--parallelism 4] [--out <path>]

            选项:
              --seed N | --seeds a,b,c   输入种子列表 (1..{{MaxSeeds}} 个, 可重复, 按 inputIndex 区分)
              --scenario <path>          场景文件 (缺省为官方 2026 布局)
              --duration <s>             覆盖比赛时长 (正数)
              --builtin-us/--builtin-them <id>
                                         覆盖内置策略档位 (builtin|mbri|aggressor|rusher|guardian),
                                         不得与同角色 --controller-* 混用
              --vehicle-pack-us/--vehicle-pack-them <id|dir>
                                         分角色挂载车型 3D 碰撞包 (vehicles/<id>/ 或目录路径)
              --rig-us/--rig-them <id|json>
                                         分角色加载统一传感器与相机安装清单 (rigs/<id>.json 或路径; 显式 --camera-* 可覆盖相机)
              --controller-us/--controller-them <cmd>
                                         外部策略进程命令 (JSONL stdio); 每场独立启动/回收,
                                         缺省角色使用内置 FSM
              --timeout-ms <ms>          单帧响应截止 (正数, 默认 100)
              --parallelism <k>          同时运行的场次数 (整数 1..{{MaxParallelism}},
                                         默认 min(CPU 核数, 8))
              --out <path>               结果文件 (同目录临时文件 + 原子替换); 缺省写 stdout
              --record-on <triggers>     条件自动录回放 (逗号组合: loss,fault,drop,all; 需配套 --replay-dir)
              --replay-dir <dir>         自动落盘 sim-replay-v1 文件的目录 (触发时结果行附加 replayPath)
              --obs-mode-us/--obs-mode-them <privileged|realistic>
                                         分角色观测隔离模式 (realistic 严格剥离全局真值)
              --camera-us/--camera-them <off|mbri_yolo8|fast_cam15|ideal_pinhole>
                                         分角色确定性模拟车载相机预设
              --odom-us/--odom-them <none|wheel_odom|wheel_odom_imu>
                                         分角色相对里程计/IMU 预设 (绝不泄漏全局坐标)
              --dr <off|mild|heavy>      确定性领域随机化档位 (与 --dr-config 互斥)
              --dr-config <json>         自定义领域随机化区间配置文件

            输出:
              每个输入种子一行 sim-batch-result-v1 JSON, 按输入顺序排列;
              stdout 只有 JSONL, 诊断与错误走 stderr. 不支持 --events.

            退出码:
              0 全部场次完成; 1 至少一场失败或输出失败; 2 参数/场景预检失败 (无 JSONL).
            """);
    }
}
