using Sim.Cli;
using Sim.Core;
using Sim.GodotShell;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// 包 2 阶段 C3 测试：桌面一键确定性推演进回放（DesktopFastReplay）：
/// - 资格门禁：放行内置/陪练/外部全赛程/visionReplay，明确拒绝 external_exhibition、
///   liveBridge、liveProcess 以及编辑/复盘/运行中状态；
/// - 确定性推演：内置档与真实外部 Python 策略（含 note）均可生成标准 ReplayFile，
///   可被 MatchSession.LoadReplay、ParityCheck.Verify 与 Sim.Cli replay-check 逐位复现。
/// </summary>
[Collection("cli-console")]
public class Pack2FastReplayTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "controllers", "example_controller.py")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void Eligibility_AllowsBuiltInSparringAndFullMatchExternal()
    {
        var baseSettings = DesktopSettings.Default with
        {
            UsController = new ControllerProfile { Mode = ControllerModes.External, Command = "python bot.py" },
            ThemController = new ControllerProfile { Mode = ControllerModes.Aggressor },
            Vision = new VisionSettings { Source = VisionSources.ClassifyRate },
        };
        var assignment = ControllerWiring.Resolve(null, baseSettings.UsController, baseSettings.ThemController);
        var ok = DesktopFastReplay.CheckEligibility(baseSettings, assignment,
            editorActive: false, realReviewOpen: false, alreadyRunning: false);
        Assert.True(ok.Allowed);
        Assert.Null(ok.Reason);

        var replayVision = baseSettings with
        {
            Vision = new VisionSettings { Source = VisionSources.VisionReplay, EvidencePath = "vision/evidence-mini" },
        };
        var okReplayVision = DesktopFastReplay.CheckEligibility(replayVision, assignment,
            editorActive: false, realReviewOpen: false, alreadyRunning: false);
        Assert.True(okReplayVision.Allowed);
    }

    [Theory]
    [InlineData(VisionSources.LiveBridge)]
    [InlineData(VisionSources.LiveProcess)]
    public void Eligibility_RejectsLiveVisionSources(string visionSource)
    {
        var settings = DesktopSettings.Default with
        {
            Vision = new VisionSettings { Source = visionSource },
        };
        var res = DesktopFastReplay.CheckEligibility(settings, ControllerAssignment.BuiltIn,
            editorActive: false, realReviewOpen: false, alreadyRunning: false);
        Assert.False(res.Allowed);
        Assert.Contains("liveBridge", res.Reason);
    }

    [Fact]
    public void Eligibility_RejectsExternalExhibitionAndBusyOrModalStates()
    {
        var exSettings = DesktopSettings.Default with
        {
            UsController = new ControllerProfile
            {
                Mode = ControllerModes.ExternalExhibition,
                Command = "python rl.py",
                TimeoutMs = 5000,
            },
        };
        var mjScenario = new Scenario
        {
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV1 },
            Blocks = OfficialLayout.Blocks,
        };
        var exAssign = ControllerWiring.Resolve(mjScenario, exSettings.UsController, exSettings.ThemController);
        var exRes = DesktopFastReplay.CheckEligibility(exSettings, exAssign, false, false, false);
        Assert.False(exRes.Allowed);
        Assert.Contains("RL 展演", exRes.Reason);

        Assert.False(DesktopFastReplay.CheckEligibility(DesktopSettings.Default, ControllerAssignment.BuiltIn, true, false, false).Allowed);
        Assert.False(DesktopFastReplay.CheckEligibility(DesktopSettings.Default, ControllerAssignment.BuiltIn, false, true, false).Allowed);
        Assert.False(DesktopFastReplay.CheckEligibility(DesktopSettings.Default, ControllerAssignment.BuiltIn, false, false, true).Allowed);
    }

    [Fact]
    public void RunDeterministic_BuiltInSparring_LoadsIntoMatchSessionAndPassesParityAndSave()
    {
        var scenario = new Scenario
        {
            Seed = 42,
            Field = FieldParams.Default with { MatchDuration = 15 },
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = new() { Controller = VehicleControllers.Rusher },
                [RoleNames.Them] = new() { Controller = VehicleControllers.Guardian },
            },
        };

        var outcome = DesktopFastReplay.RunDeterministic(scenario, ControllerAssignment.BuiltIn);
        Assert.Equal(0, outcome.UsFaults);
        Assert.Equal(0, outcome.ThemFaults);
        Assert.True(outcome.Replay.Ticks > 0);
        Assert.True(ParityCheck.Verify(outcome.Replay).Pass);

        using var session = new MatchSession(scenario);
        session.LoadReplay(outcome.Replay);
        Assert.Equal(SessionMode.Replay, session.Mode);
        Assert.Equal(outcome.Replay.Ticks, session.ReplayCache.Count);

        var tempFile = Path.Combine(Path.GetTempPath(), $"wushu-fast-replay-{Guid.NewGuid():N}.json");
        try
        {
            DesktopFastReplay.SaveReplayAtomic(outcome.Replay, tempFile);
            Assert.True(File.Exists(tempFile));

            var origOut = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);
            try
            {
                var exit = Program.Main(["replay-check", tempFile]);
                Assert.Equal(0, exit);
                Assert.Contains("PASS:", sw.ToString());
            }
            finally
            {
                Console.SetOut(origOut);
            }
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void RunDeterministic_ExternalPythonController_PreservesNoteAndPassesParity()
    {
        var repoRoot = RepoRoot();
        var scenario = new Scenario
        {
            Seed = 42,
            Field = FieldParams.Default with { MatchDuration = 6 },
            Blocks = OfficialLayout.Blocks,
        };
        var usProfile = new ControllerProfile
        {
            Mode = ControllerModes.External,
            Command = "python -X utf8 controllers/example_controller.py",
            TimeoutMs = 1500,
        };
        var assignment = ControllerWiring.Resolve(scenario, usProfile, new ControllerProfile());

        var outcome = DesktopFastReplay.RunDeterministic(scenario, assignment, repoRoot: repoRoot);
        Assert.Equal(0, outcome.UsFaults);
        Assert.Equal(0, outcome.ThemFaults);
        Assert.True(outcome.Replay.Ticks > 0);
        Assert.Contains(outcome.Replay.Header.Ticks,
            t => t.Actions.TryGetValue(RoleNames.Us, out var act) && !string.IsNullOrWhiteSpace(act.Note));
        Assert.True(ParityCheck.Verify(outcome.Replay).Pass);
    }
}
