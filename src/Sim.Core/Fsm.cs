using Sim.Protocol;

namespace Sim.Core;

/// <summary>Standardized vision detection (legacy SimVision contract).</summary>
public sealed record VisionDetection
{
    public required string Label { get; init; }

    public double Confidence { get; init; }

    public required string Source { get; init; }

    public double? OffsetX { get; init; }
}

/// <summary>Context handed to the vision adapter (no object-kind leakage to external adapters).</summary>
public sealed record VisionContext
{
    public required double T { get; init; }

    public required string Role { get; init; }

    public required RobotRuntime Robot { get; init; }

    /// <summary>Null when no sensor target is in view.</summary>
    public VisionTargetInfo? Target { get; init; }

    public required RobotRuntime Opponent { get; init; }

    /// <summary>Random source — the match rng stream (deterministic replay).</summary>
    public Func<double>? Random { get; init; }
}

/// <summary>Sensor target descriptor passed to the vision adapter.</summary>
public sealed record VisionTargetInfo
{
    public required string Kind { get; init; }

    public required string Name { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double D { get; init; }

    public required string Rel { get; init; }
}

/// <summary>
/// Synchronous vision adapter (legacy SimVision). The default adapter keeps
/// the original one-rng-draw classifyRate semantics; external YOLO bridges
/// run outside the core and only refresh a cache (later dispatch).
/// </summary>
public interface IVisionAdapter
{
    string Id { get; }

    VisionDetection Classify(VisionContext context);
}

/// <summary>Default classifyRate stub — one rng() call per classification, preserving fixed-seed traces.</summary>
public sealed class ClassifyRateVision : IVisionAdapter
{
    private readonly SimParameters _parameters;

    public ClassifyRateVision(SimParameters parameters) => _parameters = parameters;

    public string Id => "classifyRate";

    public VisionDetection Classify(VisionContext context)
    {
        var random = context.Random ?? throw new InvalidOperationException("classifyRate requires the deterministic match rng.");
        var ok = random() * 100 < _parameters.ClassifyRate;
        return ok
            ? new VisionDetection
            {
                Label = Vision.KnownTargetKind(context.Target),
                Confidence = Js.Clamp(_parameters.ClassifyRate / 100, 0, 1),
                Source = "classifyRate",
            }
            : new VisionDetection { Label = "unknown", Confidence = 0, Source = "classifyRate" };
    }
}

/// <summary>Vision helpers (normalization + target kinds).</summary>
public static class Vision
{
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["bonus"] = "buff",
        ["gain"] = "buff",
        ["penalty"] = "debuff",
        ["enemy"] = "opponent",
        ["robot"] = "opponent",
        ["none"] = "unknown",
        ["miss"] = "unknown",
    };

    /// <summary>Legacy targetKindForVision: buff/debuff/opponent.</summary>
    public static string KnownTargetKind(VisionTargetInfo? target) => target?.Kind switch
    {
        "buff" => "buff",
        "debuff" => "debuff",
        _ => "opponent",
    };

    /// <summary>normalizeVisionDetection: alias mapping + label whitelist + confidence clamping.</summary>
    public static VisionDetection Normalize(VisionDetection result, string fallbackSource)
    {
        var label = (result.Label ?? "unknown").ToLowerInvariant();
        if (Aliases.TryGetValue(label, out var aliased))
        {
            label = aliased;
        }
        if (label is not ("buff" or "debuff" or "opponent" or "unknown"))
        {
            label = "unknown";
        }
        var confidence = double.IsFinite(result.Confidence) ? Js.Clamp(result.Confidence, 0, 1) : (label == "unknown" ? 0 : 1);
        var source = (result.Source is { Length: > 0 } ? result.Source : fallbackSource);
        return new VisionDetection
        {
            Label = label,
            Confidence = confidence,
            Source = source.Length > 80 ? source[..80] : source,
            OffsetX = result.OffsetX is { } offset ? Js.Clamp(offset, -1, 1) : null,
        };
    }
}

/// <summary>
/// The built-in dual-use FSM (US/THEM share it; vehicle profiles differ),
/// ported verbatim from the legacy CORE. Emits structured events through the
/// shared bus while preserving the legacy log lines.
/// </summary>
public sealed class FsmController
{
    private readonly FieldModel _field;
    private readonly IPhysicsBackend _physics;
    private readonly SimParameters _params;
    private readonly Func<double> _rng;
    private readonly List<BlockRuntime> _blocks;
    private readonly EventBus _events;
    private readonly IVisionAdapter _vision;
    private readonly Action<RobotRuntime, string> _onBothDone;
    private readonly Func<RobotRuntime, bool>? _onAutoRestart;
    private readonly RobotRuntime _us;
    private readonly RobotRuntime _them;
    private SparringStyle _usStyle;
    private readonly SparringStyle _themStyle;

    public FsmController(FieldModel field, IPhysicsBackend physics, SimParameters parameters, Func<double> rng,
        RobotRuntime us, RobotRuntime them, List<BlockRuntime> blocks, EventBus events,
        IVisionAdapter vision, Action<RobotRuntime, string> onBothDone,
        Func<RobotRuntime, bool>? onAutoRestart = null,
        SparringStyle? usStyle = null,
        SparringStyle? themStyle = null)
    {
        _field = field;
        _physics = physics;
        _params = parameters;
        _rng = rng;
        _us = us;
        _them = them;
        _blocks = blocks;
        _events = events;
        _vision = vision;
        _onBothDone = onBothDone;
        _onAutoRestart = onAutoRestart;
        _usStyle = usStyle ?? SparringStyle.Default;
        _themStyle = themStyle ?? SparringStyle.Default;
    }

    private SparringStyle StyleFor(RobotRuntime r) => r.IsUs ? _usStyle : _themStyle;

    private RobotRuntime Other(RobotRuntime r) => r.IsUs ? _them : _us;

    /// <summary>
    /// Legacy hook called by the referee when a buff block is scored: a robot
    /// still in SCORE_BLOCK gives up its target and returns to SEARCH.
    /// </summary>
    public void HandleBuffScored(RobotRuntime pusher)
    {
        if (pusher.Fsm.State == FsmState.ScoreBlock)
        {
            pusher.V = 0;
            pusher.W = 0;
            EnterSearchFor(pusher);
            if (_physics.BackendId == PhysicsSpec.Mujoco
                && _field.DistToNearestEdge(pusher.X, pusher.Y) < 0.65)
            {
                pusher.Fsm.Scan.Phase = "score_retreat";
            }
        }
    }

    private static void SetAct(RobotRuntime r, string a) => r.Fsm.Action = a;

    private void Log(RobotRuntime r, string msg, string? cls = null, EventKind kind = EventKind.Fsm, object? data = null)
        => _events.Emit(kind, r, msg, cls, data);

    // ---------- FSM helpers ----------

    private void EnterSearchFor(RobotRuntime r)
    {
        var st = r.Fsm;
        st.State = FsmState.Search;
        st.Rec.Count = 0;
        st.Scan = new ScanState { Dir = _rng() < 0.5 ? 1 : -1 };
        st.ScoreTarget = null;
        st.ScoreProgressT = 0;
        r.V = 0;
        r.W = 0;
        Log(r, "[fsm] SEARCH: 旋转扫描中…");
    }

    private void EnterAttackFor(RobotRuntime r)
    {
        var st = r.Fsm;
        st.State = FsmState.Attack;
        st.AttackT = 0;
        r.V = 0;
        r.W = 0;
    }

    private void EnterRecoverFor(RobotRuntime r, string phase)
    {
        var st = r.Fsm;
        st.Rec.Count++;
        if (st.Rec.Count > _params.RecoverLimit)
        {
            ToDoneFor(r, "恢复次数超限 → 停车");
            return;
        }
        st.State = FsmState.Recover;
        st.Rec.Phase = phase;
        st.Rec.T = 0;
        Log(r, $"[fsm] RECOVER: 进入恢复(第{st.Rec.Count}次, 上限{Js.Num(_params.RecoverLimit)})");
    }

