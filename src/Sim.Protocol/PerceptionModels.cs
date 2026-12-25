using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sim.Protocol;

/// <summary>Per-role controller observation mode (additive protocol field; null/omitted = privileged).</summary>
public static class ObservationModes
{
    /// <summary>Default legacy mode: full world truth (robot pose, opponent, objects) is included.</summary>
    public const string Privileged = "privileged";

    /// <summary>Strict non-privileged mode: global poses/opponent/objects are stripped from Observation.</summary>
    public const string Realistic = "realistic";

    public static readonly string[] All = [Privileged, Realistic];

    public static bool IsKnown(string? mode) => mode is Privileged or Realistic;
}

/// <summary>Built-in deterministic simulated-camera hardware presets.</summary>
public static class CameraPresets
{
    public const string Off = "off";

    /// <summary>RPi4 INT8 YOLO-like: 90° FOV, ~8 FPS, 2-tick latency, 320x240, blocks only.</summary>
    public const string MbriYolo8 = "mbri_yolo8";

    /// <summary>Higher-compute front camera: 80° FOV, ~15 FPS, 1-tick latency, 640x480, blocks + opponent.</summary>
    public const string FastCam15 = "fast_cam15";

    /// <summary>Zero-noise/zero-latency geometric pinhole with 2D occlusion (for A/B ablation).</summary>
    public const string IdealPinhole = "ideal_pinhole";

    /// <summary>Custom parameter override preset.</summary>
    public const string Custom = "custom";

    public static readonly string[] EnabledPresets = [MbriYolo8, FastCam15, IdealPinhole, Custom];

    public static readonly string[] CliChoices = [Off, MbriYolo8, FastCam15, IdealPinhole];

    public static bool IsKnown(string? preset)
        => preset is Off or MbriYolo8 or FastCam15 or IdealPinhole or Custom;

    public static bool IsEnabled(SimulatedCameraSpec? spec)
        => spec is not null && !string.Equals(spec.Preset, Off, StringComparison.Ordinal);
}

/// <summary>
/// Per-vehicle simulated onboard camera configuration. Supplying only <see cref="Preset"/>
/// selects a built-in hardware profile; any non-null parameter overrides the preset default.
/// </summary>
public sealed record SimulatedCameraSpec
{
    public string Preset { get; init; } = CameraPresets.MbriYolo8;

    /// <summary>Horizontal field of view in degrees, (10, 170].</summary>
    public double? FovDeg { get; init; }

    /// <summary>Maximum detection range in metres, (0.1, 10].</summary>
    public double? MaxRange { get; init; }

    /// <summary>Forward mount offset from robot center in metres, [-0.3, 0.5].</summary>
    public double? MountForward { get; init; }

    /// <summary>Lateral mount offset from robot center in metres, [-0.3, 0.3] (body frame, left positive).</summary>
    public double? MountLateral { get; init; }

    /// <summary>Mount height above the ground/platform support surface in metres, [0.01, 0.5].</summary>
    public double? MountHeight { get; init; }

    /// <summary>Camera yaw relative to robot heading in radians, [-pi, pi] (left positive).</summary>
    public double? MountYaw { get; init; }

    /// <summary>Camera pitch in radians, [-pi/2, pi/2] (negative looks down at the stage, positive looks up).</summary>
    public double? MountPitch { get; init; }

    /// <summary>Capture frame rate in Hz, (0, 100].</summary>
    public double? Fps { get; init; }

    /// <summary>Pipeline delivery latency in simulation ticks, [0, 20].</summary>
    public int? LatencyTicks { get; init; }

    /// <summary>Frame staleness threshold in ms, (0, 5000].</summary>
    public double? MaxAgeMs { get; init; }

    public int? FrameWidth { get; init; }

    public int? FrameHeight { get; init; }

    /// <summary>When false (e.g. mbri_yolo8), opponent is not emitted as a detection but still occludes blocks.</summary>
    public bool? DetectOpponent { get; init; }

    /// <summary>When false, only on-platform active blocks are visible.</summary>
    public bool? IncludeOffPlatformBlocks { get; init; }

    /// <summary>Gaussian std on normalized offset_x (and half on offset_y), [0, 0.5].</summary>
    public double? OffsetNoiseStd { get; init; }

