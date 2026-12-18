// 实车复盘 3D 战术轨迹与关键事件标记的纯投影逻辑（无 Godot 依赖，链进 Sim.Tests 回归）。
// 严格遵守实车复盘契约：
// 1) 所有 3D 轨迹点与事件标记坐标均只来自记录中显式存在的 ReviewPose（pose 或 odom），绝不推算、不插值、不外推；
// 2) 事件标记按该事件时刻及之前最近一次记录位姿落点；该角色首次位姿出现前绝不虚构位置；
// 3) 场地坐标通过与 ArenaVisualizer / ShowPose 同源的 FieldTransform + PlatformHeight 投影。

using System;
using System.Collections.Generic;
using System.Linq;
using Sim.Core;
using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>3D 轨迹线渲染与事件标记显示选项。</summary>
public sealed record RealMatchTrajectoryOptions(
    bool ShowTrajectory = true,
    bool ShowFuturePreview = true,
    bool ShowEventMarkers = true);

/// <summary>轨迹上的单个 3D 位姿点（世界坐标，Up 为相对地面抬升高度）。</summary>
public sealed record RealMatchTrailPoint(
    int EventIndex,
    double Time,
    Vec3 WorldPosition,
    double WorldHeading,
    string Source,
    bool OnPlatform);

/// <summary>轨迹关键事件标记类型。</summary>
public enum RealMatchMarkerKind
{
    Start,
    StateChange,
    Alert,
}

/// <summary>落点在真实记录位姿上的关键事件标记。</summary>
public sealed record RealMatchTrailMarker(
    int EventIndex,
    double Time,
    string Role,
    RealMatchMarkerKind Kind,
    string Label,
    Vec3 WorldPosition,
    bool Reached);

/// <summary>单角色（我方 / 对手）的完整 3D 战术轨迹投影。</summary>
public sealed record RealMatchRoleTrajectory(
    string Role,
    IReadOnlyList<RealMatchTrailPoint> PastPoints,
    IReadOnlyList<RealMatchTrailPoint> FuturePoints,
    RealMatchTrailPoint? CurrentPoint,
    IReadOnlyList<RealMatchTrailMarker> Markers,
    double PastDistanceMeters,
    double TotalDistanceMeters,
    int VisitedPoseCount,
    int TotalPoseCount,
    IReadOnlyList<string> Sources);

/// <summary>整帧实车复盘 3D 轨迹投影（双车轨迹 + 显示选项）。</summary>
public sealed record RealMatchTrajectoryFrame(
    int CurrentEventIndex,
    RealMatchRoleTrajectory? Us,
    RealMatchRoleTrajectory? Them,
    RealMatchTrajectoryOptions Options)
{
    public bool HasAnyPose => Us is not null || Them is not null;
}

/// <summary>记录中的关键事件索引（无位姿记录同样可用，供面板一键跳转）。</summary>
public sealed record RealMatchKeyEvents(
    IReadOnlyList<int> StateChangeIndices,
    IReadOnlyList<int> AlertIndices);

public static class RealMatchTrajectoryProjection
{
    /// <summary>3D 轨迹带相对承载面的抬升高度（m），避免与台面纹理或接触阴影 z-fighting。</summary>
    public const double TrailSurfaceLift = 0.014;

    private static readonly string[] StateKeys = ["state", "fsm", "hunt_state", "mode"];

    /// <summary>提取状态切换与警戒事件索引（不依赖位姿，纯事件扫描）。</summary>
    public static RealMatchKeyEvents ExtractKeyEvents(ReviewRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var stateChanges = new List<int>();
        var alerts = new List<int>();
        var lastStateByRole = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int i = 0; i < recording.Events.Count; i++)
        {
            var ev = recording.Events[i];
            if (ev.Type == "pose") continue;
            var role = ResolveEventRole(ev);

            if (TryExtractStateValue(ev, out var stateVal))
            {
                if (lastStateByRole.TryGetValue(role, out var prevState)
                    && !string.Equals(prevState, stateVal, StringComparison.Ordinal))
                {
                    stateChanges.Add(i);
                }
                lastStateByRole[role] = stateVal;
            }

            if (IsAlertEvent(ev))
            {
                alerts.Add(i);
            }
        }

