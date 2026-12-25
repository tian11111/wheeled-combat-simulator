// One-shot external-controller probe for the desktop shell: launch the
// configured command, perform a single JSONL handshake, reap the process.
// Orchestration only — no Sim.Core, no match state, no protocol changes.

using Sim.Controller;
using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>预检失败类别（装配决策据此区分"确定性坏命令"与"可能只是慢"）。</summary>
public static class ControllerPreflightKinds
{
    /// <summary>命令起不来/进程当场退出/管道不可用 —— 确定性失败，应用时应回退。</summary>
    public const string Launch = "launch";

    /// <summary>进程活着但协议应答非法（坏行/错 requestId/非有限动作）—— 确定性失败。</summary>
    public const string Protocol = "protocol";

    /// <summary>TimeoutMs 内无合法应答 —— 可能只是首帧模型加载慢（RL 桥先加载后服务），保留并告警。</summary>
    public const string Timeout = "timeout";
}

public sealed record ControllerPreflightResult(bool Ok, string Message)
{
    /// <summary>失败类别（见 <see cref="ControllerPreflightKinds"/>）；通过时为空串。</summary>
    public string FailureKind { get; init; } = "";

    /// <summary>旧版 ../ 相对路径兼容提示（有值时建议用户迁到仓库根相对路径）。</summary>
    public string? LegacyPathNotice { get; init; }
}

public static class ControllerPreflight
{
    /// <summary>
    /// 按控制器配置形态构造合法预检帧：特权模式含 opponent/objects/robot 坐标；
    /// 非特权（realistic）模式严格剥离全局真值，并在启用模拟相机/里程计时附带合法样例帧，
    /// 确保纯感知策略与特权策略均可按真实比赛协议完成握手。
    /// </summary>
    public static Observation BuildProbeObservation(ControllerProfile? profile, string role = RoleNames.Us)
    {
        var safeRole = RoleNames.IsKnownRole(role) ? role : RoleNames.Us;
        var isRealistic = string.Equals(profile?.ObservationMode, ObservationModes.Realistic, StringComparison.Ordinal);
        var hasCamera = !string.IsNullOrEmpty(profile?.CameraPreset)
            && !string.Equals(profile!.CameraPreset, CameraPresets.Off, StringComparison.Ordinal);
        var hasLocalMotion = !string.IsNullOrEmpty(profile?.LocalMotionMode)
            && !string.Equals(profile!.LocalMotionMode, LocalMotionModes.None, StringComparison.Ordinal);

        CameraFrame? sampleCamera = hasCamera
            ? new CameraFrame
            {
                Sequence = 0,
                Status = CameraFrame.StatusNoTarget,
                CaptureT = 0,
                SimT = 0,
                AgeMs = 0,
                FrameWidth = profile!.CameraPreset == CameraPresets.MbriYolo8 ? 320 : 640,
                FrameHeight = profile.CameraPreset == CameraPresets.MbriYolo8 ? 240 : 480,
                FovDeg = profile.CameraPreset == CameraPresets.FastCam15 ? 80 : 90,
                MaxRange = profile.CameraPreset == CameraPresets.MbriYolo8 ? 2.6 : 3.0,
                SelectedTargetIndex = null,
                DetectionCount = 0,
                Detections = [],
            }
            : null;

        CameraMountView? sampleCameraMount = sampleCamera is null
            ? null
            : new CameraMountView
            {
                Preset = profile!.CameraPreset!,
                MountForward = VehicleProfile.Default.FrontExtent * 0.5,
                MountLateral = 0.0,
                MountHeight = 0.12,
                MountYaw = 0.0,
                MountPitch = 0.0,
                FovDeg = sampleCamera.FovDeg,
                VerticalFovDeg = Math.Round(
                    Math.Atan(Math.Tan(sampleCamera.FovDeg * Math.PI / 360.0)
                        * sampleCamera.FrameHeight / Math.Max(1, sampleCamera.FrameWidth))
                    * 360.0 / Math.PI,
                    4),
                MaxRange = sampleCamera.MaxRange,
                FrameWidth = sampleCamera.FrameWidth,
                FrameHeight = sampleCamera.FrameHeight,
            };

        LocalMotionView? sampleMotion = hasLocalMotion
            ? new LocalMotionView
            {
                Mode = profile!.LocalMotionMode!,
                Vx = 0,
                Wz = 0,
                OdomX = 0,
                OdomY = 0,
                OdomTh = 0,
                GyroZ = profile.LocalMotionMode == LocalMotionModes.WheelOdomImu ? 0 : null,
                YawDelta = profile.LocalMotionMode == LocalMotionModes.WheelOdomImu ? 0 : null,
            }
            : null;

        var sensors = new LegacySensors
        {
            GrayFront = 1000,
            GrayRear = 1000,
            GrayLeft = 1000,
            GrayRight = 1000,
            ShovelUnderLeft = 1,
            ShovelUnderRight = 1,
            Front = 0,
            Rear = 0,
        };
        var rawSensors = new Dictionary<string, double>
        {
            ["gray_front"] = 1000,
            ["gray_rear"] = 1000,
            ["gray_left"] = 1000,
            ["gray_right"] = 1000,
            ["shovel_under_left"] = 1,
            ["shovel_under_right"] = 1,
        };

        if (isRealistic)
        {
            return new Observation
            {
                RequestId = 1,
                Tick = 0,
                T = 0,
                Timer = 120,
                Role = safeRole,
                Scores = new Scores(),
                ObservationMode = ObservationModes.Realistic,
                Robot = new RobotView { Vehicle = new VehicleProfile() },
                Sensors = sensors,
                RawSensors = rawSensors,
                SensorLayout = SensorProfiles.WheeledCombat11,
                Opponent = null,
                Objects = null,
                Camera = sampleCamera,
                CameraMount = sampleCameraMount,
                LocalMotion = sampleMotion,
            };
        }

        return new Observation
        {
            RequestId = 1,
            Tick = 0,
            T = 0,
            Timer = 120,
            Role = safeRole,
            Scores = new Scores(),
            Robot = new RobotView
            {
                X = 1.9,
                Y = 1.9,
                Th = 0,
                OnPlatform = true,
                State = "MANUAL",
                Action = "预检握手",
                Vehicle = new VehicleProfile(),
            },
            Opponent = new OpponentView
            {
                X = 1.9,
                Y = 2.5,
                Th = Math.PI,
                OnPlatform = true,
                State = "SEARCH",
            },
            Sensors = sensors,
            RawSensors = rawSensors,
            Objects = new ObjectSet(),
            Camera = sampleCamera,
            CameraMount = sampleCameraMount,
            LocalMotion = sampleMotion,
        };
    }

