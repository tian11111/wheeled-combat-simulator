// 实车复盘时间轴同步多通道波形的数据抽取、分组、保极值降采样与点击反查（无 Godot 依赖，链进 Sim.Tests 回归）。
// 严格遵守实车复盘契约：
// 1) 保留记录原始通道名，绝不交换左右、绝不补 0 伪造缺测数据；
// 2) 显式 null 缺测处强制断开线段，降采样绝不跨缺失区间连线；
// 3) 多通道可按“独立归一化 (0–100%)”或“共享原值纵轴”投影，游标始终返回精确原值。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sim.Protocol;

namespace Sim.GodotShell;

public enum WaveformChannelGroup
{
    Gray,
    Motor,
    Vision,
    Shovel,
    Pose,
    Other,
}

public enum WaveformScaleMode
{
    NormalizedPerChannel,
    SharedRaw,
}

public sealed record WaveformSample(int EventIndex, double Time, double? Value);

public sealed record WaveformChannel(
    string Name,
    WaveformChannelGroup Group,
    IReadOnlyList<WaveformSample> Samples,
    int ValidCount,
    double Min,
    double Max,
    bool HasVariance);

public sealed record WaveformEventMarker(int EventIndex, double Time, bool IsAlert);

public sealed record WaveformCursorReadout(double Value, int EventIndex, double Time, bool IsExact);

public sealed record WaveformPlotPoint(float XNorm, float YNorm, int EventIndex, double Time, double RawValue);

public sealed record RealMatchWaveformDataset(
    double StartTime,
    double EndTime,
    IReadOnlyList<WaveformChannel> Channels,
    IReadOnlyList<string> DefaultChannelNames,
    IReadOnlyList<WaveformEventMarker> Markers,
    IReadOnlyList<int> NavigableEventIndices)
{
    public bool HasChannels => Channels.Count > 0;
    public double Duration => Math.Max(0.0, EndTime - StartTime);
}

public static class RealMatchWaveformModel
{
    public const int DefaultSelectedChannelLimit = 4;