    /// <summary>Legacy toDoneFor: stop the robot, log FINISHED and finish the match when both robots are done.</summary>
    public void ToDoneFor(RobotRuntime r, string reason)
    {
        var st = r.Fsm;
        st.State = FsmState.Finished;
        r.V = 0;
        r.W = 0;
        SetAct(r, "停车, 比赛结束");
        st.DoneReason = reason;
        Log(r, $"[fsm] FINISHED: {reason}", kind: EventKind.End, data: new { reason });
        _onBothDone(r, reason);
    }

    private static bool RotateTo(RobotRuntime r, double target, double wmax, double tol = 0.1)
    {
        var e = Js.Norm(target - r.Th);
        r.W = Js.Clamp(e, -wmax, wmax);
        return Math.Abs(e) < (tol != 0 ? tol : 0.1);
    }

    private static void DriveToward(RobotRuntime r, (double X, double Y) p, double v, double wmax)
    {
        var e = Js.Norm(Math.Atan2(p.Y - r.Y, p.X - r.X) - r.Th);
        r.W = Js.Clamp(e * 3.5, -wmax, wmax);
        r.V = v;
    }

    private static void DriveBidirectional(RobotRuntime r, (double X, double Y) target, double speed, double maxW)
    {
        var angle = Math.Atan2(target.Y - r.Y, target.X - r.X);
        var errFwd = Js.Norm(angle - r.Th);
        var errRev = Js.Norm(angle + Math.PI - r.Th);
        if (Math.Abs(errFwd) <= Math.Abs(errRev))
        {
            var align = Math.Cos(errFwd);
            r.W = Js.Clamp(errFwd * 3.5, -maxW, maxW);
            r.V = align > 0.35 ? speed * align : 0.0;
        }
        else
        {
            var align = Math.Cos(errRev);
            r.W = Js.Clamp(errRev * 3.5, -maxW, maxW);
            r.V = align > 0.35 ? -speed * align : 0.0;
        }
    }

    private double OuterFenceClearance(RobotRuntime r)
    {
        var (lx, ly) = _field.Transform.WorldToLocalPoint(r.X, r.Y);
        var fs = _field.Field.FieldSize;
        return Math.Min(Math.Min(lx, fs - lx), Math.Min(ly, fs - ly));
    }

    private (double X, double Y) NearestStraightAislePointWorld(RobotRuntime r)
    {
        var (lx, ly) = _field.Transform.WorldToLocalPoint(r.X, r.Y);
        var offset = 0.35;
        var alongMin = _field.El + 0.35;
        var alongMax = _field.Er - 0.35;
        var dLeft = Math.Abs(lx - _field.El);
        var dRight = Math.Abs(lx - _field.Er);
        var dBottom = Math.Abs(ly - _field.El);
        var dTop = Math.Abs(ly - _field.Er);
        var minD = Math.Min(Math.Min(dLeft, dRight), Math.Min(dBottom, dTop));
        double tx, ty;
        if (minD == dBottom)
        {
            tx = Js.Clamp(lx, alongMin, alongMax);
            ty = _field.El - offset;
        }
        else if (minD == dTop)
        {
            tx = Js.Clamp(lx, alongMin, alongMax);
            ty = _field.Er + offset;
        }
        else if (minD == dLeft)
        {
            tx = _field.El - offset;
            ty = Js.Clamp(ly, alongMin, alongMax);
        }
        else
        {
            tx = _field.Er + offset;
            ty = Js.Clamp(ly, alongMin, alongMax);
        }
        return _field.Transform.LocalToWorldPoint(tx, ty);
    }

    private static double AngleTo(RobotRuntime r, (double X, double Y) p) => Math.Atan2(p.Y - r.Y, p.X - r.X);

    private static string DirName(double a)
    {
        var d = Js.Norm(a - Math.PI / 2);
        if (Math.Abs(d) < 0.4)
        {
            return "南";
        }
        if (Math.Abs(Js.Norm(a)) < 0.4)
        {
            return "东";
        }
        if (Math.Abs(d - Math.PI) < 0.4 || Math.Abs(d + Math.PI) < 0.4)
        {
            return "北";
        }
        return "西";
    }

    /// <summary>
    /// 登台对准方向: 垂直指向最近台壁段; 台角走廊/台上 → null。
    /// Computed in field-local coordinates (axis-aligned platform) and
    /// returned as a world heading.
    /// </summary>
    private double? MountAlignAngle(RobotRuntime r)
    {
        var (x, y) = _field.Transform.WorldToLocalPoint(r.X, r.Y);
        var inX = x >= _field.El && x <= _field.Er;
        var inY = y >= _field.El && y <= _field.Er;
        double? local = null;
        if (inX && y < _field.El)
        {
            local = Math.PI / 2;   // 南边: 车尾朝 +y
        }
        else if (inX && y > _field.Er)
        {
            local = -Math.PI / 2;  // 北边: 车尾朝 -y
        }
        else if (inY && x < _field.El)
        {
            local = 0;             // 西边: 车尾朝 +x
        }
        else if (inY && x > _field.Er)
        {
            local = Math.PI;       // 东边: 车尾朝 -x
        }
        return local is null ? null : _field.Transform.LocalToWorldHeading(local.Value);
    }

    private double MountSpeed() => _params.MountSpeed / 1000 * 0.75;

    /// <summary>
    /// ATTACK 连续进攻超时(s): 双方都在台上互推僵持时, 内置 FSM 会永久停在 ATTACK
    /// —— 事件与计分同时冻结(seed2@300s 在 35.2s 后静默 264.8s, 8/8 场从未分出胜负)。
    /// 官方规则材料(docs/)没有给出进攻时长上限, 按 implement.md 取 5s 量级: 正常一次
    /// 追击推挤(1.25 m/s 追击 + 对准)远短于 5s, 只有互推僵持才会触顶。
    /// </summary>
    private const double AttackTimeoutSeconds = 5.0;

    /// <summary>
    /// 行走类时限的速度缩放: 登台/恢复/追块的时限按参考极速 1.5 m/s 标定,
    /// 真车电机极速更低时(如 2342 减速后 0.408 m/s)同距离需要更长时限。
    /// 仅在 maxSpeed 低于参考时放大 —— legacy/原场景(1.5) 缩放恒 1, 逐位不变。
    /// </summary>
    private static double TimeScale(RobotRuntime r)
        => Math.Max(1.0, 1.5 / Math.Max(0.05, r.Vehicle.MaxSpeed));

    // ---------- crisis gate ----------

    private void CrisisGateFor(RobotRuntime r)
    {
        var st = r.Fsm;
        if (!st.Armed || st.State is FsmState.MountRing or FsmState.Recover or FsmState.Finished)
        {
            // 登台/恢复/结束流程期间检测到的掉台由该流程自身处理, 不把 DropPending
            // 留给之后的状态消费: 否则登台瞬间会先判"已上台", 下一 tick 又被这条陈旧的
            // 标志立刻判回"掉台", 形成同 t 的 Mount+Drop 事件对。
            r.DropPending = false;
            return;
        }
        var sens = r.Sens;
        // 部分 footprint 已悬出时立即进入危机门控, 不等整车中心掉下台。
        var hang = _physics.HangOn(r) && sens.GetValueOrDefault("f") < 0.25;
        if (hang && Math.Abs(r.V) > 0.05)
        {
            r.V = 0;
            r.W = 0;
            Log(r, "[fsm] 危机门控: 前红外悬空(safety 危机) → 急刹 → RECOVER", "warn", EventKind.Recover);
            EnterRecoverFor(r, "backup");
            return;
        }
        if (r.DropPending || (r.WasOn && !_field.OnPlatform(r.X, r.Y)))
        {
            r.DropPending = false;
            var (lcx, lcy) = _field.Transform.WorldToLocalPoint(r.X, r.Y);
            var direction = DirName(Math.Atan2(lcy - _field.Center, lcx - _field.Center));
            Log(r, $"[fsm] 掉台! (方向 {direction}) → RECOVER", "warn", EventKind.Drop,
                new { direction, fallDir = Math.Atan2(lcy - _field.Center, lcx - _field.Center) });
            EnterRecoverFor(r, "spin");
        }
    }