    /// <summary>Gaussian std on reported detection confidence, [0, 0.5].</summary>
    public double? ConfidenceNoiseStd { get; init; }

    /// <summary>False-negative drop probability at near range, [0, 1].</summary>
    public double? BaseDropRate { get; init; }

    /// <summary>False-negative drop probability at maxRange, [0, 1].</summary>
    public double? FarDropRate { get; init; }

    /// <summary>Buff/debuff label swap probability, [0, 0.5].</summary>
    public double? MisclassRate { get; init; }

    /// <summary>Minimum unoccluded angular fraction required to detect a target, (0, 1].</summary>
    public double? OcclusionVisibilityThreshold { get; init; }

    /// <summary>Optional real-robot hardware metadata (e.g. device path); ignored by simulation math.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Hardware { get; init; }

    public IEnumerable<string> Validate()
    {
        if (!CameraPresets.IsKnown(Preset))
        {
            yield return $"camera: unsupported preset '{Preset}'.";
        }
        if (FovDeg is { } fov && (!double.IsFinite(fov) || fov <= 10 || fov > 170))
        {
            yield return "camera: fovDeg must be in (10, 170].";
        }
        if (MaxRange is { } maxRange && (!double.IsFinite(maxRange) || maxRange <= 0.1 || maxRange > 10))
        {
            yield return "camera: maxRange must be in (0.1, 10].";
        }
        if (MountForward is { } mount && (!double.IsFinite(mount) || mount < -0.3 || mount > 0.5))
        {
            yield return "camera: mountForward must be in [-0.3, 0.5].";
        }
        if (MountLateral is { } mountLat && (!double.IsFinite(mountLat) || mountLat < -0.3 || mountLat > 0.3))
        {
            yield return "camera: mountLateral must be in [-0.3, 0.3].";
        }
        if (MountHeight is { } mountH && (!double.IsFinite(mountH) || mountH < 0.01 || mountH > 0.5))
        {
            yield return "camera: mountHeight must be in [0.01, 0.5].";
        }
        if (MountYaw is { } mountYaw && (!double.IsFinite(mountYaw) || mountYaw < -Math.PI || mountYaw > Math.PI))
        {
            yield return "camera: mountYaw must be in [-pi, pi].";
        }
        if (MountPitch is { } mountPitch && (!double.IsFinite(mountPitch) || mountPitch < -Math.PI * 0.5 || mountPitch > Math.PI * 0.5))
        {
            yield return "camera: mountPitch must be in [-pi/2, pi/2].";
        }
        if (Fps is { } fps && (!double.IsFinite(fps) || fps <= 0 || fps > 100))
        {
            yield return "camera: fps must be in (0, 100].";
        }
        if (LatencyTicks is { } latency && (latency < 0 || latency > 20))
        {
            yield return "camera: latencyTicks must be in [0, 20].";
        }
        if (MaxAgeMs is { } maxAge && (!double.IsFinite(maxAge) || maxAge <= 0 || maxAge > 5000))
        {
            yield return "camera: maxAgeMs must be in (0, 5000].";
        }
        if (FrameWidth is { } width && (width < 32 || width > 4096))
        {
            yield return "camera: frameWidth must be in [32, 4096].";
        }
        if (FrameHeight is { } height && (height < 32 || height > 4096))
        {
            yield return "camera: frameHeight must be in [32, 4096].";
        }
        if (OffsetNoiseStd is { } offsetNoise && (!double.IsFinite(offsetNoise) || offsetNoise < 0 || offsetNoise > 0.5))
        {
            yield return "camera: offsetNoiseStd must be in [0, 0.5].";
        }
        if (ConfidenceNoiseStd is { } confNoise && (!double.IsFinite(confNoise) || confNoise < 0 || confNoise > 0.5))
        {
            yield return "camera: confidenceNoiseStd must be in [0, 0.5].";
        }
        if (BaseDropRate is { } baseDrop && (!double.IsFinite(baseDrop) || baseDrop < 0 || baseDrop > 1))
        {
            yield return "camera: baseDropRate must be in [0, 1].";
        }
        if (FarDropRate is { } farDrop && (!double.IsFinite(farDrop) || farDrop < 0 || farDrop > 1))
        {
            yield return "camera: farDropRate must be in [0, 1].";
        }
        if (MisclassRate is { } misclass && (!double.IsFinite(misclass) || misclass < 0 || misclass > 0.5))
        {
            yield return "camera: misclassRate must be in [0, 0.5].";
        }
        if (OcclusionVisibilityThreshold is { } occ && (!double.IsFinite(occ) || occ <= 0 || occ > 1))
        {
            yield return "camera: occlusionVisibilityThreshold must be in (0, 1].";
        }
    }
}

