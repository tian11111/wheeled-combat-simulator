using Sim.Cli;
using Sim.Core;
using Sim.GodotShell;
using Sim.Hosting;
using Sim.Protocol;
using Xunit.Abstractions;

namespace Sim.Tests;

/// <summary>
/// 包 2 阶段 B 测试：
/// - 3 档纯 C# 陪练（aggressor / rusher / guardian）协议校验、builtin 逐位不变、行为区分度；
/// - CLI --builtin-us / --builtin-them 透传与冲突退出 2；
/// - 桌面控制器装配/文案与 4 套非对称场景模板校验冒烟。
/// </summary>
[Collection("cli-console")]
public class Pack2SparringTests(ITestOutputHelper output)
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine([dir.FullName, .. parts])))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine([dir!.FullName, .. parts]);
    }

    private static Scenario OfficialWithControllers(string? usController, string? themController, long seed = 42)
        => new()
        {
            Seed = seed,
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = new() { Controller = usController },
                [RoleNames.Them] = new() { Controller = themController },
            },
        };

    [Theory]
    [InlineData(VehicleControllers.BuiltIn)]
    [InlineData(VehicleControllers.Mbri)]
    [InlineData(VehicleControllers.Aggressor)]
    [InlineData(VehicleControllers.Rusher)]
    [InlineData(VehicleControllers.Guardian)]
    public void VehicleProfile_AcceptsAllKnownBuiltInControllers(string controller)
    {
        var profile = new VehicleProfile { Controller = controller };
        Assert.Empty(profile.Validate());
    }

    [Fact]
    public void VehicleProfile_RejectsUnknownController()
    {
        var profile = new VehicleProfile { Controller = "berserker" };
        Assert.NotEmpty(profile.Validate());
    }

    [Fact]
    public void BuiltInNullAndExplicitBuiltIn_AreBitIdentical()
    {
        using var nullEngine = new MatchEngine(OfficialWithControllers(null, null, 42));
        using var explicitEngine = new MatchEngine(OfficialWithControllers(VehicleControllers.BuiltIn, VehicleControllers.BuiltIn, 42));
        nullEngine.RunToEnd();
        explicitEngine.RunToEnd();
        Assert.Equal(nullEngine.Scores, explicitEngine.Scores);
        Assert.Equal(
            nullEngine.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Msg}"),
            explicitEngine.Events.Events.Select(e => $"{e.Seq}|{e.Tick}|{e.Kind}|{e.Msg}"));
    }

    [Fact]
    public void ThreeSparringStyles_DifferMateriallyFromDefaultAndEachOther()
    {
        var styles = new[]
        {
            VehicleControllers.BuiltIn,
            VehicleControllers.Aggressor,
            VehicleControllers.Rusher,
            VehicleControllers.Guardian,
        };
        var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var style in styles)
        {
            var scores = new List<string>();
            var attackTicks = 0;
            var scoreBlockTicks = 0;
            var usDrops = 0;
            foreach (var seed in new[] { 42L, 1L, 2L, 3L })
            {
                using var engine = new MatchEngine(OfficialWithControllers(style, null, seed));
                var snaps = engine.RunToEnd();
                attackTicks += snaps.Count(s => s.Robots[RoleNames.Us].State == "ATTACK");
                scoreBlockTicks += snaps.Count(s => s.Robots[RoleNames.Us].State == "SCORE_BLOCK");
                usDrops += engine.Events.Events.Count(e => e.Kind == EventKind.Drop && e.Robot.Role == RoleNames.Us);
                scores.Add($"{engine.Scores.Us}:{engine.Scores.Them}");
            }
            var summary = $"scores=[{string.Join(",", scores)}] attackTicks={attackTicks} scoreBlockTicks={scoreBlockTicks} usDrops={usDrops}";
            output.WriteLine($"{style,-10} => {summary}");
            signatures[style] = summary;
        }

        // 4 种内置风格在相同 4 个 seed 下的轨迹/行为画像必须两两不同
        Assert.Equal(styles.Length, signatures.Values.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void DesktopSettings_And_ControllerWiring_SupportAllThreeSparringModes()
    {
        foreach (var mode in new[] { ControllerModes.Aggressor, ControllerModes.Rusher, ControllerModes.Guardian })
        {
            var settings = DesktopSettings.Default with
            {
                UsController = new ControllerProfile { Mode = mode },
                ThemController = new ControllerProfile { Mode = ControllerModes.Guardian },
            };
            Assert.Empty(settings.Validate());

            var baseScenario = OfficialWithControllers(null, null);
            var applied = settings.ApplyControllerSelection(baseScenario);
            Assert.Equal(mode, applied.Vehicles[RoleNames.Us].Controller);
            Assert.Equal(ControllerModes.Guardian, applied.Vehicles[RoleNames.Them].Controller);

            var resolved = ControllerWiring.Resolve(applied, settings.UsController, settings.ThemController);
            Assert.Null(resolved.Notice);
            Assert.Equal(mode, resolved.Us.Mode);
            Assert.Equal(ControllerModes.Guardian, resolved.Them.Mode);
            Assert.False(resolved.Exhibition);
            Assert.Contains("陪练", ControllerWiring.DescribeSource(resolved.Us));
        }

        // 桌面保持默认 builtin 时，HUD 来源应回落显示场景自带的 vehicles[].controller
        Assert.Equal("陪练·极速清块",
            ControllerWiring.DescribeSource(new ControllerProfile(), VehicleControllers.Rusher));
        Assert.Equal("陪练·激进推人",
            ControllerWiring.DescribeSource(new ControllerProfile(), VehicleControllers.Aggressor));
        Assert.Equal("内置 MBri",
            ControllerWiring.DescribeSource(new ControllerProfile(), VehicleControllers.Mbri));
        // 桌面显式覆写或外部进程优先级高于场景自带控制器
        Assert.Equal("陪练·稳健守台",
            ControllerWiring.DescribeSource(new ControllerProfile { Mode = ControllerModes.Guardian }, VehicleControllers.Rusher));
        Assert.Equal("外部进程 · bot.py",
            ControllerWiring.DescribeSource(new ControllerProfile { Mode = ControllerModes.External, Command = "python bot.py" }, VehicleControllers.Rusher));
    }

    [Fact]
    public void CliBuiltinOverrides_ValidateAndRejectConflictWithExternalController()
    {
        Assert.Null(Program.ValidateBuiltinOverrides("aggressor", "guardian", null, null));
        Assert.NotNull(Program.ValidateBuiltinOverrides("unknown", null, null, null));
        Assert.NotNull(Program.ValidateBuiltinOverrides("aggressor", null, "python bot.py", null));
        Assert.NotNull(Program.ValidateBuiltinOverrides(null, "rusher", null, "python bot.py"));
        // 显式指定 builtin 默认档时与外部控制器不冲突（仍由外部进程接管）
        Assert.Null(Program.ValidateBuiltinOverrides("builtin", null, "python bot.py", null));

        var overridden = Program.ApplyBuiltinOverrides(OfficialWithControllers(null, null), "aggressor", "rusher");
        Assert.Equal(VehicleControllers.Aggressor, overridden.Vehicles[RoleNames.Us].Controller);
        Assert.Equal(VehicleControllers.Rusher, overridden.Vehicles[RoleNames.Them].Controller);

        var resetToDefault = Program.ApplyBuiltinOverrides(overridden, "builtin", "builtin");
        Assert.Null(resetToDefault.Vehicles[RoleNames.Us].Controller);
        Assert.Null(resetToDefault.Vehicles[RoleNames.Them].Controller);
    }

    [Fact]
    public void CliMatchAndBatch_RejectConflictingBuiltinAndExternalWithExitCode2()
    {
        var origErr = Console.Error;
        using var err = new StringWriter();
        Console.SetError(err);
        try
        {
            var matchExit = Program.Main([
                "match", "--seed", "1", "--duration", "5",
                "--builtin-us", "aggressor", "--controller-us", "python dummy.py",
            ]);
            Assert.Equal(2, matchExit);

            var batchExit = Program.Main([
                "batch", "--seed", "1", "--duration", "5",
                "--builtin-them", "guardian", "--controller-them", "python dummy.py",
            ]);
            Assert.Equal(2, batchExit);
        }
        finally
        {
            Console.SetError(origErr);
        }
    }

    [Theory]
    [InlineData("heavy-rammer-them.json")]
    [InlineData("agile-rusher-them.json")]
    [InlineData("debuff-minefield.json")]
    [InlineData("rotated-guardian-them.json")]
    public void SparringScenarioTemplates_ValidateAndSmokeRun(string fileName)
    {
        var path = RepoFile("scenarios", "sparring", fileName);
        var scenario = ProtocolJson.Deserialize<Scenario>(File.ReadAllText(path));
        Assert.Empty(scenario.Validate());

        using var engine = MatchEngineHost.Create(scenario with { Field = scenario.Field with { MatchDuration = 10 } });
        var snaps = engine.RunToEnd();
        Assert.True(snaps.Count > 0);

        if (OperatingSystem.IsWindows() && fileName == "debuff-minefield.json")
        {
            // 6 块干扰阵在 MuJoCo v2 下同样可创建与运行（验证 R3 + R6 联动）
            var mjScenario = scenario with
            {
                Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
                Field = scenario.Field with { MatchDuration = 2 },
            };
            using var mjEngine = MatchEngineHost.Create(mjScenario);
            var mjSnaps = mjEngine.RunToEnd();
            Assert.Equal(6, mjSnaps[^1].PhysicsPoses!.Buffs.Count + mjSnaps[^1].PhysicsPoses!.Debuffs.Count);
        }
    }
}
