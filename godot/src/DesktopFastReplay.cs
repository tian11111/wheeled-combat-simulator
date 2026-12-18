// 桌面端「一键确定性推演当前配置并进入回放」纯逻辑（无 Godot 依赖，链进 Sim.Tests）：
// - 资格门禁：放行全部内置档与全赛程外部控制器（Manual）+ classifyRate / visionReplay；
//   明确拒绝 external_exhibition（RL 展演非门禁、不录回放）与 liveBridge / liveProcess
//   （活源流依赖帧到达时序，不可录普通确定性回放），以及编辑中/实车复盘中/运行中状态。
// - 推演循环：与 CLI MatchRunner.Run 同源确定性推进，外部进程沿用 DesktopPathResolver
//   仓库根工作目录与超时语义，保留可选 note 字段，并通过 MatchEngineHost.EnsureRecordable
//   门禁后产出可直接载入 MatchSession.LoadReplay 与保存落盘的标准 ReplayFile。

using Sim.Controller;
using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>一键确定性推演资格判定结果。</summary>
public sealed record FastReplayEligibility(bool Allowed, string? Reason);

/// <summary>确定性推演完成产物：标准 sim-replay-v1 回放 + 双方外部控制器 fault 计数。</summary>
public sealed record FastReplayOutcome(ReplayFile Replay, long UsFaults, long ThemFaults);

public static class DesktopFastReplay
{
    /// <summary>与 CLI MatchRunner.MaxTicks 保持一致的单场推演上限。</summary>
    public const int MaxTicks = 10_000;

    /// <summary>按契约判定当前桌面会话配置是否允许一键确定性推演并进入回放。</summary>
    public static FastReplayEligibility CheckEligibility(
        DesktopSettings settings,
        ControllerAssignment controllers,
        bool editorActive,
        bool realReviewOpen,
        bool alreadyRunning)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(controllers);

        if (alreadyRunning)
        {
            return new(false, "确定性推演正在后台运行中，请稍候");
        }
        if (editorActive)
        {
            return new(false, "布局编辑中不可推演回放，请先应用或退出布局编辑");
        }
        if (realReviewOpen)
        {
            return new(false, "实车复盘面板已打开，请先关闭复盘再推演回放");
        }
        if (controllers.Exhibition || (settings.UsController?.IsExhibition ?? false))
        {
            return new(false, "SCORE_BLOCK RL 展演按契约不可录制确定性回放；请改用内置档或外部全赛程（Manual）");
        }
        var visionSource = settings.Vision?.Source ?? VisionSources.ClassifyRate;
        if (visionSource is VisionSources.LiveBridge or VisionSources.LiveProcess)
        {
            return new(false, "实时视觉源（liveBridge / liveProcess）依赖帧到达时序，不可录制确定性回放；请切换为 classifyRate 或 visionReplay");
        }
        return new(true, null);
    }

    /// <summary>
    /// 在调用方线程（桌面端放后台 Task.Run）按当前确定性场景与控制器完整跑完一场并装配 ReplayFile。
    /// 任何异常或取消都会在 finally 中清理外部进程与引擎（含 MuJoCo 原生句柄）。
    /// </summary>
    public static FastReplayOutcome RunDeterministic(
        Scenario scenario,
        ControllerAssignment controllers,
        Func<IVisionAdapter?>? visionFactory = null,
        ContactResolveOptions? contactOptions = null,
        string? repoRoot = null,
        int maxTicks = MaxTicks,
        DomainRandomizationSummary? domainRandomization = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(controllers);
        if (controllers.Exhibition || controllers.Us.IsExhibition || controllers.Them.IsExhibition)
        {
            throw new InvalidOperationException("SCORE_BLOCK RL 展演不可运行确定性推演回放。");
        }

        using var engine = MatchEngineHost.Create(scenario, visionFactory?.Invoke(), contactOptions);
        engine.DomainRandomization = domainRandomization;
        ExternalControllerBridge? usBridge = null;
        ExternalControllerBridge? themBridge = null;
        try
        {
            if (ControllerWiring.IsRunnableExternal(controllers.Us))
            {
                var workDir = DesktopPathResolver.ResolveSubprocessWorkingDirectory(
                    controllers.Us.Command, repoRoot, Environment.CurrentDirectory, out _);
                usBridge = ExternalControllerBridge.Start(controllers.Us.Command, controllers.Us.TimeoutMs, workDir);
            }
            if (ControllerWiring.IsRunnableExternal(controllers.Them))
            {
                var workDir = DesktopPathResolver.ResolveSubprocessWorkingDirectory(
                    controllers.Them.Command, repoRoot, Environment.CurrentDirectory, out _);
                themBridge = ExternalControllerBridge.Start(controllers.Them.Command, controllers.Them.TimeoutMs, workDir);
            }

            engine.Arm();
            var fingerprints = new List<string>();
            Snapshot? lastSnapshot = null;
            var ticks = 0;

            while (!engine.Done && ticks < maxTicks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RobotAction? usAction = null;
                RobotAction? themAction = null;
                if (usBridge is not null && !engine.Done)
                {
                    usAction = usBridge.Decide(engine.BuildObservation(engine.Us));
                }
                if (themBridge is not null && !engine.Done)
                {
                    themAction = themBridge.Decide(engine.BuildObservation(engine.Them));
                }
                var snapshot = engine.Tick(usAction, themAction);
                lastSnapshot = snapshot;
                ticks++;
                if (snapshot.Events is { Count: > 0 })
                {
                    foreach (var evt in snapshot.Events)
                    {
                        fingerprints.Add($"{evt.Seq}|{evt.Tick}|{evt.Type}|{evt.Cls}|{evt.Msg}");
                    }
                }
            }

            var header = engine.BuildReplayHeader();
            MatchEngineHost.EnsureRecordable(header);
            var replay = new ReplayFile
            {
                Scenario = scenario,
                Header = header,
                Ticks = ticks,
                FinalScores = engine.Scores,
                DoneReason = engine.Done ? lastSnapshot?.DoneReason : "(未结束)",
                EventFingerprints = fingerprints,
            };
            return new FastReplayOutcome(replay, usBridge?.Faults ?? 0, themBridge?.Faults ?? 0);
        }
        finally
        {
            usBridge?.Dispose();
            themBridge?.Dispose();
        }
    }

    /// <summary>原子保存回放文件（先写同目录临时文件再覆盖，避免半截 JSON）。</summary>
    public static void SaveReplayAtomic(ReplayFile replay, string path)
    {
        ArgumentNullException.ThrowIfNull(replay);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("保存路径不能为空。", nameof(path));
        }
        MatchEngineHost.EnsureRecordable(replay.Header);
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tempPath = Path.Combine(dir ?? ".", $".{Path.GetFileName(fullPath)}.tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(tempPath, ProtocolJson.Serialize(replay));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }
}
