// 3D 传感器/运动调试叠加层与 HUD 原始通道表的纯投影逻辑（无 Godot 依赖，链进 Sim.Tests 回归）。
// 只消费只读 Snapshot（Robots / SensorLayout / RawSensors），绝不改写仿真状态、不复刻规则，
// 实况与回放自动共用同一投影。坐标变换与 Sim.Core.SensorSampler.SensorPoint 保持同源。

using System.Globalization;
using System.Text;
using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>单通道传感器的 3D 渲染与数值表投影。</summary>
public sealed record DebugSensorVisual(
    string ChannelId,
    string Label,
    SensorType Type,
    Vec3 Origin,
    Vec3? RayEnd,
    Vec3? FovLeftEnd,
    Vec3? FovRightEnd,
    double RawValue,
    double Normalized,
    bool Triggered,
    bool Disabled);

/// <summary>单条模拟相机检测的 3D 观测投影（按相机视角 offset_x + estimated_range 反推，非真值坐标）。</summary>
public sealed record DebugCameraDetectionVisual(
    string Label,
    double Confidence,
    double OffsetX,
    double EstimatedRange,
    Vec3 RayEnd,
    bool Selected);

/// <summary>单车模拟车载相机视锥与当前帧检测叠加投影。</summary>
public sealed record DebugCameraOverlay(
    long Sequence,
    string Status,
    double AgeMs,
    double FovDeg,
    double MaxRange,
    Vec3 Origin,
    Vec3 LeftBoundaryEnd,
    Vec3 RightBoundaryEnd,
    IReadOnlyList<Vec3> ArcPoints,
    IReadOnlyList<DebugCameraDetectionVisual> Detections);

/// <summary>单台小车的速度向量、传感器通道与可选模拟相机/里程计调试投影。</summary>
public sealed record DebugRobotOverlay(
    string Role,
    Vec3 VelocityOrigin,
    Vec3 CommandVelocityEnd,
    Vec3 ActualVelocityEnd,
    double CommandV,
    double CommandW,
    double ActualSpeed,
    IReadOnlyList<DebugSensorVisual> Sensors,
    DebugCameraOverlay? Camera = null,
    LocalMotionView? LocalMotion = null);

/// <summary>整帧调试叠加数据（双车传感器 + 速度向量）。</summary>
public sealed record DebugOverlayFrame(
    long Tick,
    DebugRobotOverlay? Us,
    DebugRobotOverlay? Them);

public static class DebugOverlayProjection
{
    /// <summary>速度向量长度缩放（m 视觉长度 / (m/s)），兼顾 0.4 m/s 真车极速与 1.5 m/s legacy 极速。</summary>
    public const double VelocityArrowScale = 0.36;

    /// <summary>单条速度向量在场地中的最长显示长度（m），避免高速时穿透整个擂台。</summary>
    public const double MaxVelocityArrowLength = 0.65;

    /// <summary>底盘灰度探点离承载面抬升高度（m），避免与台面纹理/接触阴影 z-fighting。</summary>
    private const double GrayMarkerLift = 0.016;

    /// <summary>地面红外探点离承载面抬升高度（m）。</summary>
    private const double GroundIrMarkerLift = 0.024;

    /// <summary>测距/边缘红外射线离承载面高度（m）。</summary>
    private const double RayLift = 0.055;

    /// <summary>速度向量箭头离承载面高度（m，高于车身顶部以便概览与俯视镜头清晰辨认）。</summary>
    private const double VelocityLift = 0.115;

    /// <summary>模拟车载相机 3D 视锥与检测方向线离承载面高度（m）。</summary>
    private const double CameraLift = 0.085;

    /// <summary>视锥远端弧线分段数。</summary>
    private const int CameraArcSegments = 12;

