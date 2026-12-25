using System.Text.Json;
using Sim.Cli;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Tests;

[Collection("cli-console")]
public class ScoreBlockRlV2Tests
{
    private static string ScenarioPath(string name) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "scenarios", name));

    private static Scenario LoadScenario(string name) =>
        ProtocolJson.Deserialize<Scenario>(File.ReadAllText(ScenarioPath(name)))!;

    [Fact]
    public void BuildObservationV2_ExtendsBase11WithBoundedSemanticFeatures()
    {
        var scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        engine.Us.X = 3.00;
        engine.Us.Y = 1.90;
        engine.Us.Th = 0.0;
        engine.Us.Vx = 0.0;
        engine.Us.Vy = 0.0;
        engine.Them.X = 2.40;
        engine.Them.Y = 1.90;
        engine.Them.Vx = 0.20;
        engine.Them.Vy = 0.0;

        var buffIdx = -1;
        var debuffIdx = -1;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            if (engine.Blocks[i].Kind == BlockKind.Buff && buffIdx < 0)
            {
                buffIdx = i;
                engine.Blocks[i].X = 2.20;
                engine.Blocks[i].Y = 3.00;
                engine.Blocks[i].Out = false;
            }
            else if (engine.Blocks[i].Kind == BlockKind.Debuff && debuffIdx < 0)
            {
                debuffIdx = i;
                engine.Blocks[i].X = 3.00;
                engine.Blocks[i].Y = 2.40;
                engine.Blocks[i].Out = false;
            }
        }
        Assert.True(buffIdx >= 0 && debuffIdx >= 0);

        var platform = scenario.Field.Platform;
        var obs11 = ScoreBlockExhibition.BuildObservation(engine, buffIdx, platform, scenario.Field.MatchDuration, true, 100.0);
        var obs26 = ScoreBlockExhibition.BuildObservationV2(engine, buffIdx, platform, scenario.Field.MatchDuration, true, 100.0);

        Assert.Equal(26, obs26.Length);
        Assert.All(obs26, v => Assert.True(double.IsFinite(v) && v >= -1.0 && v <= 1.0));
        for (var i = 0; i < 11; i++)
        {
            Assert.Equal(obs11[i], obs26[i], 12);
        }

        // Heading (cos 0, sin 0)
        Assert.Equal(1.0, obs26[11], 9);
        Assert.Equal(0.0, obs26[12], 9);
        // Distance to +X edge = 0.10 / halfSide (1.20)
        Assert.Equal(0.10 / 1.20, obs26[13], 6);
        // Edge outward normal points +X in body frame (th=0)
        Assert.True(obs26[14] > 0.99);
        Assert.Equal(0.0, obs26[15], 6);
        // Opponent behind (-X) moving +X
        Assert.True(obs26[16] < 0.0);
        Assert.Equal(0.0, obs26[17], 6);
        Assert.True(obs26[18] > 0.0);
        Assert.Equal(1.0, obs26[20]);
        // Nearest debuff to the left (+Y)
        Assert.Equal(0.0, obs26[21], 6);
        Assert.True(obs26[22] > 0.0);
        Assert.Equal(1.0, obs26[23]);
        // Buff closest to +Y edge -> push outward direction (0, +1)
        Assert.Equal(0.0, obs26[24], 6);
        Assert.True(obs26[25] > 0.99);
    }

    [Fact]
    public void ScaleNormalizedAction_RemovesV2DeadbandAndCapsTurnRate()
    {
        var v2Vehicle = LoadScenario("wushu-ring-2026-mujoco-v2.json").Vehicles![RoleNames.Us];
        var (vMid, wMid) = ScoreBlockExhibition.ScaleNormalizedAction(0.5, -0.5, v2Vehicle);
        Assert.Equal(0.204, vMid, 6);
        Assert.Equal(-1.5, wMid, 6);

        var (vMax, wMax) = ScoreBlockExhibition.ScaleNormalizedAction(2.0, 2.0, v2Vehicle);
        Assert.Equal(v2Vehicle.MaxSpeed, vMax, 6);
        Assert.Equal(ScoreBlockExhibition.MaxNormalizedTurnRate, wMax, 6);
    }

    [Fact]
    public void ApplyEdgeSafetyShield_AttenuatesOutwardAndRetreatsWithoutBlockingInward()
    {
        var scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        engine.Us.WasOn = true;
        var maxSpeed = engine.Us.Vehicle.MaxSpeed;

        // Ensure on-stage via field placement (legacy backend honors X/Y directly).
        var legacyScenario = LoadScenario("wushu-ring-2026.json") with
        {
            Vehicles = scenario.Vehicles,
        };
        var legacyEngine = MatchEngineHost.Create(legacyScenario);
        legacyEngine.Arm();
        legacyEngine.Us.WasOn = true;

        // Far from edge: untouched
        legacyEngine.Us.X = 1.90;
        legacyEngine.Us.Y = 1.90;
        legacyEngine.Us.Th = 0.0;
        Assert.Equal((maxSpeed, 1.2), ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, maxSpeed, 1.2));

        // Soft margin (dist = 0.135, midpoint of [0.10, 0.17)): outward halved, inward untouched
        legacyEngine.Us.X = 2.965;
        legacyEngine.Us.Y = 1.90;
        legacyEngine.Us.Th = 0.0;
        var (softV, softW) = ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, maxSpeed, 0.8);
        Assert.Equal(maxSpeed * 0.5, softV, 6);
        Assert.Equal(0.8, softW, 6);
        Assert.Equal((-maxSpeed, 0.8), ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, -maxSpeed, 0.8));

        // Hard margin (dist = 0.06): outward forward forces reverse retreat; inward forward passes
        legacyEngine.Us.X = 3.04;
        var (retreatV, retreatW) = ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, maxSpeed, -0.5);
        Assert.Equal(-ScoreBlockExhibition.EdgeShieldRetreatFraction * maxSpeed, retreatV, 6);
        Assert.Equal(-0.5, retreatW, 6);

        // Hard margin facing inward (th = pi): backing outward forces forward retreat; driving inward passes
        legacyEngine.Us.Th = Math.PI;
        Assert.Equal((maxSpeed, 0.0), ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, maxSpeed, 0.0));
        var (fwdRetreatV, _) = ScoreBlockExhibition.ApplyEdgeSafetyShield(legacyEngine, -maxSpeed, 0.0);
        Assert.Equal(ScoreBlockExhibition.EdgeShieldRetreatFraction * maxSpeed, fwdRetreatV, 6);

        // Corner blend normal points along (+1, +1) / sqrt(2)
        var (cnx, cny) = ScoreBlockExhibition.NearestEdgeOutwardNormal(
            legacyEngine.Field, 3.04, 3.04, ScoreBlockExhibition.EdgeShieldSoftMargin);
        Assert.Equal(Math.Sqrt(0.5), cnx, 6);
        Assert.Equal(Math.Sqrt(0.5), cny, 6);

        _ = engine;
    }

    [Fact]
    public void EvaluateCombatEvents_PenalizesDebuffPushAndRewardsThemDrop()
    {
        var us = new RobotRuntime { Role = RoleNames.Us, Name = "我方" };
        var them = new RobotRuntime { Role = RoleNames.Them, Name = "对手" };
        var events = new[]
        {
            new CoreEvent
            {
                Seq = 1,
                Kind = EventKind.BlockScore,
                T = 1.0,
                Robot = us,
                Neutral = false,
                Cls = "score",
                Msg = "debuff",
                Data = new { block = "减益块", points = 6, scorer = RoleNames.Them, kind = "debuff" },
            },
            new CoreEvent
            {
                Seq = 2,
                Kind = EventKind.Drop,
                T = 2.0,
                Robot = them,
                Neutral = false,
                Cls = "score",
                Msg = "them drop",
                Data = new { role = RoleNames.Them, points = 1, scorer = RoleNames.Us },
            },
            new CoreEvent
            {
                Seq = 3,
                Kind = EventKind.Drop,
                T = 3.0,
                Robot = them,
                Neutral = true,
                Cls = "score",
                Msg = "neutral drop",
                Data = new { reason = "other_not_on_stage" },
            },
        };

        var (delta, debuffPushes, themDrops) = RlEnvCommand.EvaluateCombatEvents(events);
        Assert.Equal(1, debuffPushes);
        Assert.Equal(1, themDrops);
        Assert.Equal(-3.0, delta, 9);
    }

    [Fact]
    public void RlEnv_DefaultPathRemains11DimWithoutV2Keys()
    {
        var lines = RunRlEnv(
            ["--scenario", ScenarioPath("wushu-ring-2026-mujoco.json")],
            "{\"op\":\"reset\",\"seed\":42}\n" +
            "{\"op\":\"step\",\"v\":0.0,\"w\":0.0}\n" +
            "{\"op\":\"close\"}\n");
        using var reset = JsonDocument.Parse(lines[0]);
        using var step = JsonDocument.Parse(lines[1]);

        Assert.Equal(11, reset.RootElement.GetProperty("obs").GetArrayLength());
        Assert.Equal(11, step.RootElement.GetProperty("obs").GetArrayLength());
        var info = step.RootElement.GetProperty("info");
        Assert.False(info.TryGetProperty("us_debuff_pushes", out _));
        Assert.False(info.TryGetProperty("them_drops", out _));
        Assert.False(info.TryGetProperty("edge_shield_triggers", out _));
        Assert.False(info.TryGetProperty("opponent_controller", out _));
    }

    [Fact]
    public void RlEnv_V2CombatModeReturns26DimAndRotatesOpponents()
    {
        var lines = RunRlEnv(
            [
                "--scenario", ScenarioPath("wushu-ring-2026-mujoco-v2.json"),
                "--obs-profile", "v2",
                "--edge-shield",
                "--opponent-pool", "builtin,aggressor,rusher,guardian",
                "--reward", "combat-v1",
            ],
            "{\"op\":\"reset\",\"seed\":42}\n" +
            "{\"op\":\"step\",\"v\":0.5,\"w\":-0.2}\n" +
            "{\"op\":\"reset\",\"seed\":43}\n" +
            "{\"op\":\"step_fsm\"}\n" +
            "{\"op\":\"close\"}\n");

        using var r1 = JsonDocument.Parse(lines[0]);
        using var s1 = JsonDocument.Parse(lines[1]);
        using var r2 = JsonDocument.Parse(lines[2]);
        using var s2 = JsonDocument.Parse(lines[3]);

        Assert.Equal(26, r1.RootElement.GetProperty("obs").GetArrayLength());
        Assert.All(r1.RootElement.GetProperty("obs").EnumerateArray(),
            e => Assert.True(double.IsFinite(e.GetDouble()) && e.GetDouble() >= -1.0 && e.GetDouble() <= 1.0));
        Assert.Equal(26, s1.RootElement.GetProperty("obs").GetArrayLength());
        // 42 % 4 == 2 -> rusher; 43 % 4 == 3 -> guardian
        Assert.Equal("rusher", r1.RootElement.GetProperty("info").GetProperty("opponent_controller").GetString());
        Assert.Equal("guardian", r2.RootElement.GetProperty("info").GetProperty("opponent_controller").GetString());
        var info = s1.RootElement.GetProperty("info");
        Assert.True(info.TryGetProperty("us_debuff_pushes", out _));
        Assert.True(info.TryGetProperty("them_drops", out _));
        Assert.True(info.TryGetProperty("edge_shield_triggers", out _));
        Assert.Equal(26, s2.RootElement.GetProperty("obs").GetArrayLength());
    }

    [Fact]
    public void RlEnv_RejectsInvalidObsProfileAndOpponentPool()
    {
        var originalOut = Console.Out;
        try
        {
            using var out1 = new StringWriter();
            Console.SetOut(out1);
            Assert.Equal(2, RlEnvCommand.Run(["--obs-profile", "bad"]));
            using var err1 = JsonDocument.Parse(out1.ToString().Trim());
            Assert.Equal("error", err1.RootElement.GetProperty("type").GetString());

            using var out2 = new StringWriter();
            Console.SetOut(out2);
            Assert.Equal(2, RlEnvCommand.Run(["--opponent-pool", "builtin,not_a_style"]));
            using var err2 = JsonDocument.Parse(out2.ToString().Trim());
            Assert.Equal("error", err2.RootElement.GetProperty("type").GetString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void RlEnv_MaxPolicyTicksTruncatesAndRejectsInvalidValues()
    {
        var lines = RunRlEnv(
            [
                "--scenario", ScenarioPath("wushu-ring-2026-mujoco-v2.json"),
                "--obs-profile", "v2",
                "--max-policy-ticks", "2",
            ],
            "{\"op\":\"reset\",\"seed\":42}\n" +
            "{\"op\":\"step\",\"v\":0.0,\"w\":0.0}\n" +
            "{\"op\":\"step\",\"v\":0.0,\"w\":0.0}\n" +
            "{\"op\":\"close\"}\n");
        using var s1 = JsonDocument.Parse(lines[1]);
        using var s2 = JsonDocument.Parse(lines[2]);
        Assert.False(s1.RootElement.GetProperty("truncated").GetBoolean());
        Assert.True(s2.RootElement.GetProperty("truncated").GetBoolean());

        var originalOut = Console.Out;
        try
        {
            using var errOut = new StringWriter();
            Console.SetOut(errOut);
            Assert.Equal(2, RlEnvCommand.Run(["--max-policy-ticks", "0"]));
            using var err = JsonDocument.Parse(errOut.ToString().Trim());
            Assert.Equal("error", err.RootElement.GetProperty("type").GetString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void JsToFixed_HandlesScientificNotationAndSubDecimalValues()
    {
        Assert.Equal("-0.00", Js.ToFixed(-9.098835289478302e-5, 2));
        Assert.Equal("0.00", Js.ToFixed(1e-30, 2));
    }

    [Fact]
    public void RlEnv_ExportReplay_ReproducesBitForBit()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"rl-export-replay-{Guid.NewGuid():N}.json");
        try
        {
            var stdin = new System.Text.StringBuilder();
            stdin.Append("{\"op\":\"reset\",\"seed\":9002}\n");
            for (var i = 0; i < 25; i++)
            {
                stdin.Append("{\"op\":\"step\",\"v\":0.6,\"w\":0.1}\n");
            }
            stdin.Append(JsonSerializer.Serialize(new { op = "export_replay", path = tempPath, post_ticks = 10 })).Append('\n');
            stdin.Append("{\"op\":\"close\"}\n");

            var lines = RunRlEnv(
                [
                    "--scenario", ScenarioPath("wushu-ring-2026-mujoco-v2.json"),
                    "--obs-profile", "v2",
                    "--edge-shield",
                    "--reward", "combat-v1",
                ],
                stdin.ToString());

            using var exportedDoc = JsonDocument.Parse(lines[26]);
            Assert.Equal("replay_exported", exportedDoc.RootElement.GetProperty("type").GetString());
            Assert.True(File.Exists(tempPath));

            var file = ProtocolJson.Deserialize<ReplayFile>(File.ReadAllText(tempPath));
            Assert.Equal("sim-replay-v1", file.Format);
            Assert.True(file.Header.TickCount >= 25);
            Assert.Empty(file.Header.Validate());

            using var replayEngine = MatchEngineHost.CreateForReplay(file);
            var actionsByTick = file.Header.Ticks.ToDictionary(t => t.Tick, t => t.Actions);
            var commandsByTick = file.Header.Ticks
                .Where(t => t.Commands is { Count: > 0 })
                .ToDictionary(t => t.Tick, t => t.Commands!);

            var fingerprints = new List<string>();
            replayEngine.Arm();
            var lastTick = Math.Max(file.Ticks, file.Header.Ticks.Count > 0 ? file.Header.Ticks[^1].Tick : 0);
            for (var tick = 1; tick <= lastTick && !replayEngine.Done; tick++)
            {
                if (commandsByTick.TryGetValue(tick, out var commands))
                {
                    foreach (var command in commands)
                    {
                        var parts = command.Split(':', 3);
                        if (parts.Length == 3 && parts[0] == "restart")
                        {
                            replayEngine.RestartPenalty(parts[1], parts[2]);
                        }
                        else if (parts.Length == 2 && parts[0] == "restart_robot" && RoleNames.IsKnownRole(parts[1]))
                        {
                            replayEngine.RestartRobot(parts[1]);
                        }
                    }
                }
                actionsByTick.TryGetValue(tick, out var actions);
                var snapshot = replayEngine.Tick(
                    actions?.GetValueOrDefault(RoleNames.Us),
                    actions?.GetValueOrDefault(RoleNames.Them));
                if (snapshot.Events is { Count: > 0 })
                {
                    foreach (var evt in snapshot.Events)
                    {
                        fingerprints.Add($"{evt.Seq}|{evt.Tick}|{evt.Type}|{evt.Cls}|{evt.Msg}");
                    }
                }
            }

            Assert.Equal(file.FinalScores.Us, replayEngine.Scores.Us);
            Assert.Equal(file.FinalScores.Them, replayEngine.Scores.Them);
            Assert.Equal(file.EventFingerprints, fingerprints);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ResolveExhibitionAction_HandlesV1PassThroughV2ScalingEdgeShieldAndClearsMetadata()
    {
        var v2Scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var legacyScenario = LoadScenario("wushu-ring-2026.json") with { Vehicles = v2Scenario.Vehicles };
        using var engine = MatchEngineHost.Create(legacyScenario);
        engine.Arm();
        engine.Us.WasOn = true;
        engine.Us.X = 1.90;
        engine.Us.Y = 1.90;
        engine.Us.Th = 0.0;

        // Legacy physical action passes through untouched.
        var physical = new RobotAction { V = 0.3, W = -0.4, RequestId = "1" };
        Assert.Same(physical, ScoreBlockExhibition.ResolveExhibitionAction(engine, physical));

        // v2 normalized scaling maps [-1,1] via vehicle limits and clears metadata.
        var scaled = ScoreBlockExhibition.ResolveExhibitionAction(engine, new RobotAction
        {
            V = 0.5,
            W = -0.5,
            RequestId = "2",
            ActionSpace = RobotActionSpaces.NormalizedV2,
            EdgeShield = true,
        });
        Assert.Equal(0.204, scaled.V, 6);
        Assert.Equal(-1.5, scaled.W, 6);
        Assert.Null(scaled.ActionSpace);
        Assert.Null(scaled.EdgeShield);
        Assert.Equal("2", scaled.RequestId);

        // Near +X edge facing outward: hard shield forces reverse retreat.
        engine.Us.X = 3.04;
        var shielded = ScoreBlockExhibition.ResolveExhibitionAction(engine, new RobotAction
        {
            V = 1.0,
            W = 0.0,
            RequestId = "3",
            ActionSpace = RobotActionSpaces.NormalizedV2,
            EdgeShield = true,
        });
        var maxSpeed = engine.Us.Vehicle.MaxSpeed;
        Assert.Equal(-ScoreBlockExhibition.EdgeShieldRetreatFraction * maxSpeed, shielded.V, 6);
        Assert.Null(shielded.ActionSpace);
        Assert.Null(shielded.EdgeShield);
    }

    [Fact]
    public void MatchRunnerExhibition_InjectsBoth11And26DimObservations()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempScript = Path.Combine(Path.GetTempPath(), $"rl-v2-probe-{Guid.NewGuid():N}.py");
        var tempLog = Path.Combine(Path.GetTempPath(), $"rl-v2-probe-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempScript, $$"""
import json, sys
for line in sys.stdin:
    frame = json.loads(line)
    req_id = frame.get("requestId")
    if "rlObservation" in frame or "rlObservationV2" in frame:
        with open({{JsonSerializer.Serialize(tempLog)}}, "w", encoding="utf-8") as f:
            json.dump({"len11": len(frame.get("rlObservation") or []),
                       "len26": len(frame.get("rlObservationV2") or []),
                       "prefix_equal": frame.get("rlObservation") == (frame.get("rlObservationV2") or [])[:11]}, f)
        out = {"v": 0.5, "w": -0.25, "actionSpace": "normalized_v2", "edgeShield": True}
    else:
        out = {"v": 0.0, "w": 0.0}
    if req_id is not None:
        out["requestId"] = req_id
    sys.stdout.write(json.dumps(out) + "\n")
    sys.stdout.flush()
""");
            var scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json") with
            {
                Seed = 10042,
                Field = LoadScenario("wushu-ring-2026-mujoco-v2.json").Field with { MatchDuration = 6.0 },
            };
            var result = MatchRunner.Run(scenario, new MatchRunner.Options
            {
                StartAtScoreBlock = true,
                ControllerUs = $"py -3.12 -X utf8 \"{tempScript}\"",
                TimeoutMs = 3000,
            });
            Assert.NotNull(result.Exhibition);
            Assert.True(result.Exhibition!.Handoff);
            Assert.Equal(0, result.UsFaults);
            Assert.Equal(0, result.ThemFaults);
            Assert.True(File.Exists(tempLog));
            using var doc = JsonDocument.Parse(File.ReadAllText(tempLog));
            Assert.Equal(11, doc.RootElement.GetProperty("len11").GetInt32());
            Assert.Equal(26, doc.RootElement.GetProperty("len26").GetInt32());
            Assert.True(doc.RootElement.GetProperty("prefix_equal").GetBoolean());
        }
        finally
        {
            if (File.Exists(tempScript)) File.Delete(tempScript);
            if (File.Exists(tempLog)) File.Delete(tempLog);
        }
    }

    [Fact]
    public void TrainingPhysicsFactory_EvictsLruModelsAtCapacityLimit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var baseScenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var factory = new Sim.Mujoco.MujocoTrainingPhysicsBackendFactory(maxCachedModels: 2);
        try
        {
            foreach (var scale in new[] { 0.85, 1.0, 1.15, 1.3 })
            {
                var sc = baseScenario with
                {
                    Physics = baseScenario.Physics! with { WheelSlideFrictionScale = scale },
                };
                using var engine = MatchEngineHost.Create(sc, null, factory);
                engine.Arm();
                engine.Tick();
                Assert.InRange(factory.CachedModelCount, 1, 2);
            }
            Assert.Equal(4, factory.CompileCount);
            Assert.Equal(2, factory.CachedModelCount);
        }
        finally
        {
            factory.ReleaseAll();
        }
        Assert.Equal(0, factory.CachedModelCount);
    }

    [Fact]
    public void RlEnv_DrMixedWithBuckets_ReturnsDeterministicPresetAndFinite26DimObs()
    {
        if (!OperatingSystem.IsWindows()) return;

        var scenarioPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "scenarios", "wushu-ring-2026-mujoco-v2.json"));
        var lines = RunRlEnv(
            ["--scenario", scenarioPath, "--obs-profile", "v2", "--edge-shield", "--reward", "combat-v1",
             "--dr", "mixed", "--dr-buckets", "4"],
            "{\"op\":\"reset\",\"seed\":100}\n{\"op\":\"reset\",\"seed\":104}\n{\"op\":\"close\"}\n");

        var resets = lines.Where(l => l.Contains("\"type\":\"reset\"")).ToArray();
        Assert.Equal(2, resets.Length);
        using var r1 = JsonDocument.Parse(resets[0]);
        using var r2 = JsonDocument.Parse(resets[1]);
        var p1 = r1.RootElement.GetProperty("info").GetProperty("dr_preset").GetString();
        var p2 = r2.RootElement.GetProperty("info").GetProperty("dr_preset").GetString();
        Assert.Equal(p1, p2);
        Assert.Contains(p1, new[] { "off", "mild", "heavy" });
        foreach (var doc in new[] { r1, r2 })
        {
            var obs = doc.RootElement.GetProperty("obs").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            Assert.Equal(26, obs.Length);
            Assert.All(obs, v => Assert.True(double.IsFinite(v) && v is >= -1.0 and <= 1.0));
        }
    }

    [Fact]
    public void BuildObservationV3E2E_ExtendsV2AndGuardsMissingTargetNaN()
    {
        var scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        using var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        engine.Us.X = 0.95;
        engine.Us.Y = 0.30;
        engine.Us.Th = -Math.PI / 2.0;
        engine.Us.Pitch = 0.25;

        var buffIdx = engine.Blocks.ToList().FindIndex(b => b.Kind == BlockKind.Buff);
        var platform = scenario.Field.Platform;
        var obs26 = ScoreBlockExhibition.BuildObservationV2(engine, buffIdx, platform, scenario.Field.MatchDuration, false, 120.0);
        var obs32 = ScoreBlockExhibition.BuildObservationV3E2E(engine, buffIdx, platform, scenario.Field.MatchDuration, false, 120.0);

        Assert.Equal(32, obs32.Length);
        Assert.All(obs32, v => Assert.True(double.IsFinite(v) && v is >= -1.0 and <= 1.0));
        for (var i = 0; i < 26; i++)
        {
            Assert.Equal(obs26[i], obs32[i], 12);
        }
        // Nearest mount point (0.95, 0.70) is behind robot facing -Y -> negative forward in body frame.
        Assert.True(obs32[26] < -0.15);
        Assert.Equal(0.0, obs32[27], 6);
        // Platform center (1.90, 1.90) is behind and to the left (world +X when facing -Y) -> negative forward, positive left.
        Assert.True(obs32[28] < -0.5);
        Assert.True(obs32[29] > 0.3);
        Assert.Equal(0.0, obs32[30], 9);
        Assert.Equal(0.25 / (Math.PI / 2.0), obs32[31], 6);

        // targetIndex == -1 must emit finite 0.0 (no NaN)
        var obsNoTarget = ScoreBlockExhibition.BuildObservationV3E2E(engine, -1, platform, scenario.Field.MatchDuration, false, 120.0);
        Assert.All(obsNoTarget, v => Assert.True(double.IsFinite(v) && v is >= -1.0 and <= 1.0));
        Assert.Equal(0.0, obsNoTarget[2], 9);
        Assert.Equal(0.0, obsNoTarget[3], 9);
    }

    [Fact]
    public void ApplyEdgeSafetyShield_IsNoOpInAisleAndDuringInwardClimb()
    {
        var v2Scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var legacyScenario = LoadScenario("wushu-ring-2026.json") with { Vehicles = v2Scenario.Vehicles };
        using var engine = MatchEngineHost.Create(legacyScenario);
        engine.Arm();
        var maxSpeed = engine.Us.Vehicle.MaxSpeed;

        // In the aisle (off-stage, WasOn=false): shield must never alter reverse or forward actions.
        engine.Us.WasOn = false;
        engine.Us.X = 0.95;
        engine.Us.Y = 0.30;
        engine.Us.Th = -Math.PI / 2.0;
        Assert.Equal((-maxSpeed, 0.4), ScoreBlockExhibition.ApplyEdgeSafetyShield(engine, -maxSpeed, 0.4));
        Assert.Equal((maxSpeed, -0.4), ScoreBlockExhibition.ApplyEdgeSafetyShield(engine, maxSpeed, -0.4));

        // Climbing just inside south edge (WasOn=true, y=0.73): reversing inward (facing -Y) passes unattenuated.
        engine.Us.WasOn = true;
        engine.Us.Y = 0.73;
        Assert.Equal((-maxSpeed, 0.0), ScoreBlockExhibition.ApplyEdgeSafetyShield(engine, -maxSpeed, 0.0));
        // Driving forward off south edge (facing -Y) IS intercepted.
        var (blockedV, _) = ScoreBlockExhibition.ApplyEdgeSafetyShield(engine, maxSpeed, 0.0);
        Assert.Equal(-ScoreBlockExhibition.EdgeShieldRetreatFraction * maxSpeed, blockedV, 6);
    }

    [Fact]
    public void RlEnv_V3E2ET0Mode_StartsAtZeroAndIsDeterministicWithRandomSpawn()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenarioPath = ScenarioPath("wushu-ring-2026-mujoco-v2.json");
        var lines = RunRlEnv(
            [
                "--scenario", scenarioPath,
                "--obs-profile", "v3_e2e",
                "--start-phase", "t0",
                "--reward", "e2e-v1",
                "--edge-shield",
                "--random-start-prob", "0.5",
                "--opponent-pool", "builtin,aggressor,rusher,guardian",
            ],
            "{\"op\":\"reset\",\"seed\":42}\n" +
            "{\"op\":\"step\",\"v\":-0.8,\"w\":0.0}\n" +
            "{\"op\":\"reset\",\"seed\":42}\n" +
            "{\"op\":\"close\"}\n");

        using var r1 = JsonDocument.Parse(lines[0]);
        using var s1 = JsonDocument.Parse(lines[1]);
        using var r2 = JsonDocument.Parse(lines[2]);

        Assert.Equal(32, r1.RootElement.GetProperty("obs").GetArrayLength());
        Assert.Equal(0, r1.RootElement.GetProperty("info").GetProperty("entry_tick").GetInt32());
        Assert.Equal("e2e_t0", r1.RootElement.GetProperty("info").GetProperty("phase").GetString());
        Assert.Equal("t0", r1.RootElement.GetProperty("info").GetProperty("start_phase").GetString());
        Assert.Equal(32, s1.RootElement.GetProperty("obs").GetArrayLength());
        Assert.True(s1.RootElement.GetProperty("info").TryGetProperty("mounted_ever", out _));
        Assert.True(s1.RootElement.GetProperty("info").TryGetProperty("center_reached", out _));
        Assert.True(s1.RootElement.GetProperty("info").TryGetProperty("remount_count", out _));
        Assert.Equal(r1.RootElement.GetProperty("obs").GetRawText(), r2.RootElement.GetProperty("obs").GetRawText());
        Assert.All(s1.RootElement.GetProperty("obs").EnumerateArray(),
            e => Assert.True(double.IsFinite(e.GetDouble()) && e.GetDouble() is >= -1.0 and <= 1.0));
    }

    [Fact]
    public void BuildObservationV4E2E_42Dim_NoClipping_RealVelocity_DebuffHazard_And_SecondBuff()
    {
        var scenario = LoadScenario("wushu-ring-2026.json") with
        {
            Vehicles = LoadScenario("wushu-ring-2026-mujoco-v2.json").Vehicles,
        };
        var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        var maxSpeed = engine.Us.Vehicle.MaxSpeed;
        engine.Us.X = 2.86;   // edge dist = 0.24m (center on platform, corners near lip)
        engine.Us.Y = 1.90;
        engine.Us.Th = 0.0;
        engine.Us.V = maxSpeed;   // commanded full forward
        engine.Us.Vx = -0.10;     // actual physical velocity moving backward!
        engine.Us.Vy = 0.05;
        engine.Us.Omega = 0.4;
        engine.Them.X = 2.20;
        engine.Them.Y = 1.90;
        engine.Them.Th = Math.PI / 2.0;
        engine.Them.Vx = maxSpeed * 1.2 - 0.10; // relVx = 1.2 * maxSpeed (< 2*maxSpeed -> not saturated)
        engine.Them.Vy = 0.05;

        var buffIndices = new List<int>();
        var debuffIdx = -1;
        for (var i = 0; i < engine.Blocks.Count; i++)
        {
            if (engine.Blocks[i].Kind == BlockKind.Buff)
            {
                buffIndices.Add(i);
                engine.Blocks[i].Out = false;
            }
            else if (engine.Blocks[i].Kind == BlockKind.Debuff && debuffIdx < 0)
            {
                debuffIdx = i;
                engine.Blocks[i].Out = false;
            }
        }
        Assert.True(buffIndices.Count >= 2 && debuffIdx >= 0);
        // Primary buff in former clipped zone (2.95, 2.95) and closest to +X/+Y corner
        engine.Blocks[buffIndices[0]].X = 2.95;
        engine.Blocks[buffIndices[0]].Y = 1.90;
        engine.Blocks[buffIndices[0]].Vx = 0.10;
        engine.Blocks[buffIndices[0]].Vy = 0.0;
        engine.Blocks[buffIndices[1]].X = 1.50;
        engine.Blocks[buffIndices[1]].Y = 1.40;
        // Put debuff straight behind primary buff along +X push normal -> high hazard
        engine.Blocks[debuffIdx].X = 3.05;
        engine.Blocks[debuffIdx].Y = 1.90;

        var obs = ScoreBlockExhibition.BuildObservationV4E2E(
            engine, buffIndices[0], scenario.Field.Platform, scenario.Field.MatchDuration, 60.0,
            prevCmdV: 0.75, prevCmdW: -0.25, prevShieldActive: true);

        Assert.Equal(42, obs.Length);
        Assert.All(obs, v => Assert.True(double.IsFinite(v) && v is >= -1.0 and <= 1.0));
        // [2..3] centered target coords (no hard clipping to 1.0 at x=2.95)
        Assert.Equal((2.95 - 1.90) / 1.20, obs[2], 6);
        Assert.True(obs[2] < 1.0);
        // [4..5] actual physical velocity, NOT commanded us.V!
        Assert.Equal(-0.10 / maxSpeed, obs[4], 6);
        Assert.Equal(0.05 / maxSpeed, obs[5], 6);
        // [7] signed edge dist positive inside, [8] center on platform == 1.0
        Assert.Equal(0.24 / 1.20, obs[7], 6);
        Assert.Equal(1.0, obs[8]);
        Assert.True(ScoreBlockExhibition.SignedEdgeDistance(engine.Field, 0.50, 1.90) < 0.0);
        Assert.Equal(0.0, ScoreBlockExhibition.SignedEdgeDistance(engine.Field, 0.70, 1.90), 9);
        // [18] opponent relVx / (2*maxSpeed) does NOT saturate at 1.2*maxSpeed
        Assert.Equal(0.60, obs[18], 6);
        Assert.True(obs[18] < 1.0);
        // [20..21] opponent relative heading cos/sin(pi/2)
        Assert.Equal(0.0, obs[20], 6);
        Assert.Equal(1.0, obs[21], 6);
        // [26] debuff in push corridor hazard > 0.5; move debuff off-axis -> 0.0
        Assert.True(obs[26] > 0.5, $"expected high hazard, got {obs[26]}");
        engine.Blocks[debuffIdx].Y = 2.80;
        var obsSafe = ScoreBlockExhibition.BuildObservationV4E2E(
            engine, buffIndices[0], scenario.Field.Platform, scenario.Field.MatchDuration, 60.0);
        Assert.Equal(0.0, obsSafe[26], 9);
        // [29..30] target buff velocity
        Assert.Equal(0.10 / maxSpeed, obs[29], 6);
        // [31..33] second buff exposed
        Assert.Equal(1.0, obs[33]);
        Assert.True(obs[31] < 0.0);
        // [39..41] prev cmd + shield echo
        Assert.Equal(0.75, obs[39], 6);
        Assert.Equal(-0.25, obs[40], 6);
        Assert.Equal(1.0, obs[41]);
        // Diagonal continuity of push normal (soft corner blend = 0.25m)
        engine.Blocks[buffIndices[0]].X = 2.95;
        engine.Blocks[buffIndices[0]].Y = 2.95;
        var obsDiag = ScoreBlockExhibition.BuildObservationV4E2E(
            engine, buffIndices[0], scenario.Field.Platform, scenario.Field.MatchDuration, 60.0);
        Assert.Equal(Math.Sqrt(0.5), obsDiag[27], 5);
        Assert.Equal(Math.Sqrt(0.5), obsDiag[28], 5);
    }

    [Fact]
    public void RlEnv_V4E2E_RandomStartSurvivesDR_And_DecouplesOpponentFromDrBucket()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenarioPath = ScenarioPath("wushu-ring-2026-mujoco-v2.json");
        var baseScenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var usZone = baseScenario.Field.StartZones[RoleNames.Us];
        var req = new System.Text.StringBuilder();
        for (var seed = 1000; seed < 1016; seed++)
        {
            req.Append("{\"op\":\"reset\",\"seed\":").Append(seed).Append(",\"trace\":true}\n");
        }
        req.Append("{\"op\":\"close\"}\n");

        var lines = RunRlEnv(
            [
                "--scenario", scenarioPath,
                "--obs-profile", "v4_e2e",
                "--start-phase", "t0",
                "--reward", "e2e-v2",
                "--edge-shield",
                "--dr", "mild",
                "--dr-buckets", "16",
                "--random-start-prob", "1.0",
                "--opponent-pool", "builtin,aggressor,rusher,guardian",
                "--them-pack-pool", "default,2027-v3,wedge-low",
            ],
            req.ToString());

        var outsideStartZone = 0;
        var oppByMod4 = new Dictionary<int, HashSet<string>>();
        var themPacks = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 16; i++)
        {
            var seed = 1000 + i;
            using var doc = JsonDocument.Parse(lines[i]);
            var obs = doc.RootElement.GetProperty("obs");
            Assert.Equal(42, obs.GetArrayLength());
            Assert.All(obs.EnumerateArray(),
                e => Assert.True(double.IsFinite(e.GetDouble()) && e.GetDouble() is >= -1.0 and <= 1.0));
            var info = doc.RootElement.GetProperty("info");
            var opp = info.GetProperty("opponent_controller").GetString()!;
            themPacks.Add(info.GetProperty("them_pack").GetString()!);
            if (!oppByMod4.TryGetValue(seed % 4, out var set))
            {
                oppByMod4[seed % 4] = set = new HashSet<string>(StringComparer.Ordinal);
            }
            set.Add(opp);
            var usTrace = info.GetProperty("trace").GetProperty("us");
            var ux = usTrace.GetProperty("x").GetDouble();
            var uy = usTrace.GetProperty("y").GetDouble();
            if (ux < usZone.MinX || ux > usZone.MaxX || uy < usZone.MinY || uy > usZone.MaxY)
            {
                outsideStartZone++;
            }
        }
        Assert.True(outsideStartZone >= 8, $"expected DR-safe random spawns outside StartZones[Us], got {outsideStartZone}/16");
        Assert.True(oppByMod4.Values.Any(s => s.Count > 1), "opponent should not remain locked to seed % 4");
        Assert.True(themPacks.Count >= 2, $"expected multiple them_pack values, got [{string.Join(", ", themPacks)}]");
    }

    [Fact]
    public void RlEnv_V4E2E_RandomStartProb035_HasUniformMix32Avalanche()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenarioPath = ScenarioPath("wushu-ring-2026-mujoco-v2.json");
        var baseScenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var usZone = baseScenario.Field.StartZones[RoleNames.Us];
        var req = new System.Text.StringBuilder();
        for (var seed = 1000; seed < 1030; seed++)
        {
            req.Append("{\"op\":\"reset\",\"seed\":").Append(seed).Append(",\"trace\":true}\n");
        }
        req.Append("{\"op\":\"close\"}\n");

        var lines = RunRlEnv(
            [
                "--scenario", scenarioPath,
                "--obs-profile", "v4_e2e",
                "--start-phase", "t0",
                "--reward", "e2e-v2",
                "--dr", "mild",
                "--dr-buckets", "32",
                "--random-start-prob", "0.35",
                "--opponent-pool", "builtin,aggressor,rusher,guardian,mbri",
                "--them-pack-pool", "default,2027-v3,wedge-low",
            ],
            req.ToString());

        var outside = 0;
        for (var i = 0; i < 30; i++)
        {
            using var doc = JsonDocument.Parse(lines[i]);
            var usTrace = doc.RootElement.GetProperty("info").GetProperty("trace").GetProperty("us");
            var ux = usTrace.GetProperty("x").GetDouble();
            var uy = usTrace.GetProperty("y").GetDouble();
            if (ux < usZone.MinX || ux > usZone.MaxX || uy < usZone.MinY || uy > usZone.MaxY)
            {
                outside++;
            }
        }
        Assert.InRange(outside, 4, 20);
    }

    [Fact]
    public void RlEnv_E2EV2Events_MatchesCompetitionPayoffs()
    {
        var us = new RobotRuntime { Role = RoleNames.Us, Name = "我方" };
        var them = new RobotRuntime { Role = RoleNames.Them, Name = "对手" };
        var events = new[]
        {
            new CoreEvent
            {
                Seq = 1, Kind = EventKind.BlockScore, T = 1.0, Robot = us, Neutral = false, Cls = "score", Msg = "debuff",
                Data = new { block = "减益块", points = 6, scorer = RoleNames.Them, kind = "debuff" },
            },
            new CoreEvent
            {
                Seq = 2, Kind = EventKind.Drop, T = 2.0, Robot = them, Neutral = false, Cls = "score", Msg = "them drop",
                Data = new { role = RoleNames.Them, points = 1, scorer = RoleNames.Us },
            },
            new CoreEvent
            {
                Seq = 3, Kind = EventKind.ScoreClock, T = 12.0, Robot = us, Neutral = false, Cls = "score", Msg = "clock us",
            },
            new CoreEvent
            {
                Seq = 4, Kind = EventKind.ScoreClock, T = 22.0, Robot = them, Neutral = false, Cls = "score", Msg = "clock them",
            },
            new CoreEvent
            {
                Seq = 5, Kind = EventKind.Inactivity, T = 32.0, Robot = us, Neutral = false, Cls = "warn", Msg = "inactive",
            },
        };
        var (delta, debuffPushes, themDrops, scUs, scThem, inactUs) = RlEnvCommand.EvaluateE2EV2Events(events);
        Assert.Equal(1, debuffPushes);
        Assert.Equal(1, themDrops);
        Assert.Equal(1, scUs);
        Assert.Equal(1, scThem);
        Assert.Equal(1, inactUs);
        // -12.0 + 2.5 + 0.8 - 0.8 - 1.5 = -11.0
        Assert.Equal(-11.0, delta, 9);
    }

    [Fact]
    public void RlEnv_E2EV3Events_MatchesFullMatchPayoffs()
    {
        var us = new RobotRuntime { Role = RoleNames.Us, Name = "我方" };
        var them = new RobotRuntime { Role = RoleNames.Them, Name = "对手" };
        var events = new[]
        {
            new CoreEvent
            {
                Seq = 1, Kind = EventKind.BlockScore, T = 1.0, Robot = us, Neutral = false, Cls = "score", Msg = "debuff",
                Data = new { block = "减益块", points = 6, scorer = RoleNames.Them, kind = "debuff" },
            },
            new CoreEvent
            {
                Seq = 2, Kind = EventKind.Drop, T = 2.0, Robot = them, Neutral = false, Cls = "score", Msg = "them drop",
                Data = new { role = RoleNames.Them, points = 1, scorer = RoleNames.Us },
            },
            new CoreEvent
            {
                Seq = 3, Kind = EventKind.ScoreClock, T = 12.0, Robot = us, Neutral = false, Cls = "score", Msg = "clock us",
            },
            new CoreEvent
            {
                Seq = 4, Kind = EventKind.ScoreClock, T = 22.0, Robot = them, Neutral = false, Cls = "score", Msg = "clock them",
            },
            new CoreEvent
            {
                Seq = 5, Kind = EventKind.Inactivity, T = 32.0, Robot = us, Neutral = false, Cls = "warn", Msg = "inactive",
            },
        };
        var (delta, debuffPushes, themDrops, scUs, scThem, inactUs) = RlEnvCommand.EvaluateE2EV3Events(events);
        Assert.Equal(1, debuffPushes);
        Assert.Equal(1, themDrops);
        Assert.Equal(1, scUs);
        Assert.Equal(1, scThem);
        Assert.Equal(1, inactUs);
        // -12.0 + 4.5 + 1.2 - 1.2 - 1.5 = -9.0
        Assert.Equal(-9.0, delta, 9);
    }

    [Fact]
    public void RlEnv_E2EV3_DoesNotTerminateEarlyOnAllBuffsOutOrTwoDrops()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scenarioPath = ScenarioPath("wushu-ring-2026-mujoco-v2.json");
        var req = new System.Text.StringBuilder();
        req.Append("{\"op\":\"reset\",\"seed\":11}\n");
        for (var i = 0; i < 60; i++)
        {
            req.Append("{\"op\":\"step\",\"v\":0.0,\"w\":0.0}\n");
        }
        req.Append("{\"op\":\"close\"}\n");

        var lines = RunRlEnv(
            [
                "--scenario", scenarioPath,
                "--obs-profile", "v4_e2e",
                "--start-phase", "t0",
                "--reward", "e2e-v3",
                "--edge-shield",
                "--us-pack", "2027-v3",
                "--opponent-pool", "mbri",
                "--max-policy-ticks", "2400",
            ],
            req.ToString());

        using var last = JsonDocument.Parse(lines[60]);
        var obs = last.RootElement.GetProperty("obs");
        Assert.Equal(42, obs.GetArrayLength());
        Assert.All(obs.EnumerateArray(),
            e => Assert.True(double.IsFinite(e.GetDouble()) && e.GetDouble() is >= -1.0 and <= 1.0));
        Assert.False(last.RootElement.GetProperty("terminated").GetBoolean());
        Assert.False(last.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void RlEnv_E2EV2Remount_TriggersOnMultiTickCrossing()
    {
        var awaiting = true;
        var leftPlatform = false;
        var remountCount = 0;

        // Tick 1: off platform after drop
        Assert.False(RlEnvCommand.TryConsumeE2EV2Remount(
            hasMountedEver: true,
            ref awaiting, ref leftPlatform,
            centerOnAfter: false, mountConfirmed: false,
            usDrops: 1, ref remountCount));
        Assert.True(leftPlatform);
        Assert.Equal(0, remountCount);

        // Tick 2: crosses edge (centerOnAfter=true, signedEdge=0.04 < 0.12 -> mountConfirmed=false)
        Assert.False(RlEnvCommand.TryConsumeE2EV2Remount(
            hasMountedEver: true,
            ref awaiting, ref leftPlatform,
            centerOnAfter: true, mountConfirmed: false,
            usDrops: 1, ref remountCount));
        Assert.True(awaiting);
        Assert.True(leftPlatform);
        Assert.Equal(0, remountCount);

        // Tick 3: clears 0.12m (mountConfirmed=true) -> consumes remount once
        Assert.True(RlEnvCommand.TryConsumeE2EV2Remount(
            hasMountedEver: true,
            ref awaiting, ref leftPlatform,
            centerOnAfter: true, mountConfirmed: true,
            usDrops: 1, ref remountCount));
        Assert.False(awaiting);
        Assert.False(leftPlatform);
        Assert.Equal(1, remountCount);

        // Tick 4: stays on platform -> must not double count
        Assert.False(RlEnvCommand.TryConsumeE2EV2Remount(
            hasMountedEver: true,
            ref awaiting, ref leftPlatform,
            centerOnAfter: true, mountConfirmed: true,
            usDrops: 1, ref remountCount));
        Assert.Equal(1, remountCount);
    }

    [Fact]
    public void RlEnv_TargetLastContactRole_PreservesScoreTimeSnapshotInT0Only()
    {
        // Multi-buff t0 mode keeps scoring snapshot even if "them" later touches the scored block off-stage.
        Assert.Equal("us", RlEnvCommand.ResolveTargetLastContactRole(
            RlEnvCommand.StartPhaseT0,
            targetBlockScores: 1,
            targetIndex: 0,
            lastScoredTargetIndex: 0,
            lastScoredContactRole: "us",
            currentBlockLastContactRole: "them"));
        // Different target index falls back to current block contact role.
        Assert.Equal("them", RlEnvCommand.ResolveTargetLastContactRole(
            RlEnvCommand.StartPhaseT0,
            targetBlockScores: 1,
            targetIndex: 1,
            lastScoredTargetIndex: 0,
            lastScoredContactRole: "us",
            currentBlockLastContactRole: "them"));
        // Legacy score_block phase stays unchanged (reads current contact role directly).
        Assert.Equal("them", RlEnvCommand.ResolveTargetLastContactRole(
            RlEnvCommand.StartPhaseScoreBlock,
            targetBlockScores: 1,
            targetIndex: 0,
            lastScoredTargetIndex: 0,
            lastScoredContactRole: "us",
            currentBlockLastContactRole: "them"));
    }

    [Fact]
    public void ExhibitionSession_E2E_PopulatesV4Observation_WithoutBreakingV3()
    {
        var scenario = LoadScenario("wushu-ring-2026-mujoco-v2.json");
        var engine = MatchEngineHost.Create(scenario);
        engine.Arm();
        var session = ScoreBlockExhibition.ExhibitionSession.CreateFromT0(engine);
        var obsBefore = session.BuildObservation(engine);
        Assert.NotNull(obsBefore.RlObservationV3E2E);
        Assert.Equal(32, obsBefore.RlObservationV3E2E!.Length);
        Assert.NotNull(obsBefore.RlObservationV4E2E);
        Assert.Equal(42, obsBefore.RlObservationV4E2E!.Length);
        Assert.Equal(0.0, obsBefore.RlObservationV4E2E[39], 9);
        Assert.Equal(0.0, obsBefore.RlObservationV4E2E[40], 9);
        Assert.Equal(0.0, obsBefore.RlObservationV4E2E[41], 9);

        var resolved = session.ResolveAction(engine, new RobotAction
        {
            V = 0.6,
            W = -0.3,
            ActionSpace = RobotActionSpaces.NormalizedV2,
            EdgeShield = true,
        });
        Assert.Null(resolved.ActionSpace);
        var obsAfter = session.BuildObservation(engine);
        Assert.Equal(32, obsAfter.RlObservationV3E2E!.Length);
        Assert.Equal(0.6, obsAfter.RlObservationV4E2E![39], 6);
        Assert.Equal(-0.3, obsAfter.RlObservationV4E2E[40], 6);
    }

    private static string[] RunRlEnv(string[] args, string stdinText)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        using var input = new StringReader(stdinText);
        using var output = new StringWriter();
        try
        {
            Console.SetIn(input);
            Console.SetOut(output);
            Assert.Equal(0, RlEnvCommand.Run(args));
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
        }
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}
