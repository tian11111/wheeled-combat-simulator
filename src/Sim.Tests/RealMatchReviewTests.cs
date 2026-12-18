using System;
using System.IO;
using System.Linq;
using Sim.Core;
using Sim.GodotShell;
using Sim.Protocol;

namespace Sim.Tests;

public sealed class RealMatchReviewTests
{
    private static string Input(string contents, string extension = ".tmp")
    {
        var path = Path.Combine(Path.GetTempPath(), $"real-review-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, contents);
        return path;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "godot"))
                && Directory.Exists(Path.Combine(dir.FullName, "src")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("无法定位仓库根目录。");
    }

    // ---------- 既有契约回归：patrol-csv / real-match-v1 / references ----------

    [Fact]
    public void Patrol_PreservesEqualTimeMissingAndQuotedValues()
    {
        var path = Input("t,front,rear,left,right,alert,on_stage,action,ir1,ir2\n0,1,,3,4,0,1,\"left, then right\",5,6\n0,2,3,4,5,1,1,stop,,7\n");
        try
        {
            var recording = RealMatchReviewData.LoadRecording(path);
            Assert.Equal(RealMatchReviewData.FormatPatrolCsv, recording.Format);
            Assert.Equal(2, recording.Events.Count);
            Assert.Equal("left, then right", recording.Events[0].Values["action"]);
            Assert.Null(recording.Events[0].Values["rear"]);
            Assert.Equal("stop", recording.Events[1].Values["action"]);
            Assert.Null(recording.Events[1].Values["ir1"]);
            Assert.Empty(RealMatchReviewData.ExtractPoses(recording));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PosesFollowOriginalEventOrderAndNeverUseFutureValues()
    {
        var path = Input("{\"format\":\"real-match-v1\",\"events\":[" +
            "{\"time\":0,\"type\":\"sensor\",\"values\":{}}," +
            "{\"time\":1,\"type\":\"pose\",\"values\":{\"role\":\"us\",\"x\":1,\"y\":2,\"heading\":0.5,\"source\":\"measured\"}}," +
            "{\"time\":1,\"type\":\"pose\",\"values\":{\"role\":\"them\",\"x\":3,\"y\":4,\"heading\":-1,\"source\":\"synthetic\"}}," +
            "{\"time\":1,\"type\":\"pose\",\"values\":{\"role\":\"us\",\"x\":9,\"y\":8,\"heading\":2,\"source\":\"later\"}}]}");
        try
        {
            var poses = RealMatchReviewData.ExtractPoses(RealMatchReviewData.LoadRecording(path));
            Assert.Equal(3, poses.Count);
            Assert.Equal(new ReviewPose(1, 1, "us", 1, 2, 0.5, "measured"), poses[0]);
            Assert.Null(RealMatchReviewData.PoseAtOrBefore(poses, "us", 0));
            Assert.Null(RealMatchReviewData.PoseAtOrBefore(poses, "them", 1));
            Assert.Equal(poses[0], RealMatchReviewData.PoseAtOrBefore(poses, "us", 2));
            Assert.Equal(poses[1], RealMatchReviewData.PoseAtOrBefore(poses, "them", 2));
            Assert.Equal(poses[2], RealMatchReviewData.PoseAtOrBefore(poses, "us", 3));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("\"role\":\"us\",\"x\":\"NaN\",\"y\":2,\"heading\":0,\"source\":\"s\"", "x")]
    [InlineData("\"role\":\"us\",\"y\":2,\"heading\":0,\"source\":\"s\"", "x")]
    [InlineData("\"role\":\"other\",\"x\":1,\"y\":2,\"heading\":0,\"source\":\"s\"", "role")]
    [InlineData("\"role\":\"us\",\"x\":1,\"y\":2,\"heading\":0,\"source\":\" \"", "source")]
    [InlineData("\"role\":\"us\",\"x\":1,\"y\":2,\"source\":\"s\"", "heading")]
    [InlineData("\"role\":\"us\",\"x\":1,\"y\":2,\"heading\":\"Infinity\",\"source\":\"s\"", "heading")]
    public void InvalidPoseIsRejectedOnImport(string fields, string reason)
    {
        var path = Input("{\"format\":\"real-match-v1\",\"events\":[{\"time\":0,\"type\":\"pose\",\"values\":{" + fields + "}}]}");
        try { Assert.Contains(reason, Assert.Throws<FormatException>(() => RealMatchReviewData.LoadRecording(path)).Message); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("t,front,rear,left,right,alert,on_stage,action,ir1,ir2\n")]
    [InlineData("{\"format\":\"real-match-v1\",\"events\":[]}")]
    [InlineData("t,front,rear,left,right,alert,on_stage,action,ir1,ir2\n2,1,2,3,4,0,1,a,1,2\n1,1,2,3,4,0,1,a,1,2\n")]
    [InlineData("{\"format\":\"real-match-v1\",\"events\":[{\"time\":1e999,\"type\":\"sensor\",\"values\":{}}]}")]
    [InlineData("boot ok\npatrol started\nno timestamps here\n")]
    [InlineData("foo,bar,baz\n1,2,3\n")]
    public void InvalidRecordingIsRejected(string contents)
    {
        var path = Input(contents, ".csv");
        try { Assert.ThrowsAny<Exception>(() => RealMatchReviewData.LoadRecording(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SeriesReference_RoundTripsInclusiveStatisticsAndSource()
    {
        var input = Input("t,left,right,valid\n0,1,,1\n0,3,,\n1,99,2,0\n");
        var output = Path.GetTempFileName();
        try
        {
            var series = RealMatchReviewData.LoadSeries(input);
            var reference = RealMatchReviewData.MakeReference(series, "point", 0, 1, 1.2, -2, 0.4);
            Assert.Equal(new ReviewStats(2, 1, 3, 2), reference.Stats["left"]);
            Assert.Equal(new ReviewStats(0, 0, 0, 0), reference.Stats["right"]);
            Assert.Equal(new ReviewStats(1, 1, 1, 1), reference.Stats["valid"]);
            RealMatchReviewData.SaveReferences(output, new[] { reference });
            var loaded = Assert.Single(RealMatchReviewData.LoadReferences(output));
            Assert.Equal(input, loaded.Source);
            Assert.Equal(1.2, loaded.X);
            Assert.Equal(reference.Stats["left"], loaded.Stats["left"]);
            var saved = File.ReadAllText(output);
            Assert.ThrowsAny<Exception>(() => RealMatchReviewData.SaveReferences(output, new[] { reference with { X = double.NaN } }));
            Assert.Equal(saved, File.ReadAllText(output));
            Assert.ThrowsAny<Exception>(() => RealMatchReviewData.MakeReference(series, "point", 1, 0, 0, 0, 0));
            Assert.ThrowsAny<Exception>(() => RealMatchReviewData.MakeReference(series, "point", 0, 1, double.NaN, 0, 0));
        }
        finally { File.Delete(input); File.Delete(output); }
    }

    [Fact]
    public void JsonScalarValuesAndReferenceRequiredFieldsAreValidated()
    {
        var input = Input("{\"format\":\"real-match-v1\",\"events\":[{\"time\":0,\"type\":\"sensor\",\"values\":{\"raw\":123,\"missing\":null}},{\"time\":0,\"type\":\"motor\",\"values\":{\"enabled\":true}}]}");
        var bad = Input("{\"format\":\"real-match-references-v1\",\"references\":[{\"name\":\"p\",\"source\":\"s\",\"startIndex\":0,\"endIndex\":0,\"y\":0,\"heading\":0,\"stats\":{}}]}");
        try
        {
            var events = RealMatchReviewData.LoadRecording(input).Events;
            Assert.Equal("123", events[0].Values["raw"]);
            Assert.Null(events[0].Values["missing"]);
            Assert.Equal("motor", events[1].Type);
            Assert.ThrowsAny<Exception>(() => RealMatchReviewData.LoadReferences(bad));
        }
        finally { File.Delete(input); File.Delete(bad); }
    }

    // ---------- 新增：多格式小车日志解析（.log / .jsonl / MBri CSV / 通用 CSV） ----------

    [Fact]
    public void TextLog_ParsesBracketSecondsClockTimestampsInlineJsonAndPoses()
    {
        var logText = """
            # boot banner skipped
            --- session start ---
            [0.000] INFO [STATE] state=PATROL x=1.20 y=1.10 heading=0.50 gray_front=610
            [0.500] WARN [SAFETY] state=EDGE_RECOVER alert=1 reason="白线警戒" odom_x=1.80 odom_y=1.30 odom_th_deg=90
            [1.000] {"type":"decision","state":"TRACK_GOOD","action":"追块","role":"us","pose":{"x":2.10,"y":1.50,"heading":0.25,"source":"overhead-cam"}}
            [1.000] [POSE] role=them x=2.60 y=2.40 yaw=-1.57 source=overhead-cam
            """;
        var path = Input(logText, ".log");
        try
        {
            var recording = RealMatchReviewData.LoadRecording(path);
            Assert.Equal(RealMatchReviewData.FormatRobotLog, recording.Format);

            var poses = RealMatchReviewData.ExtractPoses(recording);
            Assert.Equal(4, poses.Count);

            // 1) log-pose，且伴随 pose 位于同时间戳主事件之前
            Assert.Equal("us", poses[0].Role);
            Assert.Equal("log-pose", poses[0].Source);
            Assert.Equal(1.20, poses[0].X, 6);
            Assert.Equal("state", recording.Events[poses[0].EventIndex + 1].Type);
            Assert.Equal(poses[0].Time, recording.Events[poses[0].EventIndex + 1].Time);

            // 2) log-odom + 角度转弧度（90° -> π/2）
            Assert.Equal("log-odom", poses[1].Source);
            Assert.Equal(Math.PI / 2.0, poses[1].Heading, 6);
            Assert.Equal("safety", recording.Events[poses[1].EventIndex + 1].Type);
            Assert.Equal("白线警戒", recording.Events[poses[1].EventIndex + 1].Values["reason"]);

            // 3) 行内 JSON 显式 pose source
            Assert.Equal("overhead-cam", poses[2].Source);
            Assert.Equal(2.10, poses[2].X, 6);

            // 4) 纯 [POSE] 事件不生成多余空事件
            Assert.Equal("them", poses[3].Role);
            Assert.Equal(2.60, poses[3].X, 6);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TextLog_NormalizesWallClockPythonLoggingAndRejectsBackwardsOrNaNPose()
    {
        var clockLog = """
            2026-08-17 14:22:05,100 INFO [STATE] state=PATROL x=1.0 y=1.0 th=0.0
            2026-08-17 14:22:05,350 INFO [DECISION] action="前进" state=HUNT x=1.2 y=1.0 th=0.1
            """;
        var backwardsLog = "[1.000] state=A\n[0.500] state=B\n";
        var nanPoseLog = "[0.100] state=A x=NaN y=1.0 heading=0.0\n";
        var pClock = Input(clockLog, ".log");
        var pBack = Input(backwardsLog, ".log");
        var pNan = Input(nanPoseLog, ".log");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(pClock);
            Assert.Equal(0.0, rec.Events[0].Time, 6);
            Assert.Equal(0.25, rec.Events[^1].Time, 6);
            Assert.Equal("2026-08-17 14:22:05,100", rec.Events[1].Values["raw_time"]);

            Assert.Throws<FormatException>(() => RealMatchReviewData.LoadRecording(pBack));
            Assert.Throws<FormatException>(() => RealMatchReviewData.LoadRecording(pNan));
        }
        finally
        {
            File.Delete(pClock);
            File.Delete(pBack);
            File.Delete(pNan);
        }
    }

    [Fact]
    public void Jsonl_ParsesNestedPoseOdomPriorityEpochTimeAndDualRole()
    {
        var jsonl = """
            # comment line
            {"timestamp": 1786931530.0, "state": "PATROL", "pose": {"x": 1.1, "y": 1.2, "heading": 0.4, "source": "uwb"}, "odom": {"x": 9.9, "y": 9.9, "th": 0.0}}
            {"timestamp": 1786931530.5, "state": "PUSH_GOOD", "us_x": 1.5, "us_y": 1.4, "us_th": 0.2, "them_x": 2.4, "them_y": 2.2, "them_th": -2.8}
            """;
        var path = Input(jsonl, ".jsonl");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            Assert.Equal(RealMatchReviewData.FormatRobotJsonl, rec.Format);
            var poses = RealMatchReviewData.ExtractPoses(rec);

            // 第一行 pose 优先于 odom，不会发重复位姿；第二行双车前缀拆出 us + them。
            Assert.Equal(3, poses.Count);
            Assert.Equal(0.0, poses[0].Time, 6);
            Assert.Equal("uwb", poses[0].Source);
            Assert.Equal(1.1, poses[0].X, 6);

            Assert.Equal(0.5, poses[1].Time, 6);
            Assert.Equal("us", poses[1].Role);
            Assert.Equal("them", poses[2].Role);
            Assert.Equal(2.4, poses[2].X, 6);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MbriHuntCsv_RealFixturesLoadWithoutFabricatedPosesAndDetectShovelHangAlert()
    {
        var root = RepoRoot();
        var huntPath = Path.Combine(root, "src", "Sim.Tests", "fixtures", "mbri-vision-mini", "hunt_drive_20260817_095205.csv");
        var recheckPath = Path.Combine(root, "src", "Sim.Tests", "fixtures", "mbri-vision-mini", "good_recheck_20260816_223647_excerpt.csv");

        var hunt = RealMatchReviewData.LoadRecording(huntPath);
        Assert.Equal(RealMatchReviewData.FormatMbriHuntCsv, hunt.Format);
        Assert.True(hunt.Events.Count > 50);
        Assert.Empty(RealMatchReviewData.ExtractPoses(hunt));

        // 原始摘录文件第 60 行拼接了两段不同时间线（253.24s -> 1.58s），应被时间非递减契约拒绝。
        Assert.Throws<FormatException>(() => RealMatchReviewData.LoadRecording(recheckPath));

        // 取其前 59 行（单调递增段）验证 73 列解析、零虚构位姿与 shovel_hang=1 警戒提取。
        var monotonicExcerpt = string.Join("\n", File.ReadLines(recheckPath).Take(59));
        var excerptPath = Input(monotonicExcerpt, ".csv");
        try
        {
            var recheck = RealMatchReviewData.LoadRecording(excerptPath);
            Assert.Equal(RealMatchReviewData.FormatMbriHuntCsv, recheck.Format);
            Assert.Empty(RealMatchReviewData.ExtractPoses(recheck));

            var keyEvents = RealMatchTrajectoryProjection.ExtractKeyEvents(recheck);
            Assert.NotEmpty(keyEvents.StateChangeIndices);
            Assert.NotEmpty(keyEvents.AlertIndices);
            Assert.Contains(keyEvents.AlertIndices, idx =>
                recheck.Events[idx].Values.GetValueOrDefault("shovel_hang") == "1"
                || recheck.Events[idx].Values.GetValueOrDefault("shovel_state") == "REVERSE");
        }
        finally { File.Delete(excerptPath); }
    }

    [Fact]
    public void GenericRobotCsv_SupportsMillisTimeOdomPoseAndRejectsIncompleteNoFakePose()
    {
        var csv = """
            time_ms,state,odom_x,odom_y,odom_th,alert
            0,PATROL,1.0,1.0,0.0,0
            200,PATROL,,,,0
            500,TRACK_GOOD,1.5,1.2,0.3,1
            """;
        var path = Input(csv, ".csv");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            Assert.Equal(RealMatchReviewData.FormatRobotCsv, rec.Format);
            var poses = RealMatchReviewData.ExtractPoses(rec);
            // 第 2 行缺 odom，绝不补 0 虚构位姿
            Assert.Equal(2, poses.Count);
            Assert.Equal(0.0, poses[0].Time, 6);
            Assert.Equal("csv-odom", poses[0].Source);
            Assert.Equal(0.5, poses[1].Time, 6);
            Assert.Equal(1.5, poses[1].X, 6);
        }
        finally { File.Delete(path); }
    }

    // ---------- 新增：3D 轨迹线与战术标记投影测试 ----------

    [Fact]
    public void TrajectoryProjection_SplitsPastAndFutureCausallyAndHonorsToggles()
    {
        var logText = """
            [0.0] [STATE] state=PATROL x=1.0 y=1.0 heading=0.0
            [0.5] [STATE] state=TRACK_GOOD x=1.5 y=1.0 heading=0.0
            [1.0] [SAFETY] state=EDGE_RECOVER alert=1 reason="白线警戒" x=2.0 y=1.0 heading=0.0
            [1.5] [STATE] state=PATROL x=2.0 y=1.5 heading=1.5708
            """;
        var path = Input(logText, ".log");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var poses = RealMatchReviewData.ExtractPoses(rec);
            var field = new FieldParams();

            // 停在第 2 条日志主事件（t=0.5, state=TRACK_GOOD，events 索引为 3：0=pose,1=state,2=pose,3=state）
            var frame = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 3, field,
                new RealMatchTrajectoryOptions(ShowTrajectory: true, ShowFuturePreview: true, ShowEventMarkers: true));

            Assert.True(frame.HasAnyPose);
            var us = Assert.IsType<RealMatchRoleTrajectory>(frame.Us);
            Assert.Null(frame.Them);

            // 已走 2 点（0.5 m），全段 4 点（1.5 m），未来预览从当前末端衔接到后续 2 点（共 3 点）
            Assert.Equal(2, us.PastPoints.Count);
            Assert.Equal(3, us.FuturePoints.Count);
            Assert.Equal(us.PastPoints[^1].WorldPosition, us.FuturePoints[0].WorldPosition);
            Assert.Equal(0.5, us.PastDistanceMeters, 6);
            Assert.Equal(1.5, us.TotalDistanceMeters, 6);
            Assert.Equal(2, us.VisitedPoseCount);
            Assert.Equal(4, us.TotalPoseCount);

            // 标记：起点(已到达) + TRACK_GOOD切状态(已到达) + EDGE_RECOVER警戒(未到达，优先级高于切状态) + PATROL切状态(未到达)
            Assert.Equal(4, us.Markers.Count);
            Assert.Equal(RealMatchMarkerKind.Start, us.Markers[0].Kind);
            Assert.True(us.Markers[0].Reached);
            Assert.Equal(RealMatchMarkerKind.StateChange, us.Markers[1].Kind);
            Assert.True(us.Markers[1].Reached);
            Assert.Equal(RealMatchMarkerKind.Alert, us.Markers[2].Kind);
            Assert.False(us.Markers[2].Reached);

            // 关闭后续预览：不返回未来段与未到达标记
            var noFuture = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 3, field,
                new RealMatchTrajectoryOptions(ShowTrajectory: true, ShowFuturePreview: false, ShowEventMarkers: true));
            Assert.Empty(noFuture.Us!.FuturePoints);
            Assert.All(noFuture.Us.Markers, m => Assert.True(m.Reached));

            // 关闭事件标记：保留轨迹但零标记
            var noMarkers = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 3, field,
                new RealMatchTrajectoryOptions(ShowTrajectory: true, ShowFuturePreview: true, ShowEventMarkers: false));
            Assert.Empty(noMarkers.Us!.Markers);

            // 关闭总开关：零输出
            var hidden = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 3, field,
                new RealMatchTrajectoryOptions(ShowTrajectory: false, ShowFuturePreview: true, ShowEventMarkers: true));
            Assert.False(hidden.HasAnyPose);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrajectoryProjection_NeverFabricatesBeforeFirstPoseAndIgnoresAlertFalse()
    {
        var json = """
            {
              "format": "real-match-v1",
              "events": [
                {"time": 0.0, "type": "safety", "values": {"alert": true}},
                {"time": 0.1, "type": "pose", "values": {"role": "us", "x": 1.0, "y": 1.0, "heading": 0.0, "source": "measured"}},
                {"time": 0.2, "type": "safety", "values": {"alert": false}},
                {"time": 0.3, "type": "pose", "values": {"role": "us", "x": 1.4, "y": 1.0, "heading": 0.0, "source": "measured"}}
              ]
            }
            """;
        var path = Input(json, ".json");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var poses = RealMatchReviewData.ExtractPoses(rec);
            var frame = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 3, new FieldParams());

            var us = Assert.IsType<RealMatchRoleTrajectory>(frame.Us);
            // t=0.0 警戒发生在首个位姿前 -> 绝不虚构落点；t=0.2 alert=false -> 不标警戒；只保留起点标记。
            var only = Assert.Single(us.Markers);
            Assert.Equal(RealMatchMarkerKind.Start, only.Kind);

            var keyEvents = RealMatchTrajectoryProjection.ExtractKeyEvents(rec);
            Assert.Equal([0], keyEvents.AlertIndices);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrajectoryProjection_MatchesFieldTransformAndPlatformHeight()
    {
        var logText = """
            [0.0] [POSE] role=us x=1.9 y=0.3 heading=1.57079632679 source=measured
            [0.5] [POSE] role=us x=1.9 y=1.9 heading=0.0 source=measured
            """;
        var path = Input(logText, ".log");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var poses = RealMatchReviewData.ExtractPoses(rec);
            var field = new FieldParams
            {
                PlatformHeight = 0.06,
                Pose = new Pose2 { X = 1.0, Y = -0.5, Th = Math.PI / 2.0 },
            };
            var frame = RealMatchTrajectoryProjection.Build(rec, poses, currentEventIndex: 1, field);
            var us = Assert.IsType<RealMatchRoleTrajectory>(frame.Us);

            var tf = new FieldTransform(field.Pose.X, field.Pose.Y, field.Pose.Th);
            var (wx0, wy0) = tf.LocalToWorldPoint(1.9, 0.3);
            var (wx1, wy1) = tf.LocalToWorldPoint(1.9, 1.9);

            // 第 1 点在走道（y=0.3 < 0.7）-> 高度 = TrailSurfaceLift
            Assert.False(us.PastPoints[0].OnPlatform);
            Assert.Equal(wx0, us.PastPoints[0].WorldPosition.X, 6);
            Assert.Equal(RealMatchTrajectoryProjection.TrailSurfaceLift, us.PastPoints[0].WorldPosition.Up, 6);
            Assert.Equal(wy0, us.PastPoints[0].WorldPosition.Z, 6);

            // 第 2 点在擂台中心 -> 高度 = PlatformHeight + TrailSurfaceLift
            Assert.True(us.PastPoints[1].OnPlatform);
            Assert.Equal(wx1, us.PastPoints[1].WorldPosition.X, 6);
            Assert.Equal(0.06 + RealMatchTrajectoryProjection.TrailSurfaceLift, us.PastPoints[1].WorldPosition.Up, 6);
            Assert.Equal(wy1, us.PastPoints[1].WorldPosition.Z, 6);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ShippedRobotLogExample_LoadsCleanlyWithDualTrajectoriesAndKeyEvents()
    {
        var examplePath = Path.Combine(RepoRoot(), "godot", "test-data", "robot-log-example.log");
        Assert.True(File.Exists(examplePath), $"缺少示例文件：{examplePath}");

        var rec = RealMatchReviewData.LoadRecording(examplePath);
        Assert.Equal(RealMatchReviewData.FormatRobotLog, rec.Format);

        var poses = RealMatchReviewData.ExtractPoses(rec);
        Assert.True(poses.Count(p => p.Role == RoleNames.Us) >= 8);
        Assert.True(poses.Count(p => p.Role == RoleNames.Them) >= 4);

        var keyEvents = RealMatchTrajectoryProjection.ExtractKeyEvents(rec);
        Assert.True(keyEvents.StateChangeIndices.Count >= 4);
        Assert.Single(keyEvents.AlertIndices);

        var mid = rec.Events.Count / 2;
        var frame = RealMatchTrajectoryProjection.Build(rec, poses, mid, new FieldParams());
        Assert.NotNull(frame.Us);
        Assert.NotNull(frame.Them);
        Assert.True(frame.Us!.TotalDistanceMeters > 2.0);
        Assert.Contains(frame.Us.Markers, m => m.Kind == RealMatchMarkerKind.Alert);
        Assert.Contains(frame.Us.Markers, m => m.Kind == RealMatchMarkerKind.StateChange);
        Assert.Contains(frame.Us.Markers, m => m.Kind == RealMatchMarkerKind.Start);
    }

    // ---------- 新增：时间轴同步多通道波形模型与降采样测试 ----------

    [Fact]
    public void WaveformModel_ExtractsNumericAndBooleanChannelsGroupsAndSeparatesOpponentPose()
    {
        var examplePath = Path.Combine(RepoRoot(), "godot", "test-data", "robot-log-example.log");
        var rec = RealMatchReviewData.LoadRecording(examplePath);
        var dataset = RealMatchWaveformModel.Build(rec);

        Assert.True(dataset.HasChannels);
        Assert.Equal(0.0, dataset.StartTime, 6);
        Assert.Equal(3.55, dataset.EndTime, 6);

        // 应正确分组，且对手独立 [POSE] 行拆为 them.x / them.y / them.heading 不污染我方 x
        var gray = Assert.Single(dataset.Channels, c => c.Name == "gray_front");
        Assert.Equal(WaveformChannelGroup.Gray, gray.Group);
        Assert.Equal(145.0, gray.Min, 6);
        Assert.Equal(760.0, gray.Max, 6);

        var leftCmd = Assert.Single(dataset.Channels, c => c.Name == "left_cmd");
        Assert.Equal(WaveformChannelGroup.Motor, leftCmd.Group);
        Assert.Equal(-400.0, leftCmd.Min, 6);
        Assert.Equal(400.0, leftCmd.Max, 6);

        var offsetX = Assert.Single(dataset.Channels, c => c.Name == "offset_x");
        Assert.Equal(WaveformChannelGroup.Vision, offsetX.Group);

        var usX = Assert.Single(dataset.Channels, c => c.Name == "x");
        var themX = Assert.Single(dataset.Channels, c => c.Name == "them.x");
        Assert.Equal(WaveformChannelGroup.Pose, usX.Group);
        Assert.Equal(WaveformChannelGroup.Pose, themX.Group);
        // 我方 x 起点 1.90 终推至 2.98，不应混入对手 1.32
        Assert.True(usX.Min >= 1.89);
        Assert.True(themX.Min <= 1.35);

        // 默认挑选最多 4 条高优先级波动通道，且包含灰度和电机
        Assert.InRange(dataset.DefaultChannelNames.Count, 1, RealMatchWaveformModel.DefaultSelectedChannelLimit);
        Assert.Contains("gray_front", dataset.DefaultChannelNames);
        Assert.Contains("left_cmd", dataset.DefaultChannelNames);

        // 事件竖标包含至少 1 个红警戒标和若干黄切状态标
        Assert.Contains(dataset.Markers, m => m.IsAlert);
        Assert.Contains(dataset.Markers, m => !m.IsAlert);
    }

    [Fact]
    public void WaveformModel_BreaksSegmentsOnExplicitNullAndNeverFabricatesMissing()
    {
        var csv = """
            t,front,rear,left,right,alert,on_stage,action,ir1,ir2
            0.0,500,510,520,530,0,1,patrol,100,200
            0.5,,515,525,535,0,1,patrol,100,200
            1.0,400,410,420,430,1,1,avoid,900,200
            1.5,450,460,470,480,0,1,patrol,100,200
            """;
        var path = Input(csv, ".csv");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var ds = RealMatchWaveformModel.Build(rec);
            var front = Assert.Single(ds.Channels, c => c.Name == "front");

            // 显式空值（t=0.5）在 ValueAtOrBefore 返回 null，且把曲线切成 2 段（[0.0] 与 [1.0, 1.5]）
            Assert.Equal(500.0, RealMatchWaveformModel.ValueAtOrBefore(front, 0)!.Value, 6);
            Assert.Null(RealMatchWaveformModel.ValueAtOrBefore(front, 1));
            Assert.Equal(400.0, RealMatchWaveformModel.ValueAtOrBefore(front, 2)!.Value, 6);

            var segments = RealMatchWaveformModel.BuildPlotSegments(
                front, ds.StartTime, ds.EndTime, WaveformScaleMode.NormalizedPerChannel, 0, 1, maxBuckets: 200);
            Assert.Equal(2, segments.Count);
            Assert.Single(segments[0]);
            Assert.Equal(2, segments[1].Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WaveformModel_NormalizedVsSharedScaleAndExtremaPreservingDownsampling()
    {
        // 构造 2000 条样本，中间第 1000 条存在一个短时单帧尖峰（gray=50，其余 800）+ 小量纲通道 offset_x ∈ [-0.5, 0.5]
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("t,gray_front,offset_x");
        for (int i = 0; i < 2000; i++)
        {
            var t = (i * 0.01).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            var g = i == 1000 ? 50 : 800;
            var ox = i == 1000 ? -0.5 : (i % 2 == 0 ? 0.5 : 0.25);
            sb.AppendLine($"{t},{g},{ox.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        var path = Input(sb.ToString(), ".csv");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var ds = RealMatchWaveformModel.Build(rec);
            var gray = Assert.Single(ds.Channels, c => c.Name == "gray_front");
            var ox = Assert.Single(ds.Channels, c => c.Name == "offset_x");

            // 像素桶降采样到 100 桶时，第 1000 条单帧尖峰 50 必须被完整保留，绝不被步长抽样吞掉！
            var normGraySegs = RealMatchWaveformModel.BuildPlotSegments(
                gray, ds.StartTime, ds.EndTime, WaveformScaleMode.NormalizedPerChannel, 0, 1, maxBuckets: 100);
            var pts = Assert.Single(normGraySegs);
            Assert.True(pts.Count < 500, $"应显著降采样，实际 {pts.Count} 点");
            Assert.Contains(pts, p => Math.Abs(p.RawValue - 50.0) < 1e-6 && p.YNorm <= 0.001f);

            // 独立归一化模式下 offset_x 占满 [0, 1]，共享原值模式下被正确压缩到真实数值比例
            var (sMin, sMax) = RealMatchWaveformModel.ComputeSharedRange([gray, ox]);
            Assert.Equal(-0.5, sMin, 6);
            Assert.Equal(800.0, sMax, 6);

            var oxNorm = Assert.Single(RealMatchWaveformModel.BuildPlotSegments(
                ox, ds.StartTime, ds.EndTime, WaveformScaleMode.NormalizedPerChannel, sMin, sMax, maxBuckets: 100));
            Assert.Contains(oxNorm, p => p.YNorm >= 0.99f);
            Assert.Contains(oxNorm, p => p.YNorm <= 0.01f);

            var oxShared = Assert.Single(RealMatchWaveformModel.BuildPlotSegments(
                ox, ds.StartTime, ds.EndTime, WaveformScaleMode.SharedRaw, sMin, sMax, maxBuckets: 100));
            Assert.All(oxShared, p => Assert.InRange(p.YNorm, 0f, 0.01f));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WaveformModel_FindNearestEventIndexSkipsCompanionPoseAndHandlesMbriCsv()
    {
        var examplePath = Path.Combine(RepoRoot(), "godot", "test-data", "robot-log-example.log");
        var rec = RealMatchReviewData.LoadRecording(examplePath);
        var ds = RealMatchWaveformModel.Build(rec);

        // 点击 2.25s（约 2.25 / 3.55 = 0.6338）应落到 safety 主事件索引 16，而不是前置伴随 pose 索引 15
        var target = RealMatchWaveformModel.FindNearestEventIndex(ds, rec, 2.25 / 3.55);
        Assert.Equal("safety", rec.Events[target].Type);
        Assert.Equal(2.25, rec.Events[target].Time, 6);

        // 实车 MBri 73 列 CSV：自动精简默认选中 <= 4 条且排除帧宽高等元数据列，同时无纯文本崩溃
        var huntPath = Path.Combine(RepoRoot(), "src", "Sim.Tests", "fixtures", "mbri-vision-mini", "hunt_drive_20260817_095205.csv");
        var huntRec = RealMatchReviewData.LoadRecording(huntPath);
        var huntDs = RealMatchWaveformModel.Build(huntRec);
        Assert.True(huntDs.Channels.Count >= 15);
        Assert.Equal(RealMatchWaveformModel.DefaultSelectedChannelLimit, huntDs.DefaultChannelNames.Count);
        Assert.DoesNotContain("frame_width", huntDs.DefaultChannelNames);
        Assert.DoesNotContain("vision_timestamp_ms", huntDs.DefaultChannelNames);
    }

    [Fact]
    public void WaveformModel_TextOnlyLogReturnsZeroChannelsCleanly()
    {
        var logText = "[0.0] INFO boot done\n[0.5] WARN manual stop\n";
        var path = Input(logText, ".log");
        try
        {
            var rec = RealMatchReviewData.LoadRecording(path);
            var ds = RealMatchWaveformModel.Build(rec);
            Assert.False(ds.HasChannels);
            Assert.Empty(ds.DefaultChannelNames);
            Assert.Single(ds.Markers); // WARN 警戒竖标仍可提取
        }
        finally { File.Delete(path); }
    }
}
