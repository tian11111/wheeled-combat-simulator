using System.Text.Json;
using Sim.Cli;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

/// <summary>
/// SCORE_BLOCK 展演共享缝的契约测试: 预推进/目标锁定/11 维投影与训练入口
/// <c>rl-env</c> 同语义, 以及"交接前我方仍走内置 FSM、注入外部动作即切 Manual"的
/// 门控依据 (docs/CONTROLLER_PROTOCOL.md)。
/// </summary>
[Collection("cli-console")]
public class ScoreBlockExhibitionTests
{
    /// <summary>与 RlEnvCommandTests 相同的场景定位/反序列化口径（rl-env 默认场景）。</summary>
    private static Scenario MujocoScenario(int seed = 42, double duration = 120.0)
    {
        var path = ScenarioPath();
        var scenario = JsonSerializer.Deserialize<Scenario>(File.ReadAllText(path),
                          new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                      ?? throw new InvalidOperationException($"scenario '{path}' failed to deserialize");
        return scenario with { Seed = seed, Field = scenario.Field with { MatchDuration = duration } };
    }

    private static string ScenarioPath() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", "scenarios", "wushu-ring-2026-mujoco.json"));

    [Fact]
    public void Preroll_Seed42_StopsAtScoreBlockWithTheDocumentedEntryTickAndLockedTarget()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        var result = ScoreBlockExhibition.ArmAndPreroll(engine);

        Assert.False(result.NoScoreBlock);
        Assert.Null(result.Reason);
        Assert.True(result.HasTarget);
        // 10-14 基线 P0 修复重录: 掉台判据由 footprint 四角改为车体中心越界(消除台沿
        // 抖动送分)后 SEARCH/登台轨迹变化, seed 42 → entry_tick=97, 目标仍为增益块。
        // 旧值 369(10-02 域标定轮)随之失效; 重录命令: rl-env --scenario
        // scenarios/wushu-ring-2026-mujoco.json 的 reset info.entry_tick。
        Assert.Equal(97, result.EntryTick);
        Assert.Equal(result.EntryTick, result.PrerollTicks);
        Assert.Equal(engine.TickIndex, result.PrerollTicks);
        Assert.Equal("增益块", engine.Blocks[result.TargetIndex].Name);
        Assert.Equal(FsmState.ScoreBlock, engine.Us.Fsm.State);
    }

    [Fact]
    public void HandoffObservation_IsBitIdenticalToRlEnvResetObs()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (rlEnvObs, rlEnvEntryTick, rlEnvTargetName) = RunRlEnvReset(seed: 42);
        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        var handoff = ScoreBlockExhibition.ArmAndPreroll(engine);
        Assert.True(handoff.HasTarget);

        var observation = ScoreBlockExhibition.BuildObservation(engine, handoff.TargetIndex,
            engine.Scenario.Field.Platform, engine.Scenario.Field.MatchDuration,
            handoff.EntrySnapshot.Robots[RoleNames.Us].OnPlatform, handoff.EntrySnapshot.Timer);

