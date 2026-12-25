using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Sim.Core;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.Cli;

/// <summary>
/// 训练专用持久环境(JSONL stdin/stdout): reset/step/close。
/// 训练会话持有按内容哈希复用的 mjModel(编译一次); 每集新建 MatchEngine 运行时
/// 与独立 mjData; Arm 后双方内置 FSM 预推进到我方首次 SCORE_BLOCK, 锁定目标块;
/// 仅策略 step 向我方传动作, 对手始终内置 FSM。普通比赛路径与协议零改动。
/// </summary>
public static class RlEnvCommand
{
    private const double TargetReward = 1.0;
    private const double NotOursPenalty = -0.5;
    private const double OurDropPenalty = -1.0;
    private const double StepCost = -0.0001;
    private const double EdgeShapingScale = 0.1;
    private const long MaxPolicyTicks = 2400;
    // ---- 奖励变体(默认 v4 = 逐位不变; 变体经 --reward 显式选择并由 train.py 写入 run-config) ----
    // aggression-v1(2026-10-02, 用户指令"不能苟分, 让他动"): 随机块探索轮(seed 20261005)实测
    // 策略收敛到"保台读秒苟分"(20 场 BlockScore 事件 0-1 次 vs FSM 7), 根因是活动无收益:
    // 旧时间成本每 tick -0.0001 × 2400 = -0.24, 远低于行动风险(掉台 -1 / 目标被夺 -0.5),
    // 风险厌恶最优即原地苟。两项修正(仅本变体生效):
    // ① 时间成本抬到 -0.0004(苟满场 -0.96, **刻意仍低于掉台 -1** —— 防止学会跳台止损);
    // ② 逼近目标块稠密整形 0.04 × Δdist(机器人→目标块心; 电位型整形, 绕圈/振荡净收益≈0)。
    internal const string RewardV4 = "v4";
    internal const string RewardAggressionV1 = "aggression-v1";
    internal const string ObsProfileV1 = "v1";
    internal const string ObsProfileV2 = "v2";
    internal const string ObsProfileV3E2E = "v3_e2e";
    internal const string ObsProfileV4E2E = "v4_e2e";
    internal const string StartPhaseScoreBlock = "score_block";
    internal const string StartPhaseT0 = "t0";
    internal const string RewardCombatV1 = "combat-v1";
    internal const string RewardE2EV1 = "e2e-v1";
    internal const string RewardE2EV2 = "e2e-v2";
    internal const string RewardE2EV3 = "e2e-v3";
    private const double CombatStepCost = -0.0005;
    private const double CombatTargetReward = 8.0;
    private const double CombatTargetLostPenalty = -1.5;
    private const double CombatUsDropPenalty = -4.5;
    private const double CombatDebuffPushPenalty = -3.0;
    private const double CombatThemDropReward = 0.0;
    private const double CombatApproachScale = 0.12;
    private const double CombatApproachClampDist = 0.22;
    private const double CombatEdgeShapingScale = 1.5;
    private const double CombatCampingPenaltyPerTick = -0.0015;
    private const double CombatEdgeShieldPenalty = -0.003;
    private const double E2EMountReward = 3.0;
    private const double E2EClearEdgeReward = 1.0;
    private const double E2EClearEdgeDist = 0.38;
    private const double E2ERemountReward = 1.5;
    private const double E2EMountWaypointScale = 0.8;
    private const double E2EMountWaypointInset = 0.50;
    private const int E2EOffStageStallWindowTicks = 200;
    private const double E2EOffStageStallPenalty = -0.005;
    private const int E2EOffStageMaxTicks = 400;
    private const int E2EMaxDrops = 2;
    // e2e-v2 奖励常数（直击日志缺陷 #1/#12-#16，e2e-v1 保持逐位不变）
    private const double E2EV2TargetReward = 10.0;
    private const double E2EV2TargetLostPenalty = -2.5;
    private const double E2EV2DebuffPushPenalty = -12.0;
    private const double E2EV2UsDropPenalty = -5.0;
    private const double E2EV2ThemDropReward = 2.5;
    private const double E2EV2ScoreClockDelta = 0.8;
    private const double E2EV2InactivityPenalty = -1.5;
    private const double E2EV2RemountReward = 2.5;
    private const double E2EV2MountConfirmEdgeDist = 0.12;
    private const double E2EV2ClearEdgeDist = 0.35;
    private const double E2EV2OffStageTerminalPenalty = -3.0;
    private const double E2EV2StagingOffsetM = 0.30;
    private const double E2EV2StagingEdgeClampM = 0.18;
    private const double E2EV2StagingScale = 0.25;
    private const double E2EV2StagingClampDist = 0.15;
    private const double E2EV2HeadingAlignRadius = 0.60;
    private const double E2EV2HeadingAlignScale = 0.04;
    private const double E2EV2EdgeShapingScale = 2.0;
    private const double E2EV2ShieldBasePenalty = 0.012;
    private const double E2EV2ShieldStepPenalty = 0.002;
    private const double E2EV2ShieldMaxPenalty = 0.03;
    private const double E2EV2SmoothnessScale = 0.015;
    private const long E2EV2CampingIdleWindowTicks = 220;
    private const double E2EV2CampingPenaltyPerTick = -0.004;
    // e2e-v3 全赛程奖励常数（Phase C: 去掉 allBuffsOut / 2 掉台提前终止，打满 120s；e2e-v2 保持逐位不变）
    private const double E2EV3ThemDropReward = 4.5;
    private const double E2EV3ScoreClockDelta = 1.2;
    private const double E2EV3PostBuffOppEdgeScale = 0.6;
    private const double E2EV3PostBuffApproachScale = 0.15;
    private const double E2EV3PostBuffApproachClamp = 0.28;
    private const double E2EV3PostBuffCenterHoldScale = 0.20;
    private const double E2EV3PostBuffCenterHoldClamp = 0.30;
    private const long E2EV3PostBuffCombatIdleTicks = 240;
    private const double E2EV3PostBuffCombatIdlePenalty = -0.003;
    private const double E2EV3PostBuffContactDist = 0.45;
    private const double E2EV3TerminalScoreDiffScale = 0.5;
    private const double E2EV3TerminalScoreDiffMax = 20.0;
    // aggression-v2(2026-10-02 同日第二轮): v1 实测"动了但仍不推块"(BlockScore 0-2 次/20 场)——
    // 成功支付 +1 对掉台 -1 的 1:1 风险收益比不足, 且过程支付(边沿整形 0.1×Δ)太弱, 策略
    // 靠近块后贴着苟。抬杠杆: 推块成功 +5(风险收益 5:1) + 块进沿整形 0.5×Δ(0.3m 推进≈+0.15)。
    internal const string RewardAggressionV2 = "aggression-v2";
    // aggression-v3(2026-10-03, 衰减对策): v2 实测早期 checkpoint 能过 gate 但训练后期滑回
    // 苟分——根因是"苟满场"期望收益仍好过推块尝试失败(掉台 -1/被夺 -0.5), 价值收敛后
    // 贴着块不动成为最稳选项。v3 = v2 全部项 + **怠工惩罚**: 锁定目标块的台沿距离连续
    // 300 tick(15 s)无 ≥5 cm 新低 → -0.005/tick, 一有进展即清零(只认新低, 块被推离沿不回血)。
    // 苟满场从 -0.96 变为约 -11.5, 从"最稳选项"变成"最差选项"; 主动逼近/推块的策略不触发。
    internal const string RewardAggressionV3 = "aggression-v3";
    private const double AggressionStepCost = -0.0004;
    private const double ApproachShapingScale = 0.04;
    private const double AggressionTargetReward = 5.0;
    private const double AggressionEdgeShapingScale = 0.5;
    private const double CampingPenaltyPerTick = -0.005;
    private const long CampingIdleWindowTicks = 300;
    private const double CampingProgressThreshold = 0.05;
    // 常量与投影/预推进/目标锁定都委托 Sim.Hosting.ScoreBlockExhibition(唯一实现);
    // 这里的名字只保留给本文件的零观测长度与响应形状。
    private const int ObservationSize = ScoreBlockExhibition.ObservationSize;

