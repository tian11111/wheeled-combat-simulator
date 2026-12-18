using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sim.GodotShell;

public sealed record ReviewEvent(double Time, string Type, IReadOnlyDictionary<string, string?> Values);
public sealed record ReviewRecording(string Format, IReadOnlyList<ReviewEvent> Events);
public sealed record ReviewPose(int EventIndex, double Time, string Role, double X, double Y, double Heading, string Source);
public sealed record ReviewSample(double Time, IReadOnlyDictionary<string, double?> Values);
public sealed record ReviewSeries(string Source, IReadOnlyList<string> Channels, IReadOnlyList<ReviewSample> Rows);
public sealed record ReviewStats(int Count, double Min, double Max, double Mean);
public sealed record ReviewReference(string Name, string Source, int StartIndex, int EndIndex, double X, double Y, double Heading, IReadOnlyDictionary<string, ReviewStats> Stats);

public static class RealMatchReviewData
{
    public const string FormatRealMatchV1 = "real-match-v1";
    public const string FormatPatrolCsv = "patrol-csv";
    public const string FormatMbriHuntCsv = "mbri-hunt-csv";
    public const string FormatRobotCsv = "robot-csv";
    public const string FormatRobotJsonl = "robot-jsonl";
    public const string FormatRobotLog = "robot-log";

    private const string PatrolHeader = "t,front,rear,left,right,alert,on_stage,action,ir1,ir2";
    private const string GrayHeader = "t,front,rear,left,right";
    private const string ShovelHeader = "t,left,right,valid";
    private const string ReferenceFormat = "real-match-references-v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private sealed record ReferenceFile(string Format, IReadOnlyList<ReviewReference> References);

    // 至少 1e9 秒视为 Unix Epoch 时间戳（需要相对首条记录归零到 0s 起点）。
    private const double UnixEpochSecondsThreshold = 1_000_000_000.0;