        Assert.Equal(rlEnvEntryTick, handoff.EntryTick);
        Assert.Equal(rlEnvTargetName, engine.Blocks[handoff.TargetIndex].Name);
        Assert.Equal(11, observation.Length);
        // 同一实现 ⇒ 逐位一致; 这里同时覆盖 9+2 顺序与 clamp 口径。
        Assert.Equal(rlEnvObs, observation);
        Assert.All(observation, value => Assert.InRange(value, -1.0, 1.0));
        // 10-14 基线 P0 修复重录样本(±1e-4): 掉台判据改中心越界 + ATTACK 5s 超时兜底后
        // 入口 tick 97 处的位姿/块距随轨迹变化(旧样本 entry_tick=369 时代, 首项 0.1273)。
        // 新值来源: rl-env reset(seed 42) 的 obs 数组逐位照抄。
        double[] documented = [0.1423, -0.1782, 0.5625, 0.5625, 0.0, 0.0275, 1.0, 1.0, 0.9596, -0.7779, -0.7837];
        for (var i = 0; i < documented.Length; i++)
        {
            Assert.InRange(observation[i], documented[i] - 1e-4, documented[i] + 1e-4);
        }
    }

    [Fact]
    public void Preroll_GuardExhausted_ReportsNoScoreBlockWithoutRunningTheStrategy()
    {
        // legacy 物理: 5 tick 内不可能进入 SCORE_BLOCK, 用于钉 guard 边界语义。
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        var result = ScoreBlockExhibition.ArmAndPreroll(engine, maxTicks: 5);

        Assert.True(result.NoScoreBlock);
        Assert.Equal(ScoreBlockExhibition.NoScoreBlockReason, result.Reason);
        Assert.False(result.HasTarget);
        Assert.Equal(5, result.PrerollTicks);
        Assert.Equal(5, engine.TickIndex);
        Assert.NotEqual(FsmState.ScoreBlock, engine.Us.Fsm.State);
    }

    [Fact]
    public void Preroll_ScoreBlockWithoutValidTarget_ReportsReasonAndReachedTick()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        Assert.True(ScoreBlockExhibition.ArmAndPreroll(engine).HasTarget);

        // 兜底分支: 已进入 SCORE_BLOCK, 但 FSM 未选中块且没有任何合法台上增益块。
        engine.Us.Fsm.ScoreTarget = null;
        foreach (var block in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            block.Out = true;
        }

        var result = ScoreBlockExhibition.ArmAndPreroll(engine);

        Assert.True(result.NoScoreBlock);
        Assert.Equal(ScoreBlockExhibition.NoValidTargetReason, result.Reason);
        Assert.False(result.HasTarget);
        Assert.Equal(0, result.PrerollTicks);
        Assert.Equal((int)engine.TickIndex, result.EntryTick);
    }

    [Fact]
    public void Preroll_ZeroTicks_FailsFastWithoutTickingTheEngine()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        var result = ScoreBlockExhibition.ArmAndPreroll(engine, maxTicks: 0);

        Assert.True(result.NoScoreBlock);
        Assert.Equal(ScoreBlockExhibition.NoScoreBlockReason, result.Reason);
        Assert.Equal(0, result.PrerollTicks);
        Assert.Equal(0, engine.TickIndex);
    }

    [Fact]
    public void LockTarget_PrefersTheFsmChosenBlock_ThenFallsBackToTheFirstValidBuffBlock()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());

        // FSM 已选中: 直通索引 (即使该块不在台上/已出界也不改选)。
        engine.Us.Fsm.ScoreTarget = engine.Blocks[1];
        Assert.Equal(1, ScoreBlockExhibition.LockTargetIndex(engine));
        engine.Blocks[1].Out = true;
        Assert.Equal(1, ScoreBlockExhibition.LockTargetIndex(engine));

        // ScoreTarget 为空: 取第一个"台上未出界的增益块"。
        engine.Us.Fsm.ScoreTarget = null;
        Assert.Equal(0, ScoreBlockExhibition.LockTargetIndex(engine));

        // 所有增益块都出界/不在台上且 FSM 未锁定 ⇒ 无可交接目标。
        foreach (var block in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            block.Out = true;
        }
        Assert.Equal(-1, ScoreBlockExhibition.LockTargetIndex(engine));

        // FSM 选中的块已不在 Blocks 列表: 回退到台上增益块规则。
        var orphan = new BlockRuntime { Kind = BlockKind.Buff, Name = "外块", X = 1.9, Y = 1.9 };
        engine.Us.Fsm.ScoreTarget = orphan;
        foreach (var block in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            block.Out = false;
        }
        Assert.Equal(0, ScoreBlockExhibition.LockTargetIndex(engine));
    }

    [Fact]
    public void AppendOwnPosition_AppendsNormalizedPositionAfterTheExistingNineValues()
    {
        var baseObservation = Enumerable.Range(1, 9).Select(value => value / 10.0).ToArray();
        var platform = new Region { MinX = 1.0, MinY = 2.0, MaxX = 5.0, MaxY = 6.0 };

        var observation = ScoreBlockExhibition.AppendOwnPositionObservation(baseObservation,
            ownX: 5.0, ownY: 2.0, platform: platform);

        Assert.Equal(11, observation.Length);
        Assert.Equal(baseObservation, observation[..9]);
        Assert.Equal(1.0, observation[9], 12);
        Assert.Equal(-1.0, observation[10], 12);
    }

    [Fact]
    public void AppendOwnPosition_ClampsToPlatformSideRange_AndRejectsWrongBaseLength()
    {
        var platform = new Region { MinX = 1.0, MinY = 2.0, MaxX = 5.0, MaxY = 6.0 };

        var observation = ScoreBlockExhibition.AppendOwnPositionObservation(new double[9],
            ownX: 100.0, ownY: -100.0, platform: platform);

        Assert.Equal(1.0, observation[9]);
        Assert.Equal(-1.0, observation[10]);
        Assert.Throws<ArgumentException>(() => ScoreBlockExhibition.AppendOwnPositionObservation(
            new double[8], ownX: 0.0, ownY: 0.0, platform: platform));
    }

    [Fact]
    public void AfterHandoff_UsStaysOnTheFsmUntilAnExternalActionIsInjected()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        var handoff = ScoreBlockExhibition.ArmAndPreroll(engine);
        Assert.True(handoff.HasTarget);

        // 交接前: us 参数为 null ⇒ 仍由内置 FSM 决策, 不切 Manual。
        engine.Tick(null, null);
        Assert.False(engine.Us.Fsm.Manual);
        Assert.NotEqual(FsmState.Manual, engine.Us.Fsm.State);

        // 注入外部动作 ⇒ 内核把该角色切 Manual (MatchEngine.StepSimExt 契约)。
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Manual, engine.Us.Fsm.State);
    }

    [Fact]
    public void ExhibitionSession_RetargetsToNearestOnStageBuffWhenLockedBlockScores()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        engine.Us.X = 1.9;
        engine.Us.Y = 1.9;
        engine.Blocks[0].X = 1.3; engine.Blocks[0].Y = 1.3; engine.Blocks[0].Out = false;
        engine.Blocks[1].X = 2.0; engine.Blocks[1].Y = 1.9; engine.Blocks[1].Out = false;
        // Put a closer debuff to verify only Buff blocks are eligible.
        engine.Blocks[2].X = 1.92; engine.Blocks[2].Y = 1.9; engine.Blocks[2].Out = false;
        var initial = new ScoreBlockExhibition.PrerollResult(false, null, 10, 0, engine.CommitSnapshot(), 10);
        var session = new ScoreBlockExhibition.ExhibitionSession(initial);

        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);
        Assert.Equal(0, session.CurrentTargetIndex);
        Assert.Equal(0, session.RetargetCount);

        engine.Blocks[0].Out = true;
        Assert.True(session.PrepareTick(engine));
        Assert.True(session.Active);
        Assert.Equal(1, session.CurrentTargetIndex);
        Assert.Equal(1, session.RetargetCount);
        Assert.Equal(0, session.HandbackCount);
        Assert.Contains("RL推块中", session.FormatStatus(engine));
    }

    [Fact]
    public void ExhibitionSession_HandsBackToFsmSearchWhenAllBuffBlocksCleared()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        var handoff = ScoreBlockExhibition.ArmAndPreroll(engine);
        Assert.True(handoff.HasTarget);

        var session = new ScoreBlockExhibition.ExhibitionSession(handoff);
        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);

        foreach (var block in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            block.Out = true;
        }
        Assert.False(session.PrepareTick(engine));
        Assert.False(session.Active);
        Assert.Equal(1, session.HandbackCount);
        Assert.Equal("no_buff", session.LastHandbackReason);
        Assert.False(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Search, engine.Us.Fsm.State);
        if (engine.Field.DistToNearestEdge(engine.Us.X, engine.Us.Y) < 0.65)
        {
            Assert.Equal("score_retreat", engine.Us.Fsm.Scan.Phase);
        }
        Assert.Contains("增益块已清完", session.FormatStatus(engine));
    }

    [Fact]
    public void ExhibitionSession_HandsBackOnDropAndRehandoffsAfterThreeStableFullOnTicks()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        engine.Us.X = 1.9;
        engine.Us.Y = 1.9;
        engine.Blocks[0].X = 2.6; engine.Blocks[0].Y = 2.6; engine.Blocks[0].Out = false;
        engine.Blocks[1].X = 2.1; engine.Blocks[1].Y = 1.9; engine.Blocks[1].Out = false;
        var initial = new ScoreBlockExhibition.PrerollResult(false, null, 12, 0, engine.CommitSnapshot(), 12);
        var session = new ScoreBlockExhibition.ExhibitionSession(initial);

        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);

        // Simulate robot center leaving platform (drop).
        engine.Us.X = 0.2;
        engine.Us.Y = 1.9;
        Assert.False(session.PrepareTick(engine));
        Assert.False(session.Active);
        Assert.Equal(1, session.HandbackCount);
        Assert.Equal("drop", session.LastHandbackReason);
        Assert.False(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Recover, engine.Us.Fsm.State);
        Assert.Contains("掉台登台中", session.FormatStatus(engine));

        // Simulate remount: FullOn && !IsFlipped must hold for 3 consecutive ticks.
        engine.Us.X = 1.9;
        engine.Us.Y = 1.9;
        engine.Us.Th = 0.0;
        Assert.False(session.PrepareTick(engine)); // tick 1
        Assert.False(session.Active);
        Assert.False(session.PrepareTick(engine)); // tick 2
        Assert.False(session.Active);
        Assert.True(session.PrepareTick(engine));  // tick 3 -> re-handoff to nearest buff (#1)
        Assert.True(session.Active);
        Assert.Equal(1, session.RehandoffCount);
        Assert.Equal(1, session.CurrentTargetIndex);
    }

    [Fact]
    public void ExhibitionSession_FlipDebounce_IgnoresBriefTiltAndHandsBackAtHalfSecond()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        var handoff = ScoreBlockExhibition.ArmAndPreroll(engine);
        Assert.True(handoff.HasTarget);

        var session = new ScoreBlockExhibition.ExhibitionSession(handoff);
        var uprightField = engine.PhysicsBackend.GetType().GetField("_upright",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(uprightField);
        var upright = Assert.IsType<Dictionary<string, double>>(uprightField!.GetValue(engine.PhysicsBackend));

        // Put us in Manual first.
        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);

        // Brief tilt (< 0.5s, 9 ticks = 0.45s) followed by recovery must NOT hand back.
        upright[RoleNames.Us] = -0.9;
        for (var i = 0; i < 9; i++)
        {
            Assert.True(session.PrepareTick(engine));
        }
        upright[RoleNames.Us] = 1.0;
        Assert.True(session.PrepareTick(engine));
        Assert.Equal(0, session.HandbackCount);

        // Continuous tilt reaching 0.5s (10 ticks at 0.05s) must hand back to Incapacitated.
        upright[RoleNames.Us] = -0.9;
        for (var i = 0; i < 9; i++)
        {
            Assert.True(session.PrepareTick(engine));
        }
        Assert.False(session.PrepareTick(engine));
        Assert.False(session.Active);
        Assert.Equal(1, session.HandbackCount);
        Assert.Equal("flip", session.LastHandbackReason);
        Assert.False(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Incapacitated, engine.Us.Fsm.State);
        Assert.Contains("翻覆恢复中", session.FormatStatus(engine));
    }

    [Fact]
    public void ExhibitionSession_ManualRestartHandsBackUntilRemounted()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        engine.Us.X = 1.9;
        engine.Us.Y = 1.9;
        engine.Blocks[0].Out = false;
        var initial = new ScoreBlockExhibition.PrerollResult(false, null, 5, 0, engine.CommitSnapshot(), 5);
        var session = new ScoreBlockExhibition.ExhibitionSession(initial);

        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);

        Assert.True(engine.RestartRobot(RoleNames.Us));
        Assert.False(engine.Us.Fsm.Manual);

        Assert.False(session.PrepareTick(engine));
        Assert.False(session.Active);
        Assert.Equal(1, session.HandbackCount);
        Assert.Equal("restart", session.LastHandbackReason);
        Assert.Contains("重启登台中", session.FormatStatus(engine));
    }

    [Fact]
    public void NormalExternalMode_StillParksSafelyOnNullOrTimeout()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        engine.Tick(new RobotAction { V = 0.2, W = 0.1 }, null);
        Assert.True(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Manual, engine.Us.Fsm.State);

        // Without ReleaseManualToFsm, omitting an external action must park safely in Manual.
        engine.Tick(null, null);
        Assert.True(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Manual, engine.Us.Fsm.State);
        Assert.Equal(0.0, engine.Us.V);
        Assert.Equal(0.0, engine.Us.W);
    }

    [Fact]
    public void ExhibitionSession_FallbackController_SwitchesStyleAndAvoidsDebuffInAttack()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        engine.Us.X = 1.6;
        engine.Us.Y = 1.9;
        engine.Us.Th = 0.0;
        engine.Them.X = 2.4;
        engine.Them.Y = 1.9;
        // Keep one buff on stage for the initial active tick so we enter Manual normally.
        foreach (var b in engine.Blocks)
        {
            b.Out = b.Kind != BlockKind.Buff;
        }
        var buffIndex = engine.Blocks.ToList().FindIndex(b => b.Kind == BlockKind.Buff);
        var debuff = engine.Blocks.First(b => b.Kind == BlockKind.Debuff);
        debuff.X = 1.95;
        debuff.Y = 1.9;
        debuff.Out = false;

        var initial = new ScoreBlockExhibition.PrerollResult(false, null, 5, buffIndex, engine.CommitSnapshot(), 5);
        var session = new ScoreBlockExhibition.ExhibitionSession(initial, VehicleControllers.Aggressor);
        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);
        Assert.True(engine.Us.Fsm.Manual);

        // Now clear all buffs -> hands back to FSM with aggressor fallback + AvoidDebuffInAttack.
        foreach (var b in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            b.Out = true;
        }
        Assert.False(session.PrepareTick(engine));
        Assert.Equal("no_buff", session.LastHandbackReason);
        Assert.Contains("已交回FSM(aggressor)·增益块已清完", session.FormatStatus(engine));
        Assert.False(engine.Us.Fsm.Manual);
        Assert.Equal(FsmState.Search, engine.Us.Fsm.State);

        // Advance into Attack state with debuff directly ahead -> must steer around it.
        engine.Us.Fsm.State = FsmState.Attack;
        engine.Us.Fsm.AttackT = 0;
        engine.Us.X = 1.6;
        engine.Us.Y = 1.9;
        engine.Us.Th = 0.0;
        engine.Them.X = 2.4;
        engine.Them.Y = 1.9;
        debuff.X = 1.95;
        debuff.Y = 1.9;
        debuff.Out = false;
        engine.Tick(null, null);
        Assert.Contains("绕行规避(攻势避减益块)", engine.Us.Fsm.Action);
    }

    [Fact]
    public void StandardAggressor_WithoutExhibitionFallback_KeepsOriginalAttackBehavior()
    {
        var baseScenario = Samples.Scenario();
        var vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles, StringComparer.Ordinal)
        {
            [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { Controller = VehicleControllers.Aggressor },
        };
        using var engine = MatchEngineHost.Create(baseScenario with { Vehicles = vehicles });
        engine.Arm();
        engine.Us.X = 1.6;
        engine.Us.Y = 1.9;
        engine.Us.Th = 0.0;
        engine.Them.X = 2.4;
        engine.Them.Y = 1.9;
        var debuff = engine.Blocks.First(b => b.Kind == BlockKind.Debuff);
        debuff.X = 1.95;
        debuff.Y = 1.9;
        debuff.Out = false;
        engine.Us.Fsm.State = FsmState.Attack;
        engine.Us.Fsm.AttackT = 0;

        engine.Tick(null, null);
        Assert.DoesNotContain("攻势避减益块", engine.Us.Fsm.Action);
    }

    [Fact]
    public void ExhibitionSession_CreateFromT0_StaysActiveOffStageAndHandsBackOnNoBuff()
    {
        using var engine = MatchEngineHost.Create(Samples.Scenario());
        engine.Arm();
        // Start in the aisle off-stage.
        engine.Us.X = 0.95;
        engine.Us.Y = 0.30;
        engine.Us.Th = -Math.PI / 2.0;
        foreach (var b in engine.Blocks)
        {
            b.Out = b.Kind != BlockKind.Buff;
        }
        var buffIndices = engine.Blocks
            .Select((b, i) => (b, i))
            .Where(x => x.b.Kind == BlockKind.Buff)
            .Select(x => x.i)
            .ToList();
        Assert.True(buffIndices.Count >= 2);

        var session = ScoreBlockExhibition.ExhibitionSession.CreateFromT0(engine, VehicleControllers.Aggressor);
        Assert.True(session.IsE2E);
        Assert.True(session.Active);
        Assert.Equal(0, session.EntryTick);
        Assert.Contains("端到端RL(t=0) 登台中", session.FormatStatus(engine));

        // Must stay active while off-stage (no drop handback).
        Assert.True(session.PrepareTick(engine));
        Assert.Equal(0, session.HandbackCount);
        var obs = session.BuildObservation(engine);
        Assert.NotNull(obs.RlObservationV3E2E);
        Assert.Equal(32, obs.RlObservationV3E2E!.Length);
        Assert.All(obs.RlObservationV3E2E, v => Assert.True(double.IsFinite(v)));
        engine.Tick(RobotAction.Zero, null);

        // Scoring first buff retargets cleanly; clearing final buff hands back to aggressor.
        engine.Blocks[session.CurrentTargetIndex].Out = true;
        Assert.True(session.PrepareTick(engine));
        Assert.Equal(1, session.RetargetCount);
        foreach (var idx in buffIndices)
        {
            engine.Blocks[idx].Out = true;
        }
        Assert.False(session.PrepareTick(engine));
        Assert.Equal("no_buff", session.LastHandbackReason);
        Assert.Contains("端到端RL(t=0) 已交回FSM(aggressor)·增益块已清完", session.FormatStatus(engine));
    }

    [Fact]
    public void ScoreRetreat_WhenParallelToEdge_SteersTowardCenterAndExitsWithoutTwitching()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var engine = MatchEngineHost.Create(MujocoScenario());
        engine.Arm();
        // Place robot close to the west platform edge (x=0.70), facing north (+Y, parallel to edge => towardCenter≈0).
        engine.Us.X = 0.85;
        engine.Us.Y = 1.90;
        engine.Us.Th = Math.PI / 2.0;
        engine.Us.Fsm.Manual = false;
        engine.Us.Fsm.State = FsmState.Search;
        engine.Us.Fsm.Scan = new ScanState { Phase = "score_retreat", Dir = 1, T = 0 };
        engine.Us.Fsm.FlipLatched = false;

        var startEdge = engine.Field.DistToNearestEdge(engine.Us.X, engine.Us.Y);
        var fsm = new FsmController(
            engine.Field, engine.PhysicsBackend, new SimParameters(), () => 0.5,
            engine.Us, engine.Them, engine.Blocks.ToList(), new EventBus(),
            new Sim.Core.ClassifyRateVision(new SimParameters()), (_, _) => { });
        var vSignFlips = 0;
        var prevNonZeroSign = 0;
        var exitedAt = -1;
        for (var tick = 0; tick < 50; tick++)
        {
            fsm.FsmTickFor(engine.Us, 0.05);
            if (Math.Abs(engine.Us.V) > 0.05)
            {
                var sign = Math.Sign(engine.Us.V);
                if (prevNonZeroSign != 0 && sign != prevNonZeroSign)
                {
                    vSignFlips++;
                }
                prevNonZeroSign = sign;
            }
            if (engine.Us.Fsm.Scan.Phase != "score_retreat")
            {
                exitedAt = tick;
                break;
            }
            // Integrate simple kinematics so we verify heading & edge clearance progression.
            engine.Us.Th += engine.Us.W * 0.05;
            engine.Us.X += Math.Cos(engine.Us.Th) * engine.Us.V * 0.05;
            engine.Us.Y += Math.Sin(engine.Us.Th) * engine.Us.V * 0.05;
        }
        Assert.Equal(0, vSignFlips);
        Assert.True(exitedAt >= 0, "score_retreat must exit cleanly within 2.5s (50 ticks)");
        Assert.True(engine.Field.DistToNearestEdge(engine.Us.X, engine.Us.Y) > startEdge + 0.15,
            $"expected robot to move away from edge (start={startEdge:0.000}, end={engine.Field.DistToNearestEdge(engine.Us.X, engine.Us.Y):0.000})");
    }

    [Fact]
    public void RecoverSpin_WhenPinnedAtOuterFenceCornerWithStaleVelocity_UnsticksAndTransitionsToMount()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseScenario = MujocoScenario();
        var scenario = baseScenario with
        {
            Field = baseScenario.Field with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 3.55, Y = 0.45, Th = -0.35 },
                    [RoleNames.Them] = new() { X = 1.90, Y = 1.90, Th = Math.PI },
                },
            },
        };
        using var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        engine.Us.Fsm.Manual = false;
        engine.Us.Fsm.State = FsmState.Recover;
        engine.Us.Fsm.Rec = new RecoverState { Phase = "spin", Count = 1, T = 0, FallDir = -Math.PI / 4 };
        engine.Us.V = 0.70; // stale command leaked from edgeback timeout

        double FenceClearance()
        {
            var (lx, ly) = engine.Field.Transform.WorldToLocalPoint(engine.Us.X, engine.Us.Y);
            var fs = engine.Field.Field.FieldSize;
            return Math.Min(Math.Min(lx, fs - lx), Math.Min(ly, fs - ly));
        }

        var startClearance = FenceClearance();
        var leftSpin = false;
        var maxClearance = startClearance;
        for (var tick = 0; tick < 120; tick++)
        {
            engine.Tick(null, RobotAction.Zero);
            if (tick == 0)
            {
                Assert.True(engine.Us.V <= 0.40, $"stale edgeback velocity leaked into spin: V={engine.Us.V}");
            }
            maxClearance = Math.Max(maxClearance, FenceClearance());
            if (engine.Us.Fsm.State != FsmState.Recover || engine.Us.Fsm.Rec.Phase != "spin")
            {
                leftSpin = true;
                break;
            }
        }
        Assert.True(maxClearance >= startClearance + 0.08,
            $"expected robot to pull away from outer fence corner (start={startClearance:0.000}, max={maxClearance:0.000}, finalPos=({engine.Us.X:0.000},{engine.Us.Y:0.000}))");
        Assert.True(leftSpin, "expected robot to exit Recover.spin within 120 ticks (6.0s)");
    }

    [Fact]
    public void ExhibitionSession_E2E_StayRlFallback_KeepsControlAfterAllBuffsCleared()
    {
        var baseScenario = MujocoScenario();
        var scenario = baseScenario with
        {
            Field = baseScenario.Field with
            {
                Starts = new Dictionary<string, Pose2>
                {
                    [RoleNames.Us] = new() { X = 1.90, Y = 1.90, Th = 0.0 },
                    [RoleNames.Them] = new() { X = 2.60, Y = 2.60, Th = Math.PI },
                },
            },
        };
        using var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        var session = ScoreBlockExhibition.ExhibitionSession.CreateFromT0(engine, ScoreBlockExhibition.StayRlFallback);
        Assert.True(session.StayActiveAfterBlocks);
        Assert.True(session.PrepareTick(engine));
        engine.Tick(RobotAction.Zero, null);

        foreach (var b in engine.Blocks.Where(b => b.Kind == BlockKind.Buff))
        {
            b.Out = true;
        }
        Assert.True(session.PrepareTick(engine));
        Assert.True(session.Active);
        Assert.Equal(0, session.HandbackCount);
        Assert.Equal(-1, session.CurrentTargetIndex);
        Assert.Contains("全赛程对抗中·增益块已清完", session.FormatStatus(engine));
    }

    /// <summary>跑一次 rl-env reset, 返回其 obs/entry_tick/target_name（Console 重定向口径同 RlEnvCommandTests）。</summary>
    private static (double[] Obs, int EntryTick, string TargetName) RunRlEnvReset(int seed)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        using var input = new StringReader($"{{\"op\":\"reset\",\"seed\":{seed}}}\n{{\"op\":\"close\"}}\n");
        using var output = new StringWriter();
        try
        {
            Console.SetIn(input);
            Console.SetOut(output);
            Assert.Equal(0, RlEnvCommand.Run(["--scenario", ScenarioPath()]));
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
        }

        var line = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .First(l => l.Contains("\"type\":\"reset\""));
        using var response = JsonDocument.Parse(line);
        var root = response.RootElement;
        var obs = root.GetProperty("obs").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var info = root.GetProperty("info");
        return (obs, info.GetProperty("entry_tick").GetInt32(), info.GetProperty("target_name").GetString()!);
    }
}