    // ---------- 倾覆门控 (MuJoCo) ----------

    /// <summary>倾覆持续多久进入 INCAPACITATED; 恢复直立持续多久离开。</summary>
    private const double FlipEnterSeconds = 0.5;
    private const double FlipExitSeconds = 0.5;

    /// <summary>进入 INCAPACITATED 后再等多久自动重启(裁判不在场时的兜底)。</summary>
    private const double AutoRestartSeconds = 5.0;

    /// <summary>
    /// 车体倾覆(失去行动能力)门控: MuJoCo 下车会底朝天/侧躺, 此时轮子朝天无法驱动,
    /// 而 2D 语义的 FSM/RECOVER 都不知道这件事。持续倾覆 → INCAPACITATED 停车等待
    /// 裁判重启(按 R/T, 对方 +3); 被撞回直立 → 回 SEARCH(MBri 下交还控制器)。
    /// legacy 的 IsFlipped 恒 false, 该门控永不触发, 行为逐位不变。
    /// 使用独立 FlipLatched 隔离 MBri SENSOR_STOP，避免误劫持传感器失能态。
    /// 返回 true 表示本 tick 由该门控接管。
    /// </summary>
    internal bool FlippedGateFor(RobotRuntime r, double dt, bool mbriManaged = false)
    {
        var st = r.Fsm;
        var prefix = mbriManaged ? "[mbri]" : "[fsm]";
        if (st.State is FsmState.Finished or FsmState.WaitStart || !st.Armed)
        {
            st.FlipT = 0;
            st.UprightT = 0;
            st.FlipLatched = false;
            return false;
        }
        if (_physics.IsFlipped(r))
        {
            st.FlipT += dt;
            st.UprightT = 0;
        }
        else
        {
            st.UprightT += dt;
            st.FlipT = 0;
        }
        if (!st.FlipLatched && st.FlipT >= FlipEnterSeconds)
        {
            st.FlipLatched = true;
            st.State = FsmState.Incapacitated;
            st.Scan.Target = null;
            SetAct(r, "翻覆停车: 等待裁判重启");
            r.V = 0;
            r.W = 0;
            Log(r, $"{prefix} 车体翻覆, 失去行动能力 → 停车等待裁判重启 (R/T 重启)", "warn", EventKind.Incapacitated);
            return true;
        }
        if (st.FlipLatched)
        {
            if (st.UprightT >= FlipExitSeconds)
            {
                st.FlipLatched = false;
                st.State = FsmState.Search;
                if (!mbriManaged)
                {
                    st.Scan.Phase = "scan";
                    st.Scan.T = 0;
                    st.Scan.Target = null;
                    Log(r, "[fsm] 车体恢复直立 → 重新搜索", kind: EventKind.Recover);
                }
                else
                {
                    Log(r, "[mbri] 车体恢复直立 → 恢复控制", kind: EventKind.Recover);
                }
                return false;
            }
            // 裁判不在场(无头/RL/自动对局): 连续翻覆超时 → 自动重启(等同 R/T,
            // 对方 +3 由 RestartRobot 记账)。回调会重置 r.Fsm, 之后不得再摸 st。
            if (st.FlipT >= FlipEnterSeconds + AutoRestartSeconds && _onAutoRestart?.Invoke(r) == true)
            {
                Log(r, $"{prefix} 翻覆超时 → 自动重启 (等同裁判 R/T)", kind: EventKind.Restart);
                return false;
            }
            st.State = FsmState.Incapacitated;
            SetAct(r, "翻覆停车: 等待裁判重启");
            r.V = 0;
            r.W = 0;
            return true;
        }
        return false;
    }

    // ---------- mount engine ----------

    private void MountTick(RobotRuntime r, double dt, string mode)
    {
        var m = r.Fsm.Mount;
        m.T += dt;
        // 登台成功 = 四角在台(登台是"整车爬到台上"的动作, 用 footprint 判据)。
        // 掉台判据另有一套(车体中心越界, 见 MatchEngine.ObjFallCheckAll): 二者不同源,
        // 因为贴沿原地旋转时角点会短暂扫出台沿, 但车体并未掉下去。
        if (_physics.FullOn(r))
        {
            Log(r, "[fsm] 已上台 on_stage ✓ → SEARCH", kind: EventKind.Mount, data: new { via = "on_stage" });
            EnterSearchFor(r);
            return;
        }
        switch (m.Phase)
        {
            case "posture":
                SetAct(r, "姿态确认");
                m.Phase = "align";
                m.T = 0;
                Log(r, "[fsm] MOUNT_RING: 姿态确认 (不在台上) → 摆正");
                break;

            case "align":
            {
                SetAct(r, "摆正(后向对准擂台)");
                // 2026-08-14 规则: 屁股正对边缘垂直登台。
                var mAng = MountAlignAngle(r);
                var target = mAng is null
                    ? AngleTo(r, _field.NearestPlatPoint(r.X, r.Y)) + Math.PI
                    : mAng.Value + Math.PI;
                if (_physics.BackendId == PhysicsSpec.Mujoco)
                {
                    r.V = 0;
                    if (OuterFenceClearance(r) < 0.26 && m.T > 0.5)
                    {
                        DriveBidirectional(r, NearestStraightAislePointWorld(r), 0.35, 2.2);
                    }
                    else if (RotateTo(r, target, 1.6, 0.12))
                    {
                        m.Phase = "reverse";
                        m.T = 0;
                        m.Climbed = false;
                        Log(r, $"[fsm] MOUNT_RING: 摆正完成 → 倒车登台({Js.Num(_params.MountSpeed)}/800)");
                    }
                    if (m.T > Math.Min(5 * TimeScale(r), 4.5))
                    {
                        m.Phase = "rush";
                        m.T = 0;
                        m.RushSeen = false;
                        r.V = 0;
                        r.W = 0;
                        Log(r, "[fsm] MOUNT_RING: 摆正超时 → 前冲找墙");
                    }
                    break;
                }
                if (RotateTo(r, target, 1.6, 0.12))
                {
                    m.Phase = "reverse";
                    m.T = 0;
                    m.Climbed = false;
                    Log(r, $"[fsm] MOUNT_RING: 摆正完成 → 倒车登台({Js.Num(_params.MountSpeed)}/800)");
                }
                if (m.T > 5 * TimeScale(r))
                {
                    m.Phase = "rush";
                    m.T = 0;
                    m.RushSeen = false;
                    Log(r, "[fsm] MOUNT_RING: 摆正超时 → 前冲找墙");
                }
                break;
            }

            case "reverse":
                SetAct(r, $"倒车冲台 {Js.Num(_params.MountSpeed)}/800");
                r.V = -MountSpeed();
                if (r.Sens.GetValueOrDefault("gB") > _params.FallThreshold && !m.Climbed)
                {
                    m.Climbed = true;
                    Log(r, $"[fsm] 登台信号: 后向灰度 {Js.ToFixed(r.Sens.GetValueOrDefault("gB"), 0)}>{Js.Num(_params.FallThreshold)} → climbed",
                        kind: EventKind.Mount, data: new { via = "climbed" });
                }
                if (m.T > 7 * TimeScale(r))
                {
                    m.Phase = "rush";
                    m.T = 0;
                    m.RushSeen = false;
                    Log(r, "[fsm] MOUNT_RING: 倒车超时失败 → 前冲找墙");
                }
                else if (!m.Climbed && r.Sens.GetValueOrDefault("r") > 0.55 && m.T > 0.5)
                {
                    m.Phase = "rush";
                    m.T = 0;
                    m.RushSeen = false;
                    Log(r, "[fsm] MOUNT_RING: 后向受阻(倒车登台失败) → 前冲找墙");
                }
                break;

            case "rush":
            {
                SetAct(r, "前冲找墙");
                r.V = 1.0;
                if (r.Sens.GetValueOrDefault("sFL") > _params.IrTrigger || r.Sens.GetValueOrDefault("sFR") > _params.IrTrigger)
                {
                    m.RushSeen = true;
                }
                var front = (r.X + Math.Cos(r.Th) * 0.1, r.Y + Math.Sin(r.Th) * 0.1);
                if (m.RushSeen
                    && r.Sens.GetValueOrDefault("sFL") < _params.IrTrigger
                    && r.Sens.GetValueOrDefault("sFR") < _params.IrTrigger
                    && _field.OnPlatform(front.Item1, front.Item2))
                {
                    m.Phase = "fwdMount";
                    m.T = 0;
                    Log(r, "[fsm] 触发丢失: 铲前红外丢信号 = climbed → 正向登台");
                }
                if (m.T > 3.5 * TimeScale(r))
                {
                    m.Phase = "backoff";
                    m.T = 0;
                    m.BackoffT = 0;
                    Log(r, "[fsm] MOUNT_RING: 冲满时限(围栏) → 倒车");
                }
                break;
            }

            case "fwdMount":
                SetAct(r, "正向登台");
                r.V = 0.9;
                if (m.T > 3 * TimeScale(r))
                {
                    m.Phase = "backoff";
                    m.T = 0;
                    m.BackoffT = 0;
                    Log(r, "[fsm] MOUNT_RING: 正向登台受阻 → 倒车");
                }
                break;

            case "backoff":
                SetAct(r, "倒车避让");
                m.BackoffT += dt;
                if (m.BackoffT < 0.6)
                {
                    r.V = -0.6;
                }
                else
                {
                    r.V = 0;
                    RotateTo(r, r.Th + (m.Faces % 2 != 0 ? -1 : 1) * Math.PI / 2, 1.6, 0.1);
                    if (m.BackoffT > 1.7 * TimeScale(r))
                    {
                        m.Faces++;
                        m.T = 0;
                        if (m.Faces >= 4)
                        {
                            if (mode == "ring")
                            {
                                m.Phase = "fwdAlt";
                                m.FwdAltAligned = false;
                                m.T = 0;
                                Log(r, "[fsm] MOUNT_RING: 换面重试完毕 → 正冲备选");
                            }
                            else
                            {
                                r.Fsm.Rec.Phase = "edgeback";
                                r.Fsm.Rec.T = 0;
                                Log(r, "[fsm] RECOVER: 姿态登台失败 → 贴边回中");
                            }
                        }
                        else
                        {
                            m.Phase = "posture";
                            m.T = 0;
                            Log(r, $"[fsm] MOUNT_RING: 换面重试 (第 {m.Faces} 面)");
                        }
                    }
                }
                break;

            case "fwdAlt":
                SetAct(r, "正冲备选(直冲擂台)");
                if (!m.FwdAltAligned)
                {
                    if (_physics.BackendId == PhysicsSpec.Mujoco)
                    {
                        r.V = 0;
                    }
                    // 2026-08-14: 正冲也垂直对准台壁段(斜冲会被挡)。
                    var mAng = MountAlignAngle(r);
                    var tgt = mAng is null ? AngleTo(r, _field.CenterWorld) : mAng.Value;
                    if (RotateTo(r, tgt, 1.7, 0.12))
                    {
                        m.FwdAltAligned = true;
                        m.T = 0;
                    }
                    if (m.T > 4 * TimeScale(r))
                    {
                        m.FwdAltAligned = false;
                        m.T = 0;
                    }
                }
                else
                {
                    r.V = 1.0;
                    if (m.T > 8 * TimeScale(r))
                    {
                        Log(r, "[fsm] MOUNT_RING: 正冲备选失败, 放弃登台", "warn");
                        ToDoneFor(r, "登台失败");
                    }
                }
                break;
        }
    }

