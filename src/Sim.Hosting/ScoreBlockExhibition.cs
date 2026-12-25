using Sim.Core;
using Sim.Protocol;

namespace Sim.Hosting;

/// <summary>
/// SCORE_BLOCK 展演共享缝（纯函数）: 与训练入口 <c>rl-env</c> 同语义的
/// 双方内置 FSM 预推进、目标锁定与 11 维 RL 观测投影。
///
/// 唯一实现: <c>Sim.Cli.RlEnvCommand</c>（训练/评测）、无头 runner 与桌面驱动
/// 都委托这里; 任何第二份投影（尤其 Python 侧重算 bx/by、relForward/relLeft、
/// 归一化 x/y）都是缺陷。
///
/// 纪律: 无 IO、无时钟、无 RNG; 只读引擎状态, 唯一的写入是调用方显式请求的
/// <see cref="ArmAndPreroll"/> 预推进。进程/时钟编排留在 Sim.Cli/桌面/Sim.Controller 桥。
/// </summary>
public static class ScoreBlockExhibition
{
    /// <summary>
    /// 前 9 项: 目标块相对车体坐标/平台 X 边长 (relForward/relLeft)、块坐标/边长、
    /// v/w 归一、我方在台标志、目标在台标志、剩余时间比。顺序是 rl-env 契约的一部分。
    /// </summary>
    public const int BaseObservationSize = 9;

    /// <summary>前 9 项 + 我方位置相对平台中心的归一化 x/y（相对半边长）。</summary>
    public const int ObservationSize = 11;

    /// <summary>v2 对抗观测: 原 11 维 + 15 维（朝向、台沿、对手、减分块、推出方向）。</summary>
    public const int ObservationSizeV2 = 26;

    /// <summary>v3_e2e 端到端观测: 原 26 维 + 6 维（相对登台点、相对台中心、FullOn、Pitch）。</summary>
    public const int ObservationSizeV3E2E = 32;

    /// <summary>v4_e2e 端到端观测（42 维，全量 clamp 到 [-1,1]，修复截断/指令速度/FullOn 跳变等缺陷）。</summary>
    public const int ObservationSizeV4E2E = 42;

    /// <summary>v4 推出法向与台沿法向角点软融合裕度（m）。</summary>
    public const double V4CornerBlendMargin = 0.25;

    /// <summary>v4 动态切换目标增益块的距离滞回阈值（m）。</summary>
    public const double V4TargetSwitchHysteresisM = 0.35;

    /// <summary>v4 我方最近接触目标增益块后的锁定保持时间（s）。</summary>
    public const double V4TargetContactHoldSeconds = 1.0;

    /// <summary>v4 登台点相对向量归一化尺度（m，对应走道宽度 0.70m）。</summary>
    public const double V4AisleNormScale = 0.70;

    /// <summary>端到端 t=0 启动阶段标识（跳过内置 FSM 预推进，RL 从发令第 0 tick 接管）。</summary>
    public const string StartAtT0 = "t0";

    /// <summary>台沿安全护盾开始线性衰减的距离阈值（m）。</summary>
    public const double EdgeShieldSoftMargin = 0.17;

    /// <summary>台沿安全护盾触发温和回撤的距离阈值（m）。</summary>
    public const double EdgeShieldHardMargin = 0.10;

    /// <summary>硬护盾触发时的回撤速度占 MaxSpeed 比例。</summary>
    public const double EdgeShieldRetreatFraction = 0.25;

    /// <summary>v2 归一化动作的角速度缩放上限（rad/s）。</summary>
    public const double MaxNormalizedTurnRate = 3.0;

    /// <summary>预推进上限: 4800 tick（与 <c>RlEnvCommand</c> 训练入口同值）。</summary>
    public const int PrerollMaxTicks = 4800;

    /// <summary>闭环展演翻覆交回内置 FSM 前的连续翻覆时长阈值（s，与 FSM FlipEnterSeconds 同值）。</summary>
    public const double ExhibitionFlipEnterSeconds = 0.5;

    /// <summary>掉台/翻覆/重启后二次交接回 RL 前，需在台上非翻覆连续稳定的 tick 数（0.15s）。</summary>
    public const int RehandoffStableTicks = 3;

    /// <summary>e2e 全赛程模式：增益块清完后保持 RL 接管，不交回内置 FSM。</summary>
    public const string StayRlFallback = "rl";

    /// <summary>展演清块后允许的我方内置接管风格白名单。</summary>
    public static readonly string[] ExhibitionFallbackControllers =
    [
        VehicleControllers.BuiltIn,
        VehicleControllers.Guardian,
        VehicleControllers.Aggressor,
        VehicleControllers.Rusher,
        StayRlFallback,
    ];

    public static bool IsValidExhibitionFallback(string? value)
        => string.IsNullOrWhiteSpace(value)
            || ExhibitionFallbackControllers.Contains(value.Trim(), StringComparer.Ordinal);

    /// <summary>预推进上限内双方内置 FSM 未让我方进入 SCORE_BLOCK。</summary>
    public const string NoScoreBlockReason = "no_score_block";

    /// <summary>已进入 SCORE_BLOCK 但没有锁定的台上增益块。</summary>
    public const string NoValidTargetReason = "score_block_without_valid_buff_target";

    /// <summary>
    /// 预推进结果。<see cref="Reason"/> 为 null 即完成交接: <see cref="EntryTick"/> /
    /// <see cref="TargetIndex"/> / <see cref="EntrySnapshot"/> 描述交接帧; 否则是
    /// <see cref="NoScoreBlockReason"/> 或 <see cref="NoValidTargetReason"/>。
    /// </summary>
    public readonly record struct PrerollResult(
        bool NoScoreBlock,
        string? Reason,
        int EntryTick,
        int TargetIndex,
        Snapshot EntrySnapshot,
        int PrerollTicks)
    {
        /// <summary>True 表示预推进在我方 SCORE_BLOCK 状态停下且目标已锁定（可交接）。</summary>
        public bool HasTarget => !NoScoreBlock && TargetIndex >= 0;
    }

    /// <summary>
    /// <c>Arm()</c> 之后的双方内置 FSM 预推进: 每 tick 双方都不注入外部动作, 直到
    /// 我方首次进入 <see cref="FsmState.ScoreBlock"/>、比赛结束或达到
    /// <paramref name="maxTicks"/> 上限。停在 SCORE_BLOCK 后再按 FSM 规则锁定目标块。
    /// 调用方必须先 <c>engine.Arm()</c>（本方法不做发令, 也不消耗 RNG 之外的任何外部状态）。
    /// </summary>
    /// <summary>
    /// 逐 tick 入场探测：我方 FSM 首次进入 <see cref="FsmState.ScoreBlock"/> 即交接点。
    /// 与 <see cref="ArmAndPreroll"/> 的循环条件同一实现 —— CLI 的静默快进与桌面的
    /// 可见上台阶段（逐 tick 探测、逐帧渲染）共享同一入场语义。
    /// </summary>
    public static bool ScoreBlockEntryReached(MatchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return engine.Us.Fsm.State == FsmState.ScoreBlock;
    }

