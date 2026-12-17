using Sim.GodotShell;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// 桌面控制器来源装配（纯逻辑，无 Godot/无引擎/无进程）:
/// - external = 通用外部全赛程（Manual），legacy 与 mujoco 场景、我方与对手完全对称可用；
/// - external_exhibition = 我方专属 MuJoCo SCORE_BLOCK RL 展演，legacy 场景明确拒绝并回退内置 FSM；
/// - 应用时双方对称预检结论按"确定性失败单边回退 / 超时保留告警 / 旧 ../ 相对路径迁移提示"分流；
/// - HUD 来源名的命令解析。
/// </summary>
public class ControllerWiringTests
{
    private static Scenario LegacyScenario() => Samples.Scenario();

    private static Scenario MujocoScenario() => Samples.Scenario() with
    {
        Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
    };

    private static ControllerProfile External(string command = "python controllers/example_controller.py")
        => new() { Mode = ControllerModes.External, Command = command, TimeoutMs = 1000 };

    private static ControllerProfile Exhibition(string command = "py -3.12 -X utf8 tools/rl-bridge/rl_desktop_runner.py --checkpoint x.zip")
        => new() { Mode = ControllerModes.ExternalExhibition, Command = command, TimeoutMs = 5000 };

    private static ControllerProfile BuiltIn() => new();

    private static ControllerPreflightResult Failed(string kind, string message = "boom")
        => new(false, message) { FailureKind = kind };

