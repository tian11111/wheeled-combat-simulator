using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Cli;

/// <summary>
/// Shared single-match execution path used by <c>match</c>, <c>replay-record</c>
/// and <c>batch</c>: one tick loop, one controller bridge lifecycle, one set of
/// action validations. Hosts no global state — every call builds its own
/// engine, bridges and event lists, so concurrent calls (batch workers) are
/// isolated by construction and parallelism changes wall-clock only.
/// </summary>
internal static class MatchRunner
{
    /// <summary>
    /// 单场 tick 上限（10000 tick = 官方 0.05s tick 下的 500s）。CLI 的 `--duration`
    /// 校验以它为准；内核 `RunToEnd(maxTicks)` 参数化 API 不因此收紧。
    /// </summary>
    internal const int MaxTicks = 10_000;

    /// <summary>`--duration` 上限（秒）= MaxTicks × 场景 tick 长度。</summary>
    internal static double MaxDurationSeconds(double tickSeconds) => MaxTicks * tickSeconds;

    /// <summary>
    /// `--duration` 超上限的统一错误文案（match/batch 同口径）：回显原始输入、上限
    /// tick 数与对应秒数，并指明是报错而非静默截断。
    /// </summary>
    internal static string DurationCapError(string raw, double tickSeconds) =>
        $"--duration '{raw}' exceeds the {MaxTicks}-tick replay/match cap "
        + $"({MaxDurationSeconds(tickSeconds):0.###}s at {tickSeconds}s ticks); shorten the duration";

    /// <summary>
    /// SCORE_BLOCK 展演摘要（仅 <see cref="Options.StartAtScoreBlock"/> 为 true 时非
    /// null；默认关时 null ⇒ 既有摘要形状不变）。展演恒为非门禁证据。
    /// </summary>
    internal sealed record ExhibitionSummary(
        bool Handoff, string? Reason, long EntryTick, long TargetIndex, string? TargetName,
        int Retargets = 0, int Handbacks = 0, int Rehandoffs = 0)
    {
        /// <summary>R6: 展演不得标为门禁证据，也不得晋升 fidelity/盲集索引。</summary>
        public bool GateEvidenceEligible => false;
    }

    internal sealed record MatchRunResult(
        long Seed, long Ticks, Scores Scores, Scores Penalties,
        string? DoneReason, long UsFaults, long ThemFaults,
        List<string> EventFingerprints, ReplayHeader Header)
    {
        public ExhibitionSummary? Exhibition { get; init; }

        /// <summary>
        /// 每角色物理在台/离台迁移计数 (仅 `match --stats` 展示; 默认输出不变)。
        /// 掉台 = OnPlatform true→false, 上台 = false→true, 与裁判 Drop 判定同源
        /// (每 tick 提交快照的 OnPlatform), 与控制器选择无关。
        /// </summary>
        public MatchBehaviorStats? Behavior { get; init; }
    }

    /// <summary>每角色掉台/上台次数 (跨整场提交快照统计)。</summary>
    internal sealed record MatchBehaviorStats(long UsFalls, long UsMounts, long ThemFalls, long ThemMounts);

    /// <summary>在台状态迁移计数器 (逐提交快照更新; 初始快照只作基线不计数)。</summary>
    private sealed class BehaviorTracker
    {
        private bool _initialized;
        private bool _usOn;
        private bool _themOn;

        public long UsFalls { get; private set; }

        public long UsMounts { get; private set; }

        public long ThemFalls { get; private set; }

        public long ThemMounts { get; private set; }

        public void Observe(Snapshot snapshot)
        {
            var usOn = snapshot.Robots[RoleNames.Us].OnPlatform;
            var themOn = snapshot.Robots[RoleNames.Them].OnPlatform;
            if (!_initialized)
            {
                _usOn = usOn;
                _themOn = themOn;
                _initialized = true;
                return;
            }
            if (_usOn && !usOn)
            {
                UsFalls++;
            }
            else if (!_usOn && usOn)
            {
                UsMounts++;
            }
            if (_themOn && !themOn)
            {
                ThemFalls++;
            }
            else if (!_themOn && themOn)
            {
                ThemMounts++;
            }
            _usOn = usOn;
            _themOn = themOn;
        }