/// <summary>
/// Resolved onboard camera mount exposed additively on <see cref="Observation.CameraMount"/>
/// so external controllers see the exact 5DoF mounting pose configured in the rig/UI.
/// </summary>
public sealed record CameraMountView
{
    public string Preset { get; init; } = CameraPresets.MbriYolo8;

    public double MountForward { get; init; }

    public double MountLateral { get; init; }

    public double MountHeight { get; init; }

    public double MountYaw { get; init; }

    public double MountPitch { get; init; }

    public double FovDeg { get; init; }

    public double VerticalFovDeg { get; init; }

    public double MaxRange { get; init; }

    public int FrameWidth { get; init; }

    public int FrameHeight { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Hardware { get; init; }
}

/// <summary>
/// One detection emitted by the deterministic simulated camera. Field names mirror
/// <c>VisionStreamDetection</c> / <c>tools/yolo-bridge</c> so real and simulated streams share vocabulary.
/// </summary>
public sealed record CameraDetection
{
    /// <summary>0 = good/buff, 1 = bad/debuff, 2 = opponent.</summary>
    [JsonPropertyName("class_id")]
    public int ClassId { get; init; }

    /// <summary>Raw source type ("good"|"bad"|"opponent").</summary>
    [JsonPropertyName("target_type")]
    public string TargetType { get; init; } = "";

    /// <summary>Normalized label ("buff"|"debuff"|"opponent").</summary>
    [JsonPropertyName("label")]
    public string Label { get; init; } = "";

    [JsonPropertyName("confidence")]
    public double Confidence { get; init; }

    [JsonPropertyName("bbox_x1")]
    public double BboxX1 { get; init; }

    [JsonPropertyName("bbox_y1")]
    public double BboxY1 { get; init; }

    [JsonPropertyName("bbox_x2")]
    public double BboxX2 { get; init; }

    [JsonPropertyName("bbox_y2")]
    public double BboxY2 { get; init; }

    [JsonPropertyName("center_x")]
    public double CenterX { get; init; }

    [JsonPropertyName("center_y")]
    public double CenterY { get; init; }

    /// <summary>Normalized lateral offset in [-1, 1]; positive = right side of frame.</summary>
    [JsonPropertyName("offset_x")]
    public double OffsetX { get; init; }

    /// <summary>Normalized vertical offset in [-1, 1]; positive = lower half of frame.</summary>
    [JsonPropertyName("offset_y")]
    public double OffsetY { get; init; }

    /// <summary>Coarse visual range proxy inferred from noisy apparent bbox width (not ground-truth distance).</summary>
    [JsonPropertyName("estimated_range")]
    public double? EstimatedRange { get; init; }
}

/// <summary>
/// One simulated camera frame attached to <see cref="Observation.Camera"/> and
/// <see cref="Snapshot.CameraFrames"/>. Wire field names align with <c>VisionStreamFrame</c>.
/// </summary>
public sealed record CameraFrame
{
    public const string StatusTarget = "target";
    public const string StatusNoTarget = "no_target";
    public const string StatusStale = "stale";
    public const string StatusError = "error";

    [JsonPropertyName("sequence")]
    public long Sequence { get; init; }

    [JsonPropertyName("vision_status")]
    public string Status { get; init; } = StatusNoTarget;

    /// <summary>Simulation time (s) when this frame was captured.</summary>
    [JsonPropertyName("capture_t")]
    public double CaptureT { get; init; }

    /// <summary>Current simulation time (s) when this frame is delivered.</summary>
    [JsonPropertyName("sim_t")]
    public double SimT { get; init; }

    /// <summary>Age of the delivered frame in ms: (sim_t - capture_t) * 1000.</summary>
    [JsonPropertyName("age_ms")]
    public double AgeMs { get; init; }

    [JsonPropertyName("frame_width")]
    public int FrameWidth { get; init; }

    [JsonPropertyName("frame_height")]
    public int FrameHeight { get; init; }