    // ---------- recover ----------

    private void RecoverTick(RobotRuntime r, double dt)
    {
        var rc = r.Fsm.Rec;
        rc.T += dt;
        switch (rc.Phase)
        {
            case "backup":
                SetAct(r, "危机恢复: 屁股朝擂台倒车回台");
                RotateTo(r, AngleTo(r, _field.CenterWorld) + Math.PI, 1.6, 0.15);
                r.V = -0.6;
                if (r.Sens.GetValueOrDefault("f") > 0.25 && !_physics.HangOn(r))
                {
                    Log(r, "[fsm] RECOVER: 倒车回台成功 → SEARCH", kind: EventKind.Recover);
                    EnterSearchFor(r);
                }
                else if (rc.T > 4 * TimeScale(r))
                {
                    rc.T = 0;
                    Log(r, "[fsm] RECOVER: 回台超时 → 重新摆位");
                }
                // 只有车中心完全离开平台才切回 spin。
                if (!_field.OnPlatform(r.X, r.Y))
                {
                    rc.Phase = "spin";
                    rc.T = 0;
                    Log(r, "[fsm] RECOVER: 已离台 → 转为掉台恢复流程");
                }
                break;

            case "spin":
                SetAct(r, "掉台恢复: 屁股朝擂台");
                if (_physics.BackendId == PhysicsSpec.Mujoco)
                {
                    r.V = 0;
                    var targetAngle = AngleTo(r, _field.CenterWorld) + Math.PI;
                    var clearance = OuterFenceClearance(r);
                    if (clearance < 0.30 || (rc.T > 1.2 && Math.Abs(Js.Norm(targetAngle - r.Th)) > 0.30))
                    {
                        DriveBidirectional(r, NearestStraightAislePointWorld(r), clearance < 0.30 ? 0.35 : 0.30, 2.2);
                    }
                    else if (RotateTo(r, targetAngle, 1.7, 0.21) && clearance >= 0.28)
                    {
                        rc.Phase = "mount";
                        rc.T = 0;
                        r.V = 0;
                        r.W = 0;
                        r.Fsm.Mount = new MountState();
                        Log(r, "[fsm] RECOVER: 屁股已对准擂台 → 姿态登台");
                    }
                    if (rc.T > Math.Min(5 * TimeScale(r), 4.0))
                    {
                        rc.Phase = "edgeback";
                        rc.T = 0;
                        r.V = 0;
                        r.W = 0;
                        Log(r, "[fsm] RECOVER: 摆位超时 → 贴边回中");
                    }
                    break;
                }
                if (RotateTo(r, AngleTo(r, _field.CenterWorld) + Math.PI, 1.7, 0.21))
                {
                    rc.Phase = "mount";
                    rc.T = 0;
                    r.Fsm.Mount = new MountState();
                    Log(r, "[fsm] RECOVER: 屁股已对准擂台 → 姿态登台");
                }
                if (rc.T > 5 * TimeScale(r))
                {
                    rc.Phase = "edgeback";
                    rc.T = 0;
                    Log(r, "[fsm] RECOVER: 摆位超时 → 贴边回中");
                }
                break;

            case "mount":
                SetAct(r, "姿态登台");
                MountTick(r, dt, "recover");
                break;

            case "edgeback":
            {
                SetAct(r, "贴边回中");
                if (_physics.BackendId == PhysicsSpec.Mujoco)
                {
                    var tgtMj = NearestStraightAislePointWorld(r);
                    DriveBidirectional(r, tgtMj, 0.45, 2.2);
                    var distMj = Js.Hypot(tgtMj.X - r.X, tgtMj.Y - r.Y);
                    if (distMj < 0.20 || rc.T > Math.Min(2.5 * TimeScale(r), 3.0))
                    {
                        rc.Count++;
                        Log(r, $"[fsm] RECOVER: 贴边回中完成(第{rc.Count}次) → 重新摆位");
                        if (rc.Count > _params.RecoverLimit)
                        {
                            ToDoneFor(r, "恢复次数超限 → 停车");
                            return;
                        }
                        rc.Phase = "spin";
                        rc.T = 0;
                        r.V = 0;
                        r.W = 0;
                    }
                    break;
                }
                // FallDir is a field-local direction; build the target in local
                // space, clamp to the platform, then map to world.
                var tx = _field.Center + Math.Cos(rc.FallDir) * _field.Half * 0.9;
                var ty = _field.Center + Math.Sin(rc.FallDir) * _field.Half * 0.9;
                var (tlx, tly) = _field.NearestPlatPointLocal(tx, ty);
                var (lx, ly) = _field.Transform.LocalToWorldPoint(tlx, tly);
                var tgt = (X: lx, Y: ly);
                DriveToward(r, tgt, 0.7, 1.2);
                var dist = Js.Hypot(tgt.Item1 - r.X, tgt.Item2 - r.Y);
                if (dist < 0.2 || rc.T > 2.5 * TimeScale(r))
                {
                    rc.Count++;
                    Log(r, $"[fsm] RECOVER: 贴边回中完成(第{rc.Count}次) → 重新摆位");
                    if (rc.Count > _params.RecoverLimit)
                    {
                        ToDoneFor(r, "恢复次数超限 → 停车");
                        return;
                    }
                    rc.Phase = "spin";
                    rc.T = 0;
                }
                break;
            }
        }
    }