        return new RealMatchKeyEvents(stateChanges, alerts);
    }

    /// <summary>按当前事件游标投影双车 3D 轨迹与战术标记。</summary>
    public static RealMatchTrajectoryFrame Build(
        ReviewRecording recording,
        IReadOnlyList<ReviewPose> poses,
        int currentEventIndex,
        FieldParams field,
        RealMatchTrajectoryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(poses);
        ArgumentNullException.ThrowIfNull(field);
        var opts = options ?? new RealMatchTrajectoryOptions();
        if (!opts.ShowTrajectory || poses.Count == 0)
        {
            return new RealMatchTrajectoryFrame(currentEventIndex, null, null, opts);
        }

        var transform = new FieldTransform(field.Pose?.X ?? 0, field.Pose?.Y ?? 0, field.Pose?.Th ?? 0);
        var us = ProjectRole(recording, poses, RoleNames.Us, currentEventIndex, field, transform, opts);
        var them = ProjectRole(recording, poses, RoleNames.Them, currentEventIndex, field, transform, opts);
        return new RealMatchTrajectoryFrame(currentEventIndex, us, them, opts);
    }

    private static RealMatchRoleTrajectory? ProjectRole(
        ReviewRecording recording,
        IReadOnlyList<ReviewPose> allPoses,
        string role,
        int currentEventIndex,
        FieldParams field,
        FieldTransform transform,
        RealMatchTrajectoryOptions options)
    {
        var rolePoses = allPoses.Where(p => p.Role == role).ToList();
        if (rolePoses.Count == 0) return null;

        var projected = new List<RealMatchTrailPoint>(rolePoses.Count);
        var sources = new List<string>();
        foreach (var pose in rolePoses)
        {
            var point = ProjectPose(pose, field, transform);
            projected.Add(point);
            if (!sources.Contains(pose.Source, StringComparer.Ordinal))
            {
                sources.Add(pose.Source);
            }
        }

        var past = new List<RealMatchTrailPoint>();
        var future = new List<RealMatchTrailPoint>();
        foreach (var pt in projected)
        {
            if (pt.EventIndex <= currentEventIndex)
            {
                past.Add(pt);
            }
            else
            {
                future.Add(pt);
            }
        }

        // 未来预览线从当前已到达的最后一个点衔接出去，避免已走与未来之间出现视觉断缝。
        var futureChain = new List<RealMatchTrailPoint>();
        if (options.ShowFuturePreview && future.Count > 0)
        {
            if (past.Count > 0) futureChain.Add(past[^1]);
            futureChain.AddRange(future);
        }

        var pastDist = ComputePathLength(past);
        var totalDist = ComputePathLength(projected);
        var currentPoint = past.Count > 0 ? past[^1] : null;
        var markers = options.ShowEventMarkers
            ? BuildRoleMarkers(recording, role, projected, currentEventIndex, options.ShowFuturePreview)
            : (IReadOnlyList<RealMatchTrailMarker>)[];

        return new RealMatchRoleTrajectory(
            Role: role,
            PastPoints: past,
            FuturePoints: futureChain,
            CurrentPoint: currentPoint,
            Markers: markers,
            PastDistanceMeters: pastDist,
            TotalDistanceMeters: totalDist,
            VisitedPoseCount: past.Count,
            TotalPoseCount: projected.Count,
            Sources: sources);
    }

    private static RealMatchTrailPoint ProjectPose(ReviewPose pose, FieldParams field, FieldTransform transform)
    {
        var (wx, wy) = transform.LocalToWorldPoint(pose.X, pose.Y);
        var p = field.Platform;
        var onPlatform = pose.X >= p.MinX && pose.X <= p.MaxX && pose.Y >= p.MinY && pose.Y <= p.MaxY;
        var up = (onPlatform ? field.PlatformHeight : 0.0) + TrailSurfaceLift;
        var worldHeading = transform.LocalToWorldHeading(pose.Heading);
        return new RealMatchTrailPoint(pose.EventIndex, pose.Time, new Vec3(wx, up, wy), worldHeading, pose.Source, onPlatform);
    }

    private static IReadOnlyList<RealMatchTrailMarker> BuildRoleMarkers(
        ReviewRecording recording,
        string role,
        List<RealMatchTrailPoint> rolePoints,
        int currentEventIndex,
        bool includeFuture)
    {
        // 按“同位姿点取最高优先级（Alert > StateChange > Start）”合并，避免同一坐标堆叠多个重叠灯标。
        var byPoseIndex = new Dictionary<int, RealMatchTrailMarker>();
        void TryPlace(int poseIdx, RealMatchTrailMarker marker)
        {
            if (!marker.Reached && !includeFuture) return;
            if (!byPoseIndex.TryGetValue(poseIdx, out var existing) || Priority(marker.Kind) >= Priority(existing.Kind))
            {
                byPoseIndex[poseIdx] = marker;
            }
        }

        // 1) 起点标记：放在该角色首个记录位姿上
        var first = rolePoints[0];
        TryPlace(0, new RealMatchTrailMarker(
            first.EventIndex, first.Time, role, RealMatchMarkerKind.Start, "起点",
            first.WorldPosition, first.EventIndex <= currentEventIndex));

        // 2) 扫描该角色的状态切换与警戒事件，仅在已有记录位姿时落点（绝不编造位置）
        string? prevState = null;
        for (int i = 0; i < recording.Events.Count; i++)
        {
            var ev = recording.Events[i];
            if (ev.Type == "pose") continue;
            if (ResolveEventRole(ev) != role) continue;

            // 同时间戳且紧跟在后的伴随 pose 事件（同一条日志行拆出）允许作为该事件的落点，不视作未来泄露。
            var effectiveIndex = EffectivePoseLookupIndex(recording, i, role);
            var poseIdx = LatestPointIndexAtOrBefore(rolePoints, effectiveIndex);

            var isStateChange = false;
            string? nextState = null;
            if (TryExtractStateValue(ev, out var stateVal))
            {
                if (prevState is not null && !string.Equals(prevState, stateVal, StringComparison.Ordinal))
                {
                    isStateChange = true;
                    nextState = stateVal;
                }
                prevState = stateVal;
            }

            if (poseIdx < 0) continue;
            var anchor = rolePoints[poseIdx];
            var reached = i <= currentEventIndex;

            if (IsAlertEvent(ev))
            {
                var label = BuildAlertLabel(ev);
                TryPlace(poseIdx, new RealMatchTrailMarker(i, ev.Time, role, RealMatchMarkerKind.Alert, label, anchor.WorldPosition, reached));
            }
            else if (isStateChange && nextState is not null)
            {
                TryPlace(poseIdx, new RealMatchTrailMarker(i, ev.Time, role, RealMatchMarkerKind.StateChange, nextState, anchor.WorldPosition, reached));
            }
        }

        return byPoseIndex.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
    }

    private static int EffectivePoseLookupIndex(ReviewRecording recording, int eventIndex, string role)
    {
        var evTime = recording.Events[eventIndex].Time;
        var lookup = eventIndex;
        for (int j = eventIndex + 1; j < recording.Events.Count; j++)
        {
            var next = recording.Events[j];
            if (next.Type != "pose" || Math.Abs(next.Time - evTime) > 1e-12) break;
            if (next.Values.TryGetValue("role", out var r) && r == role)
            {
                lookup = j;
                break;
            }
        }
        return lookup;
    }

    private static int LatestPointIndexAtOrBefore(List<RealMatchTrailPoint> points, int eventIndex)
    {
        int found = -1;
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i].EventIndex <= eventIndex) found = i;
            else break;
        }
        return found;
    }

    private static double ComputePathLength(IReadOnlyList<RealMatchTrailPoint> points)
    {
        double total = 0;
        for (int i = 1; i < points.Count; i++)
        {
            var dx = points[i].WorldPosition.X - points[i - 1].WorldPosition.X;
            var dz = points[i].WorldPosition.Z - points[i - 1].WorldPosition.Z;
            total += Math.Sqrt(dx * dx + dz * dz);
        }
        return total;
    }

    private static int Priority(RealMatchMarkerKind kind) => kind switch
    {
        RealMatchMarkerKind.Alert => 3,
        RealMatchMarkerKind.StateChange => 2,
        _ => 1,
    };

    private static string ResolveEventRole(ReviewEvent ev)
    {
        foreach (var key in new[] { "role", "robot", "side" })
        {
            if (ev.Values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                var v = raw.Trim().ToLowerInvariant();
                if (v is "them" or "opponent" or "opp" or "enemy" or "red") return RoleNames.Them;
                return RoleNames.Us;
            }
        }
        return RoleNames.Us;
    }

    private static bool TryExtractStateValue(ReviewEvent ev, out string state)
    {
        foreach (var key in StateKeys)
        {
            if (ev.Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                state = v.Trim();
                return true;
            }
            foreach (var kv in ev.Values)
            {
                if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    state = kv.Value.Trim();
                    return true;
                }
            }
        }
        state = string.Empty;
        return false;
    }

    internal static bool IsAlertEvent(ReviewEvent ev)
    {
        if (RealMatchReviewData.IsSafetyTriggered(ev.Values)) return true;
        if (!string.Equals(ev.Type, "safety", StringComparison.OrdinalIgnoreCase)) return false;
        // 显式 alert=false / alert=0 属于正常安全状态汇报，不标红灯警戒。
        if (ev.Values.TryGetValue("alert", out var alertVal) && RealMatchReviewData.IsFalsy(alertVal))
        {
            return false;
        }
        return true;
    }

    private static string BuildAlertLabel(ReviewEvent ev)
    {
        foreach (var key in new[] { "reason", "edge", "shovel_state", "message", "level" })
        {
            if (ev.Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }
        return "警戒";
    }
}