    [JsonPropertyName("fov_deg")]
    public double FovDeg { get; init; }

    [JsonPropertyName("max_range")]
    public double MaxRange { get; init; }

    [JsonPropertyName("selected_target")]
    public int? SelectedTargetIndex { get; init; }

    [JsonPropertyName("detection_count")]
    public int DetectionCount { get; init; }

    [JsonPropertyName("detections")]
    public List<CameraDetection> Detections { get; init; } = [];

    /// <summary>Flat copy of the selected detection's label (null when none selected).</summary>
    [JsonPropertyName("label")]
    public string? Label { get; init; }

    /// <summary>Flat copy of the selected detection's confidence (null when none selected).</summary>
    [JsonPropertyName("confidence")]
    public double? Confidence { get; init; }

    public IEnumerable<string> Validate()
    {
        if (Sequence < 0)
        {
            yield return "camera frame: sequence must be >= 0.";
        }
        if (Status is not (StatusTarget or StatusNoTarget or StatusStale or StatusError))
        {
            yield return $"camera frame: unknown vision_status '{Status}'.";
        }
        if (!double.IsFinite(CaptureT) || CaptureT < 0 || !double.IsFinite(SimT) || SimT < 0
            || !double.IsFinite(AgeMs) || AgeMs < 0)
        {
            yield return "camera frame: timestamps and age_ms must be non-negative finite numbers.";
        }
        if (FrameWidth <= 0 || FrameHeight <= 0)
        {
            yield return "camera frame: frame_width and frame_height must be positive.";
        }
        if (!double.IsFinite(FovDeg) || FovDeg <= 0 || !double.IsFinite(MaxRange) || MaxRange <= 0)
        {
            yield return "camera frame: fov_deg and max_range must be positive finite numbers.";
        }
        if (Detections is null || DetectionCount != Detections.Count)
        {
            yield return "camera frame: detection_count must equal detections.Count.";
        }
        else if (SelectedTargetIndex is { } idx && (idx < 0 || idx >= Detections.Count))
        {
            yield return "camera frame: selected_target is out of range.";
        }
    }
}

/// <summary>Optional onboard local-motion sensing presets (relative to start/reset pose only).</summary>
public static class LocalMotionModes
{
    public const string None = "none";
    public const string WheelOdom = "wheel_odom";
    public const string WheelOdomImu = "wheel_odom_imu";

    public static readonly string[] All = [None, WheelOdom, WheelOdomImu];

    public static bool IsKnown(string? mode) => mode is None or WheelOdom or WheelOdomImu;

    public static bool IsEnabled(LocalMotionSpec? spec)
        => spec is not null && !string.Equals(spec.Mode, None, StringComparison.Ordinal);
}

/// <summary>Per-vehicle onboard odometry / IMU configuration.</summary>
public sealed record LocalMotionSpec
{
    public string Mode { get; init; } = LocalMotionModes.None;

    /// <summary>Gaussian noise std on wheel odometry forward speed (m/s), [0, 1].</summary>
    public double? VelocityNoiseStd { get; init; }

    /// <summary>Gaussian noise std on wheel odometry yaw rate (rad/s), [0, 3].</summary>
    public double? YawRateNoiseStd { get; init; }

    /// <summary>Blend toward commanded velocity during slip/stall events, [0, 1].</summary>
    public double? SlipFactor { get; init; }

    /// <summary>Gaussian noise std on IMU gyroZ (rad/s), [0, 2].</summary>
    public double? GyroNoiseStd { get; init; }

    /// <summary>Max initial constant gyro bias amplitude (rad/s), [0, 0.5].</summary>
    public double? GyroBiasMaxRadPerSec { get; init; }