    private static readonly HashSet<string> BooleanFlagKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "alert", "on_stage", "on_platform", "shovel_hang", "shovel_active",
        "motor_enabled", "good_locked", "vision_valid", "sensor_valid",
        "edge_alert", "fall", "dropped", "enabled", "hunt_owns_control",
    };

    private static readonly HashSet<string> NonDefaultMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "sequence", "frame_width", "frame_height", "vision_timestamp_ms",
        "detection_index", "detection_count", "class_id", "selected_target",
        "io_mask", "sensor_valid", "vision_valid", "motor_enabled",
    };

    private static readonly HashSet<string> GrayExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "front", "rear", "left", "right", "adc0", "adc1", "adc2", "adc3",
    };

    private static readonly HashSet<string> MotorExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "v", "w", "vx", "vy", "omega",
    };

    private static readonly HashSet<string> ShovelExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ir1", "ir2", "adc4", "adc5", "adc6", "adc7", "adc8", "adc9",
    };

    private static readonly HashSet<string> PoseExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "x", "y", "heading", "th", "yaw", "theta",
        "heading_deg", "th_deg", "yaw_deg", "theta_deg",
        "odom_x", "odom_y", "odom_th", "odom_heading", "odom_yaw", "odom_theta",
        "odom_th_deg", "odom_heading_deg", "odom_yaw_deg",
        "pose_x", "pose_y", "pose_heading", "pose_th", "pose_yaw",
        "us_x", "us_y", "us_heading", "us_th", "us_yaw",
        "them_x", "them_y", "them_heading", "them_th", "them_yaw",
    };

    private static readonly WaveformChannelGroup[] DefaultGroupPriority =
    [
        WaveformChannelGroup.Gray,
        WaveformChannelGroup.Motor,
        WaveformChannelGroup.Vision,
        WaveformChannelGroup.Shovel,
        WaveformChannelGroup.Other,
        WaveformChannelGroup.Pose,
    ];

    public static string GroupDisplayName(WaveformChannelGroup group) => group switch
    {
        WaveformChannelGroup.Gray => "灰度",
        WaveformChannelGroup.Motor => "电机",
        WaveformChannelGroup.Vision => "视觉",
        WaveformChannelGroup.Shovel => "铲下",
        WaveformChannelGroup.Pose => "位姿",
        _ => "其他",
    };

    /// <summary>
    /// 与 RealMatchReviewPanel 共享的逻辑步进索引（跳过同时间戳且紧邻主事件的伴随 pose）。
    /// </summary>
    public static IReadOnlyList<int> BuildPrimaryEventIndices(ReviewRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var indices = new List<int>(recording.Events.Count);
        for (int i = 0; i < recording.Events.Count; i++)
        {
            if (IsCompanionPose(recording, i)) continue;
            indices.Add(i);
        }
        if (indices.Count == 0)
        {
            for (int i = 0; i < recording.Events.Count; i++) indices.Add(i);
        }
        return indices;
    }

    public static WaveformChannelGroup ClassifyGroup(string channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName)) return WaveformChannelGroup.Other;
        var name = channelName.Trim();
        var bare = name.StartsWith("them.", StringComparison.OrdinalIgnoreCase)
            ? name[5..]
            : name.StartsWith("us.", StringComparison.OrdinalIgnoreCase)
                ? name[3..]
                : name;

        if (PoseExactKeys.Contains(bare)
            || bare.StartsWith("odom.", StringComparison.OrdinalIgnoreCase)
            || bare.StartsWith("pose.", StringComparison.OrdinalIgnoreCase))
        {
            return WaveformChannelGroup.Pose;
        }
        if (bare.Contains("shovel", StringComparison.OrdinalIgnoreCase) || ShovelExactKeys.Contains(bare))
        {
            return WaveformChannelGroup.Shovel;
        }
        if (bare.Contains("gray", StringComparison.OrdinalIgnoreCase) || GrayExactKeys.Contains(bare))
        {
            return WaveformChannelGroup.Gray;
        }
        if (bare.Contains("cmd", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("motor", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("pwm", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("wheel", StringComparison.OrdinalIgnoreCase)
            || MotorExactKeys.Contains(bare))
        {
            return WaveformChannelGroup.Motor;
        }
        if (bare.Contains("offset_", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("conf", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("bbox_", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("fps", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("inference", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("distance", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("vision_", StringComparison.OrdinalIgnoreCase)
            || bare.Contains("received_age", StringComparison.OrdinalIgnoreCase)
            || bare.StartsWith("good_", StringComparison.OrdinalIgnoreCase)
            || bare.StartsWith("bad_", StringComparison.OrdinalIgnoreCase))
        {
            return WaveformChannelGroup.Vision;
        }
        return WaveformChannelGroup.Other;
    }

    /// <summary>从已加载的 ReviewRecording 抽取全部有限数值通道、默认精选通道与事件竖标。</summary>
    public static RealMatchWaveformDataset Build(ReviewRecording recording, RealMatchKeyEvents? keyEvents = null)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var events = recording.Events;
        if (events.Count == 0)
        {
            return new RealMatchWaveformDataset(0, 0, [], [], [], []);
        }

        var keys = keyEvents ?? RealMatchTrajectoryProjection.ExtractKeyEvents(recording);
        var navigable = BuildPrimaryEventIndices(recording);
        var startTime = events[0].Time;
        var endTime = events[^1].Time;

        var channelOrder = new List<string>();
        var samplesByName = new Dictionary<string, List<WaveformSample>>(StringComparer.Ordinal);
        var validCountByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var minByName = new Dictionary<string, double>(StringComparer.Ordinal);
        var maxByName = new Dictionary<string, double>(StringComparer.Ordinal);

        for (int i = 0; i < events.Count; i++)
        {
            // 同日志行前置伴随 pose 事件已在紧随主事件中含相同字段，跳过避免同时间戳重复采样。
            if (IsCompanionPose(recording, i)) continue;
            var ev = events[i];
            var rolePrefix = ResolveThemPrefix(ev);

            foreach (var (rawKey, rawVal) in ev.Values)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                if (rawKey.Equals("raw_time", StringComparison.OrdinalIgnoreCase)) continue;
                var key = rolePrefix is not null ? rolePrefix + rawKey : rawKey;

                if (rawVal is null)
                {
                    // 仅对已有或后续可能出现数值的通道记录显式 null 断线点。
                    EnsureChannelBucket(key, channelOrder, samplesByName, validCountByName, minByName, maxByName);
                    samplesByName[key].Add(new WaveformSample(i, ev.Time, null));
                    continue;
                }

                if (!TryParseNumericOrFlag(rawKey, rawVal, out var numeric))
                {
                    continue;
                }

                EnsureChannelBucket(key, channelOrder, samplesByName, validCountByName, minByName, maxByName);
                samplesByName[key].Add(new WaveformSample(i, ev.Time, numeric));
                var count = validCountByName[key] + 1;
                validCountByName[key] = count;
                if (count == 1)
                {
                    minByName[key] = numeric;
                    maxByName[key] = numeric;
                }
                else
                {
                    if (numeric < minByName[key]) minByName[key] = numeric;
                    if (numeric > maxByName[key]) maxByName[key] = numeric;
                }
            }
        }

        var channels = new List<WaveformChannel>(channelOrder.Count);
        foreach (var name in channelOrder)
        {
            var validCount = validCountByName[name];
            if (validCount == 0) continue;
            var min = minByName[name];
            var max = maxByName[name];
            var hasVariance = Math.Abs(max - min) > 1e-12;
            channels.Add(new WaveformChannel(
                name,
                ClassifyGroup(name),
                samplesByName[name],
                validCount,
                min,
                max,
                hasVariance));
        }

        var defaultNames = SelectDefaultChannels(channels, DefaultSelectedChannelLimit);
        var markers = BuildEventMarkers(recording, keys);
        return new RealMatchWaveformDataset(startTime, endTime, channels, defaultNames, markers, navigable);
    }

    public static IReadOnlyList<string> SelectDefaultChannels(
        IReadOnlyList<WaveformChannel> channels,
        int limit = DefaultSelectedChannelLimit)
    {
        if (channels.Count == 0 || limit <= 0) return [];
        var selected = new List<string>(Math.Min(limit, channels.Count));
        var chosen = new HashSet<string>(StringComparer.Ordinal);

        bool IsMeta(WaveformChannel c) => NonDefaultMetadataKeys.Contains(c.Name);

        // 第 1 轮：按核心分组各取 1 条有波动通道（优先我方非前缀通道）
        foreach (var group in DefaultGroupPriority)
        {
            if (selected.Count >= limit) break;
            var candidate = channels.FirstOrDefault(c =>
                c.Group == group && c.HasVariance && !IsMeta(c) && !chosen.Contains(c.Name)
                && !c.Name.StartsWith("them.", StringComparison.OrdinalIgnoreCase));
            if (candidate is not null)
            {
                selected.Add(candidate.Name);
                chosen.Add(candidate.Name);
            }
        }

        // 第 2 轮：按组优先级补足剩余有波动通道
        foreach (var group in DefaultGroupPriority)
        {
            if (selected.Count >= limit) break;
            foreach (var c in channels)
            {
                if (selected.Count >= limit) break;
                if (c.Group != group || !c.HasVariance || IsMeta(c) || chosen.Contains(c.Name)) continue;
                selected.Add(c.Name);
                chosen.Add(c.Name);
            }
        }

        // 第 3 轮：若波动通道不足，再从非元数据恒定通道补齐
        foreach (var group in DefaultGroupPriority)
        {
            if (selected.Count >= limit) break;
            foreach (var c in channels)
            {
                if (selected.Count >= limit) break;
                if (c.Group != group || IsMeta(c) || chosen.Contains(c.Name)) continue;
                selected.Add(c.Name);
                chosen.Add(c.Name);
            }
        }

        // 第 4 轮：兜底（若全文件只有元数据列）
        foreach (var c in channels)
        {
            if (selected.Count >= limit) break;
            if (chosen.Add(c.Name)) selected.Add(c.Name);
        }

        return selected;
    }

    /// <summary>
    /// 查询某通道在 eventIndex 及之前最近一次有效采样；首次有效值之前或最近样本显式为 null 时返回 null。
    /// </summary>
    public static WaveformCursorReadout? ValueAtOrBefore(WaveformChannel channel, int eventIndex)
    {
        ArgumentNullException.ThrowIfNull(channel);
        WaveformSample? latest = null;
        for (int i = 0; i < channel.Samples.Count; i++)
        {
            var s = channel.Samples[i];
            if (s.EventIndex <= eventIndex) latest = s;
            else break;
        }
        if (latest is null || !latest.Value.HasValue) return null;
        return new WaveformCursorReadout(latest.Value.Value, latest.EventIndex, latest.Time, latest.EventIndex == eventIndex);
    }

    /// <summary>计算一组激活通道在共享原值模式下的联合极值范围。</summary>
    public static (double Min, double Max) ComputeSharedRange(IReadOnlyList<WaveformChannel> activeChannels)
    {
        if (activeChannels.Count == 0) return (0.0, 1.0);
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        foreach (var ch in activeChannels)
        {
            if (ch.ValidCount == 0) continue;
            if (ch.Min < min) min = ch.Min;
            if (ch.Max > max) max = ch.Max;
        }
        if (!double.IsFinite(min) || !double.IsFinite(max)) return (0.0, 1.0);
        return (min, max);
    }

    /// <summary>
    /// 将单条通道转换为适合绘制的归一化多段折线（XNorm/YNorm ∈ [0,1]）：
    /// 遇到显式 null 必断线；超长连续段按像素桶保留 (first, min, max, last) 防止漏掉短时尖峰。
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<WaveformPlotPoint>> BuildPlotSegments(
        WaveformChannel channel,
        double startTime,
        double endTime,
        WaveformScaleMode scaleMode,
        double sharedMin,
        double sharedMax,
        int maxBuckets)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var buckets = Math.Max(16, maxBuckets);
        var duration = endTime - startTime;
        var yMin = scaleMode == WaveformScaleMode.SharedRaw ? sharedMin : channel.Min;
        var yMax = scaleMode == WaveformScaleMode.SharedRaw ? sharedMax : channel.Max;
        var ySpan = yMax - yMin;

        var segments = new List<IReadOnlyList<WaveformPlotPoint>>();
        var currentRun = new List<WaveformPlotPoint>();

        void FlushRun()
        {
            if (currentRun.Count == 0) return;
            segments.Add(DownsampleRunPreservingExtrema(currentRun, buckets));
            currentRun = [];
        }

        foreach (var sample in channel.Samples)
        {
            if (!sample.Value.HasValue)
            {
                FlushRun();
                continue;
            }
            var v = sample.Value.Value;
            var xNorm = duration > 1e-12
                ? (float)Math.Clamp((sample.Time - startTime) / duration, 0.0, 1.0)
                : 0.5f;
            var yNorm = ySpan > 1e-12
                ? (float)Math.Clamp((v - yMin) / ySpan, 0.0, 1.0)
                : 0.5f;
            currentRun.Add(new WaveformPlotPoint(xNorm, yNorm, sample.EventIndex, sample.Time, v));
        }
        FlushRun();
        return segments;
    }

    /// <summary>根据波形横轴点击归一化位置 [0,1] 反查最近的主步骤事件索引。</summary>
    public static int FindNearestEventIndex(RealMatchWaveformDataset dataset, ReviewRecording recording, double xFraction)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(recording);
        if (recording.Events.Count == 0) return 0;
        var candidates = dataset.NavigableEventIndices;
        if (candidates.Count == 0) return 0;

        var clamped = Math.Clamp(xFraction, 0.0, 1.0);
        var targetTime = dataset.StartTime + clamped * dataset.Duration;
        var bestIdx = candidates[0];
        var bestDist = Math.Abs(recording.Events[bestIdx].Time - targetTime);
        for (int i = 1; i < candidates.Count; i++)
        {
            var idx = candidates[i];
            var dist = Math.Abs(recording.Events[idx].Time - targetTime);
            if (dist < bestDist - 1e-12)
            {
                bestDist = dist;
                bestIdx = idx;
            }
        }
        return bestIdx;
    }

    public static string FormatCompactValue(double value)
    {
        if (!double.IsFinite(value)) return "—";
        if (Math.Abs(value - Math.Round(value)) <= 1e-6 && Math.Abs(value) < 1e9)
        {
            return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
        }
        var abs = Math.Abs(value);
        if (abs >= 100.0) return value.ToString("0.#", CultureInfo.InvariantCulture);
        if (abs >= 10.0) return value.ToString("0.##", CultureInfo.InvariantCulture);
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // ---------- internal helpers ----------

    private static IReadOnlyList<WaveformPlotPoint> DownsampleRunPreservingExtrema(
        List<WaveformPlotPoint> run,
        int maxBuckets)
    {
        if (run.Count <= maxBuckets * 2) return run;

        var result = new List<WaveformPlotPoint>(maxBuckets * 4);
        int i = 0;
        while (i < run.Count)
        {
            var bucket = Math.Clamp((int)(run[i].XNorm * maxBuckets), 0, maxBuckets - 1);
            int start = i;
            var minPt = run[i];
            var maxPt = run[i];
            i++;
            while (i < run.Count && Math.Clamp((int)(run[i].XNorm * maxBuckets), 0, maxBuckets - 1) == bucket)
            {
                if (run[i].YNorm < minPt.YNorm) minPt = run[i];
                if (run[i].YNorm > maxPt.YNorm) maxPt = run[i];
                i++;
            }
            var firstPt = run[start];
            var lastPt = run[i - 1];

            // 按原始事件顺序发射 {first, min, max, last} 并去重，既保尖峰又保时间顺序。
            var candidates = new[] { firstPt, minPt, maxPt, lastPt }
                .OrderBy(p => p.EventIndex);
            int lastAddedEvent = -1;
            foreach (var pt in candidates)
            {
                if (pt.EventIndex == lastAddedEvent) continue;
                result.Add(pt);
                lastAddedEvent = pt.EventIndex;
            }
        }
        return result;
    }

    private static bool IsCompanionPose(ReviewRecording recording, int index)
        => recording.Events[index].Type == "pose"
            && index + 1 < recording.Events.Count
            && recording.Events[index + 1].Type != "pose"
            && Math.Abs(recording.Events[index + 1].Time - recording.Events[index].Time) <= 1e-12;

    private static string? ResolveThemPrefix(ReviewEvent ev)
    {
        foreach (var key in new[] { "role", "robot", "side" })
        {
            if (ev.Values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                var v = raw.Trim().ToLowerInvariant();
                if (v is "them" or "opponent" or "opp" or "enemy" or "red") return "them.";
                return null;
            }
        }
        return null;
    }

    private static bool TryParseNumericOrFlag(string key, string raw, out double value)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            value = 0;
            return false;
        }
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }
        if (BooleanFlagKeys.Contains(key))
        {
            if (RealMatchReviewData.IsTruthy(trimmed))
            {
                value = 1.0;
                return true;
            }
            if (RealMatchReviewData.IsFalsy(trimmed))
            {
                value = 0.0;
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static void EnsureChannelBucket(
        string key,
        List<string> order,
        Dictionary<string, List<WaveformSample>> samples,
        Dictionary<string, int> validCount,
        Dictionary<string, double> min,
        Dictionary<string, double> max)
    {
        if (samples.ContainsKey(key)) return;
        order.Add(key);
        samples[key] = [];
        validCount[key] = 0;
        min[key] = 0;
        max[key] = 0;
    }

    private static IReadOnlyList<WaveformEventMarker> BuildEventMarkers(
        ReviewRecording recording,
        RealMatchKeyEvents keyEvents)
    {
        // 同事件索引若同时是切状态和警戒，以警戒红标优先去重。
        var byIndex = new Dictionary<int, WaveformEventMarker>();
        foreach (var idx in keyEvents.StateChangeIndices)
        {
            if (idx >= 0 && idx < recording.Events.Count)
            {
                byIndex[idx] = new WaveformEventMarker(idx, recording.Events[idx].Time, IsAlert: false);
            }
        }
        foreach (var idx in keyEvents.AlertIndices)
        {
            if (idx >= 0 && idx < recording.Events.Count)
            {
                byIndex[idx] = new WaveformEventMarker(idx, recording.Events[idx].Time, IsAlert: true);
            }
        }
        return byIndex.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
    }
}