        public MatchBehaviorStats ToStats() => new(UsFalls, UsMounts, ThemFalls, ThemMounts);
    }

    internal sealed record Options
    {
        public string? ControllerUs { get; init; }

        public string? ControllerThem { get; init; }

        public double TimeoutMs { get; init; } = 100;

        public bool Events { get; init; }

        /// <summary>
        /// 展演模式: Arm 后先双方内置 FSM 预推进到我方 SCORE_BLOCK（共享缝
        /// <see cref="ScoreBlockExhibition"/>），交接后我方交给外部策略、对手不变。
        /// 默认 false = 逐 tick 语义与既有 match/replay-record/batch 完全一致。
        /// </summary>
        public bool StartAtScoreBlock { get; init; }

        /// <summary>t=0 端到端 RL 模式：跳过预推进，第 0 tick 即交由外部 RL 自主登台/回中/推块。</summary>
        public bool StartAtT0 { get; init; }

        /// <summary>展演清块后交回我方的内置接管风格（null/builtin = 原样默认）。</summary>
        public string? ExhibitionFallback { get; init; }

        /// <summary>Optional DR audit summary attached to MatchEngine for ReplayHeader persistence.</summary>
        public DomainRandomizationSummary? DomainRandomization { get; init; }
    }

    /// <summary>An external controller process could not be started.</summary>
    internal sealed class ControllerStartException(string message) : Exception(message);