    public IEnumerable<string> Validate()
    {
        if (!LocalMotionModes.IsKnown(Mode))
        {
            yield return $"localMotion: unsupported mode '{Mode}'.";
        }
        if (VelocityNoiseStd is { } vStd && (!double.IsFinite(vStd) || vStd < 0 || vStd > 1))
        {
            yield return "localMotion: velocityNoiseStd must be in [0, 1].";
        }
        if (YawRateNoiseStd is { } wStd && (!double.IsFinite(wStd) || wStd < 0 || wStd > 3))
        {
            yield return "localMotion: yawRateNoiseStd must be in [0, 3].";
        }
        if (SlipFactor is { } slip && (!double.IsFinite(slip) || slip < 0 || slip > 1))
        {
            yield return "localMotion: slipFactor must be in [0, 1].";
        }
        if (GyroNoiseStd is { } gStd && (!double.IsFinite(gStd) || gStd < 0 || gStd > 2))
        {
            yield return "localMotion: gyroNoiseStd must be in [0, 2].";
        }
        if (GyroBiasMaxRadPerSec is { } gBias && (!double.IsFinite(gBias) || gBias < 0 || gBias > 0.5))
        {
            yield return "localMotion: gyroBiasMaxRadPerSec must be in [0, 0.5].";
        }
    }
}

/// <summary>
/// Relative onboard motion estimate delivered in <see cref="Observation.LocalMotion"/>.
/// Strictly relative to the robot's own start/reset pose (0, 0, 0); never leaks world pose.
/// </summary>
public sealed record LocalMotionView
{
    public string Mode { get; init; } = LocalMotionModes.WheelOdom;

    /// <summary>Estimated body-frame forward velocity (m/s, subject to slip and noise).</summary>
    public double Vx { get; init; }

    /// <summary>Estimated yaw rate from wheel encoders (rad/s, subject to slip and noise).</summary>
    public double Wz { get; init; }

    /// <summary>Dead-reckoned X displacement relative to spawn/reset frame (m).</summary>
    public double OdomX { get; init; }

    /// <summary>Dead-reckoned Y displacement relative to spawn/reset frame (m).</summary>
    public double OdomY { get; init; }

    /// <summary>Dead-reckoned heading relative to spawn/reset heading (rad, normalized [-π, π]).</summary>
    public double OdomTh { get; init; }

    /// <summary>IMU gyro yaw rate (rad/s, with slow bias + white noise); present only in wheel_odom_imu.</summary>
    public double? GyroZ { get; init; }

    /// <summary>Integrated IMU heading relative to spawn/reset heading (rad); present only in wheel_odom_imu.</summary>
    public double? YawDelta { get; init; }

    public IEnumerable<string> Validate()
    {
        if (!LocalMotionModes.IsKnown(Mode) || Mode == LocalMotionModes.None)
        {
            yield return $"localMotion: invalid active mode '{Mode}'.";
        }
        if (!double.IsFinite(Vx) || !double.IsFinite(Wz)
            || !double.IsFinite(OdomX) || !double.IsFinite(OdomY) || !double.IsFinite(OdomTh))
        {
            yield return "localMotion: odometry values must be finite.";
        }
        if (GyroZ is { } gz && !double.IsFinite(gz))
        {
            yield return "localMotion: gyroZ must be finite.";
        }
        if (YawDelta is { } yd && !double.IsFinite(yd))
        {
            yield return "localMotion: yawDelta must be finite.";
        }
    }
}

/// <summary>Domain-randomization preset identifiers.</summary>
public static class DomainRandomizationPresets
{
    public const string Off = "off";
    public const string Mild = "mild";
    public const string Heavy = "heavy";
    public const string Custom = "custom";

    public static readonly string[] CliPresets = [Off, Mild, Heavy];

    public static bool IsKnown(string? preset)
        => preset is Off or Mild or Heavy or Custom;
}

/// <summary>Inclusive [Min, Max] numeric range for a domain-randomization dimension.</summary>
public sealed record RangeSpec(double Min, double Max)
{
    public IEnumerable<string> Validate(string name, double hardMin, double hardMax)
    {
        if (!double.IsFinite(Min) || !double.IsFinite(Max))
        {
            yield return $"dr.{name}: bounds must be finite.";
            yield break;
        }
        if (Min > Max)
        {
            yield return $"dr.{name}: min ({Min}) must be <= max ({Max}).";
        }
        if (Min < hardMin || Max > hardMax)
        {
            yield return $"dr.{name}: range [{Min}, {Max}] exceeds safe bounds [{hardMin}, {hardMax}].";
        }
    }
}

/// <summary>
/// Declarative configuration for deterministic Scenario -> Scenario domain randomization.
/// Omitted/null ranges fall back to the selected <see cref="Preset"/> defaults.
/// </summary>
public sealed record DomainRandomizationConfig
{
    public string Preset { get; init; } = DomainRandomizationPresets.Off;

