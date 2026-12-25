using Sim.Protocol;

namespace Sim.Core;

/// <summary>
/// External controller seam. The engine builds one observation per robot per
/// tick and asks the adapter for an action; <c>null</c> means "no external
/// action this tick" and the robot falls back to its built-in FSM (legacy
/// <c>stepSimExt</c> semantics). Process lifetime, request-id matching,
/// deadlines and zero-action fallback live in the adapter implementation
/// (Sim.Cli Python bridge), not in the core.
/// </summary>
public interface IControllerAdapter
{
    RobotAction? Decide(Observation observation);
}

/// <summary>Legacy referee control phases (PREP/READY/RUNNING/PAUSED/FINISHED).</summary>
public enum MatchControlPhase
{
    Prep,
    Ready,
    Running,
    Paused,
    Finished,
}

/// <summary>
/// The deterministic match kernel. Ports the legacy CORE <c>resetAll</c> /
/// <c>stepSimExt</c> / referee pipeline onto the Sim.Protocol DTOs with a
/// fixed tick length (scenario <c>tickSeconds</c>, default 0.05 s). Same seed
/// and same accepted action sequence produce bit-identical events and scores.
/// </summary>
public sealed class MatchEngine : IDisposable
{
    /// <summary>Version stamped into replay headers produced by this core.</summary>
    // 2026-09-25: mujoco 执行器边界加原地转向补偿(SEARCH 索敌闭环), 控制映射变更
    // 以 CoreVersion 增量标识; MuJoCo 回放创建/校验会额外比较此字段(legacy 不加门禁)。
    // 2026-09-28: 1.0.3 — MuJoCo 倾覆门控(车体翻覆 → INCAPACITATED 停车等待重启),
    // FSM 行为变更同样改变 MuJoCo 轨迹, 因此一并纳入版本标识。
    // 2026-09-29: 1.0.4 — 传感器 3D 化(探点重标装配.glb 光电节点 + WheeledCombat11
    // 显式启用 + MuJoCo mj_ray 真实几何探测), 感知语义与通道清单都变, MuJoCo 轨迹必变。
    // 2026-10-14: 1.0.6 — 两个基线 P0 修复改变比赛轨迹与事件流:
    //   ①掉台判据由 footprint 四角改为车体中心越界(消除贴沿旋转的角点外扫被误判掉台
    //     所致的台沿抖动死循环; seed1 对手 93 分中 90 分原来自伤送分);
    //   ②ATTACK 增加 5s 超时兜底(消除双方互推僵持下的永久空转, seed2@300s 原静默 264.8s)。
    //   两者都改变事件与比分, MuJoCo 回放身份因此升级。
    // 2026-10-14: 1.0.7 — Js.ToFixed 按 ECMAScript 语义修正(digits>0 时原实现放大
    //   10^digits 倍, 事件行 t= 显示值 = 10x 秒); 事件文本与指纹随之变化。
    // 2026-10-23: 1.0.8 — 回放命令时序修复(10-22 可靠性审计 R1): FSM 翻覆自动重启
    //   不再录为回放命令(此前回放时被双重应用, MuJoCo 含重启回放 6/10 FAIL),
    //   外部命令(RestartPenalty/RestartRobot)事件戳经 StampCommandTick 对齐到命令
    //   记录 tick。MuJoCo 回放的 header.ticks 形状变化 ⇒ 修复前录制的 MuJoCo 回放
    //   由版本门明确拒绝(而非逐位比对期谜语式失败); legacy 无命令回放逐位不变。
    public const string CoreVersion = "sim-core-1.0.8";

    private readonly Scenario _scenario;
    private readonly FieldModel _field;
    private readonly SimParameters _params;
    private readonly DeterministicRandom.Mulberry32 _rng;
    private readonly RobotRuntime _us;
    private readonly RobotRuntime _them;
    private readonly List<BlockRuntime> _blocks;
    private readonly EventBus _events;
    private readonly IPhysicsBackend _physics;
    private readonly SensorSampler _sensors;
    private readonly FsmController _fsm;

    /// <summary>
    /// MBri 移植控制器 (批3 接线): 仅在场景 vehicles[role].controller == "mbri"
    /// 时非 null。null 时该角色走既有 FsmController —— 省略字段的场景逐位不变。
    /// 裁判重启 (RestartRobot) 会替换为新实例 (真车 rearm: 滤波窗口清空)。
    /// </summary>
    private MbriFsmController? _mbriUs;
    private MbriFsmController? _mbriThem;
    private readonly SimulatedCameraRuntime? _cameraUs;
    private readonly SimulatedCameraRuntime? _cameraThem;
    private readonly LocalMotionRuntime? _localMotionUs;
    private readonly LocalMotionRuntime? _localMotionThem;
    private readonly IVisionAdapter _vision;

    /// <summary>Optional domain-randomization audit summary attached by CLI/host for replay headers.</summary>
    public DomainRandomizationSummary? DomainRandomization { get; set; }

    private MatchControlPhase _phase = MatchControlPhase.Prep;
    private double _prepRemaining = 60;
    private double _matchTimer;
    private bool _paused;
    private double _scoreUs;
    private double _scoreThem;
    private double _penaltyUs;
    private double _penaltyThem;
    private string _scorePhase = "both_off";
    private double _scorePhaseT;
    private long _lastCommittedSeq;
    private double _lastRewardUs;
    private double _lastRewardThem;
    private readonly List<ReplayTick> _replayTicks = new();
    private readonly List<string> _pendingCommands = new();
    private long _requestIdCounter;

    /// <summary>
    /// Default construction: the classifyRate random stub stays the vision
    /// adapter, preserving the one-rng-draw semantics of every existing trace.
    /// </summary>
    public MatchEngine(Scenario scenario) : this(scenario, null)
    {
    }

    /// <summary>
    /// Explicit vision adapter injection (R3): the deterministic real-vision
    /// replay path replaces the classifyRate stub for this match. A null
    /// adapter is identical to the single-argument constructor — the default
    /// path must stay bit-identical (rng draw order, events, scores).
    /// </summary>
    public MatchEngine(Scenario scenario, IVisionAdapter? visionAdapter)
        : this(scenario, visionAdapter, null)
    {
    }

    /// <summary>
    /// Creates the selected backend after the runtime entities exist.
    /// <paramref name="contactOptions"/> 为 L1/L2/L3 opt-in 接触求解扩展开关
    /// (<see cref="ContactResolveOptions"/>): null = 默认 = L1+L2+L3 全开(2026-10-03
    /// 用户拍板"都开"; 旧全关行为须显式构造三属性 false, 见 ContactResolveOptions 注释);
    /// 仅 legacy 后端消费, 开启态回放需以同开关构造引擎 (不进场景/协议字段)。
    /// </summary>
    public MatchEngine(Scenario scenario, IVisionAdapter? visionAdapter, IPhysicsBackendFactory? physicsFactory,
        ContactResolveOptions? contactOptions = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var errors = scenario.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid scenario: {string.Join(" ", errors)}", nameof(scenario));
        }
        _scenario = scenario;
        _field = new FieldModel(scenario.Field);
        _params = SimParameters.FromDictionary(scenario.Parameters);
        _rng = new DeterministicRandom.Mulberry32(unchecked((int)scenario.Seed));
        _vision = visionAdapter ?? new ClassifyRateVision(_params);

        var usVehicle = VehicleNormalizer.Normalize(
            scenario.Vehicles.TryGetValue(RoleNames.Us, out var us) ? us : new VehicleProfile());
        var themVehicle = VehicleNormalizer.Normalize(
            scenario.Vehicles.TryGetValue(RoleNames.Them, out var them) ? them : new VehicleProfile());

