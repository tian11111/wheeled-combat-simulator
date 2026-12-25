using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// Regression coverage for block-off attribution.
///
/// The referee decides a block's last-contact role from the <em>distinct roles</em> at the
/// largest contact time, not from the number of contact records. The MuJoCo backend reports
/// one record per contact point without deduplicating geom pairs, so a single robot touching
/// a block with several geoms used to be labelled <c>"simultaneous"</c> and scored nothing —
/// which is exactly how the SCORE_BLOCK pilot lost real pushes in both blind rounds.
/// </summary>
public class BlockAttributionTests
{
    private static BlockRuntime MakeBlock(params (string Role, double T)[] contacts)
    {
        var block = new BlockRuntime { Name = "增益块", Kind = BlockKind.Buff };
        block.ContactThisStep.AddRange(contacts);
        return block;
    }

    private static string? RoleOf(params (string Role, double T)[] contacts)
    {
        var block = MakeBlock(contacts);
        PhysicsWorld.FinalizeBlockContacts(new List<BlockRuntime> { block });
        return block.LastContactRole;
    }

    [Fact]
    public void SingleContactRecord_KeepsItsRole()
    {
        Assert.Equal(RoleNames.Us, RoleOf((RoleNames.Us, 0.05)));
        Assert.Equal(RoleNames.Them, RoleOf((RoleNames.Them, 0.05)));
    }

    [Fact]
    public void SeveralRecordsFromOneRobot_AreAttributedToThatRobot()
    {
        // The defect: two or more records for a single robot at the same instant.
        Assert.Equal(RoleNames.Us, RoleOf(
            (RoleNames.Us, 0.03), (RoleNames.Us, 0.045), (RoleNames.Us, 0.05), (RoleNames.Us, 0.05)));
        Assert.Equal(RoleNames.Them, RoleOf(
            (RoleNames.Them, 0.05), (RoleNames.Them, 0.05), (RoleNames.Them, 0.05)));
        Assert.Equal(RoleNames.Us, RoleOf(
            (RoleNames.Us, 0.05), (RoleNames.Us, 0.05), (RoleNames.Us, 0.05), (RoleNames.Us, 0.05)));
    }

    [Fact]
    public void BothRobotsAtTheSameInstant_RemainSimultaneous()
    {
        Assert.Equal("simultaneous", RoleOf((RoleNames.Us, 0.05), (RoleNames.Them, 0.05)));
        Assert.Equal("simultaneous", RoleOf(
            (RoleNames.Us, 0.05), (RoleNames.Us, 0.05), (RoleNames.Them, 0.05)));
        Assert.Equal("simultaneous", RoleOf(
            (RoleNames.Them, 0.05), (RoleNames.Them, 0.05), (RoleNames.Us, 0.05), (RoleNames.Us, 0.05)));
    }

    [Fact]
    public void OnlyTheLargestContactTimeDecides_AnEarlierTieIsIgnored()
    {
        Assert.Equal(RoleNames.Us, RoleOf(
            (RoleNames.Us, 0.02), (RoleNames.Them, 0.02), (RoleNames.Us, 0.05)));
    }

    [Fact]
    public void EmptyContactSet_LeavesThePreviousRoleUntouched()
    {
        var block = MakeBlock();
        block.LastContactRole = RoleNames.Us;
        PhysicsWorld.FinalizeBlockContacts(new List<BlockRuntime> { block });
        Assert.Equal(RoleNames.Us, block.LastContactRole);
    }