    // ---------- search ----------

    private TargetInfo? FindTargetFor(RobotRuntime r)
    {
        var style = StyleFor(r);
        TargetInfo? best = null;
        var list = new (string Key, string Rel)[]
        {
            ("dLF", "左前"), ("dRF", "右前"), ("dLB", "左后"), ("dRB", "右后"), ("f", "正前"),
        };
        if (style.IsDefault)
        {
            foreach (var (k, rel) in list)
            {
                if (!r.Probe.TryGetValue(k, out var pr) || pr is null || pr.Obj is null)
                {
                    continue;
                }
                if (r.Sens.GetValueOrDefault(k) < _params.IrTrigger)
                {
                    continue;
                }
                double ox, oy;
                if (pr.Obj is BlockRuntime b)
                {
                    ox = b.X; oy = b.Y;
                }
                else if (pr.Obj is RobotRuntime rb)
                {
                    ox = rb.X; oy = rb.Y;
                }
                else
                {
                    continue; // 台壁/地面 tag: not an on-stage target
                }
                if (!_field.OnPlatform(ox, oy))
                {
                    continue; // 只追台上的目标
                }
                if (best is null || pr.D < best.D)
                {
                    best = new TargetInfo { Obj = pr.Obj, D = pr.D, Rel = rel };
                }
            }
            return best;
        }

        // 陪练风格目标选择（按风格加权，绝不影响 builtin 默认分支）
        var bestScore = double.PositiveInfinity;
        foreach (var (k, rel) in list)
        {
            if (!r.Probe.TryGetValue(k, out var pr) || pr is null || pr.Obj is null)
            {
                continue;
            }
            if (r.Sens.GetValueOrDefault(k) < _params.IrTrigger)
            {
                continue;
            }
            double ox, oy;
            double weight = 1.0;
            if (pr.Obj is BlockRuntime b)
            {
                ox = b.X; oy = b.Y;
                if (style.PreferBuff)
                {
                    weight = b.Kind == BlockKind.Buff ? 0.35 : 3.0;
                }
                else if (style.PreferOpponent)
                {
                    weight = b.Kind == BlockKind.Buff ? 1.8 : 3.5;
                }
                else if (style.HoldCenter && _field.DistToNearestEdge(ox, oy) < 0.28)
                {
                    weight = 2.2; // 守台风格尽量不追太贴沿的方块
                }
            }
            else if (pr.Obj is RobotRuntime rb)
            {
                ox = rb.X; oy = rb.Y;
                if (style.PreferOpponent)
                {
                    weight = 0.25;
                }
                else if (style.PreferBuff)
                {
                    weight = 2.5;
                }
            }
            else
            {
                continue;
            }
            if (!_field.OnPlatform(ox, oy))
            {
                continue;
            }
            var score = pr.D * weight;
            if (best is null || score < bestScore)
            {
                bestScore = score;
                best = new TargetInfo { Obj = pr.Obj, D = pr.D, Rel = rel };
            }
        }
        return best;
    }

    private VisionDetection ClassifyTargetFor(RobotRuntime r, TargetInfo target)
    {
        var obj = target.Obj;
        var targetInfo = new VisionTargetInfo
        {
            Kind = obj switch
            {
                BlockRuntime b => b.Kind == BlockKind.Buff ? "buff" : "debuff",
                RobotRuntime => "opponent",
                _ => "opponent",
            },
            Name = obj switch
            {
                BlockRuntime b => b.Name,
                RobotRuntime rb => rb.Name,
                _ => "",
            },
            X = obj switch { BlockRuntime b => b.X, RobotRuntime rb => rb.X, _ => 0 },
            Y = obj switch { BlockRuntime b => b.Y, RobotRuntime rb => rb.Y, _ => 0 },
            D = target.D,
            Rel = target.Rel,
        };
        var context = new VisionContext
        {
            T = r.Fsm.SimT,
            Role = r.Role,
            Robot = r,
            Target = targetInfo,
            Opponent = Other(r),
            Random = _rng,
        };
        return Vision.Normalize(_vision.Classify(context), _vision.Id);
    }