    [Fact]
    public void BuiltInDefaults_AreNotAnExhibition()
    {
        var assignment = ControllerWiring.Resolve(MujocoScenario(), BuiltIn(), BuiltIn());

        Assert.Equal(ControllerModes.BuiltIn, assignment.Us.Mode);
        Assert.Equal(ControllerModes.BuiltIn, assignment.Them.Mode);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);
    }

    [Fact]
    public void LegacyScenario_AllowsFullMatchExternalUs_WithoutExhibition()
    {
        var us = External("python controllers/example_controller.py");
        var assignment = ControllerWiring.Resolve(LegacyScenario(), us, BuiltIn());

        Assert.Equal(ControllerModes.External, assignment.Us.Mode);
        Assert.Equal("python controllers/example_controller.py", assignment.Us.Command);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);
        Assert.Null(assignment.UsNotice);
    }

    [Fact]
    public void LegacyScenario_RejectsExternalExhibitionUs_AndSaysWhy()
    {
        var assignment = ControllerWiring.Resolve(LegacyScenario(), Exhibition(), BuiltIn());

        // physics.backend 未写 = legacy 引擎: RL 展演被拒绝, 本场回退内置 FSM。
        Assert.Equal(ControllerModes.BuiltIn, assignment.Us.Mode);
        Assert.False(assignment.Exhibition);
        Assert.NotNull(assignment.Notice);
        Assert.True(assignment.Notice!.IsRejection);
        Assert.Equal(ControllerNoticeKinds.Rejected, assignment.Notice.Kind);
        Assert.Contains("mujoco", assignment.Notice.Message);
        Assert.Contains("physics.backend", assignment.Notice.Message);
        Assert.Equal(ControllerWiring.RequiresMujocoScenario, assignment.Notice.Message);
    }

    [Fact]
    public void LegacyScenario_AllowsExternalThem_AndRejectsExhibitionThem()
    {
        var them = External("python opponent.py");
        var assignment = ControllerWiring.Resolve(LegacyScenario(), BuiltIn(), them);

        Assert.Equal(ControllerModes.BuiltIn, assignment.Us.Mode);
        Assert.Equal(ControllerModes.External, assignment.Them.Mode);
        Assert.Equal("python opponent.py", assignment.Them.Command);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);

        var badThem = ControllerWiring.Resolve(MujocoScenario(), BuiltIn(), Exhibition());
        Assert.Equal(ControllerModes.BuiltIn, badThem.Them.Mode);
        Assert.NotNull(badThem.ThemNotice);
        Assert.True(badThem.ThemNotice!.IsRejection);
        Assert.Equal(ControllerWiring.ThemExhibitionUnsupported, badThem.ThemNotice.Message);
    }

    [Fact]
    public void MujocoScenario_KeepsExhibitionUs_AndEnablesExhibition()
    {
        var assignment = ControllerWiring.Resolve(MujocoScenario(), Exhibition(), BuiltIn());

        Assert.Equal(ControllerModes.ExternalExhibition, assignment.Us.Mode);
        Assert.True(assignment.Exhibition);
        Assert.Null(assignment.Notice);
    }

    [Fact]
    public void MujocoScenario_KeepsFullMatchExternalUs_WithoutExhibition()
    {
        var assignment = ControllerWiring.Resolve(MujocoScenario(), External(), BuiltIn());

        Assert.Equal(ControllerModes.External, assignment.Us.Mode);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);
    }

    [Fact]
    public void DeterministicPreflightFailure_FallsBackToBuiltIn_SymmetricallyPerSide()
    {
        foreach (var kind in new[] { ControllerPreflightKinds.Launch, ControllerPreflightKinds.Protocol })
        {
            var probe = Failed(kind, $"{kind} failed: 坏命令");
            var usFail = ControllerWiring.Resolve(MujocoScenario(), Exhibition(), External("python ok.py"), probe,
                new ControllerPreflightResult(true, "握手成功"));

            Assert.Equal(ControllerModes.BuiltIn, usFail.Us.Mode);
            Assert.Equal(ControllerModes.External, usFail.Them.Mode);
            Assert.False(usFail.Exhibition);
            Assert.NotNull(usFail.UsNotice);
            Assert.True(usFail.UsNotice!.IsRejection);
            Assert.Null(usFail.ThemNotice);
            Assert.Contains("坏命令", usFail.Notice!.Message);
            Assert.Contains("回退内置 FSM", usFail.Notice.Message);

            var themFail = ControllerWiring.Resolve(LegacyScenario(), External("python ok.py"), External("python bad.py"),
                new ControllerPreflightResult(true, "握手成功"), probe);

            Assert.Equal(ControllerModes.External, themFail.Us.Mode);
            Assert.Equal(ControllerModes.BuiltIn, themFail.Them.Mode);
            Assert.Null(themFail.UsNotice);
            Assert.NotNull(themFail.ThemNotice);
            Assert.True(themFail.ThemNotice!.IsRejection);
            Assert.Contains("对手", themFail.Notice!.Message);
        }
    }

    [Fact]
    public void PreflightTimeout_KeepsExternalButWarns()
    {
        // RL 桥先加载 checkpoint 再服务: 首帧可能慢于 TimeoutMs, 超时不等于坏命令。
        var probe = Failed(ControllerPreflightKinds.Timeout, "controller response timeout for requestId=1");
        var assignment = ControllerWiring.Resolve(MujocoScenario(), Exhibition(), BuiltIn(), probe);

        Assert.Equal(ControllerModes.ExternalExhibition, assignment.Us.Mode);
        Assert.True(assignment.Exhibition);
        Assert.NotNull(assignment.Notice);
        Assert.False(assignment.Notice!.IsRejection);
        Assert.Equal(ControllerNoticeKinds.Warning, assignment.Notice.Kind);
        Assert.Contains("timeout", assignment.Notice.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("5000", assignment.Notice.Message);
    }

    [Fact]
    public void PassedPreflight_KeepsExternalWithoutNotice_UnlessLegacyPathHintPresent()
    {
        var clean = ControllerWiring.Resolve(MujocoScenario(), Exhibition(), BuiltIn(),
            new ControllerPreflightResult(true, "握手成功 v=0 w=0"));

        Assert.Equal(ControllerModes.ExternalExhibition, clean.Us.Mode);
        Assert.True(clean.Exhibition);
        Assert.Null(clean.Notice);

        var withLegacyHint = ControllerWiring.Resolve(LegacyScenario(), External("../controllers/example_controller.py"), BuiltIn(),
            new ControllerPreflightResult(true, "握手成功")
            {
                LegacyPathNotice = "检测到旧版相对路径 '../controllers/example_controller.py'",
            });

        Assert.Equal(ControllerModes.External, withLegacyHint.Us.Mode);
        Assert.NotNull(withLegacyHint.Notice);
        Assert.False(withLegacyHint.Notice!.IsRejection);
        Assert.Equal(ControllerNoticeKinds.Warning, withLegacyHint.Notice.Kind);
        Assert.Contains("旧版相对路径", withLegacyHint.Notice.Message);
    }

    [Fact]
    public void PreflightIsIgnoredForLegacyExhibition_BecauseTheCommandIsNeverRun()
    {
        // legacy 展演拒绝优先于预检结论: 不启动进程也不看预检。
        var assignment = ControllerWiring.Resolve(LegacyScenario(), Exhibition(), BuiltIn(),
            new ControllerPreflightResult(true, "握手成功"));

        Assert.Equal(ControllerModes.BuiltIn, assignment.Us.Mode);
        Assert.Equal(ControllerWiring.RequiresMujocoScenario, assignment.Notice!.Message);
    }

    [Fact]
    public void ExternalWithoutCommand_IsTreatedAsBuiltIn()
    {
        var assignment = ControllerWiring.Resolve(MujocoScenario(),
            new ControllerProfile { Mode = ControllerModes.External, Command = "   " }, BuiltIn());

        Assert.Equal(ControllerModes.BuiltIn, assignment.Us.Mode);
        Assert.False(assignment.Exhibition);
        Assert.Null(assignment.Notice);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("python", "python")]
    [InlineData("py -3.12 -X utf8 tools/rl-bridge/rl_desktop_runner.py --checkpoint x.zip", "rl_desktop_runner.py")]
    [InlineData("\"C:/Program Files/Bot/bot.exe\" run --fast", "bot.exe")]
    [InlineData("C:\\tools\\bridge\\adapter.py --model m.zip", "adapter.py")]
    public void CommandName_ParsesTheProcessOrScriptIdentity(string command, string expected)
        => Assert.Equal(expected, ControllerWiring.CommandName(command));

    [Fact]
    public void DescribeSource_NamesTheProcessOrTheBuiltInFsm()
    {
        Assert.Equal("内置 FSM", ControllerWiring.DescribeSource(BuiltIn()));
        Assert.Equal("内置 FSM", ControllerWiring.DescribeSource(null));
        Assert.Equal("外部进程 · rl_desktop_runner.py",
            ControllerWiring.DescribeSource(Exhibition("py -3.12 -X utf8 tools/rl-bridge/rl_desktop_runner.py --checkpoint x.zip")));
        Assert.Equal("外部进程 · bot.exe",
            ControllerWiring.DescribeSource(External("\"C:/Program Files/Bot/bot.exe\" run")));
    }
}