    /// <summary>
    /// Runs one full match headlessly. External roles each get a fresh
    /// <see cref="PythonBridge"/> (one controller process per match — never
    /// shared); both bridges are disposed on every path (completed, controller
    /// start failure, exception) via the try/finally below.
    /// </summary>
    internal static MatchRunResult Run(Scenario scenario, Options options)
    {
        using var engine = MatchEngineHost.Create(scenario);
        engine.DomainRandomization = options.DomainRandomization;
        PythonBridge? usBridge = null;
        PythonBridge? themBridge = null;
        try
        {
            if (options.ControllerUs is { } usCommand)
            {
                usBridge = StartBridge(usCommand, options.TimeoutMs);
            }
            if (options.ControllerThem is { } themCommand)
            {
                themBridge = StartBridge(themCommand, options.TimeoutMs);
            }

            engine.Arm();

            // SCORE_BLOCK 展演 / t=0 端到端: 委托共享 ExhibitionSession 闭环驱动
            //（t=0 跳过预推进，由 RL 自主登台、回中、推块与掉台重登台）。
            var exhibitionSession = default(ScoreBlockExhibition.ExhibitionSession?);
            if (options.StartAtT0)
            {
                exhibitionSession = ScoreBlockExhibition.ExhibitionSession.CreateFromT0(engine, options.ExhibitionFallback);
                if (options.Events)
                {
                    var targetLabel = exhibitionSession.InitialTargetIndex >= 0
                        ? engine.Blocks[exhibitionSession.InitialTargetIndex].Name
                        : "-";
                    Console.WriteLine($"[handoff] tick=0 target={targetLabel} state=E2E_T0 prerollTicks=0");
                }
            }
            else if (options.StartAtScoreBlock)
            {
                var preroll = ScoreBlockExhibition.ArmAndPreroll(engine);
                if (!preroll.HasTarget)
                {
                    // 沿用 rl-env 口径: 不静默跑整场, 也不调用策略。
                    return new MatchRunResult(
                        scenario.Seed,
                        engine.TickIndex,
                        engine.Scores,
                        engine.RestartPenalties,
                        ScoreBlockExhibition.NoScoreBlockReason,
                        usBridge?.Faults ?? 0,
                        themBridge?.Faults ?? 0,
                        [],
                        engine.BuildReplayHeader())
                    {
                        Exhibition = new ExhibitionSummary(false, preroll.Reason, preroll.EntryTick, -1, null),
                    };
                }
                exhibitionSession = new ScoreBlockExhibition.ExhibitionSession(preroll, options.ExhibitionFallback);
                if (options.Events)
                {
                    Console.WriteLine($"[handoff] tick={preroll.EntryTick} target={engine.Blocks[preroll.TargetIndex].Name}"
                        + $" state=SCORE_BLOCK prerollTicks={preroll.PrerollTicks}");
                }
            }

            var fingerprints = new List<string>();
            var snapshots = new List<Snapshot>();
            var behavior = new BehaviorTracker();
            behavior.Observe(engine.BuildSnapshot()); // 基线: 首 tick 前的在台状态
            while (!engine.Done && snapshots.Count < MaxTicks)
            {
                RobotAction? usAction = null;
                RobotAction? themAction = null;
                if (usBridge is not null && !engine.Done)
                {
                    if (exhibitionSession is not null)
                    {
                        usAction = exhibitionSession.PrepareTick(engine)
                            ? ScoreBlockExhibition.ResolveExhibitionAction(
                                engine,
                                usBridge.Decide(exhibitionSession.BuildObservation(engine)))
                            : null;
                    }
                    else
                    {
                        usAction = usBridge.Decide(engine.BuildObservation(engine.Us));
                    }
                }
                if (themBridge is not null && !engine.Done)
                {
                    themAction = themBridge.Decide(engine.BuildObservation(engine.Them));
                }
                var snapshot = engine.Tick(usAction, themAction);
                snapshots.Add(snapshot);
                behavior.Observe(snapshot);
                exhibitionSession?.ObserveSnapshot(snapshot);
                if (snapshot.Events is { Count: > 0 })
                {
                    foreach (var evt in snapshot.Events)
                    {
                        fingerprints.Add($"{evt.Seq}|{evt.Tick}|{evt.Type}|{evt.Cls}|{evt.Msg}");
                        if (options.Events)
                        {
                            Console.WriteLine($"[{evt.Seq,4}] t={evt.T,7:0.00} {evt.Type,-16} {evt.Msg}");
                        }
                    }
                }
            }

            return new MatchRunResult(
                scenario.Seed,
                snapshots.Count,
                engine.Scores,
                engine.RestartPenalties,
                engine.Done ? snapshots[^1].DoneReason : "(未结束)",
                usBridge?.Faults ?? 0,
                themBridge?.Faults ?? 0,
                fingerprints,
                engine.BuildReplayHeader())
            {
                Exhibition = exhibitionSession is not null
                    ? new ExhibitionSummary(
                        true,
                        null,
                        exhibitionSession.EntryTick,
                        exhibitionSession.InitialTargetIndex,
                        exhibitionSession.InitialTargetIndex >= 0
                            ? engine.Blocks[exhibitionSession.InitialTargetIndex].Name
                            : null,
                        exhibitionSession.RetargetCount,
                        exhibitionSession.HandbackCount,
                        exhibitionSession.RehandoffCount)
                    : null,
                Behavior = behavior.ToStats(),
            };
        }
        finally
        {
            usBridge?.Dispose();
            themBridge?.Dispose();
        }
    }

    private static PythonBridge StartBridge(string command, double timeoutMs)
    {
        try
        {
            return PythonBridge.Start(command, timeoutMs);
        }
        catch (Exception ex)
        {
            // Preserve the legacy top-level message text (e.g. "failed to start
            // controller process: <cmd>" or the Win32 file-not-found message)
            // while marking the failure category for batch rows.
            throw new ControllerStartException(ex.Message);
        }
    }
}