    /// <summary>从不可变 Snapshot 投影双车调试叠加数据。</summary>
    public static DebugOverlayFrame From(Snapshot snapshot, double platformHeight = SnapshotView.DefaultPlatformHeight)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new DebugOverlayFrame(
            snapshot.Tick,
            ProjectRole(snapshot, RoleNames.Us, platformHeight),
            ProjectRole(snapshot, RoleNames.Them, platformHeight));
    }

    /// <summary>把单车通道读数格式化为 HUD 等宽 BBCode 行（触发高亮、禁用灰显）。</summary>
    public static string FormatChannelTableBbcode(DebugOverlayFrame frame)
    {
        var sb = new StringBuilder();
        AppendRoleBlock(sb, frame.Us, "我方 BLUE", "#60A5FA");
        if (frame.Us is not null && frame.Them is not null)
        {
            sb.Append('\n');
        }
        AppendRoleBlock(sb, frame.Them, "对手 RED", "#F87171");
        return sb.ToString();
    }

    private static void AppendRoleBlock(StringBuilder sb, DebugRobotOverlay? overlay, string title, string accentHex)
    {
        if (overlay is null)
        {
            return;
        }
        sb.Append($"[color={accentHex}][b]{title}[/b][/color] ");
        sb.Append(string.Create(CultureInfo.InvariantCulture,
            $"[color=#94A3B8]cmd={overlay.CommandV:0.00} act={overlay.ActualSpeed:0.00} w={overlay.CommandW:0.00}[/color]\n"));

        if (overlay.Sensors.Count == 0)
        {
            sb.Append("[color=#64748B]（无传感器布局数据）[/color]");
            return;
        }

        const int perRow = 3;
        for (var i = 0; i < overlay.Sensors.Count; i++)
        {
            var sensor = overlay.Sensors[i];
            if (i > 0)
            {
                sb.Append(i % perRow == 0 ? '\n' : "  ");
            }
            var valueText = sensor.Type == SensorType.Gray
                ? sensor.RawValue.ToString("0", CultureInfo.InvariantCulture)
                : sensor.RawValue.ToString("0.00", CultureInfo.InvariantCulture);
            var cell = $"{sensor.ChannelId}={valueText}";
            if (sensor.Disabled)
            {
                sb.Append($"[color=#64748B]{cell}(关)[/color]");
            }
            else if (sensor.Type == SensorType.Gray)
            {
                var grayHex = sensor.RawValue <= 360 ? "#F59E0B" : sensor.RawValue >= 800 ? "#F1F5F9" : "#38BDF8";
                sb.Append($"[color={grayHex}]{cell}[/color]");
            }
            else if (sensor.Triggered)
            {
                sb.Append($"[color=#FBBF24][b]{cell}[/b][/color]");
            }
            else
            {
                sb.Append($"[color=#CBD5E1]{cell}[/color]");
            }
        }

        if (overlay.Camera is { } cam)
        {
            sb.Append('\n');
            var statusColor = cam.Status == CameraFrame.StatusStale ? "#64748B" : "#38BDF8";
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"[color={statusColor}][b]CAM[/b] #{cam.Sequence} {cam.Status} {cam.AgeMs:0}ms[/color]"));
            if (cam.Detections.Count == 0)
            {
                sb.Append(" [color=#64748B]无检出[/color]");
            }
            else
            {
                var limit = Math.Min(3, cam.Detections.Count);
                for (var i = 0; i < limit; i++)
                {
                    var d = cam.Detections[i];
                    var dHex = d.Label switch
                    {
                        "buff" => "#4ADE80",
                        "debuff" => "#F87171",
                        _ => "#FBBF24",
                    };
                    sb.Append(string.Create(CultureInfo.InvariantCulture,
                        $" [color={dHex}]{d.Label}({d.Confidence:0.00},ox={d.OffsetX:+0.00;-0.00})[/color]"));
                }
                if (cam.Detections.Count > limit)
                {
                    sb.Append($" [color=#94A3B8]+{cam.Detections.Count - limit}[/color]");
                }
            }
        }

        if (overlay.LocalMotion is { } lm)
        {
            sb.Append('\n');
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"[color=#A78BFA][b]ODOM[/b][/color] [color=#CBD5E1]v={lm.Vx:0.00} w={lm.Wz:0.00} rel=({lm.OdomX:+0.00;-0.00},{lm.OdomY:+0.00;-0.00})"));
            if (lm.YawDelta is { } yaw)
            {
                sb.Append(string.Create(CultureInfo.InvariantCulture, $" imuΔ={yaw:+0.00;-0.00}"));
            }
            sb.Append("[/color]");
        }
    }

    private static DebugRobotOverlay? ProjectRole(Snapshot snapshot, string role, double platformHeight)
    {
        if (!snapshot.Robots.TryGetValue(role, out var robot) || robot is null)
        {
            return null;
        }

        var supportY = ResolveSupportY(snapshot, role, robot, platformHeight);
        var cos = Math.Cos(robot.Th);
        var sin = Math.Sin(robot.Th);

        var cmdLen = ClampArrowLength(robot.V * VelocityArrowScale);
        var cmdOrigin = new Vec3(robot.X, supportY + VelocityLift, robot.Y);
        var cmdEnd = new Vec3(robot.X + cos * cmdLen, supportY + VelocityLift, robot.Y + sin * cmdLen);

        var actualSpeed = Math.Sqrt(robot.Vx * robot.Vx + robot.Vy * robot.Vy);
        Vec3 actEnd;
        if (actualSpeed > 1e-4)
        {
            var actLen = Math.Min(MaxVelocityArrowLength, actualSpeed * VelocityArrowScale);
            var inv = actLen / actualSpeed;
            actEnd = new Vec3(robot.X + robot.Vx * inv, supportY + VelocityLift + 0.008, robot.Y + robot.Vy * inv);
        }
        else
        {
            actEnd = new Vec3(robot.X, supportY + VelocityLift + 0.008, robot.Y);
        }

        var sensors = new List<DebugSensorVisual>();
        SensorProfile? profile = null;
        snapshot.SensorLayout?.TryGetValue(role, out profile);
        Dictionary<string, double>? rawMap = null;
        snapshot.RawSensors?.TryGetValue(role, out rawMap);

        if (profile is not null)
        {
            foreach (var ch in profile.Channels)
            {
                var raw = rawMap is not null && rawMap.TryGetValue(ch.Id, out var val) && double.IsFinite(val)
                    ? val
                    : ch.Min;
                var span = ch.Max - ch.Min;
                var norm = span > 1e-9 ? Math.Clamp((raw - ch.Min) / span, 0.0, 1.0) : 0.0;
                var triggered = !ch.Disabled && IsTriggered(ch, norm);

                var (wx, wy) = ProjectBodyPoint(robot, ch.Forward, ch.Lateral);
                var isPointSensor = ch.Type is SensorType.Gray or SensorType.IrGround || ch.Range <= 1e-6;
                var originUp = isPointSensor
                    ? supportY + (ch.Type == SensorType.Gray ? GrayMarkerLift : GroundIrMarkerLift)
                    : supportY + (ch.Height is { } h ? Math.Clamp(h + 0.02, 0.02, 0.14) : RayLift);
                var origin = new Vec3(wx, originUp, wy);

                Vec3? rayEnd = null;
                Vec3? fovLeft = null;
                Vec3? fovRight = null;
                if (!isPointSensor)
                {
                    var range = Math.Clamp(ch.Range, 0.05, 3.0);
                    var dir = robot.Th + ch.Angle;
                    rayEnd = new Vec3(wx + Math.Cos(dir) * range, originUp, wy + Math.Sin(dir) * range);
                    if (ch.Fov > 0.02)
                    {
                        var fovLen = range * 0.55;
                        var leftDir = dir + ch.Fov;
                        var rightDir = dir - ch.Fov;
                        fovLeft = new Vec3(wx + Math.Cos(leftDir) * fovLen, originUp, wy + Math.Sin(leftDir) * fovLen);
                        fovRight = new Vec3(wx + Math.Cos(rightDir) * fovLen, originUp, wy + Math.Sin(rightDir) * fovLen);
                    }
                }

                sensors.Add(new DebugSensorVisual(
                    ch.Id,
                    string.IsNullOrWhiteSpace(ch.Label) ? ch.Id : ch.Label!,
                    ch.Type,
                    origin,
                    rayEnd,
                    fovLeft,
                    fovRight,
                    raw,
                    norm,
                    triggered,
                    ch.Disabled));
            }
        }

        CameraFrame? cameraFrame = null;
        snapshot.CameraFrames?.TryGetValue(role, out cameraFrame);
        var cameraOverlay = cameraFrame is null ? null : ProjectCamera(robot, supportY, cameraFrame);

        LocalMotionView? localMotion = null;
        snapshot.LocalMotions?.TryGetValue(role, out localMotion);

        return new DebugRobotOverlay(
            role,
            cmdOrigin,
            cmdEnd,
            actEnd,
            robot.V,
            robot.W,
            actualSpeed,
            sensors,
            cameraOverlay,
            localMotion);
    }

    private static DebugCameraOverlay ProjectCamera(RobotState robot, double supportY, CameraFrame frame)
    {
        var spec = robot.Vehicle?.Camera;
        var hasPose3D = spec is not null
            && (spec.MountLateral is not null
                || spec.MountHeight is not null
                || spec.MountYaw is not null
                || spec.MountPitch is not null);
        var mountForward = spec?.MountForward ?? ((robot.Vehicle?.FrontExtent ?? 0.22) * 0.5);
        var mountLateral = spec?.MountLateral ?? 0.0;
        var mountHeight = hasPose3D ? (spec!.MountHeight ?? 0.12) : CameraLift;
        var mountYaw = spec?.MountYaw ?? 0.0;
        var mountPitch = spec?.MountPitch ?? 0.0;

        var (cx, cy) = ProjectBodyPoint(robot, mountForward, mountLateral);
        var camY = supportY + mountHeight;
        var origin = new Vec3(cx, camY, cy);

        var camTh = robot.Th + mountYaw;
        var halfFov = Math.Clamp(frame.FovDeg, 10.0, 170.0) * Math.PI / 360.0;
        var maxRange = Math.Clamp(frame.MaxRange, 0.2, 4.0);
        var cosP = Math.Cos(mountPitch);
        var sinP = Math.Sin(mountPitch);
        var rayRange = sinP < -1e-4 && camY > supportY
            ? Math.Min(maxRange, (camY - supportY) / (-sinP))
            : maxRange;
        var horizRange = cosP * rayRange;
        var endY = camY + sinP * rayRange;

        var leftAngle = camTh + halfFov;
        var rightAngle = camTh - halfFov;
        var leftEnd = new Vec3(cx + Math.Cos(leftAngle) * horizRange, endY, cy + Math.Sin(leftAngle) * horizRange);
        var rightEnd = new Vec3(cx + Math.Cos(rightAngle) * horizRange, endY, cy + Math.Sin(rightAngle) * horizRange);

        var arc = new List<Vec3>(CameraArcSegments + 1);
        for (var i = 0; i <= CameraArcSegments; i++)
        {
            var t = (double)i / CameraArcSegments;
            var ang = rightAngle + (leftAngle - rightAngle) * t;
            arc.Add(new Vec3(cx + Math.Cos(ang) * horizRange, endY, cy + Math.Sin(ang) * horizRange));
        }

        var sinHalf = Math.Sin(halfFov);
        var tanHalf = Math.Tan(halfFov);
        var detVisuals = new List<DebugCameraDetectionVisual>(frame.Detections.Count);
        for (var i = 0; i < frame.Detections.Count; i++)
        {
            var det = frame.Detections[i];
            // offset_x 反推相机观测方位角（含噪声与延迟，非真值）；5DoF 模式与 SimulatedCamera.TryAddCandidate3D 同源。
            var bearing = hasPose3D
                ? Math.Atan(-det.OffsetX * tanHalf)
                : Math.Asin(Math.Clamp(-det.OffsetX * sinHalf, -1.0, 1.0));
            var worldAngle = camTh + bearing;
            var estRange = Math.Clamp(det.EstimatedRange ?? (maxRange * 0.5), 0.12, maxRange);
            var detY = hasPose3D
                ? Math.Max(supportY, camY + sinP * estRange + 0.008)
                : camY + 0.008;
            var rayEnd = new Vec3(
                cx + Math.Cos(worldAngle) * (hasPose3D ? cosP * estRange : estRange),
                detY,
                cy + Math.Sin(worldAngle) * (hasPose3D ? cosP * estRange : estRange));
            detVisuals.Add(new DebugCameraDetectionVisual(
                det.Label,
                det.Confidence,
                det.OffsetX,
                estRange,
                rayEnd,
                frame.SelectedTargetIndex == i));
        }

        return new DebugCameraOverlay(
            frame.Sequence,
            frame.Status,
            frame.AgeMs,
            frame.FovDeg,
            maxRange,
            origin,
            leftEnd,
            rightEnd,
            arc,
            detVisuals);
    }

    private static (double X, double Y) ProjectBodyPoint(RobotState robot, double forward, double lateral)
    {
        var c = Math.Cos(robot.Th);
        var s = Math.Sin(robot.Th);
        return (robot.X + c * forward - s * lateral, robot.Y + s * forward + c * lateral);
    }

    private static double ResolveSupportY(Snapshot snapshot, string role, RobotState robot, double platformHeight)
    {
        if (snapshot.PhysicsPoses?.Robots.TryGetValue(role, out var pose) == true && pose is not null)
        {
            return Math.Max(0.0, pose.Z);
        }
        return robot.OnPlatform ? platformHeight : 0.0;
    }

    private static double ClampArrowLength(double signedLength)
        => Math.Clamp(signedLength, -MaxVelocityArrowLength, MaxVelocityArrowLength);

    private static bool IsTriggered(SensorChannel ch, double normalized)
    {
        if (ch.Type == SensorType.Gray)
        {
            // 灰度在走道/黑带区间（≤ 360/1000）视为边缘触发提醒。
            return normalized <= 0.36;
        }
        return ch.ActiveHigh ? normalized >= 0.35 : normalized <= 0.65;
    }
}