    private void SearchTick(RobotRuntime r, double dt)
    {
        var sc = r.Fsm.Scan;
        switch (sc.Phase)
        {
            case "score_retreat":
            {
                sc.T += dt;
                if (_field.DistToNearestEdge(r.X, r.Y) >= 0.65 || sc.T >= 2.5)
                {
                    sc.Phase = "scan";
                    sc.T = 0;
                    r.V = 0;
                    r.W = 0;
                    break;
                }
                var center = _field.CenterWorld;
                var toCenterAngle = Math.Atan2(center.Y - r.Y, center.X - r.X);
                var errFwd = Js.Norm(toCenterAngle - r.Th);
                var errRev = Js.Norm(toCenterAngle + Math.PI - r.Th);
                SetAct(r, "得分后离开台沿");
                if (Math.Abs(errFwd) <= Math.Abs(errRev))
                {
                    var align = Math.Cos(errFwd);
                    r.W = Js.Clamp(errFwd * 3.5, -2.5, 2.5);
                    r.V = align > 0.35 ? 0.40 * align : 0.0;
                }
                else
                {
                    var align = Math.Cos(errRev);
                    r.W = Js.Clamp(errRev * 3.5, -2.5, 2.5);
                    r.V = align > 0.35 ? -0.40 * align : 0.0;
                }
                break;
            }
            case "scan":
            {
                var style = StyleFor(r);
                // 扫描避边: 在台上、车头朝外且前灰度压到黑带 → 倒车回台再扫描。
                var front = (r.X + Math.Cos(r.Th) * 0.35, r.Y + Math.Sin(r.Th) * 0.35);
                if (_physics.OnStage(r)
                    && r.Sens.GetValueOrDefault("gF") < _params.EdgeThreshold
                    && !_field.OnPlatform(front.Item1, front.Item2))
                {
                    SetAct(r, "扫描避边(压到黑带, 倒车回台)");
                    r.V = -0.5;
                    r.W = 0;
                    sc.T += dt;
                    if (sc.T > 0.6)
                    {
                        sc.T = 0;
                    }
                    break;
                }
                if (!style.IsDefault)
                {
                    var center = _field.CenterWorld;
                    if (style.HoldCenter
                        && _physics.OnStage(r)
                        && (_field.DistToNearestEdge(r.X, r.Y) < style.EdgeSafeMargin
                            || Js.Hypot(r.X - center.X, r.Y - center.Y) > 0.65))
                    {
                        SetAct(r, "守台回中");
                        DriveToward(r, center, 0.70, style.ScanW);
                        sc.T += dt;
                        if (sc.T > style.ScanPollSeconds)
                        {
                            var guardTarget = FindTargetFor(r);
                            sc.T = 0;
                            if (guardTarget is not null && guardTarget.D < 0.75)
                            {
                                sc.Target = guardTarget;
                                sc.Phase = "turn";
                                Log(r, $"[fsm] SEARCH: 守台发现近身目标[{TargetName(guardTarget.Obj)}] ({Js.ToFixed(guardTarget.D, 1)}m)");
                            }
                        }
                        break;
                    }
                    if (style.PreferOpponent)
                    {
                        var opp = Other(r);
                        if (_physics.OnStage(opp) && Js.Hypot(opp.X - r.X, opp.Y - r.Y) < 1.35)
                        {
                            sc.Target = new TargetInfo { Obj = opp, D = Js.Hypot(opp.X - r.X, opp.Y - r.Y), Rel = "强追" };
                            sc.Phase = "turn";
                            sc.T = 0;
                            Log(r, $"[fsm] SEARCH: 激进锁定对手[{opp.Name}]");
                            break;
                        }
                    }
                    if (style.PreferBuff)
                    {
                        var nearBuff = _blocks
                            .Where(b => b.Kind == BlockKind.Buff && !b.Out && _field.OnPlatform(b.X, b.Y))
                            .OrderBy(b => Js.Hypot(b.X - r.X, b.Y - r.Y))
                            .FirstOrDefault();
                        if (nearBuff is not null && Js.Hypot(nearBuff.X - r.X, nearBuff.Y - r.Y) < 1.30)
                        {
                            sc.Target = new TargetInfo { Obj = nearBuff, D = Js.Hypot(nearBuff.X - r.X, nearBuff.Y - r.Y), Rel = "速清" };
                            sc.Phase = "turn";
                            sc.T = 0;
                            Log(r, $"[fsm] SEARCH: 极速锁定增益块[{nearBuff.Name}]");
                            break;
                        }
                    }
                }
                SetAct(r, "旋转扫描");
                r.W = sc.Dir * (style.IsDefault ? 2.0 : style.ScanW);
                r.V = 0;
                sc.T += dt;
                var poll = style.IsDefault ? 0.2 : style.ScanPollSeconds;
                if (sc.T > poll)
                {
                    var t = FindTargetFor(r);
                    if (t is not null)
                    {
                        sc.Target = t;
                        sc.Phase = "turn";
                        sc.T = 0;
                        var name = TargetName(t.Obj);
                        Log(r, $"[fsm] SEARCH: 对角红外发现目标[{name}] ({Js.ToFixed(t.D, 1)}m, {t.Rel})");
                    }
                    else
                    {
                        sc.T = 0;
                    }
                }
                break;
            }

            case "turn":
            {
                var target = sc.Target!;
                SetAct(r, $"转向目标[{TargetName(target.Obj)}]");
                var pos = TargetPos(target.Obj);
                DriveToward(r, pos, 0, 2.0);
                sc.T += dt;
                // mujoco 模式: 原地旋转受四轮横向滑动摩擦限制, 偏航速率仅 ~0.07 rad/s
                // (kv=0.25 伺服为登台柔性所必需, 见 09-25 登台修复报告), legacy 的
                // 3 s 预算只够转 0.2 rad, 0.15 rad 精确对准更不可达 —— 对准阈值放宽
                // 到 0.6 rad(分类/推块无需精确朝向)、超时放宽到 30 s, 让慢速旋转
                // 自然完成对准; legacy 逐位不变。
                var mujocoSearch = _physics.BackendId == PhysicsSpec.Mujoco;
                var alignTolerance = mujocoSearch ? 0.6 : 0.15;
                var turnBudget = mujocoSearch ? 30.0 : 3.0;
                if (Math.Abs(Js.Norm(AngleTo(r, pos) - r.Th)) < alignTolerance)
                {
                    sc.Phase = "classify";
                    sc.T = 0;
                    Log(r, "[fsm] SEARCH: 已对准 → 视觉识别中…");
                }
                if (sc.T > turnBudget || !_field.OnPlatform(pos.X, pos.Y))
                {
                    Log(r, "[fsm] SEARCH: 目标丢失 → 继续扫描");
                    sc.Phase = "scan";
                    sc.Target = null;
                }
                break;
            }

            case "classify":
            {
                var style = StyleFor(r);
                SetAct(r, "视觉识别中…");
                sc.T += dt;
                var classifyDelay = style.IsDefault ? 0.5 : style.ClassifySeconds;
                if (sc.T > classifyDelay)
                {
                    var t = sc.Target!;
                    var detection = ClassifyTargetFor(r, t);
                    if (!style.IsDefault)
                    {
                        var opp = Other(r);
                        if (style.PreferOpponent && detection.Label == "buff"
                            && _physics.OnStage(opp)
                            && Js.Hypot(opp.X - r.X, opp.Y - r.Y) < 0.85)
                        {
                            Log(r, "[fsm] 陪练(激进): 对手近身 → 优先 ATTACK");
                            EnterAttackFor(r);
                            break;
                        }
                        if (style.PreferBuff && detection.Label == "opponent"
                            && Js.Hypot(opp.X - r.X, opp.Y - r.Y) > 0.55)
                        {
                            var buff = _blocks
                                .Where(b => b.Kind == BlockKind.Buff && !b.Out && _field.OnPlatform(b.X, b.Y))
                                .OrderBy(b => Js.Hypot(b.X - r.X, b.Y - r.Y))
                                .FirstOrDefault();
                            if (buff is not null)
                            {
                                r.Fsm.ScoreTarget = buff;
                                r.Fsm.ScoreLastX = buff.X;
                                r.Fsm.ScoreLastY = buff.Y;
                                r.Fsm.ScoreProgressT = 0;
                                r.Fsm.State = FsmState.ScoreBlock;
                                r.V = 0;
                                r.W = 0;
                                Log(r, "[fsm] 陪练(清块): 避开纠缠 → SCORE_BLOCK");
                                break;
                            }
                        }
                    }
                    if (detection.Label == "buff")
                    {
                        // 真实回放证据可能把红外目标识别成 buff(模型输出与模拟器
                        // 世界真值允许不一致): 目标不是增益块时不伪造追踪对象,
                        // ScoreTarget 留空由 ScoreTick 兜底选取台上增益块。
                        r.Fsm.ScoreTarget = t.Obj as BlockRuntime;
                        if (r.Fsm.ScoreTarget is { } scoreTarget)
                        {
                            r.Fsm.ScoreLastX = scoreTarget.X;
                            r.Fsm.ScoreLastY = scoreTarget.Y;
                        }
                        r.Fsm.ScoreProgressT = 0;
                        Log(r, "[fsm] 视觉分类 → 增益块 → SCORE_BLOCK");
                        r.Fsm.State = FsmState.ScoreBlock;
                        r.V = 0;
                        r.W = 0;
                    }
                    else if (detection.Label == "debuff")
                    {
                        Log(r, "[fsm] 视觉分类 → 减益块 → 绕行规避");
                        sc.Phase = "evade";
                        sc.T = 0;
                        sc.Side = _rng() < 0.5 ? 1 : -1;
                    }
                    else if (detection.Label == "opponent")
                    {
                        Log(r, "[fsm] 视觉分类 → 对手 → ATTACK");
                        EnterAttackFor(r);
                    }
                    else
                    {
                        if (r.Sens.GetValueOrDefault("f") > _params.IrTrigger)
                        {
                            Log(r, "[fsm] 识别不到 + 前向持续 → 判定为对手 → ATTACK");
                            EnterAttackFor(r);
                        }
                        else
                        {
                            Log(r, "[fsm] 识别不到, 前向无持续 → 放弃, 继续扫描");
                            sc.Phase = "scan";
                            sc.Target = null;
                        }
                    }
                }
                break;
            }

            case "evade":
            {
                SetAct(r, "绕行规避(减益块)");
                sc.T += dt;
                var style = StyleFor(r);
                var avoidAware = !style.IsDefault && style.AvoidDebuffInAttack;
                var d = avoidAware
                    ? FindNearestOnStageDebuff(r)
                    : _blocks.FirstOrDefault(b => b.Kind == BlockKind.Debuff);
                if (d is null || !_field.OnPlatform(d.X, d.Y))
                {
                    Log(r, "[fsm] 绕行: 减益块消失 → 继续扫描");
                    sc.Phase = "scan";
                    break;
                }
                var pvx = -(d.Y - r.Y);
                var pvy = d.X - r.X;
                var n = Js.Hypot(pvx, pvy);
                if (n == 0)
                {
                    n = 1;
                }
                double gx;
                double gy;
                if (avoidAware)
                {
                    var center = _field.CenterWorld;
                    var x1 = d.X + pvx / n * 0.7;
                    var y1 = d.Y + pvy / n * 0.7;
                    var x2 = d.X - pvx / n * 0.7;
                    var y2 = d.Y - pvy / n * 0.7;
                    if (Js.Hypot(x1 - center.X, y1 - center.Y) <= Js.Hypot(x2 - center.X, y2 - center.Y))
                    {
                        gx = x1;
                        gy = y1;
                    }
                    else
                    {
                        gx = x2;
                        gy = y2;
                    }
                }
                else
                {
                    gx = d.X + pvx / n * 0.7 * sc.Side;
                    gy = d.Y + pvy / n * 0.7 * sc.Side;
                }
                DriveToward(r, (gx, gy), style.IsDefault ? 0.9 : style.EvadeSpeed, 2.0);
                if (Js.Hypot(gx - r.X, gy - r.Y) < 0.25 || sc.T > 4 * TimeScale(r))
                {
                    Log(r, "[fsm] 绕行完成 → 继续扫描");
                    sc.Phase = "scan";
                    sc.Target = null;
                }
                break;
            }
        }
    }