        _us = CreateRobot(RoleNames.Us, "我方", scenario.Field.Starts[RoleNames.Us], usVehicle);
        _them = CreateRobot(RoleNames.Them, "对手", scenario.Field.Starts[RoleNames.Them], themVehicle);        _blocks = CreateBlocks(scenario, _us, _them);

        // 比赛时长来自场景（官方默认 120s）；全局计时器与双方 FSM 计时器同源，
        // 避免 --duration / 自定义场景被运行时常量覆盖。
        var matchDuration = scenario.Field.MatchDuration;
        _matchTimer = matchDuration;
        _us.Fsm.Timer = matchDuration;
        _them.Fsm.Timer = matchDuration;

        _events = new EventBus();
        _cameraUs = CameraPresets.IsEnabled(usVehicle.Camera)
            ? new SimulatedCameraRuntime(scenario.Seed, isUs: true, scenario.Field.TickSeconds, usVehicle.Camera!, usVehicle)
            : null;
        _cameraThem = CameraPresets.IsEnabled(themVehicle.Camera)
            ? new SimulatedCameraRuntime(scenario.Seed, isUs: false, scenario.Field.TickSeconds, themVehicle.Camera!, themVehicle)
            : null;
        _localMotionUs = LocalMotionModes.IsEnabled(usVehicle.LocalMotion)
            ? new LocalMotionRuntime(scenario.Seed, isUs: true, usVehicle.LocalMotion!, _us)
            : null;
        _localMotionThem = LocalMotionModes.IsEnabled(themVehicle.LocalMotion)
            ? new LocalMotionRuntime(scenario.Seed, isUs: false, themVehicle.LocalMotion!, _them)
            : null;
        // 场景级控制器选择 (协议加法): "mbri" 才构造移植控制器, 其余走既有
        // FsmController 路径 —— 省略 vehicles[].controller 的场景零变化。
        _mbriUs = UsesMbri(usVehicle) ? CreateMbriController(isUs: true) : null;
        _mbriThem = UsesMbri(themVehicle) ? CreateMbriController(isUs: false) : null;
        var context = new PhysicsBackendContext(scenario, _field, _params, _us, _them, _blocks, _events,
            AntiStallPhase(scenario.Seed, RoleNames.Us), AntiStallPhase(scenario.Seed, RoleNames.Them));
        if (scenario.Physics?.Backend == PhysicsSpec.Mujoco)
        {
            if (physicsFactory is null)
            {
                throw new InvalidOperationException("MuJoCo physics requires an injected physics backend factory.");
            }
            _physics = physicsFactory.Create(context)
                ?? throw new InvalidOperationException("The MuJoCo physics backend factory returned null.");
            var backendId = _physics.BackendId;
            if (backendId != PhysicsSpec.Mujoco)
            {
                _physics.Dispose();
                throw new InvalidOperationException($"The physics backend factory returned '{backendId}' for a MuJoCo scenario.");
            }
        }
        else
        {
            _physics = new PhysicsWorld(_field, _params, _us, _them, _blocks, _events,
                context.AntiStallPhaseUs, context.AntiStallPhaseThem, contactOptions);
        }
        _sensors = new SensorSampler(_field, _params, _us, _them, _blocks, scenario.Seed, () => SimStepIndex, _physics);
        _fsm = new FsmController(_field, _physics, _params, () => _rng.Next(), _us, _them, _blocks, _events,
            _vision, OnBothDone, onAutoRestart: r => RestartRobotCore(r.Role, recordCommand: false),
            usStyle: SparringStyle.ForController(usVehicle.Controller),
            themStyle: SparringStyle.ForController(themVehicle.Controller));