    public static PrerollResult ArmAndPreroll(MatchEngine engine, int maxTicks = PrerollMaxTicks)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTicks);

        var guard = 0;
        var snap = engine.CommitSnapshot();
        while (!engine.Done && guard < maxTicks)
        {
            if (ScoreBlockEntryReached(engine))
            {
                break;
            }
            snap = engine.Tick();
            guard++;
        }

        var entryTick = (int)engine.TickIndex;
        if (engine.Done || engine.Us.Fsm.State != FsmState.ScoreBlock)
        {
            return new PrerollResult(true, NoScoreBlockReason, entryTick, -1, snap, guard);
        }

        var targetIndex = LockTargetIndex(engine);
        return targetIndex < 0
            ? new PrerollResult(true, NoValidTargetReason, entryTick, -1, snap, guard)
            : new PrerollResult(false, null, entryTick, targetIndex, snap, guard);
    }

    /// <summary>
    /// 目标锁定: 优先取我方 FSM 已选中的 <c>ScoreTarget</c>; 为空时按 FSM 规则取
    /// 第一个"台上未出界的增益块"; 都没有则 -1。
    /// </summary>
    public static int LockTargetIndex(MatchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var locked = engine.Us.Fsm.ScoreTarget;
        if (locked is not null)
        {
            for (var i = 0; i < engine.Blocks.Count; i++)
            {
                if (ReferenceEquals(engine.Blocks[i], locked))
                {
                    return i;
                }
            }
        }
        // ScoreTarget 为空: 按现有 FSM 规则选第一个有效增益块。
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            var b = engine.Blocks[i];
            if (b.Kind == BlockKind.Buff && !b.Out && engine.Field.OnPlatform(b.X, b.Y))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// 11 维 RL 观测投影（rl-env 契约唯一实现）。显式参数化 episode 语义:
    /// <paramref name="platform"/>/<paramref name="matchDuration"/> 来自 episode 场景,
    /// <paramref name="usOnPlatform"/>/<paramref name="timer"/> 来自交接/提交帧快照
    /// （与 rl-env 的 <c>snap.Robots[us].OnPlatform</c> / <c>snap.Timer</c> 同源）。
    /// 所有项 clamp 到 [-1,1]。
    /// </summary>
    public static double[] BuildObservation(MatchEngine engine, int targetIndex, Region platform,
        double matchDuration, bool usOnPlatform, double timer)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(platform);

        var side = platform.MaxX - platform.MinX;
        var (bx, by) = targetIndex >= 0 && targetIndex < engine.Blocks.Count
            ? (engine.Blocks[targetIndex].X, engine.Blocks[targetIndex].Y)
            : (double.NaN, double.NaN);
        var us = engine.Us;
        var dx = bx - us.X;
        var dy = by - us.Y;
        var cos = Math.Cos(us.Th);
        var sin = Math.Sin(us.Th);
        var relForward = double.IsNaN(dx) ? 0.0 : (cos * dx + sin * dy) / side;
        var relLeft = double.IsNaN(dx) ? 0.0 : (-sin * dx + cos * dy) / side;
        var remaining = matchDuration > 0 ? timer / matchDuration : 0.0;
        var clip = (double v) => Clamp(v, -1.0, 1.0);
        var baseObs = new[]
        {
            clip(relForward),
            clip(relLeft),
            double.IsNaN(bx) ? 0.0 : clip(bx / side),
            double.IsNaN(by) ? 0.0 : clip(by / side),
            Clamp(us.V / (us.Vehicle.MaxSpeed != 0 ? us.Vehicle.MaxSpeed : 1.5), -1.0, 1.0),
            Clamp(us.Omega / (us.Vehicle.MaxTurnRate != 0 ? us.Vehicle.MaxTurnRate : 4.0), -1.0, 1.0),
            usOnPlatform ? 1.0 : 0.0,
            targetIndex >= 0 && engine.Field.OnPlatform(engine.Blocks[targetIndex].X, engine.Blocks[targetIndex].Y) ? 1.0 : 0.0,
            Clamp(remaining, 0.0, 1.0),
        };
        return AppendOwnPositionObservation(baseObs, us.X, us.Y, platform);
    }

    /// <summary>
    /// 末尾追加我方位置: 相对平台中心、按平台半边长归一化的 x/y（clamp 到 [-1,1]）。
    /// </summary>
    public static double[] AppendOwnPositionObservation(double[] observation, double ownX, double ownY, Region platform)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(platform);
        if (observation.Length != BaseObservationSize)
        {
            throw new ArgumentException($"expected {BaseObservationSize} base observation values", nameof(observation));
        }

        var halfSide = (platform.MaxX - platform.MinX) / 2.0;
        var centerX = (platform.MinX + platform.MaxX) / 2.0;
        var centerY = (platform.MinY + platform.MaxY) / 2.0;
        var expanded = new double[ObservationSize];
        Array.Copy(observation, expanded, BaseObservationSize);
        expanded[BaseObservationSize] = Clamp((ownX - centerX) / halfSide, -1.0, 1.0);
        expanded[BaseObservationSize + 1] = Clamp((ownY - centerY) / halfSide, -1.0, 1.0);
        return expanded;
    }

    /// <summary>
    /// v2 对抗观测（26 维，全量 clamp 到 [-1,1]）：
    /// [0..10]  与 <see cref="BuildObservation"/> 逐位一致；
    /// [11..12] 自身朝向 cos(th), sin(th)；
    /// [13]     距最近台沿距离 / 平台半边长；
    /// [14..15] 最近台沿外法向（角点软融合）在车体坐标系投影；
    /// [16..20] 对手相对位姿/相对速度（车体系）与在台标志；
    /// [21..23] 最近台上减分块相对位姿（车体系）与存在标志；
    /// [24..25] 目标块→最近台沿推出方向（车体系单位向量）。
    /// </summary>
    public static double[] BuildObservationV2(MatchEngine engine, int targetIndex, Region platform,
        double matchDuration, bool usOnPlatform, double timer)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(platform);

        var base11 = BuildObservation(engine, targetIndex, platform, matchDuration, usOnPlatform, timer);
        var obs = new double[ObservationSizeV2];
        Array.Copy(base11, obs, ObservationSize);

        var us = engine.Us;
        var them = engine.Them;
        var side = platform.MaxX - platform.MinX;
        var halfSide = side / 2.0;
        var cos = Math.Cos(us.Th);
        var sin = Math.Sin(us.Th);
        var maxSpeed = us.Vehicle.MaxSpeed > 0 ? us.Vehicle.MaxSpeed : 1.5;

        obs[11] = cos;
        obs[12] = sin;
        obs[13] = Clamp(engine.Field.DistToNearestEdge(us.X, us.Y) / halfSide, -1.0, 1.0);

        var (edgeNx, edgeNy) = NearestEdgeOutwardNormal(engine.Field, us.X, us.Y, EdgeShieldSoftMargin);
        obs[14] = Clamp(cos * edgeNx + sin * edgeNy, -1.0, 1.0);
        obs[15] = Clamp(-sin * edgeNx + cos * edgeNy, -1.0, 1.0);

        var odx = them.X - us.X;
        var ody = them.Y - us.Y;
        obs[16] = Clamp((cos * odx + sin * ody) / side, -1.0, 1.0);
        obs[17] = Clamp((-sin * odx + cos * ody) / side, -1.0, 1.0);

        var ovx = them.Vx - us.Vx;
        var ovy = them.Vy - us.Vy;
        obs[18] = Clamp((cos * ovx + sin * ovy) / maxSpeed, -1.0, 1.0);
        obs[19] = Clamp((-sin * ovx + cos * ovy) / maxSpeed, -1.0, 1.0);
        obs[20] = engine.PhysicsBackend.OnStage(them) ? 1.0 : 0.0;

        BlockRuntime? nearestDebuff = null;
        var bestDebuffDistSq = double.PositiveInfinity;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            var b = engine.Blocks[i];
            if (b.Kind != BlockKind.Debuff || b.Out || !engine.Field.OnPlatform(b.X, b.Y))
            {
                continue;
            }
            var dx = b.X - us.X;
            var dy = b.Y - us.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDebuffDistSq)
            {
                bestDebuffDistSq = distSq;
                nearestDebuff = b;
            }
        }
        if (nearestDebuff is not null)
        {
            var ddx = nearestDebuff.X - us.X;
            var ddy = nearestDebuff.Y - us.Y;
            obs[21] = Clamp((cos * ddx + sin * ddy) / side, -1.0, 1.0);
            obs[22] = Clamp((-sin * ddx + cos * ddy) / side, -1.0, 1.0);
            obs[23] = 1.0;
        }

        if (targetIndex >= 0 && targetIndex < engine.Blocks.Count && !engine.Blocks[targetIndex].Out)
        {
            var tb = engine.Blocks[targetIndex];
            var (pnx, pny) = NearestEdgeOutwardNormal(engine.Field, tb.X, tb.Y, 0.0);
            obs[24] = Clamp(cos * pnx + sin * pny, -1.0, 1.0);
            obs[25] = Clamp(-sin * pnx + cos * pny, -1.0, 1.0);
        }

        return obs;
    }

    /// <summary>
    /// v3_e2e 端到端观测（32 维，全量 clamp 到 [-1,1]）：
    /// [0..25]  与 <see cref="BuildObservationV2"/> 逐位一致；
    /// [26..27] 最近台上登台点相对车体坐标 / 平台边长；
    /// [28..29] 平台中心相对车体坐标 / 平台边长；
    /// [30]     四角完全在台标志（FullOn）；
    /// [31]     车体俯仰角 Pitch / (π/2)。
    /// </summary>
    public static double[] BuildObservationV3E2E(MatchEngine engine, int targetIndex, Region platform,
        double matchDuration, bool usOnPlatform, double timer)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(platform);

        var base26 = BuildObservationV2(engine, targetIndex, platform, matchDuration, usOnPlatform, timer);
        var obs = new double[ObservationSizeV3E2E];
        Array.Copy(base26, obs, ObservationSizeV2);

        var us = engine.Us;
        var side = platform.MaxX - platform.MinX;
        var cos = Math.Cos(us.Th);
        var sin = Math.Sin(us.Th);

        var (mx, my) = engine.Field.NearestPlatPoint(us.X, us.Y);
        var mdx = mx - us.X;
        var mdy = my - us.Y;
        obs[26] = Clamp((cos * mdx + sin * mdy) / side, -1.0, 1.0);
        obs[27] = Clamp((-sin * mdx + cos * mdy) / side, -1.0, 1.0);

        var (cx, cy) = engine.Field.CenterWorld;
        var cdx = cx - us.X;
        var cdy = cy - us.Y;
        obs[28] = Clamp((cos * cdx + sin * cdy) / side, -1.0, 1.0);
        obs[29] = Clamp((-sin * cdx + cos * cdy) / side, -1.0, 1.0);

        obs[30] = engine.PhysicsBackend.FullOn(us) ? 1.0 : 0.0;
        obs[31] = Clamp(us.Pitch / (Math.PI / 2.0), -1.0, 1.0);
        return obs;
    }

    /// <summary>
    /// 真实有符号台沿距离（m）：台内为正（到最近台沿距离），台沿上为 0，台外为负（到台面边界欧氏距离相反数）。
    /// </summary>
    public static double SignedEdgeDistance(FieldModel field, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(field);
        var (lx, ly) = field.Transform.WorldToLocalPoint(x, y);
        var dMinX = lx - field.El;
        var dMaxX = field.Er - lx;
        var dMinY = ly - field.El;
        var dMaxY = field.Er - ly;
        if (dMinX >= 0.0 && dMaxX >= 0.0 && dMinY >= 0.0 && dMaxY >= 0.0)
        {
            return Math.Min(Math.Min(dMinX, dMaxX), Math.Min(dMinY, dMaxY));
        }
        var ox = Math.Max(0.0, Math.Max(-dMinX, -dMaxX));
        var oy = Math.Max(0.0, Math.Max(-dMinY, -dMaxY));
        return -Math.Sqrt(ox * ox + oy * oy);
    }

    /// <summary>
    /// v4 带滞回的台上增益块目标重选（纯函数，训练与展演共享）：
    /// 当前目标无效时立即切换最近台上增益块；若我方 1s 内刚接触当前块则保持不切；
    /// 否则仅当另一台上增益块比当前块近超过 <see cref="V4TargetSwitchHysteresisM"/> 时切换。
    /// </summary>
    public static int ResolveV4TargetIndex(MatchEngine engine, int currentTargetIndex, long lastUsContactTick)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var isCurrValid = currentTargetIndex >= 0
            && currentTargetIndex < engine.Blocks.Count
            && engine.Blocks[currentTargetIndex].Kind == BlockKind.Buff
            && !engine.Blocks[currentTargetIndex].Out
            && engine.Field.OnPlatform(engine.Blocks[currentTargetIndex].X, engine.Blocks[currentTargetIndex].Y);
        if (!isCurrValid)
        {
            return FindNearestOnStageBuffIndex(engine);
        }

        var tickSeconds = engine.Scenario.Field.TickSeconds > 0 ? engine.Scenario.Field.TickSeconds : 0.05;
        var holdTicks = (long)Math.Round(V4TargetContactHoldSeconds / tickSeconds);
        if (engine.TickIndex - lastUsContactTick <= holdTicks
            && string.Equals(engine.Blocks[currentTargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
        {
            return currentTargetIndex;
        }

        var nearest = FindNearestOnStageBuffIndex(engine);
        if (nearest >= 0 && nearest != currentTargetIndex)
        {
            var us = engine.Us;
            var curr = engine.Blocks[currentTargetIndex];
            var cand = engine.Blocks[nearest];
            var distCurr = Math.Sqrt((curr.X - us.X) * (curr.X - us.X) + (curr.Y - us.Y) * (curr.Y - us.Y));
            var distNear = Math.Sqrt((cand.X - us.X) * (cand.X - us.X) + (cand.Y - us.Y) * (cand.Y - us.Y));
            if (distNear + V4TargetSwitchHysteresisM < distCurr)
            {
                return nearest;
            }
        }
        return currentTargetIndex;
    }

    /// <summary>
    /// 评估减益块处于目标增益块沿推出方向走廊内的连带误推危险度 [0,1]。
    /// </summary>
    internal static double ComputeDebuffCorridorHazard(MatchEngine engine, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (targetIndex < 0 || targetIndex >= engine.Blocks.Count || engine.Blocks[targetIndex].Out)
        {
            return 0.0;
        }
        var tb = engine.Blocks[targetIndex];
        var (pnx, pny) = NearestEdgeOutwardNormal(engine.Field, tb.X, tb.Y, V4CornerBlendMargin);
        var maxHazard = 0.0;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            var db = engine.Blocks[i];
            if (db.Kind != BlockKind.Debuff || db.Out || !engine.Field.OnPlatform(db.X, db.Y))
            {
                continue;
            }
            var rx = db.X - tb.X;
            var ry = db.Y - tb.Y;
            var along = rx * pnx + ry * pny;
            var perp = Math.Abs(-rx * pny + ry * pnx);
            if (along > -0.05 && along < 0.80 && perp < 0.35)
            {
                var h = Clamp((1.0 - perp / 0.35) * (1.0 - Math.Max(0.0, along) / 0.80), 0.0, 1.0);
                if (h > maxHazard)
                {
                    maxHazard = h;
                }
            }
        }
        return maxHazard;
    }

    /// <summary>
    /// v4_e2e 端到端观测（42 维，全量 clamp 到 [-1,1]）：
    /// [0..1]   目标增益块相对 (fwd, left) / side（车体系）
    /// [2..3]   目标增益块居中坐标 ((bx-cx)/halfSide, (by-cy)/halfSide)
    /// [4..5]   我方真实物理速度 (vFwd, vLat) / maxSpeed（源自 us.Vx/Vy）
    /// [6]      我方真实角速度 us.Omega / maxTurnRate
    /// [7]      连续有符号台沿距离 SignedEdgeDistance / halfSide
    /// [8]      我方中心在台标志 field.OnPlatform(us.X, us.Y)
    /// [9]      剩余时间比 timer / matchDuration
    /// [10..11] 我方居中坐标 ((us.X-cx)/halfSide, (us.Y-cy)/halfSide)
    /// [12..13] 我方朝向 (cos th, sin th)
    /// [14..15] 最近台沿外法向（角点软融合 0.25m，车体系）
    /// [16..17] 对手相对位置 (fwd, left) / side
    /// [18..19] 对手相对速度 (ovx, ovy) / (2*maxSpeed)（车体系）
    /// [20..21] 对手相对朝向 (cos Δth, sin Δth)
    /// [22]     对手中心在台标志 field.OnPlatform(them.X, them.Y)
    /// [23..25] 最近台上减益块相对位置 (fwd, left)/side + 存在标志
    /// [26]     减益块位于推块走廊危险度 [0,1]
    /// [27..28] 目标增益块推出法向（角点软融合 0.25m，车体系）
    /// [29..30] 目标增益块真实速度 (bvx, bvy) / maxSpeed（车体系）
    /// [31..33] 第二近台上增益块相对位置 (fwd, left)/side + 存在标志
    /// [34..35] 最近登台点相对向量 / 0.70（走道宽归一化）
    /// [36..37] 平台中心相对向量 / side
    /// [38]     Pitch / (π/4)
    /// [39..41] 上一拍归一化控制与护盾反馈 (prevCmdV, prevCmdW, prevShieldActive)
    /// </summary>
    public static double[] BuildObservationV4E2E(
        MatchEngine engine,
        int targetIndex,
        Region platform,
        double matchDuration,
        double timer,
        double prevCmdV = 0.0,
        double prevCmdW = 0.0,
        bool prevShieldActive = false)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(platform);

        var obs = new double[ObservationSizeV4E2E];
        var us = engine.Us;
        var them = engine.Them;
        var side = platform.MaxX - platform.MinX;
        var halfSide = side / 2.0;
        var centerX = (platform.MinX + platform.MaxX) / 2.0;
        var centerY = (platform.MinY + platform.MaxY) / 2.0;
        var cos = Math.Cos(us.Th);
        var sin = Math.Sin(us.Th);
        var maxSpeed = us.Vehicle.MaxSpeed > 0 ? us.Vehicle.MaxSpeed : 1.5;
        var maxTurn = us.Vehicle.MaxTurnRate > 0 ? us.Vehicle.MaxTurnRate : 4.0;

        var hasValidTarget = targetIndex >= 0
            && targetIndex < engine.Blocks.Count
            && !engine.Blocks[targetIndex].Out;
        if (hasValidTarget)
        {
            var tb = engine.Blocks[targetIndex];
            var dx = tb.X - us.X;
            var dy = tb.Y - us.Y;
            obs[0] = Clamp((cos * dx + sin * dy) / side, -1.0, 1.0);
            obs[1] = Clamp((-sin * dx + cos * dy) / side, -1.0, 1.0);
            obs[2] = Clamp((tb.X - centerX) / halfSide, -1.0, 1.0);
            obs[3] = Clamp((tb.Y - centerY) / halfSide, -1.0, 1.0);

            var (pnx, pny) = NearestEdgeOutwardNormal(engine.Field, tb.X, tb.Y, V4CornerBlendMargin);
            obs[27] = Clamp(cos * pnx + sin * pny, -1.0, 1.0);
            obs[28] = Clamp(-sin * pnx + cos * pny, -1.0, 1.0);
            obs[29] = Clamp((cos * tb.Vx + sin * tb.Vy) / maxSpeed, -1.0, 1.0);
            obs[30] = Clamp((-sin * tb.Vx + cos * tb.Vy) / maxSpeed, -1.0, 1.0);
        }

        obs[4] = Clamp((cos * us.Vx + sin * us.Vy) / maxSpeed, -1.0, 1.0);
        obs[5] = Clamp((-sin * us.Vx + cos * us.Vy) / maxSpeed, -1.0, 1.0);
        obs[6] = Clamp(us.Omega / maxTurn, -1.0, 1.0);
        obs[7] = Clamp(SignedEdgeDistance(engine.Field, us.X, us.Y) / halfSide, -1.0, 1.0);
        obs[8] = engine.Field.OnPlatform(us.X, us.Y) ? 1.0 : 0.0;
        obs[9] = matchDuration > 0 ? Clamp(timer / matchDuration, 0.0, 1.0) : 0.0;
        obs[10] = Clamp((us.X - centerX) / halfSide, -1.0, 1.0);
        obs[11] = Clamp((us.Y - centerY) / halfSide, -1.0, 1.0);
        obs[12] = cos;
        obs[13] = sin;

        var (edgeNx, edgeNy) = NearestEdgeOutwardNormal(engine.Field, us.X, us.Y, V4CornerBlendMargin);
        obs[14] = Clamp(cos * edgeNx + sin * edgeNy, -1.0, 1.0);
        obs[15] = Clamp(-sin * edgeNx + cos * edgeNy, -1.0, 1.0);

        var odx = them.X - us.X;
        var ody = them.Y - us.Y;
        obs[16] = Clamp((cos * odx + sin * ody) / side, -1.0, 1.0);
        obs[17] = Clamp((-sin * odx + cos * ody) / side, -1.0, 1.0);
        var ovx = them.Vx - us.Vx;
        var ovy = them.Vy - us.Vy;
        obs[18] = Clamp((cos * ovx + sin * ovy) / (2.0 * maxSpeed), -1.0, 1.0);
        obs[19] = Clamp((-sin * ovx + cos * ovy) / (2.0 * maxSpeed), -1.0, 1.0);
        var dTh = them.Th - us.Th;
        obs[20] = Math.Cos(dTh);
        obs[21] = Math.Sin(dTh);
        obs[22] = engine.Field.OnPlatform(them.X, them.Y) ? 1.0 : 0.0;

        BlockRuntime? nearestDebuff = null;
        var bestDebuffDistSq = double.PositiveInfinity;
        BlockRuntime? secondBuff = null;
        var bestSecondBuffDistSq = double.PositiveInfinity;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            var b = engine.Blocks[i];
            if (b.Out || !engine.Field.OnPlatform(b.X, b.Y))
            {
                continue;
            }
            var dx = b.X - us.X;
            var dy = b.Y - us.Y;
            var distSq = dx * dx + dy * dy;
            if (b.Kind == BlockKind.Debuff && distSq < bestDebuffDistSq)
            {
                bestDebuffDistSq = distSq;
                nearestDebuff = b;
            }
            else if (b.Kind == BlockKind.Buff && i != targetIndex && distSq < bestSecondBuffDistSq)
            {
                bestSecondBuffDistSq = distSq;
                secondBuff = b;
            }
        }
        if (nearestDebuff is not null)
        {
            var ddx = nearestDebuff.X - us.X;
            var ddy = nearestDebuff.Y - us.Y;
            obs[23] = Clamp((cos * ddx + sin * ddy) / side, -1.0, 1.0);
            obs[24] = Clamp((-sin * ddx + cos * ddy) / side, -1.0, 1.0);
            obs[25] = 1.0;
        }
        obs[26] = ComputeDebuffCorridorHazard(engine, targetIndex);

        if (secondBuff is not null)
        {
            var sdx = secondBuff.X - us.X;
            var sdy = secondBuff.Y - us.Y;
            obs[31] = Clamp((cos * sdx + sin * sdy) / side, -1.0, 1.0);
            obs[32] = Clamp((-sin * sdx + cos * sdy) / side, -1.0, 1.0);
            obs[33] = 1.0;
        }

        var (mx, my) = engine.Field.NearestPlatPoint(us.X, us.Y);
        var mdx = mx - us.X;
        var mdy = my - us.Y;
        obs[34] = Clamp((cos * mdx + sin * mdy) / V4AisleNormScale, -1.0, 1.0);
        obs[35] = Clamp((-sin * mdx + cos * mdy) / V4AisleNormScale, -1.0, 1.0);

        var (cx, cy) = engine.Field.CenterWorld;
        var cdx = cx - us.X;
        var cdy = cy - us.Y;
        obs[36] = Clamp((cos * cdx + sin * cdy) / side, -1.0, 1.0);
        obs[37] = Clamp((-sin * cdx + cos * cdy) / side, -1.0, 1.0);
        obs[38] = Clamp(us.Pitch / (Math.PI / 4.0), -1.0, 1.0);
        obs[39] = Clamp(prevCmdV, -1.0, 1.0);
        obs[40] = Clamp(prevCmdW, -1.0, 1.0);
        obs[41] = prevShieldActive ? 1.0 : 0.0;
        return obs;
    }

    /// <summary>
    /// v2 归一化动作缩放: [-1,1] 映射到 [-MaxSpeed, +MaxSpeed] 与 [-min(MaxTurnRate, 3.0), +min(MaxTurnRate, 3.0)]。
    /// </summary>
    public static (double V, double W) ScaleNormalizedAction(double normV, double normW, VehicleProfile vehicle)
    {
        ArgumentNullException.ThrowIfNull(vehicle);
        var maxSpeed = vehicle.MaxSpeed > 0 ? vehicle.MaxSpeed : 1.5;
        var maxTurn = Math.Min(vehicle.MaxTurnRate > 0 ? vehicle.MaxTurnRate : 4.0, MaxNormalizedTurnRate);
        return (Clamp(normV, -1.0, 1.0) * maxSpeed, Clamp(normW, -1.0, 1.0) * maxTurn);
    }

    /// <summary>
    /// 确定性台沿安全护盾: 仅衰减/拦截指向台沿外的线速度，不阻挡转向、平行移动或回中。
    /// </summary>
    public static (double V, double W) ApplyEdgeSafetyShield(MatchEngine engine, double v, double w)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var us = engine.Us;
        if (!engine.PhysicsBackend.OnStage(us) && !(us.WasOn && engine.Field.OnPlatform(us.X, us.Y)))
        {
            return (v, w);
        }
        var dist = engine.Field.DistToNearestEdge(us.X, us.Y);
        if (dist >= EdgeShieldSoftMargin)
        {
            return (v, w);
        }
        var (nx, ny) = NearestEdgeOutwardNormal(engine.Field, us.X, us.Y, EdgeShieldSoftMargin);
        var headingOut = Math.Cos(us.Th) * nx + Math.Sin(us.Th) * ny;
        var vOut = v * headingOut;
        if (vOut <= 0.0)
        {
            return (v, w);
        }
        var maxSpeed = us.Vehicle.MaxSpeed > 0 ? us.Vehicle.MaxSpeed : 1.5;
        if (dist < EdgeShieldHardMargin)
        {
            var retreatSign = headingOut >= 0.0 ? -1.0 : 1.0;
            return (retreatSign * EdgeShieldRetreatFraction * maxSpeed, w);
        }
        var scale = (dist - EdgeShieldHardMargin) / (EdgeShieldSoftMargin - EdgeShieldHardMargin);
        return (v * scale, w);
    }

    /// <summary>
    /// 返回世界坐标系下指向最近平台台沿外侧的单位法向量；
    /// <paramref name="cornerBlendMargin"/> &gt; 0 时在角点附近对多条临近台沿按接近度加权融合。
    /// </summary>
    public static (double Nx, double Ny) NearestEdgeOutwardNormal(
        FieldModel field, double x, double y, double cornerBlendMargin = 0.0)
    {
        ArgumentNullException.ThrowIfNull(field);
        var (lx, ly) = field.Transform.WorldToLocalPoint(x, y);
        var dMinX = lx - field.El;
        var dMaxX = field.Er - lx;
        var dMinY = ly - field.El;
        var dMaxY = field.Er - ly;

        double lnx = 0.0;
        double lny = 0.0;
        if (cornerBlendMargin > 0.0)
        {
            if (dMinX < cornerBlendMargin) lnx -= Math.Max(0.0, cornerBlendMargin - Math.Max(0.0, dMinX));
            if (dMaxX < cornerBlendMargin) lnx += Math.Max(0.0, cornerBlendMargin - Math.Max(0.0, dMaxX));
            if (dMinY < cornerBlendMargin) lny -= Math.Max(0.0, cornerBlendMargin - Math.Max(0.0, dMinY));
            if (dMaxY < cornerBlendMargin) lny += Math.Max(0.0, cornerBlendMargin - Math.Max(0.0, dMaxY));
            var len = Math.Sqrt(lnx * lnx + lny * lny);
            if (len > 1e-9)
            {
                return field.Transform.LocalToWorldVector(lnx / len, lny / len);
            }
        }

        var best = Math.Abs(dMinX);
        lnx = -1.0;
        lny = 0.0;
        var cand = Math.Abs(dMaxX);
        if (cand < best) { best = cand; lnx = 1.0; lny = 0.0; }
        cand = Math.Abs(dMinY);
        if (cand < best) { best = cand; lnx = 0.0; lny = -1.0; }
        cand = Math.Abs(dMaxY);
        if (cand < best) { lnx = 0.0; lny = 1.0; }
        return field.Transform.LocalToWorldVector(lnx, lny);
    }

    /// <summary>
    /// 展演动作后处理唯一实现（与 <c>rl-env</c> 训练/评测同源）：
    /// 按可选 <see cref="RobotAction.ActionSpace"/> 执行 v2 归一化缩放，再按可选
    /// <see cref="RobotAction.EdgeShield"/> 应用确定性台沿安全护盾，最后清除元数据字段。
    /// </summary>
    public static RobotAction ResolveExhibitionAction(MatchEngine engine, RobotAction action)
        => ResolveExhibitionActionWithMeta(engine, action).Action;

    /// <summary>
    /// 与 <see cref="ResolveExhibitionAction"/> 同源，额外返回台沿安全护盾是否在本拍介入。
    /// </summary>
    public static (RobotAction Action, bool ShieldTriggered) ResolveExhibitionActionWithMeta(MatchEngine engine, RobotAction action)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(action);
        if (!action.IsFinite)
        {
            return (action, false);
        }
        if (action.ActionSpace is null && action.EdgeShield is null)
        {
            return (action, false);
        }
        var v = action.V;
        var w = action.W;
        if (string.Equals(action.ActionSpace, RobotActionSpaces.NormalizedV2, StringComparison.Ordinal))
        {
            (v, w) = ScaleNormalizedAction(v, w, engine.Us.Vehicle);
        }
        var shieldTriggered = false;
        if (action.EdgeShield == true)
        {
            var (shieldedV, shieldedW) = ApplyEdgeSafetyShield(engine, v, w);
            if (Math.Abs(shieldedV - v) > 1e-9 || Math.Abs(shieldedW - w) > 1e-9)
            {
                shieldTriggered = true;
            }
            (v, w) = (shieldedV, shieldedW);
        }
        return (action with { V = v, W = w, ActionSpace = null, EdgeShield = null }, shieldTriggered);
    }

    /// <summary>
    /// 返回场上（未出界且中心在平台内）距我方最近的增益块索引；无则返回 -1。
    /// 距离并列时取最小索引以保证确定性。
    /// </summary>
    public static int FindNearestOnStageBuffIndex(MatchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var us = engine.Us;
        var bestIndex = -1;
        var bestDistSq = double.PositiveInfinity;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            var b = engine.Blocks[i];
            if (b.Kind != BlockKind.Buff || b.Out || !engine.Field.OnPlatform(b.X, b.Y))
            {
                continue;
            }
            var dx = b.X - us.X;
            var dy = b.Y - us.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    /// <summary>
    /// 120s 全场闭环展演会话协调器（零 IO、零时钟、零 RNG），由桌面端
    /// <c>DesktopLiveDriver</c> 与 CLI <c>MatchRunner</c> 共享。
    /// 语义：锁定增益块出界时就地切换最近台上增益块；掉台、连续翻覆 0.5s、
    /// 裁判重启或增益块清零时显式交回内置 FSM（保持外部 RL 子进程待命）；
    /// 非清块回切后，待台上稳住 3 tick 且仍有增益块时自动二次交接回 RL。
    /// </summary>
    public sealed class ExhibitionSession
    {
        private Snapshot _latestSnapshot;
        private double _flipSeconds;
        private int _stableOnStageTicks;
        private bool _everSentRlAction;
        private double _lastNormCmdV;
        private double _lastNormCmdW;
        private bool _lastShieldActive;
        private int _v4TargetIndex;
        private long _v4LastContactTick = long.MinValue / 2;

        public ExhibitionSession(PrerollResult initialHandoff, string? fallbackController = null)
        {
            if (!initialHandoff.HasTarget)
            {
                throw new ArgumentException("Exhibition session requires a valid initial SCORE_BLOCK handoff.",
                    nameof(initialHandoff));
            }
            if (!IsValidExhibitionFallback(fallbackController))
            {
                throw new ArgumentException(
                    $"Unsupported exhibition fallback controller '{fallbackController}'. "
                    + $"Expected one of: {string.Join("|", ExhibitionFallbackControllers)}.",
                    nameof(fallbackController));
            }
            IsE2E = false;
            EntryTick = initialHandoff.EntryTick;
            InitialTargetIndex = initialHandoff.TargetIndex;
            CurrentTargetIndex = initialHandoff.TargetIndex;
            _v4TargetIndex = initialHandoff.TargetIndex;
            FallbackController = string.IsNullOrWhiteSpace(fallbackController)
                ? VehicleControllers.BuiltIn
                : fallbackController.Trim();
            _latestSnapshot = initialHandoff.EntrySnapshot;
            Active = true;
        }

        private ExhibitionSession(bool isE2E, int entryTick, int initialTargetIndex,
            Snapshot initialSnapshot, string? fallbackController)
        {
            if (!IsValidExhibitionFallback(fallbackController))
            {
                throw new ArgumentException(
                    $"Unsupported exhibition fallback controller '{fallbackController}'. "
                    + $"Expected one of: {string.Join("|", ExhibitionFallbackControllers)}.",
                    nameof(fallbackController));
            }
            IsE2E = isE2E;
            EntryTick = entryTick;
            InitialTargetIndex = initialTargetIndex;
            CurrentTargetIndex = initialTargetIndex;
            _v4TargetIndex = initialTargetIndex;
            FallbackController = string.IsNullOrWhiteSpace(fallbackController)
                ? VehicleControllers.BuiltIn
                : fallbackController.Trim();
            _latestSnapshot = initialSnapshot;
            Active = true;
        }

        /// <summary>创建 t=0 端到端会话：跳过 FSM 预推进，RL 自行负责登台、回中、推块与掉台重登台。</summary>
        public static ExhibitionSession CreateFromT0(MatchEngine engine, string? fallbackController = null)
        {
            ArgumentNullException.ThrowIfNull(engine);
            var targetIndex = FindNearestOnStageBuffIndex(engine);
            return new ExhibitionSession(
                isE2E: true,
                entryTick: (int)engine.TickIndex,
                initialTargetIndex: targetIndex,
                initialSnapshot: engine.CommitSnapshot(),
                fallbackController: fallbackController);
        }

        public bool IsE2E { get; }

        public int EntryTick { get; }

        public int InitialTargetIndex { get; }

        public string FallbackController { get; }

        public int CurrentTargetIndex { get; private set; }

        /// <summary>True 表示当前由 RL 策略接管；false 表示当前交由内置 FSM 接管。</summary>
        public bool Active { get; private set; }

        private bool _allBuffsClearedNoted;

        public bool StayActiveAfterBlocks =>
            IsE2E && string.Equals(FallbackController, StayRlFallback, StringComparison.Ordinal);

        public int RetargetCount { get; private set; }

        public int HandbackCount { get; private set; }

        public int RehandoffCount { get; private set; }

        /// <summary>最近一次交回 FSM 的原因：<c>drop</c> | <c>flip</c> | <c>no_buff</c> | <c>restart</c>。</summary>
        public string? LastHandbackReason { get; private set; }

        /// <summary>
        /// 在每个引擎 tick 之前评估接管权归属。返回 true 表示本 tick 应调用外部 RL
        /// 策略；返回 false 表示本 tick 传入 <c>null</c> 由内置 FSM 接管（子进程保持在线）。
        /// </summary>
        public bool PrepareTick(MatchEngine engine)
        {
            ArgumentNullException.ThrowIfNull(engine);
            var us = engine.Us;
            if (engine.Done || us.Fsm.State == FsmState.Finished)
            {
                return false;
            }

            if (Active && _everSentRlAction && !us.Fsm.Manual)
            {
                Active = false;
                HandbackCount++;
                LastHandbackReason = "restart";
                _flipSeconds = 0.0;
                _stableOnStageTicks = 0;
                _lastNormCmdV = 0.0;
                _lastNormCmdW = 0.0;
                _lastShieldActive = false;
                engine.EmitExhibitionEvent(RoleNames.Us,
                    "[exhibition] 检测到裁判重启 → 等待内置 FSM 重新登台",
                    "warn",
                    EventKind.Restart);
                return false;
            }

            var dt = engine.Scenario.Field.TickSeconds;
            if (Active)
            {
                if (!IsE2E && !engine.Field.OnPlatform(us.X, us.Y))
                {
                    Handback(engine, "drop", ManualReleaseMode.RecoverDrop);
                    return false;
                }

                if (engine.PhysicsBackend.IsFlipped(us))
                {
                    _flipSeconds += dt;
                }
                else
                {
                    _flipSeconds = 0.0;
                }
                if (_flipSeconds + 1e-9 >= ExhibitionFlipEnterSeconds)
                {
                    Handback(engine, "flip", ManualReleaseMode.IncapacitatedFlip);
                    return false;
                }

                var targetValid = CurrentTargetIndex >= 0
                    && CurrentTargetIndex < engine.Blocks.Count
                    && !engine.Blocks[CurrentTargetIndex].Out
                    && engine.Field.OnPlatform(engine.Blocks[CurrentTargetIndex].X, engine.Blocks[CurrentTargetIndex].Y);
                if (!targetValid)
                {
                    var hadValidTarget = CurrentTargetIndex >= 0;
                    var next = FindNearestOnStageBuffIndex(engine);
                    if (next >= 0)
                    {
                        CurrentTargetIndex = next;
                        if (hadValidTarget)
                        {
                            RetargetCount++;
                        }
                        engine.EmitExhibitionEvent(RoleNames.Us,
                            $"[exhibition] 目标增益块已出界 → 就地切换最近增益块 #{next + 1}",
                            data: new { targetIndex = next, retargets = RetargetCount });
                    }
                    else if (StayActiveAfterBlocks)
                    {
                        CurrentTargetIndex = -1;
                        if (!_allBuffsClearedNoted)
                        {
                            _allBuffsClearedNoted = true;
                            engine.EmitExhibitionEvent(RoleNames.Us,
                                "[exhibition] 台上增益块已清完 → 端到端 RL 继续全赛程对抗",
                                data: new { targetIndex = -1, stayRl = true });
                        }
                        _everSentRlAction = true;
                        return true;
                    }
                    else
                    {
                        CurrentTargetIndex = -1;
                        Handback(engine, "no_buff", ManualReleaseMode.SearchAfterBlocks);
                        return false;
                    }
                }

                _everSentRlAction = true;
                return true;
            }

            var availableBuff = FindNearestOnStageBuffIndex(engine);
            if (availableBuff < 0 && !StayActiveAfterBlocks)
            {
                _stableOnStageTicks = 0;
                return false;
            }

            var stableNow = IsE2E
                ? !engine.PhysicsBackend.IsFlipped(us) && us.Fsm.State != FsmState.Incapacitated
                : engine.PhysicsBackend.FullOn(us)
                    && engine.Field.OnPlatform(us.X, us.Y)
                    && !engine.PhysicsBackend.IsFlipped(us)
                    && us.Fsm.State != FsmState.Incapacitated;
            _stableOnStageTicks = stableNow ? _stableOnStageTicks + 1 : 0;
            if (_stableOnStageTicks >= RehandoffStableTicks)
            {
                Active = true;
                CurrentTargetIndex = availableBuff;
                RehandoffCount++;
                _stableOnStageTicks = 0;
                _flipSeconds = 0.0;
                _everSentRlAction = true;
                engine.EmitExhibitionEvent(RoleNames.Us,
                    IsE2E
                        ? (availableBuff >= 0
                            ? $"[exhibition] 状态恢复 → 交回端到端 RL 锁定增益块 #{availableBuff + 1}"
                            : "[exhibition] 状态恢复 → 交回端到端 RL 继续全赛程对抗")
                        : $"[exhibition] 重登台稳定 → 二次交接 RL 锁定增益块 #{availableBuff + 1}",
                    data: new { targetIndex = availableBuff, rehands = RehandoffCount });
                return true;
            }
            return false;
        }

        public void ObserveSnapshot(Snapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            _latestSnapshot = snapshot;
        }

        /// <summary>
        /// 解析外部策略原始动作并缓存 v4 所需的归一化上一拍控制与护盾触发状态。
        /// </summary>
        public RobotAction ResolveAction(MatchEngine engine, RobotAction rawAction)
        {
            ArgumentNullException.ThrowIfNull(engine);
            ArgumentNullException.ThrowIfNull(rawAction);
            if (rawAction.IsFinite)
            {
                if (string.Equals(rawAction.ActionSpace, RobotActionSpaces.NormalizedV2, StringComparison.Ordinal))
                {
                    _lastNormCmdV = Clamp(rawAction.V, -1.0, 1.0);
                    _lastNormCmdW = Clamp(rawAction.W, -1.0, 1.0);
                }
                else
                {
                    var maxSpeed = engine.Us.Vehicle.MaxSpeed > 0 ? engine.Us.Vehicle.MaxSpeed : 1.5;
                    var maxTurn = engine.Us.Vehicle.MaxTurnRate > 0 ? engine.Us.Vehicle.MaxTurnRate : 4.0;
                    _lastNormCmdV = Clamp(rawAction.V / maxSpeed, -1.0, 1.0);
                    _lastNormCmdW = Clamp(rawAction.W / maxTurn, -1.0, 1.0);
                }
            }
            else
            {
                _lastNormCmdV = 0.0;
                _lastNormCmdW = 0.0;
            }
            var (resolved, shieldTriggered) = ResolveExhibitionActionWithMeta(engine, rawAction);
            _lastShieldActive = shieldTriggered;
            return resolved;
        }

        public Observation BuildObservation(MatchEngine engine)
        {
            ArgumentNullException.ThrowIfNull(engine);
            var observation = engine.BuildObservation(engine.Us);
            var field = engine.Scenario.Field;
            var usOnPlatform = _latestSnapshot.Robots.TryGetValue(RoleNames.Us, out var us) && us.OnPlatform;
            var timer = _latestSnapshot.Timer;
            double[]? v4Obs = null;
            if (IsE2E)
            {
                if (_v4TargetIndex >= 0
                    && _v4TargetIndex < engine.Blocks.Count
                    && !engine.Blocks[_v4TargetIndex].Out
                    && string.Equals(engine.Blocks[_v4TargetIndex].LastContactRole, RoleNames.Us, StringComparison.Ordinal))
                {
                    _v4LastContactTick = engine.TickIndex;
                }
                _v4TargetIndex = ResolveV4TargetIndex(engine, _v4TargetIndex, _v4LastContactTick);
                v4Obs = BuildObservationV4E2E(
                    engine,
                    _v4TargetIndex,
                    field.Platform,
                    field.MatchDuration,
                    timer,
                    _lastNormCmdV,
                    _lastNormCmdW,
                    _lastShieldActive);
            }
            return observation with
            {
                RlObservation = ScoreBlockExhibition.BuildObservation(engine, CurrentTargetIndex,
                    field.Platform, field.MatchDuration, usOnPlatform, timer),
                RlObservationV2 = ScoreBlockExhibition.BuildObservationV2(engine, CurrentTargetIndex,
                    field.Platform, field.MatchDuration, usOnPlatform, timer),
                RlObservationV3E2E = IsE2E
                    ? ScoreBlockExhibition.BuildObservationV3E2E(engine, CurrentTargetIndex,
                        field.Platform, field.MatchDuration, usOnPlatform, timer)
                    : null,
                RlObservationV4E2E = v4Obs,
            };
        }

        public string FormatStatus(MatchEngine engine)
        {
            ArgumentNullException.ThrowIfNull(engine);
            if (IsE2E)
            {
                if (Active)
                {
                    if (!engine.PhysicsBackend.FullOn(engine.Us))
                    {
                        return $"端到端RL(t=0) 登台中 (切目标×{RetargetCount} 回切×{HandbackCount} 重交×{RehandoffCount})";
                    }
                    if (CurrentTargetIndex < 0)
                    {
                        return $"端到端RL(t=0) 全赛程对抗中·增益块已清完"
                            + $" (切目标×{RetargetCount} 回切×{HandbackCount} 重交×{RehandoffCount})";
                    }
                    var e2eTarget = CurrentTargetIndex < engine.Blocks.Count
                        ? engine.Blocks[CurrentTargetIndex].Name
                        : "增益块";
                    return $"端到端RL(t=0) 推块中 目标={e2eTarget}"
                        + $" (切目标×{RetargetCount} 回切×{HandbackCount} 重交×{RehandoffCount})";
                }
                return LastHandbackReason switch
                {
                    "flip" => $"端到端RL(t=0) 已交回FSM·翻覆恢复中 (回切×{HandbackCount} 重交×{RehandoffCount})",
                    "no_buff" => FallbackController != VehicleControllers.BuiltIn
                        ? $"端到端RL(t=0) 已交回FSM({FallbackController})·增益块已清完 (切目标×{RetargetCount} 回切×{HandbackCount})"
                        : $"端到端RL(t=0) 已交回FSM·增益块已清完 (切目标×{RetargetCount} 回切×{HandbackCount})",
                    "restart" => $"端到端RL(t=0) 已交回FSM·重启恢复中 (回切×{HandbackCount} 重交×{RehandoffCount})",
                    _ => $"端到端RL(t=0) 已交回FSM (回切×{HandbackCount} 重交×{RehandoffCount})",
                };
            }
            if (Active)
            {
                var targetName = CurrentTargetIndex >= 0 && CurrentTargetIndex < engine.Blocks.Count
                    ? engine.Blocks[CurrentTargetIndex].Name
                    : "增益块";
                if (RetargetCount == 0 && HandbackCount == 0 && RehandoffCount == 0)
                {
                    return $"展演交接 tick={EntryTick} 目标={targetName}";
                }
                return $"展演交接 tick={EntryTick} RL推块中 目标={targetName}"
                    + $" (切目标×{RetargetCount} 回切×{HandbackCount} 重交×{RehandoffCount})";
            }

            return LastHandbackReason switch
            {
                "drop" => $"展演交接 tick={EntryTick} 已交回FSM·掉台登台中 (回切×{HandbackCount} 重交×{RehandoffCount})",
                "flip" => $"展演交接 tick={EntryTick} 已交回FSM·翻覆恢复中 (回切×{HandbackCount} 重交×{RehandoffCount})",
                "no_buff" => FallbackController != VehicleControllers.BuiltIn
                    ? $"展演交接 tick={EntryTick} 已交回FSM({FallbackController})·增益块已清完 (切目标×{RetargetCount} 回切×{HandbackCount})"
                    : $"展演交接 tick={EntryTick} 已交回FSM·增益块已清完 (切目标×{RetargetCount} 回切×{HandbackCount})",
                "restart" => $"展演交接 tick={EntryTick} 已交回FSM·重启登台中 (回切×{HandbackCount} 重交×{RehandoffCount})",
                _ => $"展演交接 tick={EntryTick} 已交回FSM (回切×{HandbackCount} 重交×{RehandoffCount})",
            };
        }

        private void Handback(MatchEngine engine, string reason, ManualReleaseMode mode)
        {
            Active = false;
            HandbackCount++;
            LastHandbackReason = reason;
            _flipSeconds = 0.0;
            _stableOnStageTicks = 0;
            _lastNormCmdV = 0.0;
            _lastNormCmdW = 0.0;
            _lastShieldActive = false;
            engine.ReleaseManualToFsm(RoleNames.Us, mode,
                mode == ManualReleaseMode.SearchAfterBlocks ? FallbackController : null);
        }
    }

    private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));
}