    private static readonly string[] TimeColumnNames = ["t", "time", "ts", "timestamp", "time_s", "time_ms", "timestamp_ms"];
    private static readonly HashSet<string> RecognizedRobotCsvColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "x", "y", "heading", "th", "yaw", "theta", "heading_deg", "th_deg", "yaw_deg",
        "odom_x", "odom_y", "odom_th", "odom_heading", "odom_yaw", "odom_th_deg", "odom_heading_deg", "odom_yaw_deg",
        "us_x", "us_y", "us_heading", "us_th", "us_yaw", "them_x", "them_y", "them_heading", "them_th", "them_yaw",
        "state", "fsm", "hunt_state", "hunt_mode", "mode", "action", "decision", "alert", "on_stage",
        "left_cmd", "right_cmd", "v", "w", "vx", "vy", "front", "rear", "left", "right",
        "gray_front", "gray_rear", "gray_left", "gray_right", "ir1", "ir2", "shovel_hang", "shovel_state",
        "vision_status", "target", "target_type", "confidence", "offset_x", "role",
    };

    private static readonly HashSet<string> MbriSummaryColumns = new(StringComparer.Ordinal)
    {
        "label", "vision_status", "vision_valid", "target_type", "confidence", "offset_x", "model_distance_cm",
        "hunt_mode", "hunt_state", "hunt_reason", "near_direction",
        "shovel_state", "shovel_hang", "left_cmd", "right_cmd", "motor_enabled",
    };

    // 文本 .log 行首时间戳：
    // 1) [YYYY-MM-DD HH:MM:SS.mmm] / YYYY-MM-DDTHH:MM:SS,mmmZ
    // 2) [HH:MM:SS.mmm] / HH:MM:SS,mmm
    // 3) [12.345] / [12.345s] / [12345ms]
    // 4) t=12.345 / t=12.345s / t=12345ms
    // 5) 12.345s (必须带 s/ms 单位后缀以避免误把普通序号行当时间戳)
    private static readonly Regex TextLogPrefixRegex = new(
        @"^\s*(?:"
        + @"\[?(?<dt>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:[.,]\d{1,6})?Z?)\]?"
        + @"|\[?(?<tod>\d{1,2}:\d{2}:\d{2}(?:[.,]\d{1,6})?)\]?"
        + @"|\[(?<bnum>\d+(?:\.\d+)?)(?<bunit>ms|s)?\]"
        + @"|(?:t|time)=(?<tnum>\d+(?:\.\d+)?)(?<tunit>ms|s)?"
        + @"|(?<snum>\d+(?:\.\d+)?)(?<sunit>ms|s)"
        + @")(?:\s+|[,;]\s*|$)(?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LogLevelPrefixRegex = new(
        @"^(?:\[(?<lvl1>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)\]|(?<lvl2>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)[:\-\s]+)\s*(?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LogTagPrefixRegex = new(
        @"^\[(?<tag>[A-Za-z0-9_\-\u4e00-\u9fff]+)\]\s*(?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KeyValueTokenRegex = new(
        @"(?<![A-Za-z0-9_.-])(?<key>[A-Za-z_][A-Za-z0-9_.-]*)(?<sep>=|:(?!//))(?:""(?<dq>(?:\\""|[^""])*)""|'(?<sq>(?:\\'|[^'])*)'|(?<val>[^\s,;]+))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ReviewPose> ExtractPoses(ReviewRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var poses = new List<ReviewPose>();
        for (int i = 0; i < recording.Events.Count; i++)
        {
            var item = recording.Events[i];
            if (item.Type != "pose") continue;
            string Required(string name)
            {
                if (!item.Values.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
                    throw new FormatException($"位姿事件 {i} 缺少或无效字段：{name}。");
                return value;
            }
            var role = Required("role");
            if (role != "us" && role != "them") throw new FormatException($"位姿事件 {i} 的 role 必须为 us 或 them。");
            poses.Add(new ReviewPose(i, item.Time, role, Number(Required("x"), $"位姿事件 {i} 的 x"),
                Number(Required("y"), $"位姿事件 {i} 的 y"), Number(Required("heading"), $"位姿事件 {i} 的 heading"), Required("source")));
        }
        return poses;
    }

    public static ReviewPose? PoseAtOrBefore(IReadOnlyList<ReviewPose> poses, string role, int eventIndex)
    {
        ReviewPose? latest = null;
        foreach (var pose in poses)
            if (pose.Role == role && pose.EventIndex <= eventIndex && (latest == null || pose.EventIndex > latest.EventIndex)) latest = pose;
        return latest;
    }

    public static ReviewRecording LoadRecording(string path)
    {
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("记录文件为空。");
        var trimmed = text.TrimStart('\uFEFF').TrimStart();
        if (trimmed.Length == 0) throw new FormatException("记录文件为空。");

        // 1) JSON / JSONL 分流：跳过首部 # 注释行，保持 real-match-v1 校验完全不变，同时支持逐行 JSONL。
        var firstContentLine = FirstNonCommentLineOf(text);
        if (firstContentLine.StartsWith("{", StringComparison.Ordinal))
        {
            if (trimmed.StartsWith("{", StringComparison.Ordinal) && LooksLikeRealMatchV1(trimmed))
            {
                return ReadJsonRecording(text);
            }
            return ReadJsonlRecording(text);
        }

        // 2) CSV 分流：优先匹配既有十列巡台 CSV，其次 MBri 73 列 CSV，再次带时间列的通用机器人 CSV。
        var firstLine = FirstLineOf(text);
        if (firstLine == PatrolHeader)
        {
            return ReadPatrolCsvRecording(text);
        }
        if (LooksLikeCsvHeader(firstLine, out var headerCols))
        {
            if (IsMbriHuntHeader(headerCols))
            {
                return ReadMbriHuntCsvRecording(text);
            }
            if (IsGenericRobotCsvHeader(headerCols))
            {
                return ReadGenericRobotCsvRecording(text);
            }
            // 形如 CSV 表头（包含逗号、非时间戳日志行）但不在支持范围内 -> 明确拒绝。
            if (!TextLogPrefixRegex.IsMatch(firstLine) && Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException("不支持的 CSV 表头。需要巡台 CSV、MBri 实车 CSV，或包含时间列与位姿/遥测列的 CSV。");
            }
        }

        // 3) 文本 .log 分流：带时间戳的结构化/半结构化小车日志。
        return ReadTextLogRecording(text);
    }

    public static ReviewSeries LoadSeries(string path)
    {
        var rows = ReadCsv(File.ReadAllText(path), out var header);
        if (header != GrayHeader && header != ShovelHeader) throw new FormatException("不支持的采样 CSV 表头。");
        var names = header.Split(',').Skip(1).ToArray();
        var samples = new List<ReviewSample>();
        double previous = double.NegativeInfinity;
        foreach (var row in rows)
        {
            if (row.Count != names.Length + 1) throw new FormatException("采样 CSV 列数不匹配。");
            var time = Number(row[0], "时间"); CheckTime(time, ref previous);
            var values = new Dictionary<string, double?>();
            for (int i = 0; i < names.Length; i++) values.Add(names[i], row[i + 1].Length == 0 ? null : Number(row[i + 1], names[i]));
            samples.Add(new ReviewSample(time, values));
        }
        return new ReviewSeries(path, names, samples);
    }

    public static ReviewReference MakeReference(ReviewSeries series, string name, int startIndex, int endIndex, double x, double y, double heading)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(series.Source)) throw new ArgumentException("参考点名称和来源不能为空。");
        if (startIndex < 0 || endIndex < startIndex || endIndex >= series.Rows.Count) throw new ArgumentOutOfRangeException(nameof(startIndex), "静止区间索引无效。");
        Finite(x, "X"); Finite(y, "Y"); Finite(heading, "朝向");
        var stats = new Dictionary<string, ReviewStats>();
        foreach (var channel in series.Channels)
        {
            if (string.IsNullOrWhiteSpace(channel) || stats.ContainsKey(channel)) throw new ArgumentException("采样通道名称无效或重复。");
            int count = 0; double min = 0, max = 0, mean = 0;
            for (int i = startIndex; i <= endIndex; i++)
            {
                if (!series.Rows[i].Values.TryGetValue(channel, out var value)) throw new ArgumentException("采样行缺少通道：" + channel);
                if (!value.HasValue) continue;
                double v = value.Value; Finite(v, channel);
                if (count++ == 0) min = max = mean = v;
                else { min = Math.Min(min, v); max = Math.Max(max, v); mean = mean * ((double)(count - 1) / count) + v / count; }
            }
            Finite(mean, "均值");
            if (count > 0) mean = Math.Clamp(mean, min, max);
            stats.Add(channel, new ReviewStats(count, min, max, mean));
        }
        return new ReviewReference(name, series.Source, startIndex, endIndex, x, y, heading, stats);
    }

    public static IReadOnlyList<ReviewReference> LoadReferences(string path)
    {
        var text = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("references", out var refs) || refs.ValueKind != JsonValueKind.Array) throw new FormatException("参考点列表无效。");
        foreach (var item in refs.EnumerateArray())
        {
            RequireProperties(item, "name", "source", "startIndex", "endIndex", "x", "y", "heading", "stats");
            var stats = item.GetProperty("stats");
            if (stats.ValueKind != JsonValueKind.Object) throw new FormatException("参考点统计无效。");
            foreach (var stat in stats.EnumerateObject()) RequireProperties(stat.Value, "count", "min", "max", "mean");
        }
        var file = JsonSerializer.Deserialize<ReferenceFile>(text, JsonOptions) ?? throw new FormatException("参考点文件为空。");
        if (file.Format != ReferenceFormat || file.References == null) throw new FormatException("参考点文件版本或内容无效。");
        ValidateReferences(file.References);
        return file.References;
    }

    private static void RequireProperties(JsonElement item, params string[] names)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new FormatException("参考点结构无效。");
        foreach (var name in names)
            if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) throw new FormatException("缺少参考点字段：" + name);
    }

    public static void SaveReferences(string path, IReadOnlyList<ReviewReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        ValidateReferences(references);
        var fullPath = Path.GetFullPath(path);
        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new ReferenceFile(ReferenceFormat, references), JsonOptions));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static void ValidateReferences(IReadOnlyList<ReviewReference> references)
    {
        foreach (var r in references)
        {
            if (r == null || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Source) || r.StartIndex < 0 || r.EndIndex < r.StartIndex || r.Stats == null) throw new FormatException("参考点字段无效。");
            Finite(r.X, "X"); Finite(r.Y, "Y"); Finite(r.Heading, "朝向");
            foreach (var (name, s) in r.Stats)
            {
                if (string.IsNullOrWhiteSpace(name) || s == null || s.Count < 0 || s.Count > (long)r.EndIndex - r.StartIndex + 1) throw new FormatException("参考点统计无效。");
                Finite(s.Min, "最小值"); Finite(s.Max, "最大值"); Finite(s.Mean, "均值");
                if (s.Count == 0 ? s.Min != 0 || s.Max != 0 || s.Mean != 0 : s.Min > s.Max || s.Mean < s.Min || s.Mean > s.Max) throw new FormatException("参考点统计范围无效。");
            }
        }
    }

    // ---------- Format detection ----------

    private static bool LooksLikeRealMatchV1(string trimmed)
    {
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return true;
            // 含 "format" 或 "events" 数组 -> 按单文件 real-match-v1 严格校验，不降级成 JSONL。
            return doc.RootElement.TryGetProperty("format", out _)
                || (doc.RootElement.TryGetProperty("events", out var ev) && ev.ValueKind == JsonValueKind.Array);
        }
        catch (JsonException)
        {
            // 若头部显式声明 "format" 且不是多行独立 JSON 对象，交由 ReadJsonRecording 报精准 JSON 错误。
            var firstLine = FirstLineOf(trimmed);
            if (firstLine.Contains("\"format\"", StringComparison.Ordinal) && firstLine.Contains("real-match-v1", StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }
    }

    private static string FirstLineOf(string text)
    {
        using var reader = new StringReader(text);
        return reader.ReadLine()?.TrimStart('\uFEFF').Trim() ?? string.Empty;
    }

    private static string FirstNonCommentLineOf(string text)
    {
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.TrimStart('\uFEFF').Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal)) continue;
            return trimmed;
        }
        return string.Empty;
    }

    private static bool LooksLikeCsvHeader(string firstLine, out string[] columns)
    {
        columns = [];
        if (string.IsNullOrWhiteSpace(firstLine) || !firstLine.Contains(',')) return false;
        if (firstLine.Contains('=') || firstLine.StartsWith("[", StringComparison.Ordinal)) return false;
        var parts = firstLine.Split(',');
        if (parts.Length < 2) return false;
        foreach (var part in parts)
        {
            var col = part.Trim();
            if (col.Length == 0 || col.Any(char.IsWhiteSpace)) return false;
        }
        columns = parts.Select(p => p.Trim()).ToArray();
        return true;
    }

    private static bool IsMbriHuntHeader(string[] columns)
    {
        var set = new HashSet<string>(columns, StringComparer.Ordinal);
        return set.Contains("t")
            && set.Contains("hunt_state")
            && set.Contains("vision_status")
            && set.Contains("left_cmd")
            && set.Contains("right_cmd");
    }

    private static bool IsGenericRobotCsvHeader(string[] columns)
    {
        var hasTime = columns.Any(c => TimeColumnNames.Contains(c, StringComparer.OrdinalIgnoreCase));
        if (!hasTime) return false;
        return columns.Any(c => RecognizedRobotCsvColumns.Contains(c));
    }

    // ---------- Existing patrol-csv & real-match-v1 ----------

    private static ReviewRecording ReadPatrolCsvRecording(string text)
    {
        var rows = ReadCsv(text, out var header);
        if (header != PatrolHeader) throw new FormatException("不支持的巡台 CSV 表头。");
        var names = header.Split(',');
        var events = new List<ReviewEvent>();
        double previous = double.NegativeInfinity;
        foreach (var row in rows)
        {
            if (row.Count != names.Length) throw new FormatException("巡台 CSV 列数不匹配。");
            var time = Number(row[0], "时间"); CheckTime(time, ref previous);
            var values = new Dictionary<string, string?>();
            for (int i = 1; i < names.Length; i++)
            {
                if (i != 7 && row[i].Length != 0) Number(row[i], names[i]);
                values.Add(names[i], row[i].Length == 0 ? null : row[i]);
            }
            events.Add(new ReviewEvent(time, "patrol", values));
        }
        return new ReviewRecording(FormatPatrolCsv, events);
    }

    private static ReviewRecording ReadJsonRecording(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != FormatRealMatchV1 || !root.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) throw new FormatException("记录 JSON 的 format 或 events 无效。");
        var result = new List<ReviewEvent>(); double previous = double.NegativeInfinity;
        foreach (var item in events.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("time", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetDouble(out var time) || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(type.GetString()) || !item.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object) throw new FormatException("记录事件字段无效。");
            CheckTime(time, ref previous);
            var fields = new Dictionary<string, string?>();
            foreach (var p in values.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(p.Name) || fields.ContainsKey(p.Name)) throw new FormatException("事件字段名为空或重复。");
                var v = p.Value;
                if (type.GetString() == "pose" && ((p.Name is "role" or "source" && v.ValueKind != JsonValueKind.String) ||
                    (p.Name is "x" or "y" or "heading" && v.ValueKind != JsonValueKind.Number)))
                    throw new FormatException($"位姿事件 {result.Count} 的 {p.Name} 类型无效。");
                if (v.ValueKind == JsonValueKind.Number && (!v.TryGetDouble(out var n) || !double.IsFinite(n))) throw new FormatException("事件数值必须有限。");
                if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Undefined) throw new FormatException("事件值必须是标量或 null。");
                fields.Add(p.Name, v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText());
            }
            result.Add(new ReviewEvent(time, type.GetString()!, fields));
        }
        if (result.Count == 0) throw new FormatException("记录 JSON 没有事件。");
        var recording = new ReviewRecording(FormatRealMatchV1, result);
        ExtractPoses(recording);
        return recording;
    }

    // ---------- New: MBri 73-column CSV & generic robot CSV ----------

    private static ReviewRecording ReadMbriHuntCsvRecording(string text)
    {
        var rows = ReadCsv(text, out var header);
        var names = header.Split(',').Select(n => n.Trim()).ToArray();
        var timeIdx = Array.IndexOf(names, "t");
        if (timeIdx < 0) throw new FormatException("MBri CSV 缺少时间列 t。");

        var events = new List<ReviewEvent>(rows.Count);
        double previous = double.NegativeInfinity;
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            if (row.Count != names.Length) throw new FormatException($"MBri CSV 第 {rowIndex + 2} 行列数不匹配（期望 {names.Length}，实际 {row.Count}）。");
            var time = Number(row[timeIdx], $"第 {rowIndex + 2} 行时间");
            CheckTime(time, ref previous);

            var allValues = new Dictionary<string, string?>(StringComparer.Ordinal);
            var displayValues = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                if (i == timeIdx) continue;
                var raw = row[i];
                var value = raw.Length == 0 ? null : raw;
                allValues[names[i]] = value;
                if (value is not null || MbriSummaryColumns.Contains(names[i]))
                {
                    displayValues[names[i]] = value;
                }
            }

            var isSafety = string.Equals(allValues.GetValueOrDefault("shovel_hang"), "1", StringComparison.Ordinal)
                || string.Equals(allValues.GetValueOrDefault("shovel_state"), "REVERSE", StringComparison.OrdinalIgnoreCase);
            var evType = isSafety ? "safety" : "decision";
            // 同一行若带显式位姿，先发伴随 pose 再发主事件，确保停在主事件时 3D 车体与轨迹严格同步。
            AppendDetectedPoses(events, time, allValues, "csv-pose", "csv-odom", rowIndex + 2);
            events.Add(new ReviewEvent(time, evType, displayValues));
        }
        var recording = new ReviewRecording(FormatMbriHuntCsv, events);
        ExtractPoses(recording);
        return recording;
    }

    private static ReviewRecording ReadGenericRobotCsvRecording(string text)
    {
        var rows = ReadCsv(text, out var header);
        var names = header.Split(',').Select(n => n.Trim()).ToArray();
        var timeIdx = Array.FindIndex(names, n => TimeColumnNames.Contains(n, StringComparer.OrdinalIgnoreCase));
        if (timeIdx < 0) throw new FormatException("CSV 缺少时间列。");
        var timeColName = names[timeIdx];
        var isMillisCol = timeColName.EndsWith("_ms", StringComparison.OrdinalIgnoreCase);

        var events = new List<ReviewEvent>(rows.Count);
        double? origin = null;
        double previous = double.NegativeInfinity;
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            if (row.Count != names.Length) throw new FormatException($"CSV 第 {rowIndex + 2} 行列数不匹配（期望 {names.Length}，实际 {row.Count}）。");
            var time = ParseAndNormalizeTimestamp(row[timeIdx], isMillisCol, ref origin, $"第 {rowIndex + 2} 行时间", out var rawClock);
            CheckTime(time, ref previous);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (rawClock is not null) values["raw_time"] = rawClock;
            for (int i = 0; i < names.Length; i++)
            {
                if (i == timeIdx) continue;
                values[names[i]] = row[i].Length == 0 ? null : row[i];
            }

            var explicitType = values.GetValueOrDefault("type");
            var poses = ExtractPosesFromFields(values, "csv-pose", "csv-odom", rowIndex + 2, strictPoseEvent: string.Equals(explicitType, "pose", StringComparison.OrdinalIgnoreCase));
            if (string.Equals(explicitType, "pose", StringComparison.OrdinalIgnoreCase) && poses.Count > 0)
            {
                foreach (var p in poses) events.Add(MakePoseEvent(time, p));
                continue;
            }
            var evType = ClassifyEventType(explicitType, null, values);
            foreach (var p in poses) events.Add(MakePoseEvent(time, p));
            events.Add(new ReviewEvent(time, evType, values));
        }
        var recording = new ReviewRecording(FormatRobotCsv, events);
        ExtractPoses(recording);
        return recording;
    }

    // ---------- New: JSONL / NDJSON ----------

    private static ReviewRecording ReadJsonlRecording(string text)
    {
        using var reader = new StringReader(text);
        var events = new List<ReviewEvent>();
        double? origin = null;
        double previous = double.NegativeInfinity;
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) != null)
        {
            lineNumber++;
            var trimmed = line.TrimStart('\uFEFF').Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal)) continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch (JsonException ex)
            {
                throw new FormatException($"JSONL 第 {lineNumber} 行解析失败：{ex.Message}");
            }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new FormatException($"JSONL 第 {lineNumber} 行必须是 JSON 对象。");
                AppendJsonObjectRecord(doc.RootElement, events, ref origin, ref previous, lineNumber, "jsonl-pose", "jsonl-odom", forcedTime: null, forcedRawClock: null);
            }
        }
        if (events.Count == 0) throw new FormatException("JSONL 文件没有有效事件。");
        var recording = new ReviewRecording(FormatRobotJsonl, events);
        ExtractPoses(recording);
        return recording;
    }

    // ---------- New: Timestamped text .log ----------

    private static ReviewRecording ReadTextLogRecording(string text)
    {
        using var reader = new StringReader(text);
        var events = new List<ReviewEvent>();
        double? origin = null;
        double previous = double.NegativeInfinity;
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) != null)
        {
            lineNumber++;
            var cleaned = line.TrimStart('\uFEFF').Trim();
            if (cleaned.Length == 0 || cleaned.StartsWith("#", StringComparison.Ordinal)) continue;

            var match = TextLogPrefixRegex.Match(cleaned);
            if (!match.Success)
            {
                // 纯文本日志里允许存在启动横幅/分隔线/多行堆栈尾行，跳过不编造时间戳。
                continue;
            }

            var time = ExtractTextPrefixTime(match, ref origin, lineNumber, out var rawClock);
            var rest = match.Groups["rest"].Value.Trim();

            string? level = null;
            var levelMatch = LogLevelPrefixRegex.Match(rest);
            if (levelMatch.Success)
            {
                level = (levelMatch.Groups["lvl1"].Success ? levelMatch.Groups["lvl1"].Value : levelMatch.Groups["lvl2"].Value).ToUpperInvariant();
                rest = levelMatch.Groups["rest"].Value.Trim();
            }

            string? tag = null;
            var tagMatch = LogTagPrefixRegex.Match(rest);
            if (tagMatch.Success)
            {
                tag = tagMatch.Groups["tag"].Value;
                rest = tagMatch.Groups["rest"].Value.Trim();
            }

            // 行内 JSON 负载（例如 [1.250] {"state":"HUNT","x":1.2,"y":0.8,"heading":0.3}）
            if (rest.StartsWith("{", StringComparison.Ordinal) && rest.EndsWith("}", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rest);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        AppendJsonObjectRecord(doc.RootElement, events, ref origin, ref previous, lineNumber, "log-pose", "log-odom", forcedTime: time, forcedRawClock: rawClock, extraLevel: level, extraTag: tag);
                        continue;
                    }
                }
                catch (JsonException)
                {
                    // 非法 JSON 时退回按文本键值解析，保留原始文本便于排查。
                }
            }

            CheckTime(time, ref previous, lineNumber);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (rawClock is not null) values["raw_time"] = rawClock;
            if (level is not null) values["level"] = level;
            if (tag is not null) values["tag"] = tag;

            var messageBuilder = new StringBuilder();
            int cursor = 0;
            foreach (Match kv in KeyValueTokenRegex.Matches(rest))
            {
                if (kv.Index > cursor)
                {
                    AppendMessageChunk(messageBuilder, rest.AsSpan(cursor, kv.Index - cursor));
                }
                var key = kv.Groups["key"].Value;
                string rawVal;
                if (kv.Groups["dq"].Success) rawVal = kv.Groups["dq"].Value.Replace("\\\"", "\"", StringComparison.Ordinal);
                else if (kv.Groups["sq"].Success) rawVal = kv.Groups["sq"].Value.Replace("\\'", "'", StringComparison.Ordinal);
                else rawVal = kv.Groups["val"].Value;

                values[key] = rawVal.Equals("null", StringComparison.OrdinalIgnoreCase) || rawVal.Equals("none", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : rawVal;
                cursor = kv.Index + kv.Length;
            }
            if (cursor < rest.Length)
            {
                AppendMessageChunk(messageBuilder, rest.AsSpan(cursor));
            }
            var message = messageBuilder.ToString().Trim();
            if (message.Length > 0 && !values.ContainsKey("message"))
            {
                values["message"] = message;
            }

            var isExplicitPose = string.Equals(tag, "pose", StringComparison.OrdinalIgnoreCase)
                || string.Equals(values.GetValueOrDefault("type"), "pose", StringComparison.OrdinalIgnoreCase);
            var poses = ExtractPosesFromFields(values, "log-pose", "log-odom", lineNumber, strictPoseEvent: isExplicitPose);
            if (isExplicitPose && poses.Count > 0 && IsPurePoseRecord(values))
            {
                foreach (var p in poses) events.Add(MakePoseEvent(time, p));
                continue;
            }

            var evType = ClassifyEventType(values.GetValueOrDefault("type"), tag, values, level);
            foreach (var p in poses) events.Add(MakePoseEvent(time, p));
            events.Add(new ReviewEvent(time, evType, values));
        }

        if (events.Count == 0)
        {
            throw new FormatException("日志中未找到带时间戳的记录行（支持 [秒]、t=秒、HH:MM:SS.mmm、JSONL 或 CSV）；无时间戳日志请用“打开独立日志…”查看。");
        }
        var recording = new ReviewRecording(FormatRobotLog, events);
        ExtractPoses(recording);
        return recording;
    }

    // ---------- Shared JSON object & pose extraction helpers ----------

    private sealed record ExtractedPose(string Role, double X, double Y, double Heading, string Source);

    private static void AppendJsonObjectRecord(
        JsonElement obj,
        List<ReviewEvent> events,
        ref double? origin,
        ref double previous,
        int lineNumber,
        string defaultPoseSource,
        string defaultOdomSource,
        double? forcedTime,
        string? forcedRawClock,
        string? extraLevel = null,
        string? extraTag = null)
    {
        double time;
        string? rawClock = forcedRawClock;
        if (forcedTime.HasValue)
        {
            time = forcedTime.Value;
        }
        else
        {
            time = ExtractJsonTimestamp(obj, ref origin, lineNumber, out rawClock);
        }
        CheckTime(time, ref previous, lineNumber);

        string? explicitType = null;
        if (obj.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(typeProp.GetString()))
        {
            explicitType = typeProp.GetString()!.Trim();
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (rawClock is not null) values["raw_time"] = rawClock;
        if (extraLevel is not null) values["level"] = extraLevel;
        if (extraTag is not null) values["tag"] = extraTag;

        var extractedPoses = new List<ExtractedPose>();
        var defaultRole = ReadOptionalRole(obj) ?? "us";

        foreach (var prop in obj.EnumerateObject())
        {
            if (IsTimestampProperty(prop.Name) || prop.Name.Equals("type", StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Name.Equals("values", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
            {
                FlattenJsonObject(prop.Value, "", values, lineNumber);
                continue;
            }
            if (prop.Name.Equals("pose", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (TryExtractPoseFromJsonObject(prop.Value, defaultRole, defaultPoseSource, lineNumber, strict: true) is { } p)
                    extractedPoses.Add(p);
                continue;
            }
            if (prop.Name.Equals("odom", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (TryExtractPoseFromJsonObject(prop.Value, defaultRole, defaultOdomSource, lineNumber, strict: false) is { } o
                    && !extractedPoses.Any(existing => existing.Role == o.Role))
                {
                    extractedPoses.Add(o);
                }
                FlattenJsonObject(prop.Value, "odom_", values, lineNumber);
                continue;
            }
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                FlattenJsonObject(prop.Value, prop.Name + ".", values, lineNumber);
                continue;
            }
            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                values[prop.Name] = prop.Value.GetRawText();
                continue;
            }
            values[prop.Name] = ReadJsonScalar(prop.Value, $"第 {lineNumber} 行字段 {prop.Name}");
        }

        var isStrictPose = string.Equals(explicitType, "pose", StringComparison.OrdinalIgnoreCase);
        if (extractedPoses.Count == 0)
        {
            extractedPoses.AddRange(ExtractPosesFromFields(values, defaultPoseSource, defaultOdomSource, lineNumber, strictPoseEvent: isStrictPose));
        }

        if (isStrictPose && extractedPoses.Count > 0 && IsPurePoseRecord(values))
        {
            foreach (var p in extractedPoses) events.Add(MakePoseEvent(time, p));
            return;
        }

        var evType = ClassifyEventType(explicitType, extraTag, values, extraLevel);
        foreach (var p in extractedPoses) events.Add(MakePoseEvent(time, p));
        events.Add(new ReviewEvent(time, evType, values));
    }

    private static void FlattenJsonObject(JsonElement obj, string prefix, Dictionary<string, string?> target, int lineNumber)
    {
        foreach (var p in obj.EnumerateObject())
        {
            var key = prefix + p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object)
            {
                FlattenJsonObject(p.Value, key + ".", target, lineNumber);
            }
            else if (p.Value.ValueKind == JsonValueKind.Array)
            {
                target[key] = p.Value.GetRawText();
            }
            else
            {
                target[key] = ReadJsonScalar(p.Value, $"第 {lineNumber} 行字段 {key}");
            }
        }
    }

    private static string? ReadJsonScalar(JsonElement value, string label)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out var n) || !double.IsFinite(n)) throw new FormatException($"{label} 必须是有限数值。");
            return value.GetRawText();
        }
        return value.GetRawText();
    }

    private static double ExtractJsonTimestamp(JsonElement obj, ref double? origin, int lineNumber, out string? rawClock)
    {
        foreach (var key in TimeColumnNames)
        {
            if (!obj.TryGetProperty(key, out var prop)) continue;
            var isMs = key.EndsWith("_ms", StringComparison.OrdinalIgnoreCase);
            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (!prop.TryGetDouble(out var raw) || !double.IsFinite(raw))
                    throw new FormatException($"第 {lineNumber} 行时间字段 {key} 必须是有限数值。");
                var sec = isMs ? raw / 1000.0 : raw;
                rawClock = null;
                if (sec >= UnixEpochSecondsThreshold)
                {
                    origin ??= sec;
                    rawClock = prop.GetRawText();
                    return sec - origin.Value;
                }
                return sec;
            }
            if (prop.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.GetString()))
            {
                return ParseAndNormalizeTimestamp(prop.GetString()!, isMs, ref origin, $"第 {lineNumber} 行时间字段 {key}", out rawClock);
            }
        }
        throw new FormatException($"JSONL 第 {lineNumber} 行缺少有效时间字段（支持 time / t / ts / timestamp / time_ms）。");
    }

    private static bool IsTimestampProperty(string name)
        => TimeColumnNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static double ExtractTextPrefixTime(Match match, ref double? origin, int lineNumber, out string? rawClock)
    {
        rawClock = null;
        if (match.Groups["dt"].Success)
        {
            var raw = match.Groups["dt"].Value;
            return ParseAndNormalizeTimestamp(raw, false, ref origin, $"第 {lineNumber} 行时间", out rawClock);
        }
        if (match.Groups["tod"].Success)
        {
            var raw = match.Groups["tod"].Value;
            return ParseAndNormalizeTimestamp(raw, false, ref origin, $"第 {lineNumber} 行时间", out rawClock);
        }
        string numStr;
        string unit;
        if (match.Groups["bnum"].Success) { numStr = match.Groups["bnum"].Value; unit = match.Groups["bunit"].Value; }
        else if (match.Groups["tnum"].Success) { numStr = match.Groups["tnum"].Value; unit = match.Groups["tunit"].Value; }
        else { numStr = match.Groups["snum"].Value; unit = match.Groups["sunit"].Value; }
        var isMs = unit.Equals("ms", StringComparison.OrdinalIgnoreCase);
        return ParseAndNormalizeTimestamp(numStr, isMs, ref origin, $"第 {lineNumber} 行时间", out rawClock);
    }

    private static double ParseAndNormalizeTimestamp(string text, bool isMillis, ref double? origin, string label, out string? rawClock)
    {
        var trimmed = text.Trim();
        rawClock = null;
        if (trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            isMillis = true;
            trimmed = trimmed[..^2].Trim();
        }
        else if (trimmed.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains(':'))
        {
            trimmed = trimmed[..^1].Trim();
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
        {
            if (!double.IsFinite(numeric)) throw new FormatException(label + "必须是有限数值。");
            var sec = isMillis ? numeric / 1000.0 : numeric;
            if (sec >= UnixEpochSecondsThreshold)
            {
                origin ??= sec;
                rawClock = text.Trim();
                return sec - origin.Value;
            }
            return sec;
        }

        // 支持 Python logging 逗号毫秒格式：2026-08-17 14:22:05,120 或 14:22:05,120
        var normalizedClock = trimmed.Replace(',', '.');
        if (normalizedClock.Contains('-'))
        {
            if (DateTimeOffset.TryParse(normalizedClock, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var dto))
            {
                var sec = dto.ToUnixTimeMilliseconds() / 1000.0;
                origin ??= sec;
                rawClock = text.Trim();
                return sec - origin.Value;
            }
        }
        if (normalizedClock.Contains(':'))
        {
            var parts = normalizedClock.Split(':');
            if (parts.Length == 3
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
                && h >= 0 && h < 24 && m >= 0 && m < 60 && double.IsFinite(s) && s >= 0 && s < 60)
            {
                var sec = h * 3600.0 + m * 60.0 + s;
                origin ??= sec;
                rawClock = text.Trim();
                return sec - origin.Value;
            }
        }

        throw new FormatException($"{label}无法解析为有效时间戳：{text}");
    }

    private static void AppendDetectedPoses(
        List<ReviewEvent> events,
        double time,
        IReadOnlyDictionary<string, string?> fields,
        string defaultPoseSource,
        string defaultOdomSource,
        int lineNumber)
    {
        foreach (var pose in ExtractPosesFromFields(fields, defaultPoseSource, defaultOdomSource, lineNumber, strictPoseEvent: false))
        {
            events.Add(MakePoseEvent(time, pose));
        }
    }

    private static List<ExtractedPose> ExtractPosesFromFields(
        IReadOnlyDictionary<string, string?> fields,
        string defaultPoseSource,
        string defaultOdomSource,
        int lineNumber,
        bool strictPoseEvent)
    {
        var list = new List<ExtractedPose>();

        // 1) 双车前缀字段（us_x/us_y/us_heading 与 them_x/them_y/them_heading）
        TryAddPrefixedPose(list, fields, "us_", "us", defaultPoseSource, lineNumber);
        TryAddPrefixedPose(list, fields, "them_", "them", defaultPoseSource, lineNumber);
        if (list.Count > 0) return list;

        var role = NormalizeRole(FindFirstValue(fields, "role", "robot", "side"), strictPoseEvent, lineNumber);

        // 2) 显式位姿字段 (x, y, heading|th|yaw|theta 或 *_deg)
        var xRaw = FindFirstValue(fields, "x", "pose_x");
        var yRaw = FindFirstValue(fields, "y", "pose_y");
        var (hRaw, hDeg) = FindHeadingValue(fields, "heading", "th", "yaw", "theta", "pose_heading", "pose_th", "pose_yaw");
        if (xRaw is not null || yRaw is not null || hRaw is not null)
        {
            if (xRaw is not null && yRaw is not null && hRaw is not null)
            {
                var x = ParseFinitePoseNumber(xRaw, $"第 {lineNumber} 行 x");
                var y = ParseFinitePoseNumber(yRaw, $"第 {lineNumber} 行 y");
                var h = ParseFinitePoseNumber(hRaw, $"第 {lineNumber} 行 heading");
                if (hDeg) h *= Math.PI / 180.0;
                var source = FindFirstValue(fields, "pose_source", "source") ?? defaultPoseSource;
                list.Add(new ExtractedPose(role, x, y, h, source));
                return list;
            }
            if (strictPoseEvent)
            {
                throw new FormatException($"第 {lineNumber} 行位姿事件缺少必需字段（需要 x、y 与 heading/th/yaw）。");
            }
            // 即便不是纯 pose 事件，如果已出现的坐标是 NaN/Infinity 也必须报错而非静默忽略。
            RejectNonFiniteIfLooksNumeric(xRaw, $"第 {lineNumber} 行 x");
            RejectNonFiniteIfLooksNumeric(yRaw, $"第 {lineNumber} 行 y");
            RejectNonFiniteIfLooksNumeric(hRaw, $"第 {lineNumber} 行 heading");
        }

        // 3) 显式里程计字段 (odom_x, odom_y, odom_th|odom_heading|odom_yaw 或 *_deg)
        var oxRaw = FindFirstValue(fields, "odom_x", "odom.x");
        var oyRaw = FindFirstValue(fields, "odom_y", "odom.y");
        var (ohRaw, ohDeg) = FindHeadingValue(fields, "odom_th", "odom_heading", "odom_yaw", "odom_theta", "odom.th", "odom.heading", "odom.yaw");
        if (oxRaw is not null || oyRaw is not null || ohRaw is not null)
        {
            if (oxRaw is not null && oyRaw is not null && ohRaw is not null)
            {
                var x = ParseFinitePoseNumber(oxRaw, $"第 {lineNumber} 行 odom_x");
                var y = ParseFinitePoseNumber(oyRaw, $"第 {lineNumber} 行 odom_y");
                var h = ParseFinitePoseNumber(ohRaw, $"第 {lineNumber} 行 odom_th");
                if (ohDeg) h *= Math.PI / 180.0;
                var source = FindFirstValue(fields, "odom_source", "source") ?? defaultOdomSource;
                list.Add(new ExtractedPose(role, x, y, h, source));
                return list;
            }
            if (strictPoseEvent)
            {
                throw new FormatException($"第 {lineNumber} 行位姿事件缺少完整里程计字段（需要 odom_x、odom_y、odom_th）。");
            }
            RejectNonFiniteIfLooksNumeric(oxRaw, $"第 {lineNumber} 行 odom_x");
            RejectNonFiniteIfLooksNumeric(oyRaw, $"第 {lineNumber} 行 odom_y");
            RejectNonFiniteIfLooksNumeric(ohRaw, $"第 {lineNumber} 行 odom_th");
        }
        else if (strictPoseEvent)
        {
            throw new FormatException($"第 {lineNumber} 行位姿事件缺少 x、y、heading。");
        }

        return list;
    }

    private static void TryAddPrefixedPose(
        List<ExtractedPose> list,
        IReadOnlyDictionary<string, string?> fields,
        string prefix,
        string role,
        string defaultSource,
        int lineNumber)
    {
        var xRaw = FindFirstValue(fields, prefix + "x");
        var yRaw = FindFirstValue(fields, prefix + "y");
        var (hRaw, hDeg) = FindHeadingValue(fields, prefix + "heading", prefix + "th", prefix + "yaw", prefix + "theta");
        if (xRaw is not null && yRaw is not null && hRaw is not null)
        {
            var x = ParseFinitePoseNumber(xRaw, $"第 {lineNumber} 行 {prefix}x");
            var y = ParseFinitePoseNumber(yRaw, $"第 {lineNumber} 行 {prefix}y");
            var h = ParseFinitePoseNumber(hRaw, $"第 {lineNumber} 行 {prefix}heading");
            if (hDeg) h *= Math.PI / 180.0;
            var source = FindFirstValue(fields, prefix + "source", "pose_source", "source") ?? defaultSource;
            list.Add(new ExtractedPose(role, x, y, h, source));
        }
    }

    private static ExtractedPose? TryExtractPoseFromJsonObject(JsonElement obj, string defaultRole, string defaultSource, int lineNumber, bool strict)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
        {
            map[p.Name] = ReadJsonScalar(p.Value, $"第 {lineNumber} 行 pose.{p.Name}");
        }
        var role = NormalizeRole(FindFirstValue(map, "role", "robot", "side") ?? defaultRole, strict, lineNumber);
        var xRaw = FindFirstValue(map, "x");
        var yRaw = FindFirstValue(map, "y");
        var (hRaw, hDeg) = FindHeadingValue(map, "heading", "th", "yaw", "theta");
        if (xRaw is null || yRaw is null || hRaw is null)
        {
            if (strict) throw new FormatException($"第 {lineNumber} 行 pose 对象缺少必需字段 x / y / heading。");
            return null;
        }
        var x = ParseFinitePoseNumber(xRaw, $"第 {lineNumber} 行 pose.x");
        var y = ParseFinitePoseNumber(yRaw, $"第 {lineNumber} 行 pose.y");
        var h = ParseFinitePoseNumber(hRaw, $"第 {lineNumber} 行 pose.heading");
        if (hDeg) h *= Math.PI / 180.0;
        var source = FindFirstValue(map, "source") ?? defaultSource;
        return new ExtractedPose(role, x, y, h, source);
    }

    private static string? ReadOptionalRole(JsonElement obj)
    {
        foreach (var key in new[] { "role", "robot", "side" })
        {
            if (obj.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                return p.GetString();
        }
        return null;
    }

    private static string NormalizeRole(string? raw, bool strict, int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "us";
        var v = raw.Trim().ToLowerInvariant();
        return v switch
        {
            "us" or "self" or "blue" or "our" => "us",
            "them" or "opponent" or "opp" or "enemy" or "red" => "them",
            _ => strict ? throw new FormatException($"第 {lineNumber} 行 role 必须为 us 或 them（实际：{raw}）。") : "us",
        };
    }

    private static string? FindFirstValue(IReadOnlyDictionary<string, string?> fields, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (fields.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
            foreach (var kv in fields)
            {
                if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return kv.Value.Trim();
            }
        }
        return null;
    }

    private static (string? Raw, bool IsDegrees) FindHeadingValue(IReadOnlyDictionary<string, string?> fields, params string[] radKeys)
    {
        var rad = FindFirstValue(fields, radKeys);
        if (rad is not null) return (rad, false);
        var degKeys = radKeys.Select(k => k + "_deg").ToArray();
        var deg = FindFirstValue(fields, degKeys);
        return deg is not null ? (deg, true) : (null, false);
    }

    private static double ParseFinitePoseNumber(string raw, string label)
    {
        var cleaned = raw.Trim().TrimEnd('m', 'M');
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || !double.IsFinite(val))
            throw new FormatException(label + "必须是有限数值。");
        return val;
    }

    private static void RejectNonFiniteIfLooksNumeric(string? raw, string label)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var v = raw.Trim();
        if (v.Equals("nan", StringComparison.OrdinalIgnoreCase)
            || v.Equals("inf", StringComparison.OrdinalIgnoreCase)
            || v.Equals("-inf", StringComparison.OrdinalIgnoreCase)
            || v.Equals("infinity", StringComparison.OrdinalIgnoreCase)
            || v.Equals("-infinity", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException(label + "必须是有限数值。");
        }
    }

    private static bool IsPurePoseRecord(IReadOnlyDictionary<string, string?> values)
    {
        var poseKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "role", "robot", "side", "source", "pose_source", "odom_source", "raw_time", "level", "tag", "type",
            "x", "y", "heading", "th", "yaw", "theta", "heading_deg", "th_deg", "yaw_deg", "theta_deg",
            "pose_x", "pose_y", "pose_heading", "pose_th", "pose_yaw",
            "odom_x", "odom_y", "odom_th", "odom_heading", "odom_yaw", "odom_theta", "odom_th_deg", "odom_heading_deg", "odom_yaw_deg",
            "us_x", "us_y", "us_heading", "us_th", "us_yaw", "them_x", "them_y", "them_heading", "them_th", "them_yaw",
        };
        return values.Keys.All(poseKeys.Contains);
    }

    private static ReviewEvent MakePoseEvent(double time, ExtractedPose p)
    {
        var dict = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["role"] = p.Role,
            ["x"] = p.X.ToString(CultureInfo.InvariantCulture),
            ["y"] = p.Y.ToString(CultureInfo.InvariantCulture),
            ["heading"] = p.Heading.ToString(CultureInfo.InvariantCulture),
            ["source"] = p.Source,
        };
        return new ReviewEvent(time, "pose", dict);
    }

    private static string ClassifyEventType(
        string? explicitType,
        string? tag,
        IReadOnlyDictionary<string, string?> values,
        string? level = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitType)) return explicitType.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var t = tag.Trim().ToLowerInvariant();
            if (t is "safety" or "alert" or "guard" or "edge") return "safety";
            if (t is "state" or "fsm") return "state";
            if (t is "decision" or "act" or "action" or "ctrl") return "decision";
            if (t is "vision" or "yolo" or "cam" or "camera") return "vision";
            if (t is "motor" or "drive" or "cmd") return "motor";
            if (t is "sensor" or "gray" or "ir") return "sensor";
            if (t is "pose" or "odom") return "pose";
        }
        if (IsSafetyTriggered(values, level)) return "safety";
        if (FindFirstValue(values, "action", "decision") is not null) return "decision";
        if (FindFirstValue(values, "state", "fsm", "hunt_state", "mode") is not null) return "state";
        if (FindFirstValue(values, "vision_status", "target", "target_type", "offset_x", "confidence") is not null) return "vision";
        if (FindFirstValue(values, "left_cmd", "right_cmd", "v", "w") is not null) return "motor";
        if (FindFirstValue(values, "front", "rear", "gray_front", "ir1", "ir2", "adc0") is not null) return "sensor";
        return "log";
    }

    internal static bool IsSafetyTriggered(IReadOnlyDictionary<string, string?> values, string? level = null)
    {
        var lvl = level ?? FindFirstValue(values, "level");
        if (lvl is not null && (lvl.Equals("WARN", StringComparison.OrdinalIgnoreCase)
            || lvl.Equals("WARNING", StringComparison.OrdinalIgnoreCase)
            || lvl.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
            || lvl.Equals("FATAL", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (IsTruthy(FindFirstValue(values, "alert", "shovel_hang", "edge_alert", "fall", "dropped", "hang"))) return true;
        if (IsFalsy(FindFirstValue(values, "on_stage", "on_platform"))) return true;
        var shovelState = FindFirstValue(values, "shovel_state");
        if (shovelState is not null && shovelState.Equals("REVERSE", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsTruthy(string? v)
        => v is not null && (v.Equals("1", StringComparison.Ordinal)
            || v.Equals("true", StringComparison.OrdinalIgnoreCase)
            || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || v.Equals("on", StringComparison.OrdinalIgnoreCase));

    internal static bool IsFalsy(string? v)
        => v is not null && (v.Equals("0", StringComparison.Ordinal)
            || v.Equals("false", StringComparison.OrdinalIgnoreCase)
            || v.Equals("no", StringComparison.OrdinalIgnoreCase));

    private static void AppendMessageChunk(StringBuilder sb, ReadOnlySpan<char> chunk)
    {
        var trimmed = chunk.Trim(" \t,;|-");
        if (trimmed.Length == 0) return;
        if (sb.Length > 0) sb.Append(' ');
        sb.Append(trimmed);
    }

    // ---------- Shared CSV / numeric validators ----------

    private static List<List<string>> ReadCsv(string text, out string header)
    {
        using var reader = new StringReader(text);
        header = reader.ReadLine()?.TrimStart('\uFEFF') ?? throw new FormatException("CSV 文件为空。");
        if (header.Length == 0) throw new FormatException("CSV 文件为空。");
        var rows = new List<List<string>>(); string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var row = new List<string>(); var field = new StringBuilder(); bool quoted = false, closed = false;
            foreach (char c in line)
            {
                if (quoted) { if (c == '"') { quoted = false; closed = true; } else field.Append(c); }
                else if (closed && c == '"') { field.Append('"'); quoted = true; closed = false; }
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); closed = false; }
                else if (c == '"' && field.Length == 0 && !closed) quoted = true;
                else if (closed || c == '"') throw new FormatException("CSV 引号无效。");
                else field.Append(c);
            }
            if (quoted) throw new FormatException("CSV 引号未闭合（不支持跨行字段）。");
            row.Add(field.ToString()); rows.Add(row);
        }
        if (rows.Count == 0) throw new FormatException("CSV 没有数据行。");
        return rows;
    }

    private static double Number(string text, string name)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) throw new FormatException(name + "必须是有限数值。");
        return value;
    }
    private static void Finite(double value, string name) { if (!double.IsFinite(value)) throw new ArgumentException(name + "必须是有限数值。"); }
    private static void CheckTime(double time, ref double previous, int? lineNumber = null)
    {
        if (!double.IsFinite(time) || time < 0 || time < previous)
        {
            var prefix = lineNumber.HasValue ? $"第 {lineNumber.Value} 行" : "";
            throw new FormatException($"{prefix}时间必须为非负有限数值且非递减。");
        }
        previous = time;
    }
}