    private static string TargetName(object obj) => obj switch
    {
        BlockRuntime b => b.Name,
        RobotRuntime rb => rb.Name,
        _ => "",
    };

    private static (double X, double Y) TargetPos(object obj) => obj switch
    {
        BlockRuntime b => (b.X, b.Y),
        RobotRuntime rb => (rb.X, rb.Y),
        _ => (0, 0),
    };

    // ---------- attack / score ----------

    private void AttackTick(RobotRuntime r, double dt)
    {
        var style = StyleFor(r);
        var o = Other(r);
        if (!_physics.OnStage(o))
        {
            Log(r, "[fsm] ATTACK: 目标失效(不在台上) → SEARCH");
            EnterSearchFor(r);
            return;
        }
        r.Fsm.AttackT += dt;
        var attackTimeout = style.IsDefault ? AttackTimeoutSeconds : style.AttackTimeoutSeconds;
        if (r.Fsm.AttackT > attackTimeout)
        {
            Log(r, $"[fsm] ATTACK: 连续进攻 {Js.ToFixed(r.Fsm.AttackT, 1)}s 未分出胜负 → SEARCH(超时兜底)");
            EnterSearchFor(r);
            return;
        }
        if (!style.IsDefault && style.HoldCenter
            && _physics.OnStage(r)
            && _field.DistToNearestEdge(r.X, r.Y) < style.EdgeSafeMargin
            && _field.DistToNearestEdge(o.X, o.Y) < _field.DistToNearestEdge(r.X, r.Y))
        {
            Log(r, "[fsm] ATTACK: 守台避边止追 → SEARCH");
            EnterSearchFor(r);
            return;
        }
        if (!style.IsDefault && style.AvoidDebuffInAttack
            && TrySteerAroundDebuffInAttack(r, o, style))
        {
            return;
        }
        var d = Js.Hypot(o.X - r.X, o.Y - r.Y);
        SetAct(r, d < 0.42 ? "全速推进(推对手, 逼近边缘)" : "全速推进(追击对手)");
        DriveToward(r, (o.X, o.Y), style.IsDefault ? 1.25 : style.AttackSpeed,
            style.IsDefault ? 2.5 : style.AttackTurnW);
    }