    public RangeSpec? MaxSpeedScale { get; init; }
    public RangeSpec? AccelKScale { get; init; }
    public RangeSpec? MassScale { get; init; }
    public RangeSpec? LatFrictionScale { get; init; }
    public RangeSpec? WheelSlideFrictionScale { get; init; }
    public RangeSpec? AngDampingScale { get; init; }
    public RangeSpec? BlockMuKScale { get; init; }
    public RangeSpec? RestitutionOffset { get; init; }
    public RangeSpec? TurnBias { get; init; }
    public int? CmdLatencyMaxTicks { get; init; }
    public RangeSpec? GrayNoiseScale { get; init; }
    public RangeSpec? GrayBias { get; init; }
    public RangeSpec? IrNoiseScale { get; init; }
    public RangeSpec? IrBias { get; init; }
    public double? StartPosJitterM { get; init; }
    public double? StartHeadingJitterRad { get; init; }
    public RangeSpec? CameraDropRateScale { get; init; }
    public int? CameraLatencyExtraTicks { get; init; }

    public IEnumerable<string> Validate()
    {
        if (!DomainRandomizationPresets.IsKnown(Preset))
        {
            yield return $"dr: unsupported preset '{Preset}'.";
        }
        foreach (var e in Check(MaxSpeedScale, "maxSpeedScale", 0.3, 2.5)) yield return e;
        foreach (var e in Check(AccelKScale, "accelKScale", 0.2, 3.0)) yield return e;
        foreach (var e in Check(MassScale, "massScale", 0.3, 3.0)) yield return e;
        foreach (var e in Check(LatFrictionScale, "latFrictionScale", 0.15, 3.0)) yield return e;
        foreach (var e in Check(WheelSlideFrictionScale, "wheelSlideFrictionScale", 0.15, 3.0)) yield return e;
        foreach (var e in Check(AngDampingScale, "angDampingScale", 0.1, 3.0)) yield return e;
        foreach (var e in Check(BlockMuKScale, "blockMuKScale", 0.1, 3.0)) yield return e;
        foreach (var e in Check(RestitutionOffset, "restitutionOffset", -0.5, 0.5)) yield return e;
        foreach (var e in Check(TurnBias, "turnBias", -1.0, 1.0)) yield return e;
        foreach (var e in Check(GrayNoiseScale, "grayNoiseScale", 0.0, 5.0)) yield return e;
        foreach (var e in Check(GrayBias, "grayBias", -200, 200)) yield return e;
        foreach (var e in Check(IrNoiseScale, "irNoiseScale", 0.0, 5.0)) yield return e;
        foreach (var e in Check(IrBias, "irBias", -0.25, 0.25)) yield return e;
        foreach (var e in Check(CameraDropRateScale, "cameraDropRateScale", 0.0, 5.0)) yield return e;

        if (CmdLatencyMaxTicks is { } cmdLat && (cmdLat < 0 || cmdLat > 10))
        {
            yield return "dr.cmdLatencyMaxTicks: must be in [0, 10].";
        }
        if (StartPosJitterM is { } posJ && (!double.IsFinite(posJ) || posJ < 0 || posJ > 0.2))
        {
            yield return "dr.startPosJitterM: must be in [0, 0.2].";
        }
        if (StartHeadingJitterRad is { } headJ && (!double.IsFinite(headJ) || headJ < 0 || headJ > Math.PI / 2))
        {
            yield return "dr.startHeadingJitterRad: must be in [0, pi/2].";
        }
        if (CameraLatencyExtraTicks is { } camLat && (camLat < 0 || camLat > 10))
        {
            yield return "dr.cameraLatencyExtraTicks: must be in [0, 10].";
        }
    }

    private static IEnumerable<string> Check(RangeSpec? range, string name, double min, double max)
        => range is null ? [] : range.Validate(name, min, max);
}

/// <summary>Audit summary of deterministic DR draws applied to one match scenario.</summary>
public sealed record DomainRandomizationSummary
{
    public string Preset { get; init; } = DomainRandomizationPresets.Off;

    public long Seed { get; init; }

    public int MatchIndex { get; init; }

    /// <summary>Concrete applied multipliers/biases keyed by dotted parameter name.</summary>
    public Dictionary<string, double> Applied { get; init; } = new();
}
