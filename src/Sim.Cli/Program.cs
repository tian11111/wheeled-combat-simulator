using System.Globalization;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }
        try
        {
            return args[0] switch
            {
                "match" => RunMatch(ParseOptions(args)),
                "replay-record" => RunReplayRecord(ParseOptions(args)),
                "replay-check" => RunReplayCheck(args),
                "calibrate" => CalibrateCommand.Run(args),
                "sensor-calibration" => SensorCalibrationCommand.Run(args),
                "vision" => VisionCommand.Run(args),
                "batch" => BatchCommand.Run(args),
                "rl-env" => RunRlEnv(args),
                "--help" or "-h" => Help(),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static int RunRlEnv(string[] args)
    {
        // JSONL pipes use UTF-8 regardless of the Windows console code page.
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        return RlEnvCommand.Run(args);
    }

    // ---------- option plumbing ----------

    private sealed class Options
    {
        public List<long> Seeds { get; init; } = [42];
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
        public double TimeoutMs { get; init; } = 100;
        public bool Events { get; init; }
        public string? Out { get; init; }

        /// <summary>`--stats`: 每个 seed 追加一行在台迁移统计 (掉台/上台次数), 默认关。</summary>
        public bool Stats { get; init; }

        /// <summary>`--start-at score_block`: SCORE_BLOCK 展演（非门禁证据），默认关。</summary>
        public string? StartAt { get; init; }

        /// <summary>`--exhibition-fallback`: 展演清块后我方内置接管风格（builtin|guardian|aggressor|rusher）。</summary>
        public string? ExhibitionFallback { get; init; }

        public bool StartAtScoreBlock => StartAt == "score_block";

        public bool StartAtT0 => StartAt == ScoreBlockExhibition.StartAtT0;

        public Scenario BuildScenario(long seed)
        {
            var scenario = ScenarioPath is null ? DefaultScenario() : LoadScenario(ScenarioPath);
            if (Duration is { } duration)
            {
                // 上限判定在 CLI 层: 内核 RunToEnd(maxTicks) 参数化 API 不收紧。
                // 超限显式报错而不是让 MatchRunner 静默截到 MaxTicks。
                if (duration / scenario.Field.TickSeconds > MatchRunner.MaxTicks)
                {
                    throw new InvalidOperationException(
                        MatchRunner.DurationCapError(DurationRaw ?? duration.ToString(CultureInfo.InvariantCulture),
                            scenario.Field.TickSeconds));
                }
                scenario = scenario with { Field = scenario.Field with { MatchDuration = duration } };
            }
            scenario = ApplyBuiltinOverrides(scenario, BuiltinUs, BuiltinThem);
            scenario = ApplyVehiclePackOverrides(scenario, VehiclePackUs, VehiclePackThem);
            scenario = Perception.ApplyPerceptionOverrides(scenario);
            return scenario with { Seed = seed };
        }

        public (Scenario Scenario, DomainRandomizationSummary? DrSummary) BuildScenarioWithDr(
            long seed, int matchIndex, DomainRandomizationConfig? drConfig)
        {
            var scenario = BuildScenario(seed);
            if (drConfig is null)
            {
                return (scenario, null);
            }
            return DomainRandomizer.Apply(scenario, drConfig, seed, matchIndex);
        }

        /// <summary>
        /// Controller/timeout/event options for the shared MatchRunner.
        /// <paramref name="startAtScoreBlock"/> 只有 `match` 入口显式传入：replay-record
        /// 录的是整场动作流，不能从半场开始，否则回放身份不成立。
        /// </summary>
        public MatchRunner.Options RunnerOptions(bool startAtScoreBlock = false,
            bool startAtT0 = false,
            DomainRandomizationSummary? domainRandomization = null) => new()
        {
            ControllerUs = ControllerUs,
            ControllerThem = ControllerThem,
            TimeoutMs = TimeoutMs,
            Events = Events,
            StartAtScoreBlock = startAtScoreBlock,
            StartAtT0 = startAtT0,
            ExhibitionFallback = (startAtScoreBlock || startAtT0) ? ExhibitionFallback : null,
            DomainRandomization = domainRandomization,
        };
    }

    private static Options ParseOptions(string[] args)
    {
        string? Get(string key)
        {
            var index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        var seeds = new List<long>();
        var seedsRaw = Get("--seeds") ?? Get("--seed");
        if (seedsRaw is not null)
        {
            foreach (var part in seedsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                seeds.Add(long.Parse(part));
            }
        }
        // `--duration` 非法值必须显式报错, 不再静默回退默认 120s (审计 R3)。
        // 解析用不变文化: 逗号小数点区域会把 "120.5" 静默读成 1205 (与 rl-env 同口径)。
        double? duration = null;
        string? durationRaw = null;
        var durationIndex = Array.IndexOf(args, "--duration");
        if (durationIndex >= 0)
        {
            if (durationIndex + 1 >= args.Length)
            {
                throw new ArgumentException("--duration requires a value");
            }
            durationRaw = args[durationIndex + 1];
            if (!double.TryParse(durationRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || !double.IsFinite(parsed) || parsed <= 0)
            {
                throw new ArgumentException(
                    $"invalid --duration '{durationRaw}' (expected a finite positive number of seconds)");
            }
            duration = parsed;
        }
        return new Options
        {
            Seeds = seeds.Count > 0 ? seeds : [42],
            ScenarioPath = Get("--scenario"),
            Duration = duration,
            DurationRaw = durationRaw,
            ControllerUs = Get("--controller-us"),
            ControllerThem = Get("--controller-them"),
            BuiltinUs = Get("--builtin-us"),
            BuiltinThem = Get("--builtin-them"),
            VehiclePackUs = Get("--vehicle-pack-us"),
            VehiclePackThem = Get("--vehicle-pack-them"),
            Perception = PerceptionCliOptions.FromLookup(Get),
            TimeoutMs = double.TryParse(Get("--timeout-ms"), out var timeout) ? timeout : 100,
            Events = args.Contains("--events"),
            Out = Get("--out"),
            StartAt = Get("--start-at"),
            ExhibitionFallback = Get("--exhibition-fallback"),
            Stats = args.Contains("--stats"),
        };
    }

    private static Scenario LoadScenario(string path)
    {
        var scenario = ProtocolJson.Deserialize<Scenario>(File.ReadAllText(path));
        var errors = scenario.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"invalid scenario '{path}': {string.Join(" ", errors)}");
        }
        Console.Error.WriteLine($"scenario: {path} (id={scenario.Id}, seed={scenario.Seed})");
        return scenario;
    }

    /// <summary>Default layout: official 2026 field with frozen block coordinates.</summary>
    internal static Scenario DefaultScenario() => new()
    {
        Seed = 42,
        Blocks = OfficialLayout.Blocks,
    };

    /// <summary>校验 --builtin-us / --builtin-them 取值以及与 --controller-* 的互斥冲突。</summary>
    internal static string? ValidateBuiltinOverrides(
        string? builtinUs, string? builtinThem, string? controllerUs, string? controllerThem)
    {
        foreach (var (flag, value, extFlag, extCmd) in new[]
        {
            ("--builtin-us", builtinUs, "--controller-us", controllerUs),
            ("--builtin-them", builtinThem, "--controller-them", controllerThem),
        })
        {
            if (value is null)
            {
                continue;
            }
            if (!VehicleControllers.IsKnown(value))
            {
                return $"invalid {flag} '{value}' (expected: {string.Join("|", VehicleControllers.All)})";
            }
            if (!string.IsNullOrWhiteSpace(extCmd)
                && !string.Equals(value, VehicleControllers.BuiltIn, StringComparison.Ordinal))
            {
                return $"cannot combine {flag} '{value}' with {extFlag} for the same role";
            }
        }
        return null;
    }

    /// <summary>把 CLI 的 --builtin-us / --builtin-them 覆写进场景副本的 vehicles[].controller。</summary>
    internal static Scenario ApplyBuiltinOverrides(Scenario scenario, string? builtinUs, string? builtinThem)
    {
        if (builtinUs is null && builtinThem is null)
        {
            return scenario;
        }
        var vehicles = new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal);
        foreach (var (role, value) in new[] { (RoleNames.Us, builtinUs), (RoleNames.Them, builtinThem) })
        {
            if (value is null)
            {
                continue;
            }
            var profile = vehicles.TryGetValue(role, out var existing) && existing is not null
                ? existing
                : new VehicleProfile();
            var controller = string.Equals(value, VehicleControllers.BuiltIn, StringComparison.Ordinal)
                ? null
                : value;
            vehicles[role] = profile with { Controller = controller };
        }
        return scenario with { Vehicles = vehicles };
    }

    /// <summary>把 CLI 的 --vehicle-pack-us / --vehicle-pack-them 覆写进场景 vehicles[].collisionPack。</summary>
    internal static Scenario ApplyVehiclePackOverrides(Scenario scenario, string? packUs, string? packThem)
    {
        if (packUs is null && packThem is null)
        {
            return scenario;
        }
        var vehicles = new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal);
        foreach (var (role, value) in new[] { (RoleNames.Us, packUs), (RoleNames.Them, packThem) })
        {
            if (value is null)
            {
                continue;
            }
            var profile = vehicles.TryGetValue(role, out var existing) && existing is not null
                ? existing
                : new VehicleProfile();
            vehicles[role] = profile with { CollisionPack = value.Trim() };
        }
        return scenario with { Vehicles = vehicles };
    }

    /// <summary>预检并准备碰撞包(失败返回错误信息; Legacy 2D 提示通过 notices 返回)。</summary>
    internal static string? ValidateVehiclePackOverrides(Scenario scenario, out IReadOnlyList<string> notices)
    {
        notices = [];
        try
        {
            _ = VehiclePackHost.PrepareScenario(scenario, out notices);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return ex.Message;
        }
    }

    // ---------- match ----------

    private static void PrintResult(MatchRunner.MatchRunResult result)
    {
        Console.WriteLine(
            $"seed={result.Seed} ticks={result.Ticks} score 我方 {result.Scores.Us:0.#} : {result.Scores.Them:0.#} 对手"
            + $" done={result.DoneReason} faults(us/them)={result.UsFaults}/{result.ThemFaults}"
            + $" penalties={result.Penalties.Us:0.#}/{result.Penalties.Them:0.#}"
            // 展演元数据只在显式 --start-at score_block 时追加, 默认输出不变。
            + (result.Exhibition is { } exhibition
                ? $" exhibition=true gateEvidenceEligible={exhibition.GateEvidenceEligible.ToString().ToLowerInvariant()}"
                  + $" handoff={exhibition.Handoff.ToString().ToLowerInvariant()} entryTick={exhibition.EntryTick}"
                  + $" target={exhibition.TargetName ?? "-"}"
                  + (exhibition.Handoff
                      ? $" retargets={exhibition.Retargets} handbacks={exhibition.Handbacks} rehands={exhibition.Rehandoffs}"
                      : "")
                  + (exhibition.Reason is { } reason ? $" reason={reason}" : "")
                : ""));
    }

    private static int RunMatch(Options options)
    {
        if (options.StartAt is not null && !options.StartAtScoreBlock && !options.StartAtT0)
        {
            Console.Error.WriteLine($"--start-at only supports 'score_block' or 't0', got '{options.StartAt}'");
            return 2;
        }
        if (options.ExhibitionFallback is not null)
        {
            if (!options.StartAtScoreBlock && !options.StartAtT0)
            {
                Console.Error.WriteLine("--exhibition-fallback requires --start-at score_block or t0");
                return 2;
            }
            if (!ScoreBlockExhibition.IsValidExhibitionFallback(options.ExhibitionFallback))
            {
                Console.Error.WriteLine(
                    $"invalid --exhibition-fallback '{options.ExhibitionFallback}' "
                    + $"(expected: {string.Join("|", ScoreBlockExhibition.ExhibitionFallbackControllers)})");
                return 2;
            }
        }
        if (ValidateBuiltinOverrides(options.BuiltinUs, options.BuiltinThem,
                options.ControllerUs, options.ControllerThem) is { } builtinErr)
        {
            Console.Error.WriteLine(builtinErr);
            return 2;
        }
        if (options.Perception.ValidateAndResolve(out var drConfig) is { } perceptionErr)
        {
            Console.Error.WriteLine(perceptionErr);
            return 2;
        }
        var preflightScenario = options.BuildScenario(options.Seeds[0]);
        var preflightErrors = preflightScenario.Validate().ToList();
        if (preflightErrors.Count > 0)
        {
            Console.Error.WriteLine($"invalid scenario overrides: {string.Join(" ", preflightErrors)}");
            return 2;
        }
        if (ValidateVehiclePackOverrides(preflightScenario, out var packNotices) is { } packErr)
        {
            Console.Error.WriteLine(packErr);
            return 2;
        }
        foreach (var notice in packNotices)
        {
            Console.Error.WriteLine($"notice: {notice}");
        }
        var results = new List<MatchRunner.MatchRunResult>();
        for (var idx = 0; idx < options.Seeds.Count; idx++)
        {
            var seed = options.Seeds[idx];
            var (scenario, drSummary) = options.BuildScenarioWithDr(seed, idx, drConfig);
            var result = MatchRunner.Run(scenario,
                options.RunnerOptions(
                    startAtScoreBlock: options.StartAtScoreBlock,
                    startAtT0: options.StartAtT0,
                    domainRandomization: drSummary));
            PrintResult(result);
            if (options.Stats && result.Behavior is { } behavior)
            {
                // 机器可读的在台迁移统计 (掉台/上台次数), 仅显式 --stats 时输出。
                Console.WriteLine(
                    $"stats seed={result.Seed} us_falls={behavior.UsFalls} them_falls={behavior.ThemFalls}"
                    + $" us_mounts={behavior.UsMounts} them_mounts={behavior.ThemMounts}");
            }
            results.Add(result);
        }
        if (results.Count > 1)
        {
            var usWins = results.Count(r => r.Scores.Us > r.Scores.Them);
            var draws = results.Count(r => r.Scores.Us == r.Scores.Them);
            Console.WriteLine($"summary: matches={results.Count} 我方胜={usWins} 平={draws} 对手胜={results.Count - usWins - draws}");
        }
        return 0;
    }

    // ---------- replay-record / replay-check ----------

    private static int RunReplayRecord(Options options)
    {
        if (options.StartAt is not null)
        {
            // 回放身份建在整场动作流上: 从半场开始的录制不可复现。
            Console.Error.WriteLine("--start-at is only supported by 'match' (replay-record records a full match)");
            return 2;
        }
        if (options.ExhibitionFallback is not null)
        {
            Console.Error.WriteLine("--exhibition-fallback is only supported by 'match --start-at score_block'");
            return 2;
        }
        if (ValidateBuiltinOverrides(options.BuiltinUs, options.BuiltinThem,
                options.ControllerUs, options.ControllerThem) is { } builtinErr)
        {
            Console.Error.WriteLine(builtinErr);
            return 2;
        }
        if (options.Perception.ValidateAndResolve(out var drConfig) is { } perceptionErr)
        {
            Console.Error.WriteLine(perceptionErr);
            return 2;
        }
        if (options.Out is null)
        {
            Console.Error.WriteLine("replay-record requires --out <path>");
            return 2;
        }
        if (options.Seeds.Count != 1)
        {
            Console.Error.WriteLine("replay-record requires exactly one --seed");
            return 2;
        }

        var (scenario, drSummary) = options.BuildScenarioWithDr(options.Seeds[0], 0, drConfig);
        var scenarioErrors = scenario.Validate().ToList();
        if (scenarioErrors.Count > 0)
        {
            Console.Error.WriteLine($"invalid scenario overrides: {string.Join(" ", scenarioErrors)}");
            return 2;
        }
        if (ValidateVehiclePackOverrides(scenario, out var packNotices) is { } packErr)
        {
            Console.Error.WriteLine(packErr);
            return 2;
        }
        foreach (var notice in packNotices)
        {
            Console.Error.WriteLine($"notice: {notice}");
        }
        var result = MatchRunner.Run(scenario, options.RunnerOptions(domainRandomization: drSummary));
        var file = new ReplayFile
        {
            Scenario = scenario,
            Header = result.Header,
            Ticks = result.Ticks,
            FinalScores = result.Scores,
            DoneReason = result.DoneReason,
            EventFingerprints = result.EventFingerprints,
        };
        // 决策⑥ 门禁: live 桥场次不可作为普通 replay 录制(校验失败零产出, 提示指路 sidecar)。
        MatchEngineHost.EnsureRecordable(file.Header);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.Out))!);
        File.WriteAllText(options.Out, ProtocolJson.Serialize(file));
        PrintResult(result);
        Console.WriteLine($"replay written: {options.Out} ({file.EventFingerprints.Count} events, {file.Header.TickCount} recorded ticks)");
        return 0;
    }

    private static int RunReplayCheck(string[] args)
    {
        var path = args.FirstOrDefault(a => !a.StartsWith('-') && a != "replay-check")
            ?? throw new ArgumentException("replay-check requires a replay file path");
        var file = ProtocolJson.Deserialize<ReplayFile>(File.ReadAllText(path));
        var errors = file.Header.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"invalid replay header: {string.Join(" ", errors)}");
        }

        using var engine = MatchEngineHost.CreateForReplay(file);
        var actionsByTick = file.Header.Ticks.ToDictionary(t => t.Tick, t => t.Actions);
        var commandsByTick = file.Header.Ticks
            .Where(t => t.Commands is { Count: > 0 })
            .ToDictionary(t => t.Tick, t => t.Commands!);

        var fingerprints = new List<string>();
        engine.Arm();
        var lastTick = Math.Max(file.Ticks, file.Header.Ticks.Count > 0 ? file.Header.Ticks[^1].Tick : 0);
        for (var tick = 1; tick <= lastTick && !engine.Done; tick++)
        {
            if (commandsByTick.TryGetValue(tick, out var commands))
            {
                ApplyCommands(engine, commands);
            }
            actionsByTick.TryGetValue(tick, out var actions);
            var snapshot = engine.Tick(
                actions?.GetValueOrDefault(RoleNames.Us),
                actions?.GetValueOrDefault(RoleNames.Them));
            if (snapshot.Events is { Count: > 0 })
            {
                foreach (var evt in snapshot.Events)
                {
                    fingerprints.Add($"{evt.Seq}|{evt.Tick}|{evt.Type}|{evt.Cls}|{evt.Msg}");
                }
            }
        }

        var scoreOk = engine.Scores.Us == file.FinalScores.Us && engine.Scores.Them == file.FinalScores.Them;
        var eventsOk = fingerprints.SequenceEqual(file.EventFingerprints);
        Console.WriteLine($"replay-check {path}: scores {engine.Scores.Us:0.#}:{engine.Scores.Them:0.#}"
            + $" (expected {file.FinalScores.Us:0.#}:{file.FinalScores.Them:0.#})"
            + $" events {fingerprints.Count}/{file.EventFingerprints.Count}");
        if (scoreOk && eventsOk)
        {
            Console.WriteLine("PASS: replay reproduces the recorded match bit-for-bit.");
            return 0;
        }
        var firstDiff = fingerprints.Zip(file.EventFingerprints).FirstOrDefault(p => p.First != p.Second);
        if (firstDiff.First is not null || firstDiff.Second is not null)
        {
            Console.Error.WriteLine($"first event divergence:\n  replay: {firstDiff.First ?? "(none)"}\n  record: {firstDiff.Second ?? "(none)"}");
        }
        Console.Error.WriteLine("FAIL: replay does not reproduce the recorded match.");
        return 1;
    }

    private static void ApplyCommands(MatchEngine engine, List<string> commands)
    {
        foreach (var command in commands)
        {
            var parts = command.Split(':', 3);
            if (parts.Length == 3 && parts[0] == "restart")
            {
                engine.RestartPenalty(parts[1], parts[2]);
            }
            else if (parts.Length == 2 && parts[0] == "restart_robot")
            {
                if (RoleNames.IsKnownRole(parts[1]))
                {
                    engine.RestartRobot(parts[1]);
                }
                else
                {
                    Console.Error.WriteLine($"warning: unknown recorded command '{command}' ignored");
                }
            }
            else
            {
                Console.Error.WriteLine($"warning: unknown recorded command '{command}' ignored");
            }
        }
    }

    // ---------- help ----------

    private static int Help()
    {
        PrintUsage();
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"unknown command '{command}'");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Sim.Cli — 武术擂台无头评测/回放工具

            用法:
              dotnet run --project src/Sim.Cli -- match [--seed 42|--seeds 1,2,3] [--scenario <path>]
                         [--duration 120] [--builtin-us <id>] [--builtin-them <id>]
                         [--vehicle-pack-us <id|dir>] [--vehicle-pack-them <id|dir>]
                         [--rig-us <id|json>] [--rig-them <id|json>]
                         [--controller-us <cmd>] [--controller-them <cmd>]
                         [--obs-mode-us privileged|realistic] [--obs-mode-them privileged|realistic]
                         [--camera-us off|mbri_yolo8|fast_cam15|ideal_pinhole] [--camera-them <preset>]
                         [--odom-us none|wheel_odom|wheel_odom_imu] [--odom-them <mode>]
                         [--dr off|mild|heavy | --dr-config <json>]
                         [--timeout-ms 100] [--events] [--stats] [--start-at score_block]
              dotnet run --project src/Sim.Cli -- batch [--seed 42|--seeds 1,2,3] [--scenario <path>]
                         [--duration 120] [--builtin-us <id>] [--builtin-them <id>]
                         [--vehicle-pack-us <id|dir>] [--vehicle-pack-them <id|dir>]
                         [--rig-us <id|json>] [--rig-them <id|json>]
                         [--controller-us <cmd>] [--controller-them <cmd>]
                         [--obs-mode-us/them ...] [--camera-us/them ...] [--odom-us/them ...]
                         [--dr off|mild|heavy | --dr-config <json>]
                         [--timeout-ms 100] [--parallelism 4] [--out artifacts/batch.jsonl]
                         [--record-on <loss|fault|drop|all>] [--replay-dir <dir>]
              dotnet run --project src/Sim.Cli -- replay-record --seed 42 --out replays/seed-42.json
                         [--scenario <path>] [--builtin-us <id>] [--builtin-them <id>]
                         [--vehicle-pack-us <id|dir>] [--vehicle-pack-them <id|dir>]
                         [--rig-us <id|json>] [--rig-them <id|json>]
                         [--controller-us <cmd>] [--controller-them <cmd>]
                         [--obs-mode-us/them ...] [--camera-us/them ...] [--odom-us/them ...]
                         [--dr off|mild|heavy | --dr-config <json>] [--events]
              dotnet run --project src/Sim.Cli -- replay-check replays/seed-42.json
              dotnet run --project src/Sim.Cli -- rl-env [--scenario scenarios/wushu-ring-2026-mujoco.json]
                         [--reward v4|aggression-v1|aggression-v2|aggression-v3] [--duration 120]
                         [--rig-us <id|json>] [--rig-them <id|json>]
              dotnet run --project src/Sim.Cli -- calibrate --input telemetry.json [--out calibration/report.json]
                         [--vehicle-id ID] [--base-scenario scenarios/wushu-ring-2026.json]
                         [--emit-scenario scenarios/calibrated.json] [--fidelity fidelity.json]
                         [--update-fidelity] [--force]
              dotnet run --project src/Sim.Cli -- sensor-calibration import --data-dir <MBri/data>
                         --manifest selection.json --out calibration/sensor-report.json
                         [--config config.py] [--force]
              dotnet run --project src/Sim.Cli -- vision import --manifest <json>
                         --evidence-out <dir> --out calibration/vision-import.json [--data-dir <path>] [--force]
              dotnet run --project src/Sim.Cli -- vision evaluate --evidence <dir>
                         --scenario scenarios/wushu-ring-2026.json --out calibration/vision-eval.json
                         [--max-age-ms 500] [--session <file>] [--json] [--force]
              dotnet run --project src/Sim.Cli -- vision live --source <csv>
                         --scenario scenarios/wushu-ring-2026.json --out calibration/vision-live.json
                         [--max-age-ms 500] [--json] [--force]
              dotnet run --project src/Sim.Cli -- vision live --process "<命令行>"
                         --scenario scenarios/wushu-ring-2026.json --out calibration/vision-live-process.json
                         [--realtime 1x] [--max-age-ms 500] [--json] [--force]

            说明:
              --controller-* 启动外部策略进程（JSONL stdio 协议, decide(obs) -> {"v":..,"w":..});
              缺省时对应角色使用内置 FSM。超时/坏行按零动作回退并计入 faults。
              --stats 在每个 seed 的人类摘要后追加一行机器可读在台迁移统计
              (us_falls/them_falls/us_mounts/them_mounts; 与裁判掉台判定同源的提交快照迁移)。
              --start-at score_block 仅 match: 双方内置 FSM 预推进到我方 SCORE_BLOCK 后才把
              我方交给外部策略(obs 追加 11 维 rlObservation), 对手不变; 未进入入口则返回
              no_score_block 摘要、不跑策略。展演为非门禁证据(gateEvidenceEligible=false)。
            """);
    }
}