    public static int Run(string[] args)
    {
        var scenarioPath = "scenarios/wushu-ring-2026-mujoco.json";
        var duration = 120.0;
        var rewardVariant = RewardV4;
        var obsProfile = ObsProfileV1;
        var startPhase = StartPhaseScoreBlock;
        var randomStartProb = 0.0;
        var edgeShield = false;
        var maxPolicyTicks = MaxPolicyTicks;
        var opponentPool = new List<string>();
        string? usPack = null;
        string? themPack = null;
        var themPackPool = new List<string>();
        var drMode = DrModeOff;
        var drBuckets = 0;
        string? rigUs = null;
        string? rigThem = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--scenario" && i + 1 < args.Length) scenarioPath = args[i + 1];
            else if (args[i] == "--reward" && i + 1 < args.Length) rewardVariant = args[i + 1];
            else if (args[i] == "--obs-profile")
            {
                if (i + 1 >= args.Length)
                {
                    EmitError("missing value for --obs-profile (expected 'v1'/'v2'/'v3_e2e'/'v4_e2e')");
                    return 2;
                }
                obsProfile = args[++i];
            }
            else if (args[i] == "--start-phase")
            {
                if (i + 1 >= args.Length)
                {
                    EmitError("missing value for --start-phase (expected 'score_block'/'t0')");
                    return 2;
                }
                startPhase = args[++i];
            }
            else if (args[i] == "--random-start-prob")
            {
                if (i + 1 >= args.Length
                    || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out randomStartProb)
                    || !double.IsFinite(randomStartProb) || randomStartProb is < 0.0 or > 1.0)
                {
                    EmitError("invalid --random-start-prob (expected a finite number in [0, 1])");
                    return 2;
                }
            }
            else if (args[i] == "--edge-shield") edgeShield = true;
            else if (args[i] == "--max-policy-ticks")
            {
                if (i + 1 >= args.Length
                    || !long.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxPolicyTicks)
                    || maxPolicyTicks <= 0)
                {
                    EmitError("invalid --max-policy-ticks (expected a positive integer)");
                    return 2;
                }
            }
            else if (args[i] == "--opponent-pool")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --opponent-pool");
                    return 2;
                }
                var entries = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (entries.Length == 0)
                {
                    EmitError("empty --opponent-pool");
                    return 2;
                }
                foreach (var entry in entries)
                {
                    if (!VehicleControllers.IsKnown(entry))
                    {
                        EmitError($"unknown opponent controller '{entry}' in --opponent-pool");
                        return 2;
                    }
                    opponentPool.Add(entry);
                }
            }
            else if (args[i] == "--us-pack")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --us-pack");
                    return 2;
                }
                usPack = args[++i];
            }
            else if (args[i] == "--them-pack")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --them-pack");
                    return 2;
                }
                themPack = args[++i];
            }
            else if (args[i] == "--them-pack-pool")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --them-pack-pool");
                    return 2;
                }
                var entries = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (entries.Length == 0)
                {
                    EmitError("empty --them-pack-pool");
                    return 2;
                }
                foreach (var entry in entries)
                {
                    themPackPool.Add(entry);
                }
            }
            else if (args[i] == "--dr")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing value for --dr (expected off|mild|heavy|mixed)");
                    return 2;
                }
                drMode = args[++i];
            }
            else if (args[i] == "--rig-us")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --rig-us");
                    return 2;
                }
                rigUs = args[++i];
            }
            else if (args[i] == "--rig-them")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    EmitError("missing or empty --rig-them");
                    return 2;
                }
                rigThem = args[++i];
            }
            else if (args[i] == "--dr-buckets")
            {
                if (i + 1 >= args.Length
                    || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out drBuckets)
                    || drBuckets < 0)
                {
                    EmitError("invalid --dr-buckets (expected a non-negative integer)");
                    return 2;
                }
            }
            else if (args[i] == "--duration" && i + 1 < args.Length
                && !TryParseDuration(args[i + 1], out duration, out var durationError))
            {
                // 启动参数非法: 明确应答一条 error 再以 2 退出, 而不是让持久环境
                // 进程在第一条请求前抛未捕获异常。
                EmitError(durationError!);
                return 2;
            }
        }
        if (!string.IsNullOrEmpty(themPack) && themPackPool.Count > 0)
        {
            EmitError("--them-pack and --them-pack-pool are mutually exclusive");
            return 2;
        }
        if (obsProfile is not (ObsProfileV1 or ObsProfileV2 or ObsProfileV3E2E or ObsProfileV4E2E))
        {
            EmitError($"unknown --obs-profile '{obsProfile}' (expected '{ObsProfileV1}'/'{ObsProfileV2}'/'{ObsProfileV3E2E}'/'{ObsProfileV4E2E}')");
            return 2;
        }
        if (startPhase is not (StartPhaseScoreBlock or StartPhaseT0))
        {
            EmitError($"unknown --start-phase '{startPhase}' (expected '{StartPhaseScoreBlock}'/'{StartPhaseT0}')");
            return 2;
        }
        if (rewardVariant is not (RewardV4 or RewardAggressionV1 or RewardAggressionV2 or RewardAggressionV3 or RewardCombatV1 or RewardE2EV1 or RewardE2EV2 or RewardE2EV3))
        {
            EmitError($"unknown --reward '{rewardVariant}' (expected '{RewardV4}'/'{RewardAggressionV1}'/'{RewardAggressionV2}'/'{RewardAggressionV3}'/'{RewardCombatV1}'/'{RewardE2EV1}'/'{RewardE2EV2}'/'{RewardE2EV3}')");
            return 2;
        }
        if (drMode is not (DrModeOff or DrModeMild or DrModeHeavy or DrModeMixed))
        {
            EmitError($"unknown --dr '{drMode}' (expected 'off'/'mild'/'heavy'/'mixed')");
            return 2;
        }
        VehicleRig? resolvedRigUs = null;
        VehicleRig? resolvedRigThem = null;
        if (rigUs is not null)
        {
            try
            {
                resolvedRigUs = VehicleRigHost.Load(rigUs);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException)
            {
                EmitError($"invalid --rig-us '{rigUs}': {ex.Message}");
                return 2;
            }
        }
        if (rigThem is not null)
        {
            try
            {
                resolvedRigThem = VehicleRigHost.Load(rigThem);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException)
            {
                EmitError($"invalid --rig-them '{rigThem}': {ex.Message}");
                return 2;
            }
        }

        var factory = new MujocoTrainingPhysicsBackendFactory();
        MatchEngine? engine = null;
        var state = new EpisodeState
        {
            RewardVariant = rewardVariant,
            ObsProfile = obsProfile,
            StartPhase = startPhase,
            RandomStartProb = randomStartProb,
            EdgeShield = edgeShield,
            MaxPolicyTicksLimit = maxPolicyTicks,
            OpponentPool = opponentPool,
            UsPack = usPack,
            ThemPack = themPack,
            ThemPackPool = themPackPool,
            DrMode = drMode,
            DrBuckets = drBuckets,
            ResolvedRigUs = resolvedRigUs,
            ResolvedRigThem = resolvedRigThem,
        };
        try
        {
            string? line;
            while ((line = Console.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var opElement)
                        || opElement.ValueKind != JsonValueKind.String)
                    {
                        throw new JsonException("request must be an object with a string 'op'.");
                    }
                    var op = opElement.GetString();
                    switch (op)
                    {
                        case "reset":
                            var seed = root.GetProperty("seed").GetInt32();
                            // Opt-in per-episode diagnostic trace. Absent or false keeps the
                            // training/evaluation response shape byte-identical.
                            var trace = root.TryGetProperty("trace", out var traceElement)
                                        && traceElement.ValueKind == JsonValueKind.True;
                            var resetTimingEnabled = root.TryGetProperty("timing", out var resetTimingElement)
                                                     && resetTimingElement.ValueKind == JsonValueKind.True;
                            var reset = Reset(factory, scenarioPath, seed, duration, state, ref engine, trace, resetTimingEnabled);
                            Emit(new { type = "reset", obs = reset.Obs, info = reset.Info });
                            break;
                        case "step":
                        {
                            if (engine is null)
                            {
                                EmitError("step before reset");
                                continue;
                            }
                            var v = root.GetProperty("v").GetDouble();
                            var w = root.GetProperty("w").GetDouble();
                            var stepTimingEnabled = root.TryGetProperty("timing", out var stepTimingElement)
                                                    && stepTimingElement.ValueKind == JsonValueKind.True;
                            var step = Step(engine, state, v, w, duration, stepTimingEnabled);
                            Emit(new { type = "step", obs = step.Obs, reward = step.Reward,
                                       terminated = step.Terminated, truncated = step.Truncated, info = step.Info });
                            break;
                        }
                        case "step_fsm":
                        {
                            if (engine is null)
                            {
                                EmitError("step_fsm before reset");
                                continue;
                            }
                            var fsmTimingEnabled = root.TryGetProperty("timing", out var fsmTimingElement)
                                                   && fsmTimingElement.ValueKind == JsonValueKind.True;
                            var stepFsm = Step(engine, state, null, null, duration, fsmTimingEnabled);
                            Emit(new { type = "step", obs = stepFsm.Obs, reward = stepFsm.Reward,
                                       terminated = stepFsm.Terminated, truncated = stepFsm.Truncated, info = stepFsm.Info });
                            break;
                        }
                        case "export_replay":
                        {
                            if (engine is null)
                            {
                                EmitError("export_replay before reset");
                                continue;
                            }
                            if (!root.TryGetProperty("path", out var pathElement)
                                || pathElement.ValueKind != JsonValueKind.String
                                || string.IsNullOrWhiteSpace(pathElement.GetString()))
                            {
                                EmitError("export_replay requires a non-empty string 'path'");
                                continue;
                            }
                            var postTicks = 0;
                            if (root.TryGetProperty("post_ticks", out var postTicksElement))
                            {
                                if (postTicksElement.ValueKind != JsonValueKind.Number
                                    || !postTicksElement.TryGetInt32(out postTicks)
                                    || postTicks < 0 || postTicks > 600)
                                {
                                    EmitError("export_replay 'post_ticks' must be an integer in [0, 600]");
                                    continue;
                                }
                            }
                            var exported = ExportReplay(engine, state, pathElement.GetString()!, postTicks);
                            Emit(new
                            {
                                type = "replay_exported",
                                path = exported.Path,
                                ticks = exported.Ticks,
                                recorded_ticks = exported.RecordedTicks,
                                events = exported.Events,
                                final_score_us = exported.FinalScoreUs,
                                final_score_them = exported.FinalScoreThem,
                                done_reason = exported.DoneReason,
                            });
                            break;
                        }
                        case "close":
                            engine?.Dispose();
                            engine = null;
                            factory.ReleaseAll();
                            Emit(new { type = "closed" });
                            return 0;
                        default:
                            EmitError($"unknown op: {op}");
                            break;
                    }
                }
                catch (Exception exc) when (exc is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
                {
                    engine?.Dispose();
                    engine = null;
                    factory.ReleaseAll();
                    EmitError($"bad request: {exc.Message}");
                }
                catch (Exception exc)
                {
                    engine?.Dispose();
                    engine = null;
                    factory.ReleaseAll();
                    EmitError($"request failed: {exc.Message}");
                }
            }
        }
        finally
        {
            // Episode owns mjData; training factory owns shared mjModels.
            engine?.Dispose();
            factory.ReleaseAll();
        }
        return 0;
    }

    private static void Emit(object payload) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, JsonOptions()));

    private static void EmitError(string message) =>
        Emit(new { type = "error", message });

    /// <summary>
    /// `--duration` 解析必须用不变文化: 逗号小数点区域会把 "120.5" 静默读成 1205;
    /// 非法取值则由调用方应答 error 并退出, 不抛未捕获异常。
    /// </summary>
    internal static bool TryParseDuration(string? raw, out double seconds, out string? error)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
            || !double.IsFinite(seconds) || seconds <= 0)
        {
            seconds = 0;
            error = $"invalid --duration '{raw}' (expected a finite positive number of seconds)";
            return false;
        }
        error = null;
        return true;
    }

    // 静态单例: JsonSerializerOptions 的元数据缓存挂在实例上, 持久进程逐 tick new 会
    // 每步重建元数据（训练热路径）。选项内容与旧实现逐字节一致, 输出不变。
    private static readonly JsonSerializerOptions JsonOptionsInstance = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static JsonSerializerOptions JsonOptions() => JsonOptionsInstance;

    private sealed class EpisodeState
    {
        public Scenario Scenario = new();
        public bool NoScoreBlock;

        /// <summary>奖励变体(--reward, 会话级): v4 = 逐位不变默认; aggression-v1..v3 / combat-v1 / e2e-v1。</summary>
        public string RewardVariant = RewardV4;
        public string ObsProfile = ObsProfileV1;
        public string StartPhase = StartPhaseScoreBlock;
        public double RandomStartProb;
        public bool EdgeShield;
        public long MaxPolicyTicksLimit = MaxPolicyTicks;
        public IReadOnlyList<string> OpponentPool = Array.Empty<string>();
        public string? UsPack;
        public string? ThemPack;
        public IReadOnlyList<string> ThemPackPool = Array.Empty<string>();
        public string DrMode = DrModeOff;
        public int DrBuckets;
        public string EffectiveDrPreset = DrModeOff;
        public VehicleRig? ResolvedRigUs;
        public VehicleRig? ResolvedRigThem;

        /// <summary>v4_e2e / e2e-v2 反馈与事件计数状态。</summary>
        public double PrevCmdV;
        public double PrevCmdW;
        public bool PrevShieldActive;
        public int ConsecutiveShieldTicks;
        public long LastTargetUsContactTick = long.MinValue / 2;
        public int SimDrops;
        public int InactivityPenalties;
        public int ScoreClockUs;
        public int ScoreClockThem;
        public long PostBuffCombatIdleTicks;
        public double PostBuffThemMinEdge = double.NaN;

        /// <summary>aggression-v3 / combat-v1 / e2e-v1 怠工惩罚状态: 目标块台沿距离已达新低 / 连续无进展 tick 数。</summary>
        public double CampingBaselineEdge = double.NaN;
        public long CampingIdleTicks;
        public int UsDebuffPushes;
        public int ThemDrops;
        public int EdgeShieldTriggers;

        /// <summary>t=0 端到端阶段进度与重登台计数。</summary>
        public bool HasMountedEver;
        public int MountTick = -1;
        public bool HasClearedEdge;
        public int RemountCount;
        public bool AwaitingRemount;
        public bool LeftPlatformSinceDrop;
        public int OffStageTicks;
        public int LastScoredTargetIndex = -1;
        public long LastScoredOutcomeTick = -1;
        public string LastScoredContactRole = "";
        public (double X, double Y)[] InitialBlockPositions = [];

        /// <summary>Diagnostic trace opt-in (set per episode by the <c>reset</c> request).</summary>
        public bool Trace;

        public long LastSeq;
        public int Seed;
        public int EntryTick;
        public int TargetIndex = -1;
        public long PolicyTicks;
        public int TargetBlockScores;
        public int TargetBlockOffs;
        public int UsDrops;
        public int UsBlockScoreEvents;
        public int ThemBlockScoreEvents;
        public int UnownedBlockOffs;
        public bool AttributionAmbiguous;
        public double EntryTargetX;
        public double EntryTargetY;
        public long TargetOutcomeTick = -1;
    }

    private static int ObsSize(EpisodeState state) => state.ObsProfile switch
    {
        ObsProfileV4E2E => ScoreBlockExhibition.ObservationSizeV4E2E,
        ObsProfileV3E2E => ScoreBlockExhibition.ObservationSizeV3E2E,
        ObsProfileV2 => ScoreBlockExhibition.ObservationSizeV2,
        _ => ObservationSize,
    };

    private static bool HasV2Info(EpisodeState state) =>
        state.RewardVariant is RewardCombatV1 or RewardE2EV1 or RewardE2EV2
        || state.ObsProfile is ObsProfileV2 or ObsProfileV3E2E or ObsProfileV4E2E
        || state.StartPhase == StartPhaseT0
        || state.EdgeShield;

    private const string DrModeOff = "off";
    private const string DrModeMild = "mild";
    private const string DrModeHeavy = "heavy";
    private const string DrModeMixed = "mixed";

    internal static string ResolveDrPreset(string drMode, int drSeed) => drMode switch
    {
        DrModeOff => DrModeOff,
        DrModeMild => DrModeMild,
        DrModeHeavy => DrModeHeavy,
        DrModeMixed => (Math.Abs((long)drSeed) % 10) switch
        {
            < 3 => DrModeOff,   // 30% nominal
            < 8 => DrModeMild,  // 50% mild
            _ => DrModeHeavy,   // 20% heavy
        },
        _ => throw new ArgumentException($"Unsupported DR mode '{drMode}'.", nameof(drMode)),
    };

    private static Scenario EpisodeScenario(string basePath, int seed, double duration, EpisodeState state)
    {
        var scenario = ProtocolJson.Deserialize<Scenario>(File.ReadAllText(basePath))
                      ?? throw new InvalidOperationException($"scenario '{basePath}' failed to deserialize");
        scenario = scenario with { Seed = seed, Field = scenario.Field with { MatchDuration = duration } };
        var isV4Path = state.ObsProfile == ObsProfileV4E2E || state.RewardVariant == RewardE2EV2;

        static double HashUnit(string salt) => (uint)DeterministicRandom.HashString32(salt) / 4294967296.0;
        static uint HashMixV4(string salt) => (uint)DeterministicRandom.Mix32(DeterministicRandom.HashString32(salt));
        static double HashUnitV4(string salt) => HashMixV4(salt) / 4294967296.0;

        if (!isV4Path && state.StartPhase == StartPhaseT0 && state.RandomStartProb > 0.0)
        {
            if (HashUnit($"e2e-spawn-gate:{seed}") < state.RandomStartProb)
            {
                var fieldModel = new FieldModel(scenario.Field);
                var side = (int)(HashUnit($"e2e-spawn-side:{seed}") * 4.0) % 4;
                var along = fieldModel.El + 0.28 + HashUnit($"e2e-spawn-pos:{seed}") * Math.Max(0.01, (fieldModel.Er - fieldModel.El) - 0.56);
                var (lx, ly) = side switch
                {
                    0 => (along, fieldModel.El - 0.36),
                    1 => (along, fieldModel.Er + 0.36),
                    2 => (fieldModel.El - 0.36, along),
                    _ => (fieldModel.Er + 0.36, along),
                };
                var (wx, wy) = fieldModel.Transform.LocalToWorldPoint(lx, ly);
                var themStart = scenario.Field.Starts.GetValueOrDefault(RoleNames.Them);
                if (themStart is not null && Js.Hypot(wx - themStart.X, wy - themStart.Y) < 0.65)
                {
                    (wx, wy) = fieldModel.Transform.LocalToWorldPoint(2.0 * fieldModel.Center - lx, 2.0 * fieldModel.Center - ly);
                }
                var heading = (HashUnit($"e2e-spawn-th:{seed}") * 2.0 - 1.0) * Math.PI;
                var starts = new Dictionary<string, Pose2>(scenario.Field.Starts, StringComparer.Ordinal)
                {
                    [RoleNames.Us] = new Pose2 { X = wx, Y = wy, Th = heading },
                };
                scenario = scenario with { Field = scenario.Field with { Starts = starts } };
            }
        }
        if (state.OpponentPool.Count > 0 || !string.IsNullOrEmpty(state.UsPack)
            || !string.IsNullOrEmpty(state.ThemPack) || state.ThemPackPool.Count > 0)
        {
            var vehicles = scenario.Vehicles is not null
                ? new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal)
                : new Dictionary<string, VehicleProfile>(StringComparer.Ordinal);
            if (state.OpponentPool.Count > 0)
            {
                var oppIdx = isV4Path
                    ? (int)(HashMixV4($"rl-opp:{seed}") % (uint)state.OpponentPool.Count)
                    : (int)(Math.Abs((long)seed) % state.OpponentPool.Count);
                var opponent = state.OpponentPool[oppIdx];
                var them = vehicles.TryGetValue(RoleNames.Them, out var existingThem) && existingThem is not null
                    ? existingThem
                    : VehicleProfile.Default;
                vehicles[RoleNames.Them] = them with { Controller = opponent };
            }
            if (!string.IsNullOrEmpty(state.UsPack))
            {
                var us = vehicles.TryGetValue(RoleNames.Us, out var existingUs) && existingUs is not null
                    ? existingUs
                    : VehicleProfile.Default;
                vehicles[RoleNames.Us] = us with { CollisionPack = state.UsPack };
            }
            if (state.ThemPackPool.Count > 0)
            {
                var packIdx = (int)(HashMixV4($"rl-them-pack:{seed}") % (uint)state.ThemPackPool.Count);
                var token = state.ThemPackPool[packIdx];
                var resolvedPack = string.Equals(token, "default", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(token, "none", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : token;
                var them = vehicles.TryGetValue(RoleNames.Them, out var existingThem) && existingThem is not null
                    ? existingThem
                    : VehicleProfile.Default;
                vehicles[RoleNames.Them] = them with { CollisionPack = resolvedPack };
            }
            else if (!string.IsNullOrEmpty(state.ThemPack))
            {
                var them = vehicles.TryGetValue(RoleNames.Them, out var existingThem) && existingThem is not null
                    ? existingThem
                    : VehicleProfile.Default;
                vehicles[RoleNames.Them] = them with { CollisionPack = state.ThemPack };
            }
            scenario = scenario with { Vehicles = vehicles };
        }

        if (state.ResolvedRigUs is not null)
        {
            scenario = VehicleRigHost.ApplyRig(scenario, RoleNames.Us, state.ResolvedRigUs);
        }
        if (state.ResolvedRigThem is not null)
        {
            scenario = VehicleRigHost.ApplyRig(scenario, RoleNames.Them, state.ResolvedRigThem);
        }

        if (state.DrMode == DrModeOff)
        {
            state.EffectiveDrPreset = DrModeOff;
        }
        else
        {
            var drSeed = state.DrBuckets > 0
                ? (isV4Path
                    ? (int)(HashMixV4($"rl-dr:{seed}") % (uint)state.DrBuckets)
                    : (int)(Math.Abs((long)seed) % state.DrBuckets))
                : seed;
            var effectivePreset = ResolveDrPreset(state.DrMode, drSeed);
            state.EffectiveDrPreset = effectivePreset;
            if (effectivePreset != DrModeOff)
            {
                var (derived, _) = DomainRandomizer.Apply(scenario, effectivePreset, drSeed, matchIndex: 0);
                scenario = derived;
            }
        }

        // v4 修复: 随机台下出生必须在 DomainRandomizer.Apply 之后应用，避免被 clamp 回 StartZones[Us]。
        if (isV4Path && state.StartPhase == StartPhaseT0 && state.RandomStartProb > 0.0
            && HashUnitV4($"e2e-spawn-gate:{seed}") < state.RandomStartProb)
        {
            var fieldModel = new FieldModel(scenario.Field);
            var minBound = 0.20;
            var maxBound = Math.Max(minBound + 0.01, scenario.Field.FieldSize - 0.20);
            var kindRoll = HashUnitV4($"v4-spawn-kind:{seed}");
            var side = (int)(HashUnitV4($"e2e-spawn-side:{seed}") * 4.0) % 4;
            double lx;
            double ly;
            if (kindRoll < 0.50)
            {
                // 50% 四边直道，覆盖距台沿 0.24..0.52m（贴台阶到近外墙全区间）。
                var along = fieldModel.El + 0.10 + HashUnitV4($"e2e-spawn-pos:{seed}") * Math.Max(0.01, (fieldModel.Er - fieldModel.El) - 0.20);
                var offset = 0.24 + HashUnitV4($"v4-spawn-off:{seed}") * 0.28;
                (lx, ly) = side switch
                {
                    0 => (along, fieldModel.El - offset),
                    1 => (along, fieldModel.Er + offset),
                    2 => (fieldModel.El - offset, along),
                    _ => (fieldModel.Er + offset, along),
                };
            }
            else if (kindRoll < 0.80)
            {
                // 30% 近外墙（距场外围墙 0.20..0.32m，模拟真实掉台顶墙）。
                var wallOffset = 0.20 + HashUnitV4($"v4-spawn-wall:{seed}") * 0.12;
                var along = minBound + 0.10 + HashUnitV4($"e2e-spawn-pos:{seed}") * Math.Max(0.01, (maxBound - minBound) - 0.20);
                (lx, ly) = side switch
                {
                    0 => (along, wallOffset),
                    1 => (along, scenario.Field.FieldSize - wallOffset),
                    2 => (wallOffset, along),
                    _ => (scenario.Field.FieldSize - wallOffset, along),
                };
            }
            else
            {
                // 20% 四个外角区间 [0.24..0.58] × [0.24..0.58]。
                var cxOff = 0.24 + HashUnitV4($"v4-spawn-cx:{seed}") * 0.34;
                var cyOff = 0.24 + HashUnitV4($"v4-spawn-cy:{seed}") * 0.34;
                (lx, ly) = side switch
                {
                    0 => (cxOff, cyOff),
                    1 => (scenario.Field.FieldSize - cxOff, cyOff),
                    2 => (cxOff, scenario.Field.FieldSize - cyOff),
                    _ => (scenario.Field.FieldSize - cxOff, scenario.Field.FieldSize - cyOff),
                };
            }
            lx = Math.Clamp(lx, minBound, maxBound);
            ly = Math.Clamp(ly, minBound, maxBound);
            // 兜底保证出生点严格在台外。
            if (lx >= fieldModel.El && lx <= fieldModel.Er && ly >= fieldModel.El && ly <= fieldModel.Er)
            {
                lx = Math.Max(minBound, fieldModel.El - 0.28);
            }
            var (wx, wy) = fieldModel.Transform.LocalToWorldPoint(lx, ly);
            var themStart = scenario.Field.Starts.GetValueOrDefault(RoleNames.Them);
            if (themStart is not null && Js.Hypot(wx - themStart.X, wy - themStart.Y) < 0.65)
            {
                (wx, wy) = fieldModel.Transform.LocalToWorldPoint(
                    Math.Clamp(2.0 * fieldModel.Center - lx, minBound, maxBound),
                    Math.Clamp(2.0 * fieldModel.Center - ly, minBound, maxBound));
            }
            var heading = (HashUnitV4($"e2e-spawn-th:{seed}") * 2.0 - 1.0) * Math.PI;
            var starts = new Dictionary<string, Pose2>(scenario.Field.Starts, StringComparer.Ordinal)
            {
                [RoleNames.Us] = new Pose2 { X = wx, Y = wy, Th = heading },
            };
            scenario = scenario with { Field = scenario.Field with { Starts = starts } };
        }
        return scenario;
    }

    private static (double[] Obs, Dictionary<string, object?> Info) Reset(
        MujocoTrainingPhysicsBackendFactory factory, string scenarioPath, int seed,
        double duration, EpisodeState state, ref MatchEngine? engineRef, bool trace, bool timing)
    {
        var totalTimer = timing ? Stopwatch.StartNew() : null;
        engineRef?.Dispose();
        engineRef = null;
        var scenario = EpisodeScenario(scenarioPath, seed, duration, state);
        state.Scenario = scenario;
        var engine = MatchEngineHost.Create(scenario, null, factory);
        engineRef = engine;
        engine.Arm();
        var resetMs = totalTimer?.Elapsed.TotalMilliseconds ?? 0.0;

        state.NoScoreBlock = false;
        state.Trace = trace;
        state.Seed = seed;
        state.PolicyTicks = 0;
        state.CampingBaselineEdge = double.NaN;
        state.CampingIdleTicks = 0;
        state.UsDebuffPushes = 0;
        state.ThemDrops = 0;
        state.EdgeShieldTriggers = 0;
        state.PrevCmdV = 0.0;
        state.PrevCmdW = 0.0;
        state.PrevShieldActive = false;
        state.ConsecutiveShieldTicks = 0;
        state.LastTargetUsContactTick = long.MinValue / 2;
        state.SimDrops = 0;
        state.InactivityPenalties = 0;
        state.ScoreClockUs = 0;
        state.ScoreClockThem = 0;
        state.PostBuffCombatIdleTicks = 0;
        state.PostBuffThemMinEdge = double.NaN;
        state.HasMountedEver = false;
        state.MountTick = -1;
        state.HasClearedEdge = false;
        state.RemountCount = 0;
        state.AwaitingRemount = false;
        state.LeftPlatformSinceDrop = false;
        state.OffStageTicks = 0;
        state.LastScoredTargetIndex = -1;
        state.LastScoredOutcomeTick = -1;
        state.LastScoredContactRole = "";
        state.InitialBlockPositions = engine.Blocks.Select(b => (b.X, b.Y)).ToArray();
        state.LastSeq = LatestEventSequence(engine);
        state.EntryTick = -1;
        state.TargetIndex = -1;
        state.TargetBlockScores = 0;
        state.TargetBlockOffs = 0;
        state.UsDrops = 0;
        state.UsBlockScoreEvents = 0;
        state.ThemBlockScoreEvents = 0;
        state.UnownedBlockOffs = 0;
        state.AttributionAmbiguous = false;
        state.EntryTargetX = double.NaN;
        state.EntryTargetY = double.NaN;
        state.TargetOutcomeTick = -1;

        if (state.StartPhase == StartPhaseT0)
        {
            state.EntryTick = 0;
            state.NoScoreBlock = false;
            state.TargetIndex = ScoreBlockExhibition.FindNearestOnStageBuffIndex(engine);
            if (state.TargetIndex >= 0)
            {
                state.EntryTargetX = engine.Blocks[state.TargetIndex].X;
                state.EntryTargetY = engine.Blocks[state.TargetIndex].Y;
            }
            state.LastSeq = LatestEventSequence(engine);
            var (t0Obs, t0Info) = BuildObservation(engine, state, seed,
                engine.Field.OnPlatform(engine.Us.X, engine.Us.Y), engine.Scenario.Field.MatchDuration);
            var t0InfoOut = Info(engine, state, seed, state.TargetIndex >= 0 ? state.TargetIndex : null);
            foreach (var kv in t0Info) t0InfoOut[kv.Key] = kv.Value;
            t0InfoOut["pre_roll_ticks"] = 0;
            AttachTrace(t0InfoOut, engine, state);
            AttachResetTiming(t0InfoOut, timing, resetMs, 0, null, totalTimer);
            return (t0Obs, t0InfoOut);
        }

        // 预推进: 双方内置 FSM, 直到我方首次 SCORE_BLOCK 或比赛结束。
        // 目标锁定/预推进语义的唯一实现在 Sim.Hosting.ScoreBlockExhibition。
        var prerollTimer = timing ? Stopwatch.StartNew() : null;
        var preroll = ScoreBlockExhibition.ArmAndPreroll(engine);
        var guard = preroll.PrerollTicks;
        prerollTimer?.Stop();

        if (preroll.NoScoreBlock)
        {
            state.NoScoreBlock = true;
            // 旧口径: 未进 SCORE_BLOCK 时 entry_tick 保持 -1; 已进入但没有可锁定增益块
            // 时 entry_tick 记录当时的 tick, 并显式给出 reason。
            var noValidTarget = preroll.Reason == ScoreBlockExhibition.NoValidTargetReason;
            if (noValidTarget)
            {
                state.EntryTick = preroll.EntryTick;
            }
            var info = Info(engine, state, seed, null);
            info["no_score_block"] = true;
            if (noValidTarget)
            {
                info["reason"] = preroll.Reason;
            }
            info["pre_roll_ticks"] = guard;
            AttachTrace(info, engine, state);
            AttachResetTiming(info, timing, resetMs, guard, prerollTimer, totalTimer);
            return (new double[ObsSize(state)], info);
        }

        state.EntryTick = preroll.EntryTick;
        state.TargetIndex = preroll.TargetIndex;
        state.EntryTargetX = engine.Blocks[state.TargetIndex].X;
        state.EntryTargetY = engine.Blocks[state.TargetIndex].Y;
        // Ignore Arm/mount/search events; strategy metrics start at stage entry.
        state.LastSeq = LatestEventSequence(engine);
        var (obs, entryInfo) = BuildObservation(engine, state, seed,
            preroll.EntrySnapshot.Robots[RoleNames.Us].OnPlatform, preroll.EntrySnapshot.Timer);
        var infoOut = Info(engine, state, seed, null);
        foreach (var kv in entryInfo) infoOut[kv.Key] = kv.Value;
        AttachTrace(infoOut, engine, state);
        AttachResetTiming(infoOut, timing, resetMs, guard, prerollTimer, totalTimer);
        return (obs, infoOut);
    }

    private static (double[] Obs, double Reward, bool Terminated, bool Truncated, Dictionary<string, object?> Info) Step(
        MatchEngine engine, EpisodeState state, double? v, double? w, double duration, bool timing)
    {
        var totalTimer = timing ? Stopwatch.StartNew() : null;
        if (state.NoScoreBlock)
        {
            // 未进入阶段的 seed: 首个 step 不执行动作, 立即零成功终止(保留该 seed 于评测)。
            var zeroInfo = Info(engine, state, state.Seed, null);
            zeroInfo["no_score_block"] = true;
            AttachTrace(zeroInfo, engine, state);
            AttachStepTiming(zeroInfo, timing, tickMs: 0.0, totalTimer);
            return (new double[ObsSize(state)], 0.0, true, false, zeroInfo);
        }

        var edgeBefore = EdgeDistance(engine, state.TargetIndex);
        var isE2EPhase = state.StartPhase == StartPhaseT0;
        var isE2EV2 = state.RewardVariant == RewardE2EV2;
        var isE2EV3 = state.RewardVariant == RewardE2EV3;
        var isE2EV2Like = isE2EV2 || isE2EV3;
        var isE2EReward = state.RewardVariant == RewardE2EV1 || isE2EV2Like;
        var isCombat = state.RewardVariant == RewardCombatV1;
        var aggression = state.RewardVariant is RewardAggressionV1 or RewardAggressionV2 or RewardAggressionV3;
        var aggressionV2 = state.RewardVariant is RewardAggressionV2 or RewardAggressionV3;
        var blockDistBefore = (aggression || isCombat || isE2EReward) ? TargetBlockDistance(engine, state.TargetIndex) : double.NaN;
        var fullOnBefore = (isE2EPhase || isE2EReward) && engine.PhysicsBackend.FullOn(engine.Us);
        var centerOnBefore = (isE2EV2Like || state.ObsProfile == ObsProfileV4E2E) && engine.Field.OnPlatform(engine.Us.X, engine.Us.Y);
        var stageDistBefore = isE2EV2Like ? StagingPointDistance(engine, state.TargetIndex) : double.NaN;
        var headingAlignBefore = isE2EV2Like ? HeadingPushAlignment(engine, state.TargetIndex) : double.NaN;
        var themOnBefore = isE2EV3 && engine.Field.OnPlatform(engine.Them.X, engine.Them.Y);
        var themEdgeBefore = (isE2EV3 && themOnBefore) ? engine.Field.DistToNearestEdge(engine.Them.X, engine.Them.Y) : double.NaN;
        var oppDistBefore = isE2EV3 ? Js.Hypot(engine.Them.X - engine.Us.X, engine.Them.Y - engine.Us.Y) : double.NaN;
        var selfCenterDistBefore = isE2EV3 ? Js.Hypot(engine.Us.X - engine.Field.CenterWorld.X, engine.Us.Y - engine.Field.CenterWorld.Y) : double.NaN;
        var hasClearedEdgeBefore = state.HasClearedEdge;
        var mountWpDistBefore = (isE2EPhase || isE2EReward) ? InteriorMountWaypointDistance(engine) : double.NaN;
        var wasOut = engine.Blocks.Select(b => b.Out).ToArray();
        state.PolicyTicks++;
        var tickTimer = timing ? Stopwatch.StartNew() : null;
        var shieldTriggeredThisStep = false;
        var stepNormV = 0.0;
        var stepNormW = 0.0;
        var prevCmdVForStep = state.PrevCmdV;
        var prevCmdWForStep = state.PrevCmdW;
        Snapshot snapshot;
        if (v is null)
        {
            snapshot = engine.Tick(null, null);   // 内置 FSM 驱动我方(基线对照口径，不经缩放/护盾)
        }
        else
        {
            var cmdV = v.Value;
            var cmdW = w ?? 0.0;
            if (state.ObsProfile is ObsProfileV2 or ObsProfileV3E2E or ObsProfileV4E2E)
            {
                stepNormV = Math.Max(-1.0, Math.Min(1.0, cmdV));
                stepNormW = Math.Max(-1.0, Math.Min(1.0, cmdW));
                (cmdV, cmdW) = ScoreBlockExhibition.ScaleNormalizedAction(cmdV, cmdW, engine.Us.Vehicle);
            }
            if (state.EdgeShield)
            {
                var (shieldedV, shieldedW) = ScoreBlockExhibition.ApplyEdgeSafetyShield(engine, cmdV, cmdW);
                if (Math.Abs(shieldedV - cmdV) > 1e-9 || Math.Abs(shieldedW - cmdW) > 1e-9)
                {
                    shieldTriggeredThisStep = true;
                    state.EdgeShieldTriggers++;
                }
                (cmdV, cmdW) = (shieldedV, shieldedW);
            }
            snapshot = engine.Tick(new RobotAction { V = cmdV, W = cmdW }, null);
            state.PrevCmdV = stepNormV;
            state.PrevCmdW = stepNormW;
            state.PrevShieldActive = shieldTriggeredThisStep;
        }
        tickTimer?.Stop();
        var events = engine.Events.Events.Where(e => e.Seq > state.LastSeq).ToList();
        state.LastSeq = LatestEventSequence(engine);
        state.UsBlockScoreEvents += events.Count(e => e.Kind == EventKind.BlockScore && !e.Neutral && e.Robot.IsUs);
        state.ThemBlockScoreEvents += events.Count(e => e.Kind == EventKind.BlockScore && !e.Neutral && !e.Robot.IsUs);
        state.UnownedBlockOffs += events.Count(e => e.Kind == EventKind.BlockOff);

        var reward = (isCombat || isE2EReward) ? CombatStepCost : (aggression ? AggressionStepCost : StepCost);
        var terminated = false;
        var truncated = false;
        var targetScored = false;
        var targetLost = false;
        var attributionAmbiguous = false;
        var simDropped = isE2EV2Like && events.Any(e => e.Kind == EventKind.SimultaneousDrop);
        var usDropped = events.Any(e => e.Kind == EventKind.Drop && !e.Neutral && e.Robot.IsUs) || simDropped;
        var (combatEventReward, usDebuffPushes, themDropsByUs, scUsDelta, scThemDelta, inactUsDelta) = isE2EV3
            ? EvaluateE2EV3Events(events)
            : (isE2EV2
                ? EvaluateE2EV2Events(events)
                : (EvaluateCombatEvents(events) is var ce ? (ce.RewardDelta, ce.UsDebuffPushes, ce.ThemDropsByUs, 0, 0, 0) : default));
        state.UsDebuffPushes += usDebuffPushes;
        state.ThemDrops += themDropsByUs;
        state.ScoreClockUs += scUsDelta;
        state.ScoreClockThem += scThemDelta;
        state.InactivityPenalties += inactUsDelta;
        if (simDropped) state.SimDrops++;
        var blockStates = Enumerable.Range(0, engine.Blocks.Count)
            .Select(i => (engine.Blocks[i].Name, engine.Blocks[i].Kind, wasOut[i], engine.Blocks[i].Out)).ToArray();
        var eventFacts = events.Select(e => (e.Kind, e.Robot.IsUs, e.Neutral, e.Tick, EventBlockName(e))).ToArray();

        if (isE2EPhase || isE2EReward)
        {
            var stepBuffScores = 0;
            var stepBuffLost = 0;
            for (var i = 0; i < engine.Blocks.Count; i++)
            {
                if (!wasOut[i] && engine.Blocks[i].Out && engine.Blocks[i].Kind == BlockKind.Buff)
                {
                    var attr = ClassifyTargetOutcome(i, engine.Blocks[i].Name, blockStates, eventFacts, engine.TickIndex);
                    if (attr.Ambiguous)
                    {
                        attributionAmbiguous = true;
                        state.AttributionAmbiguous = true;
                    }
                    if (attr.TargetScored)
                    {
                        stepBuffScores++;
                        state.TargetBlockScores++;
                        state.LastScoredTargetIndex = i;
                        state.LastScoredOutcomeTick = engine.TickIndex;
                        state.LastScoredContactRole = engine.Blocks[i].LastContactRole ?? "";
                        state.TargetOutcomeTick = engine.TickIndex;
                        targetScored = true;
                    }
                    else if (attr.TargetLost)
                    {
                        stepBuffLost++;
                        state.TargetBlockOffs += attr.TargetBlockOff ? 1 : 0;
                        targetLost = true;
                    }
                }
            }

            if (isE2EV2Like)
            {
                reward += stepBuffScores * E2EV2TargetReward + stepBuffLost * E2EV2TargetLostPenalty;
            }
            else if (isE2EReward)
            {
                reward += stepBuffScores * CombatTargetReward + stepBuffLost * CombatTargetLostPenalty;
            }
            else if (isCombat)
            {
                reward += stepBuffScores * CombatTargetReward + stepBuffLost * CombatTargetLostPenalty;
            }
            else
            {
                reward += stepBuffScores * (aggressionV2 ? AggressionTargetReward : TargetReward)
                        + stepBuffLost * NotOursPenalty;
            }

            if (usDropped)
            {
                reward += isE2EV2Like ? E2EV2UsDropPenalty : ((isE2EReward || isCombat) ? CombatUsDropPenalty : OurDropPenalty);
                state.UsDrops++;
                state.OffStageTicks = 0;
                if (isE2EV2Like)
                {
                    state.HasClearedEdge = false;
                    state.AwaitingRemount = true;
                    state.LeftPlatformSinceDrop = false;
                    state.CampingBaselineEdge = double.NaN;
                    state.CampingIdleTicks = 0;
                    state.PostBuffCombatIdleTicks = 0;
                    state.PostBuffThemMinEdge = double.NaN;
                }
            }
            if (isE2EV2Like)
            {
                reward += combatEventReward;
                if (shieldTriggeredThisStep)
                {
                    state.ConsecutiveShieldTicks++;
                    var shieldPen = Math.Min(E2EV2ShieldMaxPenalty,
                        E2EV2ShieldBasePenalty + E2EV2ShieldStepPenalty * (state.ConsecutiveShieldTicks - 1));
                    reward -= shieldPen;
                }
                else
                {
                    state.ConsecutiveShieldTicks = 0;
                }
                if (v is not null && state.PolicyTicks > 1)
                {
                    var dv = stepNormV - prevCmdVForStep;
                    var dw = stepNormW - prevCmdWForStep;
                    reward -= E2EV2SmoothnessScale * (dv * dv + 0.5 * dw * dw);
                }
            }
            else if (isE2EReward || isCombat)
            {
                reward += combatEventReward;
                if (shieldTriggeredThisStep)
                {
                    reward += CombatEdgeShieldPenalty;
                }
            }

            if (state.TargetIndex >= 0 && state.TargetIndex < engine.Blocks.Count
                && !engine.Blocks[state.TargetIndex].Out
                && string.Equals(engine.Blocks[state.TargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
            {
                state.LastTargetUsContactTick = engine.TickIndex;
            }

            if (isE2EV2Like)
            {
                var centerOnAfter = engine.Field.OnPlatform(engine.Us.X, engine.Us.Y);
                var signedEdgeAfter = ScoreBlockExhibition.SignedEdgeDistance(engine.Field, engine.Us.X, engine.Us.Y);
                var mountConfirmed = (centerOnAfter && signedEdgeAfter >= E2EV2MountConfirmEdgeDist)
                    || engine.PhysicsBackend.FullOn(engine.Us);
                if (state.AwaitingRemount && !centerOnAfter)
                {
                    state.LeftPlatformSinceDrop = true;
                }
                if (!state.HasMountedEver && mountConfirmed)
                {
                    state.HasMountedEver = true;
                    state.MountTick = (int)engine.TickIndex;
                    reward += E2EMountReward;
                }
                else if (TryConsumeE2EV2Remount(
                    state.HasMountedEver,
                    ref state.AwaitingRemount,
                    ref state.LeftPlatformSinceDrop,
                    centerOnAfter,
                    mountConfirmed,
                    state.UsDrops,
                    ref state.RemountCount))
                {
                    reward += E2EV2RemountReward;
                }
                if (state.HasMountedEver && !state.HasClearedEdge && centerOnAfter
                    && signedEdgeAfter >= E2EV2ClearEdgeDist)
                {
                    state.HasClearedEdge = true;
                    reward += E2EClearEdgeReward;
                }
                if ((!centerOnAfter || !hasClearedEdgeBefore) && !double.IsNaN(mountWpDistBefore))
                {
                    reward += E2EMountWaypointScale * (mountWpDistBefore - InteriorMountWaypointDistance(engine));
                }
                if (!centerOnAfter)
                {
                    state.OffStageTicks++;
                    if (state.OffStageTicks > E2EOffStageStallWindowTicks)
                    {
                        reward += E2EOffStageStallPenalty;
                    }
                }
                else
                {
                    state.OffStageTicks = 0;
                }

                var edgeAfterE2E = EdgeDistance(engine, state.TargetIndex);
                if (centerOnAfter && state.TargetIndex >= 0 && state.TargetIndex < engine.Blocks.Count
                    && !engine.Blocks[state.TargetIndex].Out)
                {
                    if (!double.IsNaN(edgeAfterE2E) && !double.IsNaN(edgeBefore)
                        && string.Equals(engine.Blocks[state.TargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
                    {
                        reward += E2EV2EdgeShapingScale * (edgeBefore - edgeAfterE2E);
                    }
                    if (!double.IsNaN(stageDistBefore))
                    {
                        var stageDistAfter = StagingPointDistance(engine, state.TargetIndex);
                        if (!double.IsNaN(stageDistAfter))
                        {
                            reward += E2EV2StagingScale * (Math.Max(E2EV2StagingClampDist, stageDistBefore)
                                                            - Math.Max(E2EV2StagingClampDist, stageDistAfter));
                        }
                    }
                    if (!double.IsNaN(blockDistBefore) && !double.IsNaN(headingAlignBefore))
                    {
                        var blockDistAfter = TargetBlockDistance(engine, state.TargetIndex);
                        if (!double.IsNaN(blockDistAfter)
                            && blockDistBefore < E2EV2HeadingAlignRadius
                            && blockDistAfter < E2EV2HeadingAlignRadius)
                        {
                            var headingAlignAfter = HeadingPushAlignment(engine, state.TargetIndex);
                            if (!double.IsNaN(headingAlignAfter))
                            {
                                reward += E2EV2HeadingAlignScale * (headingAlignAfter - headingAlignBefore);
                            }
                        }
                    }
                    if (!double.IsNaN(edgeAfterE2E))
                    {
                        if (double.IsNaN(state.CampingBaselineEdge)
                            || edgeAfterE2E < state.CampingBaselineEdge - CampingProgressThreshold)
                        {
                            state.CampingBaselineEdge = double.IsNaN(state.CampingBaselineEdge)
                                ? edgeAfterE2E
                                : Math.Min(state.CampingBaselineEdge, edgeAfterE2E);
                            state.CampingIdleTicks = 0;
                        }
                        else
                        {
                            state.CampingIdleTicks++;
                            if (state.CampingIdleTicks > E2EV2CampingIdleWindowTicks)
                            {
                                reward += E2EV2CampingPenaltyPerTick;
                            }
                        }
                    }
                }
                else if (isE2EV3 && centerOnAfter && state.TargetIndex < 0)
                {
                    var themOnAfter = engine.Field.OnPlatform(engine.Them.X, engine.Them.Y);
                    if (themOnAfter)
                    {
                        var themEdgeAfter = engine.Field.DistToNearestEdge(engine.Them.X, engine.Them.Y);
                        var oppDistAfter = Js.Hypot(engine.Them.X - engine.Us.X, engine.Them.Y - engine.Us.Y);
                        if (themOnBefore)
                        {
                            reward += E2EV3PostBuffOppEdgeScale * (themEdgeBefore - themEdgeAfter);
                            if (centerOnBefore)
                            {
                                reward += E2EV3PostBuffApproachScale * (Math.Max(E2EV3PostBuffApproachClamp, oppDistBefore)
                                                                        - Math.Max(E2EV3PostBuffApproachClamp, oppDistAfter));
                            }
                        }
                        if (oppDistAfter < E2EV3PostBuffContactDist || themDropsByUs > 0 || usDropped
                            || double.IsNaN(state.PostBuffThemMinEdge)
                            || themEdgeAfter < state.PostBuffThemMinEdge - 0.08)
                        {
                            state.PostBuffCombatIdleTicks = 0;
                            state.PostBuffThemMinEdge = double.IsNaN(state.PostBuffThemMinEdge)
                                ? themEdgeAfter
                                : Math.Min(state.PostBuffThemMinEdge, themEdgeAfter);
                        }
                        else
                        {
                            state.PostBuffCombatIdleTicks++;
                            if (state.PostBuffCombatIdleTicks > E2EV3PostBuffCombatIdleTicks)
                            {
                                reward += E2EV3PostBuffCombatIdlePenalty;
                            }
                        }
                    }
                    else
                    {
                        state.PostBuffCombatIdleTicks = 0;
                        state.PostBuffThemMinEdge = double.NaN;
                        if (centerOnBefore)
                        {
                            var selfCenterDistAfter = Js.Hypot(
                                engine.Us.X - engine.Field.CenterWorld.X,
                                engine.Us.Y - engine.Field.CenterWorld.Y);
                            reward += E2EV3PostBuffCenterHoldScale * (Math.Max(E2EV3PostBuffCenterHoldClamp, selfCenterDistBefore)
                                                                      - Math.Max(E2EV3PostBuffCenterHoldClamp, selfCenterDistAfter));
                        }
                    }
                }
            }
            else
            {
                var fullOnAfter = engine.PhysicsBackend.FullOn(engine.Us);
                if (!state.HasMountedEver && fullOnAfter)
                {
                    state.HasMountedEver = true;
                    state.MountTick = (int)engine.TickIndex;
                    if (isE2EReward) reward += E2EMountReward;
                }
                else if (state.HasMountedEver && !fullOnBefore && fullOnAfter && state.UsDrops > state.RemountCount)
                {
                    state.RemountCount++;
                    if (isE2EReward) reward += E2ERemountReward;
                }
                if (state.HasMountedEver && !state.HasClearedEdge && fullOnAfter
                    && engine.Field.DistToNearestEdge(engine.Us.X, engine.Us.Y) >= E2EClearEdgeDist)
                {
                    state.HasClearedEdge = true;
                    if (isE2EReward) reward += E2EClearEdgeReward;
                }
                if (isE2EReward && (!fullOnAfter || !hasClearedEdgeBefore) && !double.IsNaN(mountWpDistBefore))
                {
                    reward += E2EMountWaypointScale * (mountWpDistBefore - InteriorMountWaypointDistance(engine));
                }
                if (!fullOnAfter)
                {
                    state.OffStageTicks++;
                    if (isE2EReward && state.OffStageTicks > E2EOffStageStallWindowTicks)
                    {
                        reward += E2EOffStageStallPenalty;
                    }
                }
                else
                {
                    state.OffStageTicks = 0;
                }

                var edgeAfterE2E = EdgeDistance(engine, state.TargetIndex);
                if (fullOnAfter && state.TargetIndex >= 0 && state.TargetIndex < engine.Blocks.Count
                    && !engine.Blocks[state.TargetIndex].Out)
                {
                    if (isE2EReward && !double.IsNaN(edgeAfterE2E) && !double.IsNaN(edgeBefore)
                        && string.Equals(engine.Blocks[state.TargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
                    {
                        reward += CombatEdgeShapingScale * (edgeBefore - edgeAfterE2E);
                    }
                    if (isE2EReward && !double.IsNaN(blockDistBefore))
                    {
                        var blockDistAfterE2E = TargetBlockDistance(engine, state.TargetIndex);
                        if (!double.IsNaN(blockDistAfterE2E))
                        {
                            reward += CombatApproachScale * (Math.Max(CombatApproachClampDist, blockDistBefore)
                                                             - Math.Max(CombatApproachClampDist, blockDistAfterE2E));
                        }
                    }
                    if (isE2EReward && !double.IsNaN(edgeAfterE2E))
                    {
                        if (double.IsNaN(state.CampingBaselineEdge)
                            || edgeAfterE2E < state.CampingBaselineEdge - CampingProgressThreshold)
                        {
                            state.CampingBaselineEdge = double.IsNaN(state.CampingBaselineEdge)
                                ? edgeAfterE2E
                                : Math.Min(state.CampingBaselineEdge, edgeAfterE2E);
                            state.CampingIdleTicks = 0;
                        }
                        else
                        {
                            state.CampingIdleTicks++;
                            if (state.CampingIdleTicks > CampingIdleWindowTicks)
                            {
                                reward += CombatCampingPenaltyPerTick;
                            }
                        }
                    }
                }
            }

            if (state.ObsProfile == ObsProfileV4E2E)
            {
                var nextTarget = ScoreBlockExhibition.ResolveV4TargetIndex(
                    engine, state.TargetIndex, state.LastTargetUsContactTick);
                if (nextTarget != state.TargetIndex)
                {
                    state.TargetIndex = nextTarget;
                    if (nextTarget >= 0)
                    {
                        state.EntryTargetX = engine.Blocks[nextTarget].X;
                        state.EntryTargetY = engine.Blocks[nextTarget].Y;
                    }
                    state.CampingBaselineEdge = double.NaN;
                    state.CampingIdleTicks = 0;
                }
            }
            else if (state.TargetIndex < 0 || state.TargetIndex >= engine.Blocks.Count || engine.Blocks[state.TargetIndex].Out)
            {
                var nextBuff = ScoreBlockExhibition.FindNearestOnStageBuffIndex(engine);
                if (nextBuff >= 0)
                {
                    state.TargetIndex = nextBuff;
                    state.EntryTargetX = engine.Blocks[nextBuff].X;
                    state.EntryTargetY = engine.Blocks[nextBuff].Y;
                    state.CampingBaselineEdge = double.NaN;
                    state.CampingIdleTicks = 0;
                }
            }

            if (isE2EV2Like && state.OffStageTicks >= E2EOffStageMaxTicks)
            {
                reward += E2EV2OffStageTerminalPenalty;
            }
            var allBuffsOut = ScoreBlockExhibition.FindNearestOnStageBuffIndex(engine) < 0;
            terminated = isE2EV3
                ? (state.OffStageTicks >= E2EOffStageMaxTicks || engine.Done)
                : (allBuffsOut || state.UsDrops >= E2EMaxDrops || state.OffStageTicks >= E2EOffStageMaxTicks || engine.Done);
            if (!terminated && state.PolicyTicks >= state.MaxPolicyTicksLimit) truncated = true;
            if (isE2EV3 && (engine.Done || truncated))
            {
                reward += E2EV3TerminalScoreDiffScale * Math.Clamp(
                    engine.Scores.Us - engine.Scores.Them,
                    -E2EV3TerminalScoreDiffMax,
                    E2EV3TerminalScoreDiffMax);
            }
            if ((terminated || truncated) && state.TargetBlockScores > 0 && state.LastScoredTargetIndex >= 0
                && state.LastScoredTargetIndex < state.InitialBlockPositions.Length)
            {
                state.TargetIndex = state.LastScoredTargetIndex;
                state.EntryTargetX = state.InitialBlockPositions[state.LastScoredTargetIndex].X;
                state.EntryTargetY = state.InitialBlockPositions[state.LastScoredTargetIndex].Y;
                state.TargetOutcomeTick = state.LastScoredOutcomeTick;
            }
        }
        else
        {
            var targetName = TargetBlockName(engine, state.TargetIndex);
            var attribution = ClassifyTargetOutcome(state.TargetIndex, targetName, blockStates, eventFacts, engine.TickIndex);
            targetScored = attribution.TargetScored;
            targetLost = attribution.TargetLost;
            attributionAmbiguous = attribution.Ambiguous;
            if (attributionAmbiguous) state.AttributionAmbiguous = true;
            if (targetScored || targetLost) state.TargetOutcomeTick = engine.TickIndex;
            if (targetScored)
            {
                reward += isCombat ? CombatTargetReward : (aggressionV2 ? AggressionTargetReward : TargetReward);
                state.TargetBlockScores++;
            }
            else if (targetLost)
            {
                var targetBlockOff = attribution.TargetBlockOff;
                if (isCombat)
                {
                    reward += CombatTargetLostPenalty;
                }
                else if (targetBlockOff)
                {
                    reward += NotOursPenalty;
                }
                state.TargetBlockOffs += targetBlockOff ? 1 : 0;
            }

            if (usDropped)
            {
                reward += isCombat ? CombatUsDropPenalty : OurDropPenalty;
                state.UsDrops++;
            }
            if (isCombat)
            {
                reward += combatEventReward;
                if (shieldTriggeredThisStep)
                {
                    reward += CombatEdgeShieldPenalty;
                }
            }
            terminated = targetScored || targetLost || usDropped;

            var edgeAfter = EdgeDistance(engine, state.TargetIndex);
            if (!double.IsNaN(edgeAfter) && !double.IsNaN(edgeBefore))
            {
                if (isCombat)
                {
                    if (state.TargetIndex >= 0 && state.TargetIndex < engine.Blocks.Count
                        && string.Equals(engine.Blocks[state.TargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
                    {
                        reward += CombatEdgeShapingScale * (edgeBefore - edgeAfter);
                    }
                }
                else
                {
                    reward += (aggressionV2 ? AggressionEdgeShapingScale : EdgeShapingScale) * (edgeBefore - edgeAfter);
                }
            }
            if ((aggression || isCombat) && !double.IsNaN(blockDistBefore))
            {
                var blockDistAfter = TargetBlockDistance(engine, state.TargetIndex);
                if (!double.IsNaN(blockDistAfter))
                {
                    if (isCombat)
                    {
                        reward += CombatApproachScale * (Math.Max(CombatApproachClampDist, blockDistBefore)
                                                         - Math.Max(CombatApproachClampDist, blockDistAfter));
                    }
                    else
                    {
                        reward += ApproachShapingScale * (blockDistBefore - blockDistAfter);
                    }
                }
            }
            if ((state.RewardVariant == RewardAggressionV3 || isCombat) && !double.IsNaN(edgeAfter))
            {
                // 怠工惩罚(见 RewardAggressionV3 注释): 台沿距离无新低则计怠工, 有 5cm 新低即清零。
                if (double.IsNaN(state.CampingBaselineEdge)
                    || edgeAfter < state.CampingBaselineEdge - CampingProgressThreshold)
                {
                    state.CampingBaselineEdge = double.IsNaN(state.CampingBaselineEdge)
                        ? edgeAfter
                        : Math.Min(state.CampingBaselineEdge, edgeAfter);
                    state.CampingIdleTicks = 0;
                }
                else
                {
                    state.CampingIdleTicks++;
                    if (state.CampingIdleTicks > CampingIdleWindowTicks)
                    {
                        reward += isCombat ? CombatCampingPenaltyPerTick : CampingPenaltyPerTick;
                    }
                }
            }

            if (engine.Done) terminated = true;
            if (!terminated && state.PolicyTicks >= state.MaxPolicyTicksLimit) truncated = true;
        }

        var (obs, info) = BuildObservation(engine, state, state.Seed, snapshot.Robots[RoleNames.Us].OnPlatform, snapshot.Timer);
        info["policy_ticks"] = state.PolicyTicks;
        if (aggression || isCombat || isE2EReward)
        {
            // 默认 v4 不写该键: rl-env 响应形状对默认路径逐字节不变(gym_env 契约注释)。
            info["reward_variant"] = state.RewardVariant;
        }
        info["target_scored"] = targetScored;
        info["target_lost_not_ours"] = targetLost;
        info["attribution_ambiguous_this_step"] = attributionAmbiguous;
        info["us_dropped"] = usDropped;
        AttachTrace(info, engine, state, events);
        AttachStepTiming(info, timing, tickTimer?.Elapsed.TotalMilliseconds ?? 0.0, totalTimer);
        return (obs, reward, terminated, truncated, info);
    }

    private static void AttachResetTiming(Dictionary<string, object?> info, bool timing,
        double resetMs, int prerollTicks, Stopwatch? prerollTimer, Stopwatch? totalTimer)
    {
        if (!timing) return;
        var timingInfo = new Dictionary<string, object?>
        {
            ["kind"] = "reset",
            ["resetMs"] = Math.Round(resetMs, 4),
            ["prerollTicks"] = prerollTicks,
            ["prerollMs"] = Math.Round(prerollTimer!.Elapsed.TotalMilliseconds, 4),
        };
        info["timing"] = timingInfo;
        totalTimer!.Stop();
        timingInfo["totalMs"] = Math.Round(totalTimer.Elapsed.TotalMilliseconds, 4);
    }

    private static void AttachStepTiming(Dictionary<string, object?> info, bool timing,
        double tickMs, Stopwatch? totalTimer)
    {
        if (!timing) return;
        var timingInfo = new Dictionary<string, object?>
        {
            ["kind"] = "step",
            ["tickMs"] = Math.Round(tickMs, 4),
        };
        info["timing"] = timingInfo;
        totalTimer!.Stop();
        timingInfo["totalMs"] = Math.Round(totalTimer.Elapsed.TotalMilliseconds, 4);
    }

    private static long LatestEventSequence(MatchEngine engine) =>
        engine.Events.Events.Count == 0 ? 0 : engine.Events.Events[^1].Seq;

    private static string? TargetBlockName(MatchEngine engine, int index) =>
        index >= 0 && index < engine.Blocks.Count ? engine.Blocks[index].Name : null;

    internal static (double RewardDelta, int UsDebuffPushes, int ThemDropsByUs) EvaluateCombatEvents(
        IEnumerable<CoreEvent> events)
    {
        var debuffPushes = 0;
        var themDropsByUs = 0;
        foreach (var e in events)
        {
            if (e.Kind == EventKind.BlockScore && !e.Neutral && e.Robot.IsUs
                && string.Equals(EventStringField(e, "kind"), "debuff", StringComparison.Ordinal))
            {
                debuffPushes++;
            }
            else if (e.Kind == EventKind.Drop && !e.Neutral && !e.Robot.IsUs
                && string.Equals(EventStringField(e, "scorer"), RoleNames.Us, StringComparison.Ordinal))
            {
                themDropsByUs++;
            }
        }
        var delta = debuffPushes * CombatDebuffPushPenalty + themDropsByUs * CombatThemDropReward;
        return (delta, debuffPushes, themDropsByUs);
    }

    internal static bool TryConsumeE2EV2Remount(
        bool hasMountedEver,
        ref bool awaitingRemount,
        ref bool leftPlatformSinceDrop,
        bool centerOnAfter,
        bool mountConfirmed,
        int usDrops,
        ref int remountCount)
    {
        if (awaitingRemount && !centerOnAfter)
        {
            leftPlatformSinceDrop = true;
        }
        if (hasMountedEver && awaitingRemount && leftPlatformSinceDrop && mountConfirmed && usDrops > remountCount)
        {
            remountCount++;
            awaitingRemount = false;
            leftPlatformSinceDrop = false;
            return true;
        }
        return false;
    }

    internal static string ResolveTargetLastContactRole(
        string startPhase,
        int targetBlockScores,
        int targetIndex,
        int lastScoredTargetIndex,
        string lastScoredContactRole,
        string currentBlockLastContactRole)
    {
        if (startPhase == StartPhaseT0 && targetBlockScores > 0
            && targetIndex == lastScoredTargetIndex
            && !string.IsNullOrEmpty(lastScoredContactRole))
        {
            return lastScoredContactRole;
        }
        return currentBlockLastContactRole;
    }

    internal static (double RewardDelta, int UsDebuffPushes, int ThemDropsByUs,
        int ScoreClockUs, int ScoreClockThem, int InactivityUs) EvaluateE2EV2Events(
        IEnumerable<CoreEvent> events)
    {
        var debuffPushes = 0;
        var themDropsByUs = 0;
        var scoreClockUs = 0;
        var scoreClockThem = 0;
        var inactivityUs = 0;
        var delta = 0.0;
        foreach (var e in events)
        {
            if (e.Kind == EventKind.BlockScore && !e.Neutral && e.Robot.IsUs
                && string.Equals(EventStringField(e, "kind"), "debuff", StringComparison.Ordinal))
            {
                debuffPushes++;
                delta += E2EV2DebuffPushPenalty;
            }
            else if (e.Kind == EventKind.Drop && !e.Neutral && !e.Robot.IsUs
                && string.Equals(EventStringField(e, "scorer"), RoleNames.Us, StringComparison.Ordinal))
            {
                themDropsByUs++;
                delta += E2EV2ThemDropReward;
            }
            else if (e.Kind == EventKind.ScoreClock && !e.Neutral)
            {
                if (e.Robot.IsUs)
                {
                    delta += E2EV2ScoreClockDelta;
                    scoreClockUs++;
                }
                else
                {
                    delta -= E2EV2ScoreClockDelta;
                    scoreClockThem++;
                }
            }
            else if (e.Kind == EventKind.Inactivity && !e.Neutral && e.Robot.IsUs)
            {
                delta += E2EV2InactivityPenalty;
                inactivityUs++;
            }
        }
        return (delta, debuffPushes, themDropsByUs, scoreClockUs, scoreClockThem, inactivityUs);
    }

    internal static (double RewardDelta, int UsDebuffPushes, int ThemDropsByUs,
        int ScoreClockUs, int ScoreClockThem, int InactivityUs) EvaluateE2EV3Events(
        IEnumerable<CoreEvent> events)
    {
        var debuffPushes = 0;
        var themDropsByUs = 0;
        var scoreClockUs = 0;
        var scoreClockThem = 0;
        var inactivityUs = 0;
        var delta = 0.0;
        foreach (var e in events)
        {
            if (e.Kind == EventKind.BlockScore && !e.Neutral && e.Robot.IsUs
                && string.Equals(EventStringField(e, "kind"), "debuff", StringComparison.Ordinal))
            {
                debuffPushes++;
                delta += E2EV2DebuffPushPenalty;
            }
            else if (e.Kind == EventKind.Drop && !e.Neutral && !e.Robot.IsUs
                && string.Equals(EventStringField(e, "scorer"), RoleNames.Us, StringComparison.Ordinal))
            {
                themDropsByUs++;
                delta += E2EV3ThemDropReward;
            }
            else if (e.Kind == EventKind.ScoreClock && !e.Neutral)
            {
                if (e.Robot.IsUs)
                {
                    delta += E2EV3ScoreClockDelta;
                    scoreClockUs++;
                }
                else
                {
                    delta -= E2EV3ScoreClockDelta;
                    scoreClockThem++;
                }
            }
            else if (e.Kind == EventKind.Inactivity && !e.Neutral && e.Robot.IsUs)
            {
                delta += E2EV2InactivityPenalty;
                inactivityUs++;
            }
        }
        return (delta, debuffPushes, themDropsByUs, scoreClockUs, scoreClockThem, inactivityUs);
    }

    private static string? EventBlockName(CoreEvent e) => EventStringField(e, "block");

    private static string? EventStringField(CoreEvent e, string propertyName)
    {
        if (e.Data is null) return null;
        var payload = JsonSerializer.SerializeToElement(e.Data, JsonOptions());
        return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(propertyName, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    internal readonly record struct TargetAttribution(bool TargetScored, bool TargetLost, bool Ambiguous, bool TargetBlockOff);

    internal static TargetAttribution ClassifyTargetOutcome(
        int targetIndex,
        string? targetName,
        IReadOnlyList<(string Name, BlockKind Kind, bool WasOut, bool IsOut)> blocks,
        IReadOnlyList<(EventKind Kind, bool IsUs, bool Neutral, long Tick, string? BlockName)> events,
        long currentTick)
    {
        var targetOutTransition = targetIndex >= 0 && targetIndex < blocks.Count
            && !blocks[targetIndex].WasOut && blocks[targetIndex].IsOut;
        if (!targetOutTransition) return default;

        var matchingExits = blocks.Count(b => b.Kind == BlockKind.Buff && b.WasOut == false && b.IsOut
            && string.Equals(b.Name, targetName, StringComparison.Ordinal));
        var matchingScores = events.Count(e => e.Kind == EventKind.BlockScore && e.IsUs && !e.Neutral
            && e.Tick == currentTick && string.Equals(e.BlockName, targetName, StringComparison.Ordinal));
        var matchingOutcomeEvents = events.Count(e => (e.Kind is EventKind.BlockScore or EventKind.BlockOff)
            && e.Tick == currentTick && string.Equals(e.BlockName, targetName, StringComparison.Ordinal));
        var ambiguous = (matchingExits > 1 || matchingScores > 1) && matchingOutcomeEvents > 0;
        var scored = matchingExits == 1 && matchingScores == 1;
        var blockOff = matchingExits == 1 && events.Any(e => e.Kind == EventKind.BlockOff && e.Tick == currentTick
            && string.Equals(e.BlockName, targetName, StringComparison.Ordinal));
        return new TargetAttribution(scored, !scored, ambiguous, blockOff);
    }

    private static double EdgeDistance(MatchEngine engine, int index) =>
        index >= 0 && index < engine.Blocks.Count
            ? engine.Field.DistToNearestEdge(engine.Blocks[index].X, engine.Blocks[index].Y)
            : double.NaN;

    /// <summary>我方车到目标块心的距离(aggression-v1 逼近整形用); 目标缺失 ⇒ NaN。</summary>
    private static double TargetBlockDistance(MatchEngine engine, int index) =>
        index >= 0 && index < engine.Blocks.Count
            ? Js.Hypot(engine.Blocks[index].X - engine.Us.X, engine.Blocks[index].Y - engine.Us.Y)
            : double.NaN;

    private static double InteriorMountWaypointDistance(MatchEngine engine)
    {
        var (mx, my) = engine.Field.NearestPlatPoint(engine.Us.X, engine.Us.Y);
        var (cx, cy) = engine.Field.CenterWorld;
        var dx = cx - mx;
        var dy = cy - my;
        var len = Math.Sqrt(dx * dx + dy * dy);
        var wx = len > 1e-6 ? mx + dx / len * E2EMountWaypointInset : cx;
        var wy = len > 1e-6 ? my + dy / len * E2EMountWaypointInset : cy;
        return Js.Hypot(wx - engine.Us.X, wy - engine.Us.Y);
    }

    private static double StagingPointDistance(MatchEngine engine, int targetIndex)
    {
        if (targetIndex < 0 || targetIndex >= engine.Blocks.Count || engine.Blocks[targetIndex].Out)
        {
            return double.NaN;
        }
        var tb = engine.Blocks[targetIndex];
        var (pnx, pny) = ScoreBlockExhibition.NearestEdgeOutwardNormal(
            engine.Field, tb.X, tb.Y, ScoreBlockExhibition.V4CornerBlendMargin);
        var sx = tb.X - pnx * E2EV2StagingOffsetM;
        var sy = tb.Y - pny * E2EV2StagingOffsetM;
        var (lsx, lsy) = engine.Field.Transform.WorldToLocalPoint(sx, sy);
        lsx = Math.Clamp(lsx, engine.Field.El + E2EV2StagingEdgeClampM, engine.Field.Er - E2EV2StagingEdgeClampM);
        lsy = Math.Clamp(lsy, engine.Field.El + E2EV2StagingEdgeClampM, engine.Field.Er - E2EV2StagingEdgeClampM);
        (sx, sy) = engine.Field.Transform.LocalToWorldPoint(lsx, lsy);
        return Js.Hypot(sx - engine.Us.X, sy - engine.Us.Y);
    }

    private static double HeadingPushAlignment(MatchEngine engine, int targetIndex)
    {
        if (targetIndex < 0 || targetIndex >= engine.Blocks.Count || engine.Blocks[targetIndex].Out)
        {
            return double.NaN;
        }
        var tb = engine.Blocks[targetIndex];
        var (pnx, pny) = ScoreBlockExhibition.NearestEdgeOutwardNormal(
            engine.Field, tb.X, tb.Y, ScoreBlockExhibition.V4CornerBlendMargin);
        return Math.Cos(engine.Us.Th) * pnx + Math.Sin(engine.Us.Th) * pny;
    }

    /// <summary>
    /// 观测投影: 唯一实现在 <see cref="ScoreBlockExhibition"/>, 这里只补本 episode 的 info 指标。
    /// </summary>
    private static (double[] Obs, Dictionary<string, object?> Info) BuildObservation(
        MatchEngine engine, EpisodeState state, int seed, bool usOnPlatform, double timer)
    {
        var field = state.Scenario.Field;
        var targetIndex = state.TargetIndex;
        var obs = state.ObsProfile switch
        {
            ObsProfileV4E2E => ScoreBlockExhibition.BuildObservationV4E2E(engine, targetIndex, field.Platform,
                field.MatchDuration, timer, state.PrevCmdV, state.PrevCmdW, state.PrevShieldActive),
            ObsProfileV3E2E => ScoreBlockExhibition.BuildObservationV3E2E(engine, targetIndex, field.Platform,
                field.MatchDuration, usOnPlatform, timer),
            ObsProfileV2 => ScoreBlockExhibition.BuildObservationV2(engine, targetIndex, field.Platform,
                field.MatchDuration, usOnPlatform, timer),
            _ => ScoreBlockExhibition.BuildObservation(engine, targetIndex, field.Platform,
                field.MatchDuration, usOnPlatform, timer),
        };
        var info = Info(engine, state, seed, targetIndex);
        return (obs, info);
    }

    private static Dictionary<string, object?> Info(
        MatchEngine engine, EpisodeState state, int seed, int? targetIndex)
    {
        var info = new Dictionary<string, object?>
        {
            ["seed"] = seed,
            ["entry_tick"] = state.EntryTick,
            ["policy_ticks"] = state.PolicyTicks,
            ["target_index"] = state.TargetIndex,
            ["us_block_scores"] = state.TargetBlockScores,
            ["us_block_score_events"] = state.UsBlockScoreEvents,
            ["them_block_score_events"] = state.ThemBlockScoreEvents,
            ["target_block_offs"] = state.TargetBlockOffs,
            ["unowned_block_offs"] = state.UnownedBlockOffs,
            ["us_drops"] = state.UsDrops,
            ["attribution_ambiguous"] = state.AttributionAmbiguous,
            ["target_name"] = TargetBlockName(engine, state.TargetIndex) ?? "",
            ["target_entry_x"] = state.TargetIndex >= 0 ? state.EntryTargetX : (double?)null,
            ["target_entry_y"] = state.TargetIndex >= 0 ? state.EntryTargetY : (double?)null,
            ["target_x"] = state.TargetIndex >= 0 ? engine.Blocks[state.TargetIndex].X : (double?)null,
            ["target_y"] = state.TargetIndex >= 0 ? engine.Blocks[state.TargetIndex].Y : (double?)null,
            ["target_out"] = state.TargetIndex >= 0 && engine.Blocks[state.TargetIndex].Out,
            ["target_last_contact_role"] = state.TargetIndex >= 0
                ? ResolveTargetLastContactRole(
                    state.StartPhase,
                    state.TargetBlockScores,
                    state.TargetIndex,
                    state.LastScoredTargetIndex,
                    state.LastScoredContactRole,
                    engine.Blocks[state.TargetIndex].LastContactRole ?? "")
                : "",
            ["target_outcome_tick"] = state.TargetOutcomeTick,
            ["phase_entry_tick"] = state.EntryTick,
            ["phase_ticks"] = state.PolicyTicks,
            ["phase"] = state.StartPhase == StartPhaseT0 ? "e2e_t0" : (state.NoScoreBlock ? "no_score_block" : "score_block"),
            ["done_reason"] = engine.Done ? engine.Us.Fsm.DoneReason : "",
            ["faults"] = 0,
            ["score_us"] = engine.Scores.Us,
            ["score_them"] = engine.Scores.Them,
        };
        if (targetIndex is not null)
        {
            var distance = EdgeDistance(engine, targetIndex.Value);
            info["target_edge_distance"] = double.IsFinite(distance) ? distance : (double?)null;
        }
        if (HasV2Info(state))
        {
            info["us_debuff_pushes"] = state.UsDebuffPushes;
            info["them_drops"] = state.ThemDrops;
            info["edge_shield_triggers"] = state.EdgeShieldTriggers;
            info["opponent_controller"] = state.Scenario.Vehicles?.GetValueOrDefault(RoleNames.Them)?.Controller
                                          ?? VehicleControllers.BuiltIn;
            info["them_pack"] = state.Scenario.Vehicles?.GetValueOrDefault(RoleNames.Them)?.CollisionPack
                                ?? "default";
        }
        if (state.RewardVariant is RewardE2EV2 or RewardE2EV3)
        {
            info["sim_drops"] = state.SimDrops;
            info["inactivity_penalties"] = state.InactivityPenalties;
            info["score_clock_us"] = state.ScoreClockUs;
            info["score_clock_them"] = state.ScoreClockThem;
        }
        if (state.StartPhase == StartPhaseT0)
        {
            info["start_phase"] = StartPhaseT0;
            info["mounted_ever"] = state.HasMountedEver;
            info["mount_tick"] = state.MountTick;
            info["center_reached"] = state.HasClearedEdge;
            info["remount_count"] = state.RemountCount;
        }
        if (state.DrMode != DrModeOff)
        {
            info["dr_preset"] = state.EffectiveDrPreset;
        }
        return info;
    }

    // ---------- opt-in diagnostic trace ----------

    /// <summary>
    /// Adds the per-tick diagnostic trace to <paramref name="info"/> only when the episode
    /// opted in. The trace is a read-only projection of referee-visible state: it consumes
    /// no randomness and mutates nothing, so determinism is unaffected and the default
    /// (non-trace) response shape stays byte-identical.
    /// </summary>
    private static void AttachTrace(Dictionary<string, object?> info, MatchEngine engine,
        EpisodeState state, IReadOnlyList<CoreEvent>? events = null)
    {
        if (!state.Trace) return;
        info["trace"] = BuildTrace(engine, state, events ?? Array.Empty<CoreEvent>());
    }

    private static Dictionary<string, object?> BuildTrace(MatchEngine engine, EpisodeState state,
        IReadOnlyList<CoreEvent> events)
    {
        var blocks = new List<object?>(engine.Blocks.Count);
        foreach (var block in engine.Blocks)
        {
            blocks.Add(BlockTrace(engine, block));
        }
        var eventTraces = new List<object?>(events.Count);
        foreach (var evt in events)
        {
            eventTraces.Add(EventTrace(evt));
        }
        return new Dictionary<string, object?>
        {
            ["tick"] = engine.TickIndex,
            ["policy_ticks"] = state.PolicyTicks,
            ["seed"] = state.Seed,
            ["us"] = RobotTrace(engine, engine.Us),
            ["them"] = RobotTrace(engine, engine.Them),
            ["target_index"] = state.TargetIndex,
            ["blocks"] = blocks,
            ["events"] = eventTraces,
        };
    }

    private static Dictionary<string, object?> RobotTrace(MatchEngine engine, RobotRuntime robot) => new()
    {
        ["x"] = robot.X,
        ["y"] = robot.Y,
        ["th"] = robot.Th,
        // V/W are the kernel-clamped requested commands: for the policy path these are the
        // accepted actions, for the FSM path the FSM request. One unit for both paths.
        ["v"] = robot.V,
        ["w"] = robot.W,
        ["vx"] = robot.Vx,
        ["vy"] = robot.Vy,
        ["on_stage"] = engine.PhysicsBackend.OnStage(robot),
        ["edge_distance"] = engine.Field.DistToNearestEdge(robot.X, robot.Y),
        ["fsm_state"] = FsmStateNames.ToWire(robot.Fsm.State),
        ["score_target_index"] = ScoreTargetIndex(engine, robot),
    };

    private static int ScoreTargetIndex(MatchEngine engine, RobotRuntime robot)
    {
        var target = robot.Fsm.ScoreTarget;
        if (target is null) return -1;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            if (ReferenceEquals(engine.Blocks[i], target))
            {
                return i;
            }
        }
        return -1;
    }

    private static Dictionary<string, object?> BlockTrace(MatchEngine engine, BlockRuntime block)
    {
        var contacts = new List<object?>(block.ContactThisStep.Count);
        foreach (var (role, t) in block.ContactThisStep)
        {
            contacts.Add(new Dictionary<string, object?> { ["r"] = role, ["t"] = t });
        }
        return new Dictionary<string, object?>
        {
            ["name"] = block.Name,
            ["kind"] = block.Kind.ToString(),
            ["x"] = block.X,
            ["y"] = block.Y,
            ["vx"] = block.Vx,
            ["vy"] = block.Vy,
            ["out"] = block.Out,
            ["was_on"] = block.WasOn,
            ["edge_distance"] = engine.Field.DistToNearestEdge(block.X, block.Y),
            ["last_contact_role"] = block.LastContactRole ?? "",
            ["contacts"] = contacts,
        };
    }

    private static Dictionary<string, object?> EventTrace(CoreEvent evt)
    {
        string? block = null;
        string? reason = null;
        if (evt.Data is not null)
        {
            var payload = JsonSerializer.SerializeToElement(evt.Data, JsonOptions());
            if (payload.ValueKind == JsonValueKind.Object)
            {
                if (payload.TryGetProperty("block", out var blockElement)
                    && blockElement.ValueKind == JsonValueKind.String)
                {
                    block = blockElement.GetString();
                }
                if (payload.TryGetProperty("reason", out var reasonElement)
                    && reasonElement.ValueKind == JsonValueKind.String)
                {
                    reason = reasonElement.GetString();
                }
            }
        }
        return new Dictionary<string, object?>
        {
            ["seq"] = evt.Seq,
            ["tick"] = evt.Tick,
            ["kind"] = evt.Kind.ToString(),
            ["role"] = evt.Robot.Role,
            ["is_us"] = evt.Robot.IsUs,
            ["neutral"] = evt.Neutral,
            ["block"] = block ?? "",
            ["reason"] = reason ?? "",
        };
    }

    private sealed record ExportedReplaySummary(
        string Path,
        long Ticks,
        int RecordedTicks,
        int Events,
        double FinalScoreUs,
        double FinalScoreThem,
        string? DoneReason);

    private static ExportedReplaySummary ExportReplay(MatchEngine engine, EpisodeState state, string path, int postTicks)
    {
        for (var i = 0; i < postTicks && !engine.Done; i++)
        {
            engine.Tick(engine.Us.Fsm.Manual ? RobotAction.Zero : null, null);
        }
        var header = engine.BuildReplayHeader();
        MatchEngineHost.EnsureRecordable(header);
        var fingerprints = engine.Events.Events
            .Select(e => e.ToProtocolEvent())
            .Select(evt => $"{evt.Seq}|{evt.Tick}|{evt.Type}|{evt.Cls}|{evt.Msg}")
            .ToList();
        var replay = new ReplayFile
        {
            Scenario = state.Scenario,
            Header = header,
            Ticks = engine.TickIndex,
            FinalScores = engine.Scores,
            DoneReason = engine.BuildSnapshot().DoneReason,
            EventFingerprints = fingerprints,
        };
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(fullPath, ProtocolJson.Serialize(replay), new System.Text.UTF8Encoding(false));
        return new ExportedReplaySummary(
            fullPath,
            replay.Ticks,
            header.TickCount,
            fingerprints.Count,
            replay.FinalScores.Us,
            replay.FinalScores.Them,
            replay.DoneReason);
    }
}
