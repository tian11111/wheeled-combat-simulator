using System.Text.Json;
using Sim.Core;
using Sim.GodotShell;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// 包 1（桌面策略调试闭环与开箱卫生）端到端纯逻辑回归：
/// 1) 外部策略可选 note 字段解析/截断/空白折叠/回放保留与旧回放逐位兼容；
/// 2) 合法最小预检探测帧与仓库根路径/旧版 ../ 相对路径兼容解析；
/// 3) F3 3D 调试叠加层传感器坐标、速度向量与 HUD 通道数值表投影；
/// 4) fidelity.json.coreVersion 与 MatchEngine.CoreVersion 一致性门禁。
/// </summary>
public sealed class Pack1DebugLoopTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "fidelity.json")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    // ---------- 1. 外部控制器 note 解析、展示与回放兼容 ----------

    [Fact]
    public void TryParseActionLine_ParsesAndNormalizesOptionalNote()
    {
        var ok = ProtocolJson.TryParseActionLine(
            """{"v":0.8,"w":-0.4,"requestId":5,"note":"  追击增益块\n第2行  "}""",
            out var action, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal("追击增益块 第2行", action!.Note);

        var longNote = new string('A', RobotAction.MaxNoteLength + 25);
        Assert.True(ProtocolJson.TryParseActionLine(
            $"{{\"v\":0.5,\"w\":0,\"note\":\"{longNote}\"}}", out var truncated, out _));
        Assert.Equal(RobotAction.MaxNoteLength, truncated!.Note!.Length);

        // 空白 note 与非字符串 note 均视为无备注，绝不拒绝合法动作。
        Assert.True(ProtocolJson.TryParseActionLine("""{"v":0.5,"w":0,"note":"   "}""", out var blank, out _));
        Assert.Null(blank!.Note);
        Assert.True(ProtocolJson.TryParseActionLine("""{"v":0.5,"w":0,"note":42}""", out var nonString, out _));
        Assert.Null(nonString!.Note);

        // 缺省 null 不进入序列化 JSON，老回放线格式逐字节不变。
        Assert.DoesNotContain("\"note\"", ProtocolJson.Serialize(blank));
        Assert.Contains("\"note\":", ProtocolJson.Serialize(action));
    }

    [Fact]
    public void MatchEngine_DisplaysActionNote_PreservesInReplay_AndKeepsEventFingerprintsIdentical()
    {
        var scenario = Samples.Scenario();
        using var plainEngine = new MatchEngine(scenario);
        using var notedEngine = new MatchEngine(scenario);
        plainEngine.Arm();
        notedEngine.Arm();

        Snapshot? lastPlain = null;
        Snapshot? lastNoted = null;
        for (var i = 0; i < 10; i++)
        {
            var note = i < 5 ? "追击增益块" : "回中心";
            lastPlain = plainEngine.Tick(new RobotAction { V = 0.6, W = 0.2 }, null);
            lastNoted = notedEngine.Tick(new RobotAction { V = 0.6, W = 0.2, Note = note }, null);
        }

        Assert.Equal("外部策略 v=0.60 w=0.20", lastPlain!.Robots[RoleNames.Us].Action);
        Assert.Equal("外部策略 · 回中心 (v=0.60 w=0.20)", lastNoted!.Robots[RoleNames.Us].Action);

        // 事件流与比分必须逐位一致（note 纯展示元数据，不进入裁判事件指纹）。
        Assert.Equal(plainEngine.Scores, notedEngine.Scores);
        Assert.Equal(
            plainEngine.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}"),
            notedEngine.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}"));

        // 回放头序列化 → 反序列化 → 引擎重放，note 完整保留且行为逐位一致。
        var headerJson = ProtocolJson.Serialize(notedEngine.BuildReplayHeader());
        var roundTripped = ProtocolJson.Deserialize<ReplayHeader>(headerJson);
        Assert.Equal("追击增益块", roundTripped.Ticks[0].Actions[RoleNames.Us].Note);
        Assert.Equal("回中心", roundTripped.Ticks[^1].Actions[RoleNames.Us].Note);

        using var replayed = new MatchEngine(scenario);
        replayed.Arm();
        Snapshot? lastReplayed = null;
        foreach (var tick in roundTripped.Ticks)
        {
            tick.Actions.TryGetValue(RoleNames.Us, out var usAct);
            tick.Actions.TryGetValue(RoleNames.Them, out var themAct);
            lastReplayed = replayed.Tick(usAct, themAct);
        }
        Assert.Equal("外部策略 · 回中心 (v=0.60 w=0.20)", lastReplayed!.Robots[RoleNames.Us].Action);
        Assert.Equal(
            notedEngine.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}"),
            replayed.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Cls}|{e.Msg}"));
    }

    // ---------- 2. 预检合法探测帧与仓库根路径/旧 ../ 兼容 ----------

    [Fact]
    public void ControllerPreflight_ProbeObservation_IsSchemaValid_AndHasNoRlObservation()
    {
        var probe = ControllerPreflight.BuildProbeObservation(RoleNames.Them);

        Assert.Empty(probe.Validate());
        Assert.Equal(RoleNames.Them, probe.Role);
        Assert.NotNull(probe.Opponent);
        Assert.NotNull(probe.Sensors);
        Assert.NotNull(probe.Objects);
        Assert.Null(probe.RlObservation);
    }

    [Fact]
    public void DesktopPathResolver_ResolvesFileDirectoryAndSubprocessWorkingDirectory()
    {
        var root = RepoRoot();
        var godotDir = Path.Combine(root, "godot");

        // 视觉目录与文件在 CWD=godot/ 时应自动回退命中仓库根。
        var fixtureDir = DesktopPathResolver.ResolveDirectoryPath(
            "src/Sim.Tests/fixtures/mbri-vision-mini", godotDir, root);
        Assert.True(Directory.Exists(fixtureDir));

        var scenarioFile = DesktopPathResolver.ResolveFilePath(
            "scenarios/wushu-ring-2026.json", godotDir, root);
        Assert.True(File.Exists(scenarioFile));

        // 仓库根相对写法：WorkingDirectory 默认锚定到仓库根，无迁移提示。
        var wdModern = DesktopPathResolver.ResolveSubprocessWorkingDirectory(
            "python controllers/example_controller.py", root, godotDir, out var noticeModern);
        Assert.Equal(Path.GetFullPath(root), wdModern);
        Assert.Null(noticeModern);

        // 历史 ../ 相对写法（原 godot/ 基准）：自动兼容回退到 godot/ 并给出清晰迁移提示。
        var wdLegacy = DesktopPathResolver.ResolveSubprocessWorkingDirectory(
            "python ../controllers/example_controller.py", root, godotDir, out var noticeLegacy);
        Assert.Equal(Path.GetFullPath(godotDir), wdLegacy);
        Assert.NotNull(noticeLegacy);
        Assert.Contains("controllers/example_controller.py", noticeLegacy);
    }

    // ---------- 3. F3 3D 调试叠加层与 HUD 通道表投影 ----------

    [Fact]
    public void DebugOverlayProjection_ProjectsBothRobotsSensorsVelocityAndBbcode()
    {
        using var engine = new MatchEngine(Samples.Scenario());
        engine.Arm();
        Snapshot snap = engine.Tick();
        for (var i = 0; i < 5; i++)
        {
            snap = engine.Tick();
        }

        var overlay = DebugOverlayProjection.From(snap, engine.Scenario.Field.PlatformHeight);
        Assert.Equal(snap.Tick, overlay.Tick);
        Assert.NotNull(overlay.Us);
        Assert.NotNull(overlay.Them);
        Assert.Equal(snap.SensorLayout![RoleNames.Us].Channels.Count, overlay.Us!.Sensors.Count);

        // 验证至少包含点状灰度通道（RayEnd=null）与测距射线通道（RayEnd!=null）。
        Assert.Contains(overlay.Us.Sensors, s => s.Type == SensorType.Gray && s.RayEnd is null);
        Assert.Contains(overlay.Us.Sensors, s => s.RayEnd is not null);

        // 验证首个灰度探点世界坐标与 SensorSampler.SensorPoint 平面旋转公式同源。
        var usState = snap.Robots[RoleNames.Us];
        var firstGray = snap.SensorLayout[RoleNames.Us].Channels.First(c => c.Type == SensorType.Gray);
        var projectedGray = overlay.Us.Sensors.First(s => s.ChannelId == firstGray.Id);
        var expectedX = usState.X + Math.Cos(usState.Th) * firstGray.Forward - Math.Sin(usState.Th) * firstGray.Lateral;
        var expectedY = usState.Y + Math.Sin(usState.Th) * firstGray.Forward + Math.Cos(usState.Th) * firstGray.Lateral;
        Assert.Equal(expectedX, projectedGray.Origin.X, 6);
        Assert.Equal(expectedY, projectedGray.Origin.Z, 6);

        var bbcode = DebugOverlayProjection.FormatChannelTableBbcode(overlay);
        Assert.Contains("我方 BLUE", bbcode);
        Assert.Contains("对手 RED", bbcode);
        Assert.Contains($"{firstGray.Id}=", bbcode);
    }

    [Fact]
    public void ExampleController_PreflightsAndRunsFullMatchOnLegacyWithNote()
    {
        var root = RepoRoot();
        var profile = new ControllerProfile
        {
            Mode = ControllerModes.External,
            Command = "python -X utf8 controllers/example_controller.py",
            TimeoutMs = 3000,
        };

        var preflight = ControllerPreflight.Run(profile, RoleNames.Us, root);
        Assert.True(preflight.Ok, preflight.Message);
        Assert.Null(preflight.LegacyPathNotice);
        Assert.Contains("回中心", preflight.Message);

        var assignment = ControllerWiring.Resolve(Samples.Scenario(), profile, new ControllerProfile(), preflight);
        Assert.Equal(ControllerModes.External, assignment.Us.Mode);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);

        using var driver = new DesktopLiveDriver(
            Samples.Scenario(), assignment.Us, assignment.Them,
            exhibitionUs: assignment.Exhibition, repoRoot: root);
        driver.Start();
        driver.RequestArm();

        Snapshot? observed = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (driver.TryTakeLatest(out var snap)
                && snap.Robots.TryGetValue(RoleNames.Us, out var us)
                && us.Manual
                && us.Action is not null
                && us.Action.Contains("追击增益块", StringComparison.Ordinal))
            {
                observed = snap;
                break;
            }
            Thread.Sleep(25);
        }

        Assert.NotNull(observed);
        Assert.Contains("外部策略 · 追击增益块", observed!.Robots[RoleNames.Us].Action);
        Assert.Equal(0, driver.Status.UsController.Faults);
    }

    // ---------- 4. fidelity.json.coreVersion 与内核版本一致性门禁 ----------

    [Fact]
    public void FidelityManifest_CoreVersionMatchesMatchEngineCoreVersion()
    {
        var path = Path.Combine(RepoRoot(), "fidelity.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var declared = doc.RootElement.GetProperty("coreVersion").GetString();

        Assert.Equal(MatchEngine.CoreVersion, declared);
    }
}