        // resetAll tail: refresh sensors once so PREP-phase views show real data.
        _sensors.SampleSensorsFor(_us);
        _sensors.SampleSensorsFor(_them);
        _cameraUs?.Update(0, 0, _us, _them, _blocks, _field);
        _cameraThem?.Update(0, 0, _them, _us, _blocks, _field);
    }

    /// <summary>
    /// 场景级控制器判据: vehicles[].controller == "mbri" (大小写敏感, 协议常量)。
    /// </summary>
    private static bool UsesMbri(VehicleProfile vehicle)
        => string.Equals(vehicle.Controller, VehicleControllers.Mbri, StringComparison.Ordinal);

    /// <summary>该角色生效的 MBri 控制器, null = 走既有内置 FSM。</summary>
    private MbriFsmController? MbriFor(RobotRuntime r) => r.IsUs ? _mbriUs : _mbriThem;

    /// <summary>
    /// MBri 控制器工厂 + P2 视觉源接线: 未配置模拟相机时沿用 ObjectSet 真值投影
    /// (特权观测); 当该车配置了模拟相机时改为消费确定性 SimulatedCameraRuntime 并如实标注
    /// vision="simulated-camera"。仅在 mbri 场景调用; 其余路径零触碰。
    /// </summary>
    private MbriFsmController CreateMbriController(bool isUs)
    {
        var robot = isUs ? _us : _them;
        var maxSpeed = robot.Vehicle.MaxSpeed;
        var startReverseSeconds = MbriFsmController.ComputeStartReverseSeconds(maxSpeed);
        var tailFirstRemount = string.Equals(_scenario.Physics?.Backend, PhysicsSpec.Mujoco, StringComparison.Ordinal);
        var camera = isUs ? _cameraUs : _cameraThem;
        if (camera is not null)
        {
            return new(_events, _scenario.Field.TickSeconds, startReverseSeconds, tailFirstRemount, maxSpeed)
            {
                VisionDisclosureTag = "simulated-camera",
                VisionSource = (observer, _) => camera.ToMbriVisionFrame(observer.Fsm.SimT),
            };
        }
        return new(_events, _scenario.Field.TickSeconds, startReverseSeconds, tailFirstRemount, maxSpeed)
        {
            VisionDisclosureTag = "privileged-truth",
            VisionSource = (observer, tick) =>
                MbriVisionProjector.Project(observer, _blocks, _field, tick, _scenario.Field.TickSeconds),
        };
    }

    /// <summary>
    /// 反僵局铲刃微调初相 (rad): 由 (seed, role) 经既有 <c>hashString32</c> 派生到
    /// [0, 2π)。独立哈希派生, 不消费 Mulberry32 比赛随机流; 同 seed 同 role 恒同相。
    /// </summary>
    private static double AntiStallPhase(long seed, string role)
        => (uint)DeterministicRandom.HashString32($"anti-stall:{seed}:{role}") / 4294967296.0 * (2 * Math.PI);

    /// <summary>
    /// Spawns a robot. Scenario start poses are field-local (see
    /// <see cref="FieldModel.Transform"/>); runtime state is world-space.
    /// </summary>
    private RobotRuntime CreateRobot(string role, string name, Pose2 start, VehicleProfile vehicle)
    {
        var t = _field.Transform;
        var (x, y) = t.LocalToWorldPoint(start.X, start.Y);
        return new()
        {
            Role = role,
            Name = name,
            X = x,
            Y = y,
            Th = t.LocalToWorldHeading(start.Th),
            Vehicle = vehicle,
            R = vehicle.CollisionRadius,
            ZG = _field.StageHeightAt(x, y),
            StallAnchorX = x,
            StallAnchorY = y,
        };
    }

    /// <summary>
    /// Block layout: fixed scenario coordinates are field-local and freeze
    /// the layout; null coordinates fall back to the legacy defaults and then
    /// the seeded <c>respawnBlock</c> placement (20 attempts in field-local
    /// coordinates, rejecting positions within 0.8 m of either robot or inside
    /// the central 0.6 m zone). Runtime positions are world-space.
    /// </summary>
    private List<BlockRuntime> CreateBlocks(Scenario scenario, RobotRuntime us, RobotRuntime them)
    {
        var defaults = OfficialLayout.Blocks
            .Select(b => (b.Kind, b.Kind == BlockKind.Buff ? "增益块" : "减益块", b.X!.Value, b.Y!.Value))
            .ToList();
        var blocks = new List<BlockRuntime>();
        for (var i = 0; i < scenario.Blocks.Count; i++)
        {
            var spec = scenario.Blocks[i];
            var (kind, name, fx, fy) = i < defaults.Count
                ? defaults[i]
                : (spec.Kind, spec.Kind == BlockKind.Buff ? "增益块" : "减益块", 1.9, 1.9);
            var block = new BlockRuntime
            {
                Kind = spec.Kind,
                Name = name,
                X = spec.X ?? fx,
                Y = spec.Y ?? fy,
                R = spec.Radius ?? scenario.Field.BlockRadius,
            };
            if (spec.X is null || spec.Y is null)
            {
                RespawnBlock(block, us, them, blocks);
            }
            else
            {
                // spec coordinates are field-local; map into the world once.
                (block.X, block.Y) = _field.Transform.LocalToWorldPoint(block.X, block.Y);
                block.WasOn = _field.OnPlatform(block.X, block.Y);
            }
            blocks.Add(block);
        }
        return blocks;
    }

    private void RespawnBlock(BlockRuntime block, RobotRuntime us, RobotRuntime them,
        IReadOnlyList<BlockRuntime>? placed = null)
    {
        // Deterministic placement happens in field-local coordinates so the
        // seeded draw order never depends on the field pose.
        var (ux, uy) = _field.Transform.WorldToLocalPoint(us.X, us.Y);
        var (tx, ty) = _field.Transform.WorldToLocalPoint(them.X, them.Y);
        // 已放置的块保持 0.5 m 间距: 三块各自独立抽点时不能叠在一起
        // (比较在 field-local; placed 内的坐标此刻均为 world)。
        List<(double X, double Y)>? placedLocal = null;
        if (placed is not null)
        {
            placedLocal = new List<(double, double)>(placed.Count);
            foreach (var other in placed)
            {
                placedLocal.Add(_field.Transform.WorldToLocalPoint(other.X, other.Y));
            }
        }
        var el = _field.El;
        var span = 2 * _field.Half - 0.7;
        for (var i = 0; i < 20; i++)
        {
            var x = el + 0.35 + _rng.Next() * span;
            var y = el + 0.35 + _rng.Next() * span;
            var distUs = Js.Hypot(ux - x, uy - y);
            var distThem = Js.Hypot(tx - x, ty - y);
            if (Math.Min(distUs, distThem) > 0.8 && !(x > 1.6 && x < 2.2 && y > 1.6 && y < 2.2)
                && (placedLocal is null || placedLocal.All(p => Js.Hypot(p.X - x, p.Y - y) > 0.5)))
            {
                (block.X, block.Y) = _field.Transform.LocalToWorldPoint(x, y);
                break;
            }
        }
        block.Vx = 0;
        block.Vy = 0;
        block.WasOn = true;
        block.Out = false;
        block.ContactThisStep.Clear();
        block.LastContactRole = null;
    }

    // ---------- public state ----------

    public Scenario Scenario => _scenario;

    public FieldModel Field => _field;

    /// <summary>物理世界只读诊断入口 (反僵局微调参数/初相等, 供测试与诊断; 不开放写路径)。</summary>
    public PhysicsWorld Physics => _physics as PhysicsWorld
        ?? throw new InvalidOperationException("PhysicsWorld diagnostics are available only with legacy physics.");

    /// <summary>Selected physics backend identity and model metadata.</summary>
    public IPhysicsBackend PhysicsBackend => _physics;

    public void Dispose() => _physics.Dispose();

    public RobotRuntime Us => _us;

    public RobotRuntime Them => _them;

    public IReadOnlyList<BlockRuntime> Blocks => _blocks;

    public EventBus Events => _events;

    public MatchControlPhase Phase => _phase;

    public bool Paused => _paused;

    /// <summary>Committed tick count (one snapshot per tick).</summary>
    public long TickIndex { get; private set; }

    /// <summary>Legacy simStepIndex (sensor-noise stream key, 1-based after the first step).</summary>
    public long SimStepIndex { get; private set; }

    public Scores Scores => new() { Us = _scoreUs, Them = _scoreThem };

    public Scores RestartPenalties => new() { Us = _penaltyUs, Them = _penaltyThem };

    public double MatchTimer => _matchTimer;

    public bool Done => _phase == MatchControlPhase.Finished;

    // ---------- referee commands ----------

    /// <summary>Arms both robots (legacy <c>arm()</c>): WAIT_START → MOUNT_RING and PREP/READY → RUNNING.</summary>
    public void Arm()
    {
        ArmFor(_us);
        ArmFor(_them);
    }

    private void ArmFor(RobotRuntime r)
    {
        var st = r.Fsm;
        if (st.Manual)
        {
            _events.Emit(EventKind.Arm, r, "手动模式无需发令", "warn");
            return;
        }
        if (st.Armed)
        {
            if (st.State == FsmState.WaitStart)
            {
                _events.Emit(EventKind.Arm, r, "已在等待/运行中", "warn");
            }
            return;
        }
        st.Armed = true;
        if (_phase is MatchControlPhase.Prep or MatchControlPhase.Ready)
        {
            _phase = MatchControlPhase.Running;
            _paused = false;
            _prepRemaining = 0;
        }
        _scorePhase = ScoreClockPhase();
        _scorePhaseT = 0;
        st.State = FsmState.MountRing;
        st.Mount = new MountState();
        if (MbriFor(r) is { } mbri)
        {
            // MBri 发令 (真车 run()): 首 tick 起重放 START_REVERSE 开局上台。
            mbri.Arm();
            _events.Emit(EventKind.Arm, r, "[mbri] 发令! 等待开局后退上台");
            return;
        }
        _events.Emit(EventKind.Arm, r, "[fsm] 发令! WAIT_START → MOUNT_RING");
    }

    /// <summary>Pauses a RUNNING match (legacy <c>pauseMatch</c>). Returns the resulting phase.</summary>
    public MatchControlPhase Pause(string? reason = null)
    {
        if (_phase == MatchControlPhase.Running)
        {
            _phase = MatchControlPhase.Paused;
            _paused = true;
            _events.Emit(EventKind.Pause, _us, $"[referee] 比赛暂停{(reason is { Length: > 0 } ? ": " + reason : "")}", "score", neutral: true);
        }
        return _phase;
    }

    /// <summary>Resumes a PAUSED match (legacy <c>resumeMatch</c>). Returns the resulting phase.</summary>
    public MatchControlPhase Resume()
    {
        if (_phase == MatchControlPhase.Paused)
        {
            _phase = MatchControlPhase.Running;
            _paused = false;
            _events.Emit(EventKind.Resume, _us, "[referee] 比赛继续", "score", neutral: true);
        }
        return _phase;
    }

    /// <summary>
    /// Restart/debug penalty (legacy <c>restartFor</c>): "restart"/"reboot" kinds cost the
    /// opponent 4 points, anything else 3. Returns the points awarded.
    /// </summary>
    public double RestartPenalty(string role, string kind = "debug")
    {
        var r = role == RoleNames.Them ? _them : _us;
        var key = r.IsUs ? RoleNames.Us : RoleNames.Them;
        var label = (kind ?? "debug").ToLowerInvariant();
        var pts = label.Contains("restart") || label.Contains("reboot") ? 4 : 3;
        if (r.IsUs)
        {
            _penaltyUs += pts;
        }
        else
        {
            _penaltyThem += pts;
        }
        OppGain(r, pts, "penalty");
        StampCommandTick();
        _events.Emit(EventKind.RestartPenalty, r,
            $"[referee] {(pts == 4 ? "重启" : "调试")}判罚, 对方 +{Js.Num(pts)} ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})", "score");
        RecordCommand($"restart:{key}:{kind}");
        return pts;
    }

    /// <summary>
    /// A command issued outside <see cref="StepSimExt"/> (referee/CLI/RPC, i.e. between
    /// ticks) is recorded on the next committed row, which is <c>TickIndex + 1</c>; its
    /// events must carry that same tick instead of the previous tick's leftover value.
    /// Inside <see cref="StepSimExt"/> this is already the value the bus holds, so the
    /// call is a no-op there (FSM auto-restart). Pure assignment — no IO/clock/random.
    /// </summary>
    private void StampCommandTick() => _events.Tick = TickIndex + 1;

    /// <summary>
    /// Real restart (referee R/T): the target robot returns to its scenario
    /// start pose with motion, sensor and FSM transients cleaned. Per the 2026
    /// rules (重启机器人: 举手示意并经裁判同意后重启给对方加 3 分) the opponent
    /// is awarded exactly 3 points — the +4 path is the unapproved-restart
    /// penalty, kept only in the legacy <see cref="RestartPenalty"/> kind
    /// mapping — and the restarted role's penalty total increments once. The
    /// match clock, the other robot and the blocks are preserved, and the
    /// restarted robot re-enters MOUNT_RING (armed) so it resumes the
    /// mount/recovery flow without extending the clock — a robot that already
    /// finished is revivable while the match is still active.
    /// Only legal while the match is live (<see cref="MatchControlPhase.Running"/>
    /// or <see cref="MatchControlPhase.Paused"/>); Prep/Ready/Finished reject
    /// with no score, event or replay changes. Records the additive command
    /// <c>restart_robot:&lt;role&gt;</c>.
    /// Returns false when the current phase rejects the restart.
    /// </summary>
    public bool RestartRobot(string role) => RestartRobotCore(role, recordCommand: true);

    /// <param name="recordCommand">
    /// False only for the FSM's own auto-restart callback: that restart is already
    /// re-derived by replaying the same action stream, so recording it as a command
    /// would apply it a second time on replay and fork the match.
    /// </param>
    private bool RestartRobotCore(string role, bool recordCommand)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (!RoleNames.IsKnownRole(role))
        {
            throw new ArgumentException($"Unknown role '{role}'.", nameof(role));
        }
        if (_phase is not (MatchControlPhase.Running or MatchControlPhase.Paused))
        {
            return false;
        }
        var r = role == RoleNames.Us ? _us : _them;
        ResetRobotToStart(r);
        const double points = 3; // 2026 规则: 裁判同意的重启 = 对方 +3 (+4 是未经同意的违规判罚)
        if (r.IsUs)
        {
            _penaltyUs += points;
        }
        else
        {
            _penaltyThem += points;
        }
        OppGain(r, points, "restart");
        if (recordCommand)
        {
            StampCommandTick();
        }
        _events.Emit(EventKind.Restart, r,
            $"[referee] 真实重启 {r.Name}: 回到出发点并清理瞬态, 对方 +{Js.Num(points)} ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
            "score",
            new { role = r.Role, points, scorer = r.IsUs ? RoleNames.Them : RoleNames.Us });
        if (recordCommand)
        {
            RecordCommand($"restart_robot:{r.Role}");
        }
        return true;
    }

    /// <summary>
    /// Resets one robot's mutable runtime state to its scenario start pose
    /// (mapped through <see cref="FieldModel.Transform"/>) and replaces the
    /// FSM runtime with clean sub-state objects. Match elapsed time
    /// (<c>Fsm.SimT</c>) is kept and the FSM clock is set to the current match
    /// timer, so the match ends exactly when it would have anyway.
    /// </summary>
    private void ResetRobotToStart(RobotRuntime r)
    {
        var start = _scenario.Field.Starts[r.Role];
        var t = _field.Transform;
        var (x, y) = t.LocalToWorldPoint(start.X, start.Y);
        r.X = x;
        r.Y = y;
        r.Th = t.LocalToWorldHeading(start.Th);
        r.V = 0;
        r.W = 0;
        r.Vx = 0;
        r.Vy = 0;
        r.Omega = 0;
        r.SpinOmega = 0;
        r.ZG = _field.StageHeightAt(x, y);
        r.Pitch = 0;
        r.Roll = 0;
        r.IsStalled = false;
        r.StallT = 0;
        r.StallAnchorX = x;
        r.StallAnchorY = y;
        r.WedgedFront = false;
        r.FrontLoad = 1;
        r.CmdQueue = new Queue<(double V, double W)>();
        r.CmdV = 0;
        r.CmdW = 0;
        r.IrHyst = new Dictionary<string, HysteresisState>();
        r.Probe = new Dictionary<string, SensorProbe>();
        r.Sens = new Dictionary<string, double>();
        r.RawSens = new Dictionary<string, double>();
        r.DropPending = false;
        r.WasOn = _field.OnPlatform(x, y);
        r.Fsm = new FsmRuntime
        {
            SimT = r.Fsm.SimT,      // 比赛已进行时间不回退 (事件时间戳保持单调)
            Timer = _matchTimer,    // 剩余比赛时间: 不延长比赛时钟
            Armed = true,
            State = FsmState.MountRing,
            Mount = new MountState(),
            // 裁判重启 = 复位到出发点: 倾覆计时一并清零, 否则重启后会立刻再次判为翻覆。
            FlipT = 0,
            UprightT = 0,
        };
        _physics.ResetRobot(r);
        // MBri 角色重启 = 真车 rearm: 换新实例清空滤波窗口/子状态机, 与
        // FsmRuntime 一并复位 (上面 Armed=true, 首 tick 起重放开局上台);
        // P2 视觉源随工厂一并接好。
        if (MbriFor(r) is not null)
        {
            var fresh = CreateMbriController(r.IsUs);
            fresh.Arm();
            if (r.IsUs)
            {
                _mbriUs = fresh;
            }
            else
            {
                _mbriThem = fresh;
            }
        }
        if (r.IsUs)
        {
            _cameraUs?.Reset();
            _localMotionUs?.Reset(r);
        }
        else
        {
            _cameraThem?.Reset();
            _localMotionThem?.Reset(r);
        }
        // resetAll tail: refresh sensors once so paused/pre-commit views show
        // real data at the new pose (pure recomputation, no rng draws).
        _sensors.SampleSensorsFor(r);
        if (r.IsUs)
        {
            _cameraUs?.Update(SimStepIndex, r.Fsm.SimT, _us, _them, _blocks, _field);
        }
        else
        {
            _cameraThem?.Update(SimStepIndex, r.Fsm.SimT, _them, _us, _blocks, _field);
        }
    }

    private void OnBothDone(RobotRuntime robot, string reason)
    {
        if (_us.Fsm.State == FsmState.Finished && _them.Fsm.State == FsmState.Finished)
        {
            _phase = MatchControlPhase.Finished;
            _paused = false;
            _matchTimer = 0;
        }
    }

    // ---------- scoring helpers ----------

    // 按规则记分表分类的计分明细 (掉台/读秒/推块/判罚/重启/消极), 供记分牌显示。
    private readonly Dictionary<string, double> _breakdownUs = new();
    private readonly Dictionary<string, double> _breakdownThem = new();

    private void Gain(RobotRuntime r, double pts, string source = "other")
    {
        var breakdown = r.IsUs ? _breakdownUs : _breakdownThem;
        breakdown[source] = breakdown.GetValueOrDefault(source) + pts;
        if (r.IsUs)
        {
            _scoreUs += pts;
        }
        else
        {
            _scoreThem += pts;
        }
    }

    private void OppGain(RobotRuntime r, double pts, string source = "other")
        => Gain(r.IsUs ? _them : _us, pts, source);

    private void LogScore(RobotRuntime r, string msg, EventKind kind = EventKind.BlockScore, object? data = null)
        => _events.Emit(kind, r, msg, "score", data);

    private RobotRuntime ResolveRole(string role) => role switch
    {
        RoleNames.Us => _us,
        RoleNames.Them => _them,
        _ => throw new ArgumentException($"Unknown robot role '{role}'.", nameof(role)),
    };

    /// <summary>
    /// Explicitly releases a robot from <see cref="FsmState.Manual"/> back to the built-in FSM.
    /// Does not affect normal external-controller timeout/null parking semantics in <see cref="StepSimExt"/>.
    /// </summary>
    public bool ReleaseManualToFsm(string role, ManualReleaseMode mode, string? fallbackController = null)
    {
        var robot = ResolveRole(role);
        _events.Tick = TickIndex + 1;
        return _fsm.ReleaseFromManual(robot, mode, fallbackController);
    }

    /// <summary>
    /// Emits an exhibition lifecycle event stamped to the upcoming tick snapshot.
    /// </summary>
    public void EmitExhibitionEvent(string role, string message, string? cls = null,
        EventKind kind = EventKind.Fsm, object? data = null)
    {
        var robot = ResolveRole(role);
        _events.Tick = TickIndex + 1;
        _events.Emit(kind, robot, message, cls, data);
    }

    // ---------- main tick ----------

    /// <summary>
    /// Advances the match by one fixed tick (scenario <c>tickSeconds</c>).
    /// External actions follow the legacy <c>stepSimExt</c> contract: a provided
    /// action puts that robot into manual mode for the tick; null leaves the
    /// robot to its own FSM. Returns the committed snapshot.
    /// </summary>
    public Snapshot Tick(RobotAction? usAction = null, RobotAction? themAction = null)
    {
        var d = _scenario.Field.TickSeconds;
        StepSimExt(d, usAction, themAction);
        TickIndex++;
        return CommitSnapshot();
    }

    private void StepSimExt(double d, RobotAction? usAction, RobotAction? themAction)
    {
        var acts = new Dictionary<RobotRuntime, RobotAction?>
        {
            [_us] = usAction,
            [_them] = themAction,
        };
        var hasExternalAction = usAction is not null || themAction is not null;

        if (_phase is MatchControlPhase.Paused or MatchControlPhase.Finished)
        {
            return;
        }
        if (_phase == MatchControlPhase.Prep && !hasExternalAction)
        {
            _prepRemaining = Math.Max(0, _prepRemaining - d);
            if (_prepRemaining <= 1e-9)
            {
                _prepRemaining = 0;
                _phase = MatchControlPhase.Ready;
            }
            ObjFallCheckAll();
            return;
        }
        if (_phase == MatchControlPhase.Ready && !hasExternalAction)
        {
            ObjFallCheckAll();
            return;
        }
        if (hasExternalAction && _phase is MatchControlPhase.Prep or MatchControlPhase.Ready)
        {
            _phase = MatchControlPhase.Running;
            _paused = false;
            _prepRemaining = 0;
        }
        SimStepIndex++;
        _events.Tick = TickIndex + 1;
        foreach (var o in _blocks)
        {
            o.ContactThisStep.Clear();
        }
        foreach (var r in new[] { _us, _them })
        {
            if (acts[r] is { } act)
            {
                var st = r.Fsm;
                st.Armed = true;
                st.Manual = true;
                if (st.State != FsmState.Finished)
                {
                    st.State = FsmState.Manual;
                }
            }
        }
        foreach (var r in new[] { _us, _them })
        {
            var st = r.Fsm;
            if (acts[r] is { } act)
            {
                // Non-finite actions never reach the dynamics (zero-action fallback).
                var action = act.IsFinite ? act : RobotAction.Zero;
                st.SimT += d;
                st.Timer -= d;
                if (st.Timer < 1e-9)
                {
                    st.Timer = 0;
                }
                if (st.Timer == 0 && st.State != FsmState.Finished)
                {
                    _fsm.ToDoneFor(r, "比赛时间结束(手动模式)");
                }
                var vehicle = r.Vehicle;
                r.V = Js.Clamp(action.V, -vehicle.MaxSpeed, vehicle.MaxSpeed);
                r.W = Js.Clamp(action.W, -vehicle.MaxTurnRate, vehicle.MaxTurnRate);
                var note = RobotAction.NormalizeNote(action.Note);
                st.Action = note is null
                    ? $"外部策略 v={Js.ToFixed(r.V, 2)} w={Js.ToFixed(r.W, 2)}"
                    : $"外部策略 · {note} (v={Js.ToFixed(r.V, 2)} w={Js.ToFixed(r.W, 2)})";
            }
            else if (st.Armed && st.State != FsmState.Finished)
            {
                ScoringTickFor(r, d);
            }
            _sensors.SampleSensorsFor(r);
        }
        foreach (var r in new[] { _us, _them })
        {
            if (acts[r] is not null)
            {
                continue;
            }
            if (r.Fsm.Armed && r.Fsm.State != FsmState.Finished)
            {
                if (MbriFor(r) is not null)
                {
                    // 批3 接线 + 倾覆门控对齐: 持续翻覆 0.5s 停轮进 INCAPACITATED，
                    // 5.5s 触发自动重启（替换新 MBri 实例并重放 START_REVERSE）；
                    // 未翻覆时直接放行 mbri.TickFor（FlipLatched 隔离 SENSOR_STOP）。
                    if (!_fsm.FlippedGateFor(r, d, mbriManaged: true))
                    {
                        // 自动重启会替换 _mbriUs/_mbriThem，必须重新读取 MbriFor(r)。
                        MbriFor(r)!.TickFor(r, SimStepIndex);
                    }
                }
                else
                {
                    _fsm.FsmTickFor(r, d);
                }
            }
        }

        _physics.Step(d);
        _cameraUs?.Update(SimStepIndex, _us.Fsm.SimT, _us, _them, _blocks, _field);
        _cameraThem?.Update(SimStepIndex, _them.Fsm.SimT, _them, _us, _blocks, _field);
        _localMotionUs?.Update(SimStepIndex, d, _us);
        _localMotionThem?.Update(SimStepIndex, d, _them);
        ObjFallCheckAll();
        UpdateScoreClock(d);
        UpdateInactivity(d);
        _matchTimer = Math.Max(0, Math.Min(_us.Fsm.Timer, _them.Fsm.Timer));
        // 掉台判据统一用"车体中心是否在台面内"(见 ObjFallCheckAll): 中心是车体质量中心,
        // 中心越界才算真的掉下去; 四角判据(OnStage/footprint)会把"贴沿原地旋转时角点短暂
        // 扫出台沿"误判成掉台, 实测造成 0.7-1.0s 的抖动循环与 73-97% 送分。
        _us.WasOn = _field.OnPlatform(_us.X, _us.Y);
        _them.WasOn = _field.OnPlatform(_them.X, _them.Y);

        RecordReplayTick(acts);
    }

    private void ScoringTickFor(RobotRuntime r, double dt)
    {
        var st = r.Fsm;
        st.SimT += dt;
        st.Timer -= dt;
        // Float integration may leave a tiny positive residue on the last frame;
        // treat it as expired so headless and API done semantics agree.
        if (st.Timer < 1e-9)
        {
            st.Timer = 0;
        }
        if (st.Timer == 0 && st.State != FsmState.Finished)
        {
            _events.Emit(EventKind.Timeout, r, "[fsm] 比赛时间到 → FINISHED");
            _fsm.ToDoneFor(r, "比赛时间结束");
        }
    }

    // ---------- referee: blocks and drops ----------

    private void ObjFallCheckAll()
    {
        PhysicsWorld.FinalizeBlockContacts(_blocks);
        foreach (var o in _blocks)
        {
            if (o.Out)
            {
                continue; // 已推下台: 本场不再参与(静止)
            }
            var on = _field.OnPlatform(o.X, o.Y);
            if (o.WasOn && !on)
            {
                o.WasOn = false;
                var role = o.LastContactRole;
                var pusher = role == RoleNames.Us ? _us : role == RoleNames.Them ? _them : null;
                if (o.Kind == BlockKind.Buff && pusher is not null)
                {
                    Gain(pusher, 3, "block_buff");
                    LogScore(pusher,
                        $"[score] 增益块被推下擂台! {pusher.Name} +3 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
                        data: new { block = o.Name, points = 3, scorer = pusher.Role, kind = o.Kind.ToString().ToLowerInvariant() });
                    _fsm.HandleBuffScored(pusher);
                }
                else if (o.Kind == BlockKind.Debuff && pusher is not null)
                {
                    OppGain(pusher, 6, "block_debuff");
                    LogScore(pusher,
                        $"[score] 失误! 减益块被推下, 对方 +6 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
                        data: new { block = o.Name, points = 6, scorer = (pusher.IsUs ? RoleNames.Them : RoleNames.Us), kind = "debuff" });
                }
                else if (role == "simultaneous")
                {
                    LogScore(_us, $"[score] 双方同时接触{o.Name}并将其推出台外, 按规则不计分",
                        EventKind.BlockOff, new { block = o.Name, reason = "simultaneous" });
                }
                else
                {
                    LogScore(_us, $"[score] {o.Name}离开擂台(无有效最后接触), 不计分",
                        EventKind.BlockOff, new { block = o.Name, reason = "no_valid_contact" });
                }
                o.Out = true;
                o.Vx = 0;
                o.Vy = 0;
            }
            else if (on)
            {
                o.WasOn = true;
            }
        }

        // Robot drops: judge both robots from the same before/after state so a
        // simultaneous drop cannot score for either side.
        var prevUs = _us.WasOn;
        var prevThem = _them.WasOn;
        // 掉台 = 车体中心离开台面 (四角判据见上: 会把贴沿旋转的角点外扫误判成掉台)。
        var nowUs = _field.OnPlatform(_us.X, _us.Y);
        var nowThem = _field.OnPlatform(_them.X, _them.Y);
        var usDrop = prevUs && !nowUs;
        var themDrop = prevThem && !nowThem;
        if (usDrop)
        {
            _us.DropPending = true;
            var (lux, luy) = _field.Transform.WorldToLocalPoint(_us.X, _us.Y);
            _us.Fsm.Rec.FallDir = Math.Atan2(luy - _field.Center, lux - _field.Center);
        }
        if (themDrop)
        {
            _them.DropPending = true;
            var (ltx, lty) = _field.Transform.WorldToLocalPoint(_them.X, _them.Y);
            _them.Fsm.Rec.FallDir = Math.Atan2(lty - _field.Center, ltx - _field.Center);
        }
        if (usDrop && themDrop)
        {
            _events.Emit(EventKind.SimultaneousDrop, _us,
                $"[score] 双方同帧掉台, 按规则双方均不得分 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})", "score",
                new { us = new { x = _us.X, y = _us.Y }, them = new { x = _them.X, y = _them.Y } }, neutral: true);
        }
        else if (usDrop && prevThem && nowThem && _us.Fsm.Armed && _us.Fsm.State != FsmState.Finished)
        {
            OppGain(_us, 1, "drop");
            LogScore(_us, $"[score] 我方掉台, 对方 +1 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
                EventKind.Drop, new { role = RoleNames.Us, points = 1, scorer = RoleNames.Them });
        }
        else if (themDrop && prevUs && nowUs && _them.Fsm.Armed && _them.Fsm.State != FsmState.Finished)
        {
            OppGain(_them, 1, "drop");
            LogScore(_them, $"[score] 对手掉台, 我方 +1 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
                EventKind.Drop, new { role = RoleNames.Them, points = 1, scorer = RoleNames.Us });
        }
        else if (usDrop || themDrop)
        {
            LogScore(usDrop ? _us : _them, "[score] 掉台时另一方不在台上, 按规则本次不计分",
                EventKind.Drop, new { reason = "other_not_on_stage" });
        }
        _us.WasOn = nowUs;
        _them.WasOn = nowThem;
    }

    // ---------- referee: score clock and inactivity ----------

    private string ScoreClockPhase()
        => _field.OnPlatform(_us.X, _us.Y) && !_field.OnPlatform(_them.X, _them.Y) ? "us_only"
        : !_field.OnPlatform(_us.X, _us.Y) && _field.OnPlatform(_them.X, _them.Y) ? "them_only"
        : _field.OnPlatform(_us.X, _us.Y) && _field.OnPlatform(_them.X, _them.Y) ? "both_on" : "both_off";

    private void UpdateScoreClock(double d)
    {
        var phase = ScoreClockPhase();
        if (phase != _scorePhase)
        {
            _scorePhase = phase;
            _scorePhaseT = 0;
            return;
        }
        if (phase is "us_only" or "them_only")
        {
            _scorePhaseT += d;
            while (_scorePhaseT >= 10)
            {
                _scorePhaseT -= 10;
                var r = phase == "us_only" ? _us : _them;
                Gain(r, 1, "clock");
                LogScore(r, $"[score] 登台/掉台读秒: {r.Name} +1 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})",
                    EventKind.ScoreClock, new { points = 1, phase });
            }
        }
        else
        {
            _scorePhaseT = 0;
        }
    }

    private void UpdateInactivity(double d)
    {
        foreach (var r in new[] { _us, _them })
        {
            var st = r.Fsm;
            var exempt = !st.Armed
                || st.State is FsmState.WaitStart or FsmState.MountRing or FsmState.Recover or FsmState.Finished
                || !_physics.OnStage(r);
            if (exempt)
            {
                st.InactiveT = 0;
                st.InactiveWarned = false;
                continue;
            }
            var moving = Js.Hypot(r.Vx, r.Vy) > 0.05 || Math.Abs(r.W) > 0.15;
            if (moving)
            {
                st.InactiveT = 0;
                st.InactiveWarned = false;
                continue;
            }
            st.InactiveT += d;
            if (st.InactiveT >= 10 && !st.InactiveWarned)
            {
                st.InactiveWarned = true;
                OppGain(r, 1, "inactivity");
                _events.Emit(EventKind.Inactivity, r,
                    $"[score] 消极比赛超过10秒, 对方 +1 ({Js.Num(_scoreUs)}:{Js.Num(_scoreThem)})", "warn",
                    new { role = r.Role, points = 1 });
            }
        }
    }

    // ---------- observations ----------

    /// <summary>Builds the observation for one robot (the <c>obs</c> of decide(obs)).</summary>
    public Observation BuildObservation(RobotRuntime r)
    {
        _requestIdCounter++;
        var other = r.IsUs ? _them : _us;
        var cameraRuntime = r.IsUs ? _cameraUs : _cameraThem;
        var camera = cameraRuntime?.CurrentFrame(r.Fsm.SimT);
        var cameraMount = cameraRuntime?.Config.ToMountView();
        var localMotion = r.IsUs ? _localMotionUs?.BuildView() : _localMotionThem?.BuildView();
        var isRealistic = string.Equals(r.Vehicle.ObservationMode, ObservationModes.Realistic, StringComparison.Ordinal);

        if (isRealistic)
        {
            return new Observation
            {
                RequestId = _requestIdCounter,
                Tick = TickIndex,
                T = r.Fsm.SimT,
                Role = r.Role,
                Timer = r.Fsm.Timer,
                Scores = Scores,
                ObservationMode = ObservationModes.Realistic,
                Robot = new RobotView
                {
                    Vehicle = r.Vehicle,
                },
                Sensors = ToLegacySensors(r.Sens),
                RawSensors = new Dictionary<string, double>(r.RawSens),
                SensorLayout = r.Vehicle.Sensors,
                Perception = BuildPerception(),
                Opponent = null,
                Objects = null,
                Camera = camera,
                CameraMount = cameraMount,
                LocalMotion = localMotion,
            };
        }

        return new Observation
        {
            RequestId = _requestIdCounter,
            Tick = TickIndex,
            T = r.Fsm.SimT,
            Role = r.Role,
            Timer = r.Fsm.Timer,
            Scores = Scores,
            Robot = new RobotView
            {
                X = r.X,
                Y = r.Y,
                Th = r.Th,
                V = r.V,
                W = r.W,
                OnPlatform = _physics.OnStage(r),
                Hang = _physics.HangOn(r),
                State = FsmStateNames.ToWire(r.Fsm.State),
                Action = r.Fsm.Action,
                Vehicle = r.Vehicle,
            },
            Sensors = ToLegacySensors(r.Sens),
            RawSensors = new Dictionary<string, double>(r.RawSens),
            SensorLayout = r.Vehicle.Sensors,
            Perception = BuildPerception(),
            Opponent = new OpponentView
            {
                X = other.X,
                Y = other.Y,
                Th = other.Th,
                OnPlatform = _physics.OnStage(other),
                State = FsmStateNames.ToWire(other.Fsm.State),
            },
            Objects = BuildObjectSet(),
            Camera = camera,
            CameraMount = cameraMount,
            LocalMotion = localMotion,
        };
    }

    internal static LegacySensors ToLegacySensors(Dictionary<string, double> sens) => new()
    {
        GrayFront = sens.GetValueOrDefault("gF"),
        GrayRear = sens.GetValueOrDefault("gB"),
        GrayLeft = sens.GetValueOrDefault("gL"),
        GrayRight = sens.GetValueOrDefault("gR"),
        ShovelUnderLeft = sens.GetValueOrDefault("uL"),
        ShovelUnderRight = sens.GetValueOrDefault("uR"),
        ShovelFrontLeft = sens.GetValueOrDefault("sFL"),
        ShovelFrontRight = sens.GetValueOrDefault("sFR"),
        DiagLeftFront = sens.GetValueOrDefault("dLF"),
        DiagRightFront = sens.GetValueOrDefault("dRF"),
        DiagLeftRear = sens.GetValueOrDefault("dLB"),
        DiagRightRear = sens.GetValueOrDefault("dRB"),
        Front = sens.GetValueOrDefault("f"),
        Rear = sens.GetValueOrDefault("r"),
    };

    private Perception BuildPerception() => new()
    {
        FieldGray = _field.GetFieldGrayInfo(),
        Vision = BuildVisionInfo(),
    };

    /// <summary>
    /// Vision metadata: the default classifyRate stub keeps its legacy
    /// "default" shape (bit-compatibility); the injected replay adapter reports
    /// the visionReplay mode plus its consumption registry; the live bridge reports
    /// its own mode (it never uses the classifyRate stub parameters).
    /// </summary>
    private VisionInfo BuildVisionInfo()
    {
        if (_vision is VisionReplayAdapter replay)
        {
            return new VisionInfo
            {
                Mode = VisionReplayAdapter.ModeName,
                External = replay.BuildExternalSnapshot(),
            };
        }
        if (_vision is LiveVisionBridge)
        {
            return new VisionInfo { Mode = LiveVisionBridge.ModeName };
        }
        return new VisionInfo
        {
            Mode = "default",
            ClassifyRate = _params.ClassifyRate,
        };
    }

    private ObjectSet BuildObjectSet()
    {
        var buffs = new List<EnergyBlockView>();
        var debuffs = new List<EnergyBlockView>();
        EnergyBlockView View(BlockRuntime b) => new()
        {
            X = b.X,
            Y = b.Y,
            OnPlatform = _field.OnPlatform(b.X, b.Y),
            Out = b.Out,
            LastTouch = b.LastContactRole,
        };
        foreach (var b in _blocks)
        {
            if (b.Kind == BlockKind.Buff)
            {
                buffs.Add(View(b));
            }
            else
            {
                debuffs.Add(View(b));
            }
        }
        // Debuff keeps "first debuff" semantics for older consumers; Debuffs
        // (2026-10-04) exposes every debuff block in block index order.
        return new ObjectSet { Buffs = buffs, Debuff = debuffs.FirstOrDefault(), Debuffs = debuffs };
    }

    // ---------- snapshots ----------

    /// <summary>Commits one immutable snapshot: events since the last commit plus the reward delta.</summary>
    public Snapshot CommitSnapshot()
    {
        var newEvents = _events.Events
            .Where(e => e.Seq > _lastCommittedSeq)
            .Select(e => e.ToProtocolEvent())
            .ToList();
        _lastCommittedSeq = _events.Events.Count == 0 ? 0 : _events.Events[^1].Seq;
        var snapshot = BuildSnapshot(newEvents,
            new Scores { Us = _scoreUs - _lastRewardUs, Them = _scoreThem - _lastRewardThem });
        _lastRewardUs = _scoreUs;
        _lastRewardThem = _scoreThem;
        return snapshot;
    }

    /// <summary>Builds a snapshot of the current state without committing event bookkeeping.</summary>
    public Snapshot BuildSnapshot(List<Event>? events = null, Scores? reward = null) => new()
    {
        Tick = TickIndex,
        T = Math.Max(_us.Fsm.SimT, _them.Fsm.SimT),
        Timer = _matchTimer,
        Phase = _phase switch
        {
            MatchControlPhase.Prep or MatchControlPhase.Ready => MatchPhase.Prep,
            MatchControlPhase.Running => MatchPhase.Run,
            MatchControlPhase.Paused => MatchPhase.Run,
            _ => MatchPhase.Done,
        },
        Paused = _paused,
        Done = Done,
        DoneReason = Done ? (_us.Fsm.DoneReason.Length > 0 ? _us.Fsm.DoneReason : _them.Fsm.DoneReason) : null,
        Scores = Scores,
        RestartPenalties = RestartPenalties,
        Robots = new Dictionary<string, RobotState>
        {
            [RoleNames.Us] = ToRobotState(_us),
            [RoleNames.Them] = ToRobotState(_them),
        },
        Sensors = new Dictionary<string, LegacySensors>
        {
            [RoleNames.Us] = ToLegacySensors(_us.Sens),
            [RoleNames.Them] = ToLegacySensors(_them.Sens),
        },
        RawSensors = new Dictionary<string, Dictionary<string, double>>
        {
            [RoleNames.Us] = new Dictionary<string, double>(_us.RawSens),
            [RoleNames.Them] = new Dictionary<string, double>(_them.RawSens),
        },
        SensorLayout = new Dictionary<string, SensorProfile>
        {
            [RoleNames.Us] = _us.Vehicle.Sensors!,
            [RoleNames.Them] = _them.Vehicle.Sensors!,
        },
        Perception = BuildPerception(),
        Objects = BuildObjectSet(),
        PhysicsPoses = _physics.BuildPhysicsPoses(),
        CameraFrames = BuildSnapshotCameraFrames(),
        LocalMotions = BuildSnapshotLocalMotions(),
        Events = events,
        Reward = reward,
        ScoreBreakdown = new Dictionary<string, Dictionary<string, double>>
        {
            [RoleNames.Us] = new Dictionary<string, double>(_breakdownUs),
            [RoleNames.Them] = new Dictionary<string, double>(_breakdownThem),
        },
        ScoreClockPhase = _scorePhase is "us_only" or "them_only" ? _scorePhase : null,
        ScoreClockSeconds = _scorePhaseT,
    };

    private RobotState ToRobotState(RobotRuntime r) => new()
    {
        X = r.X,
        Y = r.Y,
        Th = r.Th,
        V = r.V,
        W = r.W,
        Vx = r.Vx,
        Vy = r.Vy,
        Speed = Js.Hypot(r.Vx, r.Vy),
        Omega = r.Omega,
        Pitch = r.Pitch,
        Roll = r.Roll,
        ZG = r.ZG,
        IsStalled = r.IsStalled,
        WedgedFront = r.WedgedFront,
        FrontLoad = r.FrontLoad,
        OnPlatform = _physics.OnStage(r),
        Hang = _physics.HangOn(r),
        State = FsmStateNames.ToWire(r.Fsm.State),
        Action = r.Fsm.Action,
        Armed = r.Fsm.Armed,
        Manual = r.Fsm.Manual,
        Timer = r.Fsm.Timer,
        Vehicle = r.Vehicle,
    };

    // ---------- replay recording ----------

    private void RecordCommand(string command) => _pendingCommands.Add(command);

    private void RecordReplayTick(Dictionary<RobotRuntime, RobotAction?> acts)
    {
        var actions = new Dictionary<string, RobotAction>();
        foreach (var (r, act) in acts)
        {
            if (act is { IsFinite: true } action)
            {
                var clamped = action.ClampTo(r.Vehicle);
                var normalizedNote = RobotAction.NormalizeNote(clamped.Note);
                actions[r.IsUs ? RoleNames.Us : RoleNames.Them] = normalizedNote == clamped.Note
                    ? clamped
                    : clamped with { Note = normalizedNote };
            }
        }
        List<string>? commands = null;
        if (_pendingCommands.Count > 0)
        {
            commands = new List<string>(_pendingCommands);
            _pendingCommands.Clear();
        }
        if (actions.Count > 0 || commands is not null)
        {
            _replayTicks.Add(new ReplayTick { Tick = TickIndex + 1, T = _us.Fsm.SimT, Actions = actions, Commands = commands });
        }
    }

    /// <summary>Builds the replay header for the match run so far (accepted actions/commands by tick).</summary>
    public ReplayHeader BuildReplayHeader() => new()
    {
        RulesetId = _scenario.Id,
        Seed = _scenario.Seed,
        CoreVersion = CoreVersion,
        VisionMode = _vision switch
        {
            VisionReplayAdapter => VisionReplayAdapter.ModeName,
            // live 桥场次: 帧到达依赖外部时序, 普通 replay 录制/复现对其无效
            // (由 MatchEngineHost.EnsureRecordable 拒绝并指路 sidecar 证据包)。
            LiveVisionBridge => LiveVisionBridge.ModeName,
            _ => "default",
        },
        VisionEvidenceId = _vision is VisionReplayAdapter evidence ? evidence.EvidenceId : null,
        VisionEvidenceSha256 = _vision is VisionReplayAdapter sha ? sha.EvidenceSha256 : null,
        PhysicsBackend = _physics.BackendId == PhysicsSpec.Mujoco ? _physics.BackendId : null,
        PhysicsEngineVersion = _physics.BackendId == PhysicsSpec.Mujoco ? _physics.EngineVersion : null,
        PhysicsModelSha256 = _physics.BackendId == PhysicsSpec.Mujoco ? _physics.ModelSha256 : null,
        ObservationModes = BuildHeaderObservationModes(),
        DomainRandomization = DomainRandomization,
        Parameters = _scenario.Parameters is null ? null : new Dictionary<string, double>(_scenario.Parameters),
        Vehicles = new Dictionary<string, VehicleProfile>
        {
            [RoleNames.Us] = _us.Vehicle,
            [RoleNames.Them] = _them.Vehicle,
        },
        FieldGray = new FieldGrayRef
        {
            Id = _field.GetFieldGrayInfo().Id ?? "hand_drawn",
            Mode = _field.GetFieldGrayInfo().Mode,
        },
        Ticks = new List<ReplayTick>(_replayTicks),
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Runs the match to completion headlessly: arm both robots and tick until done or max ticks.</summary>
    public List<Snapshot> RunToEnd(int maxTicks = 10_000)
    {
        Arm();
        var snapshots = new List<Snapshot>();
        while (!Done && snapshots.Count < maxTicks)
        {
            snapshots.Add(Tick());
        }
        return snapshots;
    }

    private Dictionary<string, CameraFrame>? BuildSnapshotCameraFrames()
    {
        if (_cameraUs is null && _cameraThem is null)
        {
            return null;
        }
        var map = new Dictionary<string, CameraFrame>();
        if (_cameraUs is not null)
        {
            map[RoleNames.Us] = _cameraUs.CurrentFrame(_us.Fsm.SimT);
        }
        if (_cameraThem is not null)
        {
            map[RoleNames.Them] = _cameraThem.CurrentFrame(_them.Fsm.SimT);
        }
        return map;
    }

    private Dictionary<string, LocalMotionView>? BuildSnapshotLocalMotions()
    {
        if (_localMotionUs is null && _localMotionThem is null)
        {
            return null;
        }
        var map = new Dictionary<string, LocalMotionView>();
        if (_localMotionUs is not null)
        {
            map[RoleNames.Us] = _localMotionUs.BuildView();
        }
        if (_localMotionThem is not null)
        {
            map[RoleNames.Them] = _localMotionThem.BuildView();
        }
        return map;
    }

    private Dictionary<string, string>? BuildHeaderObservationModes()
    {
        var usMode = _us.Vehicle.ObservationMode ?? ObservationModes.Privileged;
        var themMode = _them.Vehicle.ObservationMode ?? ObservationModes.Privileged;
        if (usMode == ObservationModes.Privileged && themMode == ObservationModes.Privileged)
        {
            return null;
        }
        return new Dictionary<string, string>
        {
            [RoleNames.Us] = usMode,
            [RoleNames.Them] = themMode,
        };
    }
}