    public static Observation BuildProbeObservation(string role = RoleNames.Us)
        => BuildProbeObservation(profile: null, role: role);

    /// <summary>
    /// Probes one controller profile with the exact bridge semantics a real
    /// match uses (same JSONL contract, same timeout, same fault categories).
    /// A healthy controller answers one valid action; anything the bridge
    /// counts as a fault (unlaunchable command, bad line, wrong request id,
    /// timeout, dead process) fails the probe. The probe process is always
    /// reaped before returning.
    /// </summary>
    public static ControllerPreflightResult Run(
        ControllerProfile profile,
        string role = RoleNames.Us,
        string? repoRoot = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.IsExternal || string.IsNullOrWhiteSpace(profile.Command))
        {
            return new(true, profile.IsMbri ? "内置 MBri 无需预检" : "内置 FSM 无需预检");
        }
        var workingDir = DesktopPathResolver.ResolveSubprocessWorkingDirectory(
            profile.Command, repoRoot, Environment.CurrentDirectory, out var legacyNotice);
        ExternalControllerBridge? bridge = null;
        try
        {
            bridge = ExternalControllerBridge.Start(profile.Command, profile.TimeoutMs, workingDir);
            var action = bridge.Decide(BuildProbeObservation(profile, role));
            if (bridge.Faults > 0)
            {
                // 被丢弃的应答(非法动作行/答了别的 requestId)优先: 它比随后的应答超时
                // 更能说明控制器坏了。
                if (bridge.LastProtocolFault.Length > 0)
                {
                    return new(false, bridge.LastProtocolFault)
                    {
                        FailureKind = ControllerPreflightKinds.Protocol,
                        LegacyPathNotice = legacyNotice,
                    };
                }
                // 进程已退出(开始写之后才死)也算启动类确定性失败, 不能落进"加载慢"的超时桶。
                if (!bridge.IsRunning)
                {
                    var dead = bridge.LastFault.Length > 0 ? bridge.LastFault : "控制器进程已退出";
                    return new(false, dead)
                    {
                        FailureKind = ControllerPreflightKinds.Launch,
                        LegacyPathNotice = legacyNotice,
                    };
                }
                var message = bridge.LastFault.Length > 0 ? bridge.LastFault : "控制器未按协议应答";
                return new(false, message)
                {
                    FailureKind = ClassifyFault(bridge.LastFault),
                    LegacyPathNotice = legacyNotice,
                };
            }
            if (!double.IsFinite(action.V) || !double.IsFinite(action.W))
            {
                return new(false, "控制器返回非有限动作")
                {
                    FailureKind = ControllerPreflightKinds.Protocol,
                    LegacyPathNotice = legacyNotice,
                };
            }
            var noteSuffix = RobotAction.NormalizeNote(action.Note) is { } note ? $" · {note}" : "";
            return new(true, $"握手成功 v={action.V:0.###} w={action.W:0.###}{noteSuffix}")
            {
                LegacyPathNotice = legacyNotice,
            };
        }
        catch (Exception error)
        {
            // 启动失败（坏命令行/文件不存在/无权限）是确定性失败。
            return new(false, error.Message)
            {
                FailureKind = ControllerPreflightKinds.Launch,
                LegacyPathNotice = legacyNotice,
            };
        }
        finally
        {
            bridge?.Dispose();
        }
    }

    /// <summary>
    /// 桥的 fault 文案 → 失败类别（纯函数，供装配决策与单测；文案前缀由
    /// <see cref="ExternalControllerBridge"/> 固定产出）。
    /// </summary>
    public static string ClassifyFault(string? lastFault)
    {
        var fault = lastFault ?? "";
        if (fault.StartsWith("controller response timeout", StringComparison.Ordinal))
        {
            return ControllerPreflightKinds.Timeout;
        }
        if (fault.StartsWith("controller process is not running", StringComparison.Ordinal)
            || fault.StartsWith("controller process exited", StringComparison.Ordinal)
            || fault.StartsWith("controller stdin failed", StringComparison.Ordinal)
            || fault.StartsWith("controller stdout failed", StringComparison.Ordinal))
        {
            return ControllerPreflightKinds.Launch;
        }
        return ControllerPreflightKinds.Protocol;
    }
}