    private BlockRuntime? FindNearestOnStageDebuff(RobotRuntime r)
    {
        BlockRuntime? best = null;
        var bestDistSq = double.PositiveInfinity;
        foreach (var b in _blocks)
        {
            if (b.Kind != BlockKind.Debuff || b.Out || !_field.OnPlatform(b.X, b.Y))
            {
                continue;
            }
            var dx = b.X - r.X;
            var dy = b.Y - r.Y;
            var dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = b;
            }
        }
        return best;
    }

    private bool TrySteerAroundDebuffInAttack(RobotRuntime r, RobotRuntime opp, SparringStyle style)
    {
        var oppDx = opp.X - r.X;
        var oppDy = opp.Y - r.Y;
        var distToOpp = Js.Hypot(oppDx, oppDy);
        if (distToOpp < 1e-6)
        {
            return false;
        }
        var dirX = oppDx / distToOpp;
        var dirY = oppDy / distToOpp;
        var headX = Math.Cos(r.Th);
        var headY = Math.Sin(r.Th);

        BlockRuntime? blocker = null;
        var bestDist = double.PositiveInfinity;
        foreach (var b in _blocks)
        {
            if (b.Kind != BlockKind.Debuff || b.Out || !_field.OnPlatform(b.X, b.Y))
            {
                continue;
            }
            var bx = b.X - r.X;
            var by = b.Y - r.Y;
            var dist = Js.Hypot(bx, by);
            var along = bx * dirX + by * dirY;
            var perp = -bx * dirY + by * dirX;
            var headingDot = bx * headX + by * headY;
            var blocksCharge = along > 0 && along < Math.Min(distToOpp, 0.55) && Math.Abs(perp) < 0.24;
            var closeAhead = dist < 0.28 && headingDot > 0;
            if ((blocksCharge || closeAhead) && dist < bestDist)
            {
                bestDist = dist;
                blocker = b;
            }
        }
        if (blocker is null)
        {
            return false;
        }

        var perpX = -dirY;
        var perpY = dirX;
        const double offset = 0.36;
        const double margin = 0.30;
        var center = _field.CenterWorld;
        var p1 = (X: blocker.X + perpX * offset, Y: blocker.Y + perpY * offset);
        var p2 = (X: blocker.X - perpX * offset, Y: blocker.Y - perpY * offset);
        var chosen = Js.Hypot(p1.X - center.X, p1.Y - center.Y) <= Js.Hypot(p2.X - center.X, p2.Y - center.Y)
            ? p1
            : p2;
        var (lx, ly) = _field.Transform.WorldToLocalPoint(chosen.X, chosen.Y);
        lx = Js.Clamp(lx, _field.El + margin, _field.Er - margin);
        ly = Js.Clamp(ly, _field.El + margin, _field.Er - margin);
        var wp = _field.Transform.LocalToWorldPoint(lx, ly);
        SetAct(r, "绕行规避(攻势避减益块)");
        DriveToward(r, wp, Math.Min(style.AttackSpeed, 0.90), style.AttackTurnW);
        return true;
    }

    private bool ReturnFromMujocoScoreEdge(RobotRuntime r, BlockRuntime target)
    {
        // Keep MuJoCo scoring runs away from the platform edge before the
        // chassis footprint reaches it; legacy scoring remains unchanged.
        if (_physics.BackendId != PhysicsSpec.Mujoco
            || !_physics.OnStage(r)
            || _field.DistToNearestEdge(r.X, r.Y) >= 0.27
            || _field.DistToNearestEdge(target.X, target.Y)
                >= _field.DistToNearestEdge(r.X, r.Y))
        {
            return false;
        }

        var targetHeadingError = Math.Abs(Js.Norm(AngleTo(r, (target.X, target.Y)) - r.Th));
        if (targetHeadingError < 0.6)
        {
            // The target is between the chassis and the edge. Back away along
            // the current heading before trying to rotate beside the block.
            r.V = -0.4;
            r.W = 0;
        }
        else
        {
            var center = _field.CenterWorld;
            var headingError = Math.Abs(Js.Norm(AngleTo(r, center) - r.Th));
            DriveToward(r, center, 0.35, 1.2);
            if (headingError > 0.25)
            {
                r.V = 0;
            }
        }
        SetAct(r, "SCORE_BLOCK: 近台沿回中");
        return true;
    }

    private void ScoreTick(RobotRuntime r, double dt)
    {
        var st = r.Fsm;
        var otherR = Other(r);
        var b = st.ScoreTarget;
        if (b is null || b.Kind != BlockKind.Buff || b.Out || !_field.OnPlatform(b.X, b.Y))
        {
            b = _blocks.FirstOrDefault(x => x.Kind == BlockKind.Buff && !x.Out && _field.OnPlatform(x.X, x.Y));
            st.ScoreTarget = b;
            if (b is null)
            {
                Log(r, "[fsm] SCORE_BLOCK: 增益块丢失 → SEARCH");
                EnterSearchFor(r);
                return;
            }
            st.ScoreLastX = b.X;
            st.ScoreLastY = b.Y;
            st.ScoreProgressT = 0;
        }
        // 另一台车已贴近同一块且自身并未有效推动时, 让出目标。
        var otherTarget = otherR.Fsm.ScoreTarget;
        if (otherTarget == b && Js.Hypot(otherR.X - b!.X, otherR.Y - b.Y) < 0.48 && Js.Hypot(r.X - b.X, r.Y - b.Y) > 0.32)
        {
            var alt = _blocks.FirstOrDefault(x => !ReferenceEquals(x, b) && x.Kind == BlockKind.Buff && !x.Out && _field.OnPlatform(x.X, x.Y));
            if (alt is not null)
            {
                st.ScoreTarget = alt;
                b = alt;
                st.ScoreLastX = b.X;
                st.ScoreLastY = b.Y;
                st.ScoreProgressT = 0;
                Log(r, "[fsm] SCORE_BLOCK: 目标被占用 → 切换另一增益块");
            }
        }
        var moved = Js.Hypot(b!.X - st.ScoreLastX, b.Y - st.ScoreLastY);
        if (moved > 0.012)
        {
            st.ScoreLastX = b.X;
            st.ScoreLastY = b.Y;
            st.ScoreProgressT = 0;
        }
        else
        {
            st.ScoreProgressT += dt;
        }
        var scoreTimeout = _physics.BackendId == PhysicsSpec.Mujoco
            && _field.DistToNearestEdge(b.X, b.Y) >= 0.45 ? 8.0 : 2.0;
        if (st.ScoreProgressT > scoreTimeout)
        {
            var alt = _blocks.FirstOrDefault(x => !ReferenceEquals(x, b) && x.Kind == BlockKind.Buff && !x.Out && _field.OnPlatform(x.X, x.Y));
            if (alt is not null)
            {
                st.ScoreTarget = alt;
                st.ScoreLastX = alt.X;
                st.ScoreLastY = alt.Y;
                st.ScoreProgressT = 0;
                Log(r, "[fsm] SCORE_BLOCK: 目标无进展超时 → 切换目标");
                return;
            }
            Log(r, "[fsm] SCORE_BLOCK: 目标无进展超时 → SEARCH");
            EnterSearchFor(r);
            return;
        }
        var style = StyleFor(r);
        if (!style.IsDefault)
        {
            if (style.PreferOpponent && _physics.OnStage(otherR)
                && Js.Hypot(otherR.X - r.X, otherR.Y - r.Y) < 0.55)
            {
                Log(r, "[fsm] SCORE_BLOCK: 激进转火对手 → ATTACK");
                EnterAttackFor(r);
                return;
            }
            if (style.HoldCenter && _physics.OnStage(r)
                && _field.DistToNearestEdge(r.X, r.Y) < style.EdgeSafeMargin
                && _field.DistToNearestEdge(b.X, b.Y) < _field.DistToNearestEdge(r.X, r.Y))
            {
                SetAct(r, "SCORE_BLOCK: 守台回中防掉台");
                DriveToward(r, _field.CenterWorld, 0.55, style.ScoreTurnW);
                return;
            }
        }
        if (ReturnFromMujocoScoreEdge(r, b))
        {
            return;
        }
        if (_physics.BackendId == PhysicsSpec.Mujoco
            && (_field.DistToNearestEdge(b.X, b.Y) >= 0.45
                || Js.Hypot(b.X - r.X, b.Y - r.Y) < 0.65)
            && Math.Abs(Js.Norm(AngleTo(r, (b.X, b.Y)) - r.Th)) > 0.25)
        {
            SetAct(r, "SCORE_BLOCK: 对准增益块");
            DriveToward(r, (b.X, b.Y), 0, style.IsDefault ? 2.0 : style.ScoreTurnW);
            return;
        }
        if (_field.DistToNearestEdge(b.X, b.Y) < 0.45)
        {
            SetAct(r, "推增益块接近边缘, 减速");
            DriveToward(r, (b.X, b.Y), style.IsDefault ? 0.35 : style.ScoreEdgeSpeed,
                style.IsDefault ? 2.0 : style.ScoreTurnW);
        }
        else
        {
            SetAct(r, "推增益块");
            DriveToward(r, (b.X, b.Y), style.IsDefault ? 0.9 : style.ScoreSpeed,
                style.IsDefault ? 2.0 : style.ScoreTurnW);
        }
    }

    // ---------- main dispatch ----------

    /// <summary>
    /// Explicitly hands a robot back from <see cref="FsmState.Manual"/> to the built-in FSM.
    /// Does not alter <see cref="FsmState.Manual"/> timeout/parking behavior when callers simply omit actions.
    /// </summary>
    internal bool ReleaseFromManual(RobotRuntime r, ManualReleaseMode mode, string? fallbackController = null)
    {
        var st = r.Fsm;
        if (!st.Armed || st.State == FsmState.Finished)
        {
            return false;
        }
        st.Manual = false;
        r.DropPending = false;
        st.ScoreTarget = null;
        st.ScoreProgressT = 0;
        r.V = 0;
        r.W = 0;

        switch (mode)
        {
            case ManualReleaseMode.RecoverDrop:
            {
                var (lcx, lcy) = _field.Transform.WorldToLocalPoint(r.X, r.Y);
                st.Rec.FallDir = Math.Atan2(lcy - _field.Center, lcx - _field.Center);
                st.FlipT = 0;
                st.UprightT = 0;
                Log(r, "[exhibition] 掉台 → 交回内置 FSM 恢复登台", "warn", EventKind.Recover);
                EnterRecoverFor(r, "spin");
                break;
            }
            case ManualReleaseMode.IncapacitatedFlip:
                st.FlipLatched = true;
                st.State = FsmState.Incapacitated;
                st.Scan.Target = null;
                st.FlipT = FlipEnterSeconds;
                st.UprightT = 0;
                SetAct(r, "翻覆停车: 等待裁判重启");
                Log(r, "[exhibition] 车体翻覆 → 交回内置 FSM 停车等待重启 (R/T 重启)", "warn", EventKind.Incapacitated);
                break;
            case ManualReleaseMode.SearchAfterBlocks:
            {
                st.FlipT = 0;
                st.UprightT = 0;
                var styleTag = "";
                if (r.IsUs && !string.IsNullOrWhiteSpace(fallbackController)
                    && !string.Equals(fallbackController, VehicleControllers.BuiltIn, StringComparison.Ordinal))
                {
                    _usStyle = SparringStyle.ForController(fallbackController) with { AvoidDebuffInAttack = true };
                    styleTag = $"({fallbackController})";
                }
                Log(r, $"[exhibition] 台上增益块已清完 → 交回内置 FSM{styleTag} 接管剩余赛程", kind: EventKind.Fsm);
                EnterSearchFor(r);
                if (_physics.BackendId == PhysicsSpec.Mujoco
                    && _field.DistToNearestEdge(r.X, r.Y) < 0.65)
                {
                    st.Scan.Phase = "score_retreat";
                }
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported manual release mode.");
        }
        return true;
    }

    /// <summary>One FSM tick for one robot (crisis gate first, exactly like the legacy fsmTickFor).</summary>
    public void FsmTickFor(RobotRuntime r, double dt)
    {
        CrisisGateFor(r);
        var st = r.Fsm;
        if (FlippedGateFor(r, dt))
        {
            return;
        }
        if (st.State == FsmState.Recover)
        {
            RecoverTick(r, dt);
            return;
        }
        switch (st.State)
        {
            case FsmState.WaitStart:
                SetAct(r, "等待发令");
                r.V = 0;
                r.W = 0;
                break;
            case FsmState.MountRing:
                MountTick(r, dt, "ring");
                break;
            case FsmState.Search:
                SearchTick(r, dt);
                break;
            case FsmState.Attack:
                AttackTick(r, dt);
                break;
            case FsmState.ScoreBlock:
                ScoreTick(r, dt);
                break;
            case FsmState.Manual:
                // 外部策略超时/退出 → 显式停车, 不沿用上一帧指令。
                SetAct(r, "外部策略未提供动作 → 停车");
                r.V = 0;
                r.W = 0;
                break;
            case FsmState.Finished:
                SetAct(r, "停车, 比赛结束");
                r.V = 0;
                r.W = 0;
                break;
        }
    }
}