    [Fact]
    public void MujocoSinglePusher_PushingTheBlockOffStage_ScoresForUs()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Same geometry as NativeMode_PushesBlockOffStage: us drives straight at the buff
        // block, the opponent is far away at the opposite corner.
        var scenario = new Scenario
        {
            Seed = 42,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV1 },
            Blocks =
            [
                OfficialLayout.Blocks[0] with { X = 2.85, Y = 1.9 },
                OfficialLayout.Blocks[1] with { X = 1.1, Y = 2.8 },
                OfficialLayout.Blocks[2] with { X = 1.9, Y = 2.8 },
            ],
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 2.2, Y = 1.9, Th = 0 },
                    [RoleNames.Them] = new() { X = 1.9, Y = 1.1, Th = 0 },
                },
            },
        };

        using var engine = MatchEngineHost.Create(scenario);
        var block = engine.Blocks[0];
        var leftStage = false;
        var usScored = false;
        var blockOffs = new List<string>();
        for (var i = 0; i < 160; i++)
        {
            var wasOn = block.WasOn;
            engine.Tick(new RobotAction { V = 0.6 }, RobotAction.Zero);
            if (wasOn && !block.WasOn)
            {
                leftStage = true;
            }
            // Events are cumulative; only this tick's are new.
            var tick = engine.TickIndex;
            foreach (var e in engine.Events.Events)
            {
                if (e.Tick != tick)
                {
                    continue;
                }
                if (e.Kind == EventKind.BlockScore && e.Robot.IsUs && e.Msg.Contains("增益块"))
                {
                    usScored = true;
                }
                if (e.Kind == EventKind.BlockOff && e.Msg.Contains("增益块"))
                {
                    blockOffs.Add(e.Msg);
                }
            }
        }

        Assert.True(leftStage || block.Out, $"the buff block never left the stage (x={block.X:F3})");
        Assert.True(usScored,
            $"a lone pusher was not credited; block offs seen: [{string.Join(" | ", blockOffs)}]");
        Assert.DoesNotContain(blockOffs, msg => msg.Contains("同时接触"));
        Assert.True(engine.Scores.Us >= 3, $"us score {engine.Scores.Us} did not include +3 for the buff");
    }

    private static Scenario LoadV2()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "scenarios", "wushu-ring-2026-mujoco-v2.json")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return ProtocolJson.Deserialize<Scenario>(
            File.ReadAllText(Path.Combine(dir!.FullName, "scenarios", "wushu-ring-2026-mujoco-v2.json")))!;
    }

    [Fact]
    public void MujocoIndirectPush_UsPushesBuffIntoStaleThemDebuff_CreditsThemSix()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Reproduce the seed=11 failure mode:
        // 1) Them touches the debuff block first (stamping LastContactRole = "them"), then backs away.
        // 2) Us pushes a buff block straight into the debuff block until the debuff leaves the stage,
        //    without us ever directly touching the debuff block.
        var scenario = LoadV2() with
        {
            Seed = 42,
            Blocks =
            [
                OfficialLayout.Blocks[0] with { X = 2.60, Y = 1.90 },
                OfficialLayout.Blocks[1] with { X = 1.10, Y = 1.10 },
                OfficialLayout.Blocks[2] with { X = 2.86, Y = 1.90 },
            ],
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 2.25, Y = 1.90, Th = 0 },
                    [RoleNames.Them] = new() { X = 2.86, Y = 2.20, Th = -Math.PI / 2 },
                },
            },
        };

        using var engine = MatchEngineHost.Create(scenario);
        var debuff = engine.Blocks[2];
        // Settle bodies onto the platform first.
        for (var i = 0; i < 10; i++)
        {
            engine.Tick(RobotAction.Zero, RobotAction.Zero);
        }
        var stampedThem = false;
        for (var i = 0; i < 60; i++)
        {
            engine.Tick(RobotAction.Zero, new RobotAction { V = 0.35 });
            if (debuff.LastContactRole == RoleNames.Them)
            {
                stampedThem = true;
                break;
            }
        }
        Assert.True(stampedThem,
            $"expected opponent to brush debuff first (them={engine.Them.X:F3},{engine.Them.Y:F3}; db={debuff.X:F3},{debuff.Y:F3}; role={debuff.LastContactRole})");
        Assert.False(debuff.Out, "debuff block should still be on stage after initial brush");

        // Move opponent far away from the push lane by backing up steadily.
        for (var i = 0; i < 50; i++)
        {
            engine.Tick(RobotAction.Zero, new RobotAction { V = -0.408 });
        }
        Assert.Equal(RoleNames.Them, debuff.LastContactRole);
        Assert.False(debuff.Out, "debuff block should still be on stage before indirect push");

        var debuffCreditedToThem = false;
        var usDirectDistMin = double.PositiveInfinity;
        for (var i = 0; i < 120 && !debuff.Out; i++)
        {
            engine.Tick(new RobotAction { V = 0.408 }, RobotAction.Zero);
            var distUsDebuff = Js.Hypot(engine.Us.X - debuff.X, engine.Us.Y - debuff.Y);
            if (distUsDebuff < usDirectDistMin)
            {
                usDirectDistMin = distUsDebuff;
            }
            var tick = engine.TickIndex;
            foreach (var e in engine.Events.Events)
            {
                if (e.Tick == tick && e.Kind == EventKind.BlockScore && e.Robot.IsUs && e.Msg.Contains("减益块"))
                {
                    debuffCreditedToThem = true;
                }
            }
        }

        Assert.True(debuff.Out, $"debuff block never left stage (x={debuff.X:F3}, y={debuff.Y:F3})");
        Assert.True(usDirectDistMin > 0.28, $"expected us to remain separated by buff block (minDist={usDirectDistMin:F3})");
        Assert.True(debuffCreditedToThem,
            $"indirect push by us did not credit opponent +6 (lastRole={debuff.LastContactRole}, score={engine.Scores.Us}:{engine.Scores.Them})");
        Assert.True(engine.Scores.Them >= 6, $"them score {engine.Scores.Them} did not include +6 for debuff");
    }

    [Fact]
    public void MujocoBallisticBlockTransfer_SlidingBuffKnocksOffDebuff_CreditsThemSix()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Low surface friction (BLOCK_MU_K=0.05) lets the launched buff glide after us reverses,
        // so us is clearly separated from both blocks when the sliding buff hits the stale-them debuff.
        var baseV2 = LoadV2();
        var parameters = new Dictionary<string, double>(baseV2.Parameters ?? new Dictionary<string, double>())
        {
            ["BLOCK_MU_K"] = 0.05,
        };
        var scenario = baseV2 with
        {
            Seed = 42,
            Parameters = parameters,
            Blocks =
            [
                OfficialLayout.Blocks[0] with { X = 2.86, Y = 1.90 },
                OfficialLayout.Blocks[1] with { X = 1.10, Y = 1.10 },
                OfficialLayout.Blocks[2] with { X = 3.09, Y = 1.90 },
            ],
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 2.55, Y = 1.90, Th = 0 },
                    [RoleNames.Them] = new() { X = 1.10, Y = 2.60, Th = 0 },
                },
            },
        };

        using var engine = MatchEngineHost.Create(scenario);
        var buff = engine.Blocks[0];
        var debuff = engine.Blocks[2];
        for (var i = 0; i < 10; i++)
        {
            engine.Tick(RobotAction.Zero, RobotAction.Zero);
        }
        debuff.LastContactRole = RoleNames.Them;

        // Accelerate buff forward until sliding briskly, then reverse immediately so us separates before impact.
        var released = false;
        var usReleasedDist = 0.0;
        for (var i = 0; i < 80 && !debuff.Out; i++)
        {
            if (!released && buff.Vx >= 0.34)
            {
                released = true;
                usReleasedDist = Js.Hypot(engine.Us.X - debuff.X, engine.Us.Y - debuff.Y);
            }
            var action = released
                ? new RobotAction { V = -0.408 }
                : new RobotAction { V = 0.408 };
            engine.Tick(action, RobotAction.Zero);
        }

        // Let the sliding buff collide with the debuff and knock it off stage.
        for (var i = 0; i < 80 && !debuff.Out; i++)
        {
            engine.Tick(new RobotAction { V = -0.408 }, RobotAction.Zero);
        }

        Assert.True(released, $"buff never reached ballistic launch speed (buff.vx={buff.Vx:F3}, buff.x={buff.X:F3}, us.x={engine.Us.X:F3})");
        Assert.True(usReleasedDist > 0.28, $"expected us to release before impact (dist={usReleasedDist:F3})");
        Assert.True(debuff.Out, $"debuff block never left stage after ballistic hit (x={debuff.X:F3}, buff.x={buff.X:F3}, buff.vx={buff.Vx:F3})");
        Assert.Equal(RoleNames.Us, debuff.LastContactRole);
        Assert.True(engine.Scores.Them >= 6,
            $"ballistic knock-off by us buff did not credit opponent +6 (score={engine.Scores.Us}:{engine.Scores.Them})");
    }

    [Fact]
    public void MujocoSimultaneousIndirectPush_BothRobotsPushBlocksIntoEachOther_ScoresNothing()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Symmetric indirect push along the north edge (y=3.02):
        // us drives +x pushing buff 0, them drives -x pushing buff 1, angled slightly outward so both
        // blocks collide with each other and slide off the y=3.10 edge simultaneously.
        var scenario = LoadV2() with
        {
            Seed = 42,
            Blocks =
            [
                OfficialLayout.Blocks[0] with { X = 1.82, Y = 3.00 },
                OfficialLayout.Blocks[1] with { X = 1.98, Y = 3.00 },
                OfficialLayout.Blocks[2] with { X = 1.90, Y = 1.10 },
            ],
            Field = FieldParams.Default with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 1.54, Y = 2.84, Th = 0.45 },
                    [RoleNames.Them] = new() { X = 2.26, Y = 2.84, Th = Math.PI - 0.45 },
                },
            },
        };

        using var engine = MatchEngineHost.Create(scenario);
        var block0 = engine.Blocks[0];
        var block1 = engine.Blocks[1];
        for (var i = 0; i < 120 && !block0.Out && !block1.Out; i++)
        {
            engine.Tick(new RobotAction { V = 0.408 }, new RobotAction { V = 0.408 });
        }

        Assert.True(block0.Out || block1.Out,
            $"expected at least one buff block pushed off (b0={block0.X:F2},{block0.Y:F2},{block0.Out}; b1={block1.X:F2},{block1.Y:F2},{block1.Out})");
        var fallen = block0.Out ? block0 : block1;
        Assert.Equal("simultaneous", fallen.LastContactRole);
        Assert.Equal(0, engine.Scores.Us);
        Assert.Equal(0, engine.Scores.Them);
    }
}
