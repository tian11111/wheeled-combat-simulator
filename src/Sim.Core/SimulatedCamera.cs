using System.Text.Json;
using Sim.Protocol;

namespace Sim.Core;

/// <summary>Resolved concrete parameters of a simulated onboard camera (preset + explicit overrides).</summary>
public sealed record ResolvedCameraConfig(
    string Preset,
    double FovDeg,
    double MaxRange,
    double MountForward,
    double Fps,
    int LatencyTicks,
    double MaxAgeMs,
    int FrameWidth,
    int FrameHeight,
    bool DetectOpponent,
    bool IncludeOffPlatformBlocks,
    double OffsetNoiseStd,
    double ConfidenceNoiseStd,
    double BaseDropRate,
    double FarDropRate,
    double MisclassRate,
    double OcclusionVisibilityThreshold,
    double MountLateral = 0.0,
    double MountHeight = 0.12,
    double MountYaw = 0.0,
    double MountPitch = 0.0,
    bool HasPose3D = false,
    Dictionary<string, JsonElement>? Hardware = null)
{
    public double HalfFovRad => FovDeg * Math.PI / 360.0;

    public double HalfVerticalFovRad
    {
        get
        {
            var aspect = FrameHeight > 0 && FrameWidth > 0 ? (double)FrameHeight / FrameWidth : 0.75;
            return Math.Atan(Math.Tan(HalfFovRad) * aspect);
        }
    }

    public double VerticalFovDeg => HalfVerticalFovRad * 360.0 / Math.PI;

    public int FrameIntervalTicks(double tickSeconds)
        => Math.Max(1, (int)Math.Round(1.0 / (Fps * tickSeconds), MidpointRounding.AwayFromZero));

    public CameraMountView ToMountView() => new()
    {
        Preset = Preset,
        MountForward = MountForward,
        MountLateral = MountLateral,
        MountHeight = MountHeight,
        MountYaw = MountYaw,
        MountPitch = MountPitch,
        FovDeg = FovDeg,
        VerticalFovDeg = Math.Round(VerticalFovDeg, 4),
        MaxRange = MaxRange,
        FrameWidth = FrameWidth,
        FrameHeight = FrameHeight,
        Hardware = Hardware is null ? null : new Dictionary<string, JsonElement>(Hardware, StringComparer.Ordinal),
    };
}

/// <summary>Built-in hardware preset defaults for <see cref="SimulatedCameraSpec"/>.</summary>
public static class SimulatedCameraDefaults
{
    public static ResolvedCameraConfig Resolve(SimulatedCameraSpec spec, VehicleProfile vehicle)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(vehicle);

        var defaultMount = vehicle.FrontExtent * 0.5;
        var baseCfg = spec.Preset switch
        {
            CameraPresets.FastCam15 => new ResolvedCameraConfig(
                Preset: CameraPresets.FastCam15,
                FovDeg: 80.0,
                MaxRange: 3.0,
                MountForward: defaultMount,
                Fps: 15.0,
                LatencyTicks: 1,
                MaxAgeMs: 350.0,
                FrameWidth: 640,
                FrameHeight: 480,
                DetectOpponent: true,
                IncludeOffPlatformBlocks: false,
                OffsetNoiseStd: 0.015,
                ConfidenceNoiseStd: 0.04,
                BaseDropRate: 0.01,
                FarDropRate: 0.10,
                MisclassRate: 0.01,
                OcclusionVisibilityThreshold: 0.25),
            CameraPresets.IdealPinhole => new ResolvedCameraConfig(
                Preset: CameraPresets.IdealPinhole,
                FovDeg: 90.0,
                MaxRange: 3.5,
                MountForward: defaultMount,
                Fps: 20.0,
                LatencyTicks: 0,
                MaxAgeMs: 500.0,
                FrameWidth: 640,
                FrameHeight: 480,
                DetectOpponent: true,
                IncludeOffPlatformBlocks: false,
                OffsetNoiseStd: 0.0,
                ConfidenceNoiseStd: 0.0,
                BaseDropRate: 0.0,
                FarDropRate: 0.0,
                MisclassRate: 0.0,
                OcclusionVisibilityThreshold: 0.25),
            _ => new ResolvedCameraConfig(
                Preset: spec.Preset == CameraPresets.Custom ? CameraPresets.Custom : CameraPresets.MbriYolo8,
                FovDeg: 90.0,
                MaxRange: 2.6,
                MountForward: defaultMount,
                Fps: 8.0,
                LatencyTicks: 2,
                MaxAgeMs: 500.0,
                FrameWidth: 320,
                FrameHeight: 240,
                DetectOpponent: false,
                IncludeOffPlatformBlocks: false,
                OffsetNoiseStd: 0.025,
                ConfidenceNoiseStd: 0.05,
                BaseDropRate: 0.03,
                FarDropRate: 0.18,
                MisclassRate: 0.02,
                OcclusionVisibilityThreshold: 0.25),
        };

        var hasPose3D = spec.MountLateral is not null
            || spec.MountHeight is not null
            || spec.MountYaw is not null
            || spec.MountPitch is not null;

        return baseCfg with
        {
            FovDeg = spec.FovDeg ?? baseCfg.FovDeg,
            MaxRange = spec.MaxRange ?? baseCfg.MaxRange,
            MountForward = spec.MountForward ?? baseCfg.MountForward,
            MountLateral = spec.MountLateral ?? 0.0,
            MountHeight = spec.MountHeight ?? 0.12,
            MountYaw = spec.MountYaw ?? 0.0,
            MountPitch = spec.MountPitch ?? 0.0,
            HasPose3D = hasPose3D,
            Hardware = spec.Hardware is null
                ? null
                : new Dictionary<string, JsonElement>(spec.Hardware, StringComparer.Ordinal),
            Fps = spec.Fps ?? baseCfg.Fps,
            LatencyTicks = spec.LatencyTicks ?? baseCfg.LatencyTicks,
            MaxAgeMs = spec.MaxAgeMs ?? baseCfg.MaxAgeMs,
            FrameWidth = spec.FrameWidth ?? baseCfg.FrameWidth,
            FrameHeight = spec.FrameHeight ?? baseCfg.FrameHeight,
            DetectOpponent = spec.DetectOpponent ?? baseCfg.DetectOpponent,
            IncludeOffPlatformBlocks = spec.IncludeOffPlatformBlocks ?? baseCfg.IncludeOffPlatformBlocks,
            OffsetNoiseStd = spec.OffsetNoiseStd ?? baseCfg.OffsetNoiseStd,
            ConfidenceNoiseStd = spec.ConfidenceNoiseStd ?? baseCfg.ConfidenceNoiseStd,
            BaseDropRate = spec.BaseDropRate ?? baseCfg.BaseDropRate,
            FarDropRate = spec.FarDropRate ?? baseCfg.FarDropRate,
            MisclassRate = spec.MisclassRate ?? baseCfg.MisclassRate,
            OcclusionVisibilityThreshold = spec.OcclusionVisibilityThreshold ?? baseCfg.OcclusionVisibilityThreshold,
        };
    }
}

/// <summary>
/// Deterministic per-robot simulated onboard camera with 2D angular occlusion,
/// fixed-rate capture, delivery latency pipeline, staleness tracking, distance-dependent
/// false negatives, label swaps, and bounding-box/offset jitter.
/// Zero IO, zero wall-clock, zero draws from Mulberry32.
/// </summary>
internal sealed class SimulatedCameraRuntime
{
    private readonly long _seed;
    private readonly bool _isUs;
    private readonly double _tickSeconds;
    private readonly int _intervalTicks;
    private readonly ResolvedCameraConfig _cfg;
    private readonly Queue<(long DeliverTick, CameraFrame Frame)> _pipeline = new();

    private long _nextSequence;
    private CameraFrame? _latestDelivered;
    private long _lastCapturedTick = -1;

    public ResolvedCameraConfig Config => _cfg;

    public SimulatedCameraRuntime(long seed, bool isUs, double tickSeconds, SimulatedCameraSpec spec, VehicleProfile vehicle)
    {
        _seed = seed;
        _isUs = isUs;
        _tickSeconds = tickSeconds;
        _cfg = SimulatedCameraDefaults.Resolve(spec, vehicle);
        _intervalTicks = _cfg.FrameIntervalTicks(tickSeconds);
    }

    public void Reset()
    {
        _pipeline.Clear();
        _latestDelivered = null;
        _lastCapturedTick = -1;
    }

    /// <summary>
    /// Advances capture & delivery for the given simulation tick.
    /// Safe to call once at initialization (tick=0) and once per committed tick.
    /// </summary>
    public void Update(long tick, double simT, RobotRuntime self, RobotRuntime opponent,
        IReadOnlyList<BlockRuntime> blocks, FieldModel field)
    {
        if (tick != _lastCapturedTick && tick % _intervalTicks == 0)
        {
            _lastCapturedTick = tick;
            var captured = CaptureFrame(_nextSequence++, simT, self, opponent, blocks, field);
            var deliverTick = tick + _cfg.LatencyTicks;
            _pipeline.Enqueue((deliverTick, captured));
        }

        while (_pipeline.Count > 0 && _pipeline.Peek().DeliverTick <= tick)
        {
            _latestDelivered = _pipeline.Dequeue().Frame;
        }
    }

    /// <summary>Returns the currently delivered camera frame at <paramref name="simT"/> (or a stale frame).</summary>
    public CameraFrame CurrentFrame(double simT)
    {
        if (_latestDelivered is null)
        {
            return new CameraFrame
            {
                Sequence = 0,
                Status = CameraFrame.StatusStale,
                CaptureT = 0,
                SimT = simT,
                AgeMs = simT * 1000.0,
                FrameWidth = _cfg.FrameWidth,
                FrameHeight = _cfg.FrameHeight,
                FovDeg = _cfg.FovDeg,
                MaxRange = _cfg.MaxRange,
                SelectedTargetIndex = null,
                DetectionCount = 0,
                Detections = [],
                Label = null,
                Confidence = null,
            };
        }

        var ageMs = Math.Max(0.0, (simT - _latestDelivered.CaptureT) * 1000.0);
        if (ageMs > _cfg.MaxAgeMs)
        {
            return new CameraFrame
            {
                Sequence = _latestDelivered.Sequence,
                Status = CameraFrame.StatusStale,
                CaptureT = _latestDelivered.CaptureT,
                SimT = simT,
                AgeMs = Math.Round(ageMs, 3),
                FrameWidth = _cfg.FrameWidth,
                FrameHeight = _cfg.FrameHeight,
                FovDeg = _cfg.FovDeg,
                MaxRange = _cfg.MaxRange,
                SelectedTargetIndex = null,
                DetectionCount = 0,
                Detections = [],
                Label = null,
                Confidence = null,
            };
        }

        return _latestDelivered with
        {
            SimT = simT,
            AgeMs = Math.Round(ageMs, 3),
        };
    }

    /// <summary>Projects the current delivered <see cref="CameraFrame"/> into <see cref="MbriVisionFrame"/> for built-in mbri.</summary>
    public MbriVisionFrame ToMbriVisionFrame(double simT)
    {
        var frame = CurrentFrame(simT);
        if (frame.Status == CameraFrame.StatusStale)
        {
            return new MbriVisionFrame(frame.Sequence, MbriVisionFrame.StatusStale, [], null);
        }

        var detections = new List<MbriVisionDetection>();
        MbriVisionDetection? selected = null;
        for (var i = 0; i < frame.Detections.Count; i++)
        {
            var det = frame.Detections[i];
            if (det.Label is not ("buff" or "debuff"))
            {
                continue;
            }
            var type = det.Label == "buff" ? "good" : "bad";
            var mapped = new MbriVisionDetection(type, det.OffsetX, det.Confidence);
            detections.Add(mapped);
            if (frame.SelectedTargetIndex == i)
            {
                selected = mapped;
            }
        }
        selected ??= detections.FirstOrDefault();
        var status = detections.Count > 0 ? MbriVisionFrame.StatusTarget : MbriVisionFrame.StatusNoTarget;
        return new MbriVisionFrame(frame.Sequence, status, detections, selected);
    }

    private sealed record Candidate(
        string Key,
        string TrueLabel,
        bool Detectable,
        double Distance,
        double Bearing,
        double AngularRadius,
        double PhysicalRadius,
        double AspectHeightToWidth,
        double? ProjectedOffsetX = null,
        double? ProjectedOffsetY = null);

    private CameraFrame CaptureFrame(long seq, double simT, RobotRuntime self, RobotRuntime opponent,
        IReadOnlyList<BlockRuntime> blocks, FieldModel field)
    {
        var halfFov = _cfg.HalfFovRad;
        var fovRad = halfFov * 2.0;
        var candidates = new List<Candidate>(blocks.Count + 1);

        if (_cfg.HasPose3D)
        {
            var (camX, camY, camZ) = ComputeCameraWorldPosition(self, _cfg.MountForward, _cfg.MountLateral, _cfg.MountHeight);
            var camYaw = self.Th + _cfg.MountYaw;
            var camPitch = _cfg.MountPitch;
            var halfVFov = _cfg.HalfVerticalFovRad;

            TryAddCandidate3D(
                candidates,
                key: "opponent",
                trueLabel: "opponent",
                detectable: _cfg.DetectOpponent,
                tx: opponent.X,
                ty: opponent.Y,
                tz: opponent.ZG + 0.06,
                radius: Math.Max(0.08, opponent.Vehicle.CollisionRadius),
                halfHeight: 0.06,
                aspectHeightToWidth: 0.65,
                camX, camY, camZ, camYaw, camPitch, halfFov, halfVFov);

            for (var i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.Out)
                {
                    continue;
                }
                if (!_cfg.IncludeOffPlatformBlocks && !field.OnPlatform(b.X, b.Y))
                {
                    continue;
                }
                var bz = field.StageHeightAt(b.X, b.Y) + 0.05;
                TryAddCandidate3D(
                    candidates,
                    key: $"block:{i}",
                    trueLabel: b.Kind == BlockKind.Buff ? "buff" : "debuff",
                    detectable: true,
                    tx: b.X,
                    ty: b.Y,
                    tz: bz,
                    radius: Math.Max(0.04, b.R),
                    halfHeight: 0.05,
                    aspectHeightToWidth: 1.0,
                    camX, camY, camZ, camYaw, camPitch, halfFov, halfVFov);
            }
        }
        else
        {
            var cos = Math.Cos(self.Th);
            var sin = Math.Sin(self.Th);
            var camX = self.X + cos * _cfg.MountForward;
            var camY = self.Y + sin * _cfg.MountForward;

            // Opponent always enters the 2D occluder list (even when DetectOpponent == false).
            TryAddCandidate(
                candidates,
                key: "opponent",
                trueLabel: "opponent",
                detectable: _cfg.DetectOpponent,
                tx: opponent.X,
                ty: opponent.Y,
                radius: Math.Max(0.08, opponent.Vehicle.CollisionRadius),
                aspectHeightToWidth: 0.65,
                camX, camY, self.Th, halfFov);

            for (var i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.Out)
                {
                    continue;
                }
                if (!_cfg.IncludeOffPlatformBlocks && !field.OnPlatform(b.X, b.Y))
                {
                    continue;
                }
                TryAddCandidate(
                    candidates,
                    key: $"block:{i}",
                    trueLabel: b.Kind == BlockKind.Buff ? "buff" : "debuff",
                    detectable: true,
                    tx: b.X,
                    ty: b.Y,
                    radius: Math.Max(0.04, b.R),
                    aspectHeightToWidth: 1.0,
                    camX, camY, self.Th, halfFov);
            }
        }

        // Near-to-far ordering for deterministic 2D angular occlusion.
        candidates.Sort((a, b) =>
        {
            var cmp = a.Distance.CompareTo(b.Distance);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
        });

        var occludedIntervals = new List<(double Lo, double Hi)>();
        var detections = new List<CameraDetection>();
        var bestIdx = -1;
        var bestArea = -1.0;

        foreach (var cand in candidates)
        {
            var lo = Math.Max(-halfFov, cand.Bearing - cand.AngularRadius);
            var hi = Math.Min(halfFov, cand.Bearing + cand.AngularRadius);
            var span = hi - lo;
            if (span <= 1e-6)
            {
                continue;
            }

            var visibleFraction = ComputeVisibleFraction(lo, hi, occludedIntervals);
            MergeOccludedInterval(occludedIntervals, lo, hi);

            if (!cand.Detectable || visibleFraction < _cfg.OcclusionVisibilityThreshold)
            {
                continue;
            }

            var distRatio = Js.Clamp(cand.Distance / _cfg.MaxRange, 0.0, 1.0);

            // Distance-dependent false-negative drop.
            var dropProb = Js.Clamp(_cfg.BaseDropRate + (_cfg.FarDropRate - _cfg.BaseDropRate) * distRatio * distRatio, 0.0, 0.95);
            if (dropProb > 0 && Draw(seq, cand.Key, "drop") < dropProb)
            {
                continue;
            }

            // Label & optional buff/debuff misclassification.
            var label = cand.TrueLabel;
            if (label is "buff" or "debuff" && _cfg.MisclassRate > 0 && Draw(seq, cand.Key, "misclass") < _cfg.MisclassRate)
            {
                label = label == "buff" ? "debuff" : "buff";
            }

            // Confidence model: ideal_pinhole keeps fixed high confidence (scaled by occlusion).
            double confidence;
            if (_cfg.ConfidenceNoiseStd == 0 && _cfg.OffsetNoiseStd == 0 && _cfg.BaseDropRate == 0 && _cfg.FarDropRate == 0)
            {
                confidence = Js.Clamp(0.95 * (0.5 + 0.5 * visibleFraction), 0.15, 0.99);
            }
            else
            {
                var baseConf = (0.94 - 0.34 * distRatio * distRatio) * (0.5 + 0.5 * visibleFraction);
                var noise = _cfg.ConfidenceNoiseStd > 0
                    ? DeterministicRandom.NextGaussian(Draw(seq, cand.Key, "conf1"), Draw(seq, cand.Key, "conf2")) * _cfg.ConfidenceNoiseStd
                    : 0.0;
                confidence = Js.Clamp(baseConf + noise, 0.15, 0.99);
            }

            // Normalized screen offsets (offset_x > 0 => right of frame, matching MBri convention).
            var rawOffsetX = cand.ProjectedOffsetX ?? Js.Clamp(-Math.Sin(cand.Bearing) / Math.Sin(halfFov), -1.0, 1.0);
            var rawOffsetY = cand.ProjectedOffsetY ?? Js.Clamp(0.55 - 0.90 * distRatio, -0.85, 0.85);
            var noiseX = _cfg.OffsetNoiseStd > 0
                ? DeterministicRandom.NextGaussian(Draw(seq, cand.Key, "ox1"), Draw(seq, cand.Key, "ox2")) * _cfg.OffsetNoiseStd
                : 0.0;
            var noiseY = _cfg.OffsetNoiseStd > 0
                ? DeterministicRandom.NextGaussian(Draw(seq, cand.Key, "oy1"), Draw(seq, cand.Key, "oy2")) * (_cfg.OffsetNoiseStd * 0.5)
                : 0.0;
            var offsetX = Js.Clamp(rawOffsetX + noiseX, -1.0, 1.0);
            var offsetY = Js.Clamp(rawOffsetY + noiseY, -1.0, 1.0);

            var centerX = (offsetX + 1.0) * 0.5 * _cfg.FrameWidth;
            var centerY = (offsetY + 1.0) * 0.5 * _cfg.FrameHeight;

            var sizeJitter = _cfg.OffsetNoiseStd > 0
                ? 1.0 + DeterministicRandom.NextGaussian(Draw(seq, cand.Key, "sz1"), Draw(seq, cand.Key, "sz2")) * (_cfg.OffsetNoiseStd * 1.5)
                : 1.0;
            var wPx = Js.Clamp(_cfg.FrameWidth * (2.0 * cand.AngularRadius / fovRad) * visibleFraction * Math.Max(0.6, sizeJitter), 6.0, _cfg.FrameWidth);
            var hPx = Js.Clamp(wPx * cand.AspectHeightToWidth, 6.0, _cfg.FrameHeight);

            var x1 = Js.Clamp(centerX - wPx * 0.5, 0.0, _cfg.FrameWidth);
            var x2 = Js.Clamp(centerX + wPx * 0.5, 0.0, _cfg.FrameWidth);
            var y1 = Js.Clamp(centerY - hPx * 0.5, 0.0, _cfg.FrameHeight);
            var y2 = Js.Clamp(centerY + hPx * 0.5, 0.0, _cfg.FrameHeight);
            if (x2 <= x1) x2 = Math.Min(_cfg.FrameWidth, x1 + 1.0);
            if (y2 <= y1) y2 = Math.Min(_cfg.FrameHeight, y1 + 1.0);
            var actualCenterX = (x1 + x2) * 0.5;
            var actualCenterY = (y1 + y2) * 0.5;

            // Coarse range proxy derived purely from apparent bbox width (never exact world distance).
            var apparentAngle = Math.Max(0.02, ((x2 - x1) / _cfg.FrameWidth) * fovRad);
            var nominalRadius = label == "opponent" ? 0.16 : 0.075;
            var estRange = Js.Clamp(nominalRadius / Math.Tan(Math.Min(Math.PI * 0.45, apparentAngle * 0.5)), 0.08, _cfg.MaxRange * 1.25);

            var (classId, targetType) = label switch
            {
                "buff" => (0, "good"),
                "debuff" => (1, "bad"),
                _ => (2, "opponent"),
            };

            var area = (x2 - x1) * (y2 - y1);
            var idx = detections.Count;
            detections.Add(new CameraDetection
            {
                ClassId = classId,
                TargetType = targetType,
                Label = label,
                Confidence = Math.Round(confidence, 4),
                BboxX1 = Math.Round(x1, 2),
                BboxY1 = Math.Round(y1, 2),
                BboxX2 = Math.Round(x2, 2),
                BboxY2 = Math.Round(y2, 2),
                CenterX = Math.Round(actualCenterX, 2),
                CenterY = Math.Round(actualCenterY, 2),
                OffsetX = Math.Round(offsetX, 4),
                OffsetY = Math.Round(offsetY, 4),
                EstimatedRange = Math.Round(estRange, 3),
            });

            if (area > bestArea)
            {
                bestArea = area;
                bestIdx = idx;
            }
        }

        int? selectedIdx = bestIdx >= 0 ? bestIdx : null;
        var selectedDet = selectedIdx is { } s ? detections[s] : null;
        return new CameraFrame
        {
            Sequence = seq,
            Status = detections.Count > 0 ? CameraFrame.StatusTarget : CameraFrame.StatusNoTarget,
            CaptureT = Math.Round(simT, 4),
            SimT = Math.Round(simT, 4),
            AgeMs = 0,
            FrameWidth = _cfg.FrameWidth,
            FrameHeight = _cfg.FrameHeight,
            FovDeg = _cfg.FovDeg,
            MaxRange = _cfg.MaxRange,
            SelectedTargetIndex = selectedIdx,
            DetectionCount = detections.Count,
            Detections = detections,
            Label = selectedDet?.Label,
            Confidence = selectedDet?.Confidence,
        };
    }

    private void TryAddCandidate(List<Candidate> list, string key, string trueLabel, bool detectable,
        double tx, double ty, double radius, double aspectHeightToWidth,
        double camX, double camY, double camTh, double halfFov)
    {
        var dx = tx - camX;
        var dy = ty - camY;
        var dist = Js.Hypot(dx, dy);
        if (dist < 0.05 || dist > _cfg.MaxRange + radius)
        {
            return;
        }
        var bearing = Js.Norm(Math.Atan2(dy, dx) - camTh);
        var angRadius = Math.Asin(Math.Min(1.0, radius / Math.Max(0.05, dist)));
        if (Math.Abs(bearing) > halfFov + angRadius)
        {
            return;
        }
        list.Add(new Candidate(key, trueLabel, detectable, dist, bearing, angRadius, radius, aspectHeightToWidth));
    }

    internal static (double X, double Y, double Z) ComputeCameraWorldPosition(
        RobotRuntime r, double forward, double lateral, double height)
    {
        var c = Math.Cos(r.Th);
        var s = Math.Sin(r.Th);
        var cr = Math.Cos(r.Roll);
        var sr = Math.Sin(r.Roll);
        var cp = Math.Cos(r.Pitch);
        var sp = Math.Sin(r.Pitch);
        var ry = cr * lateral - sr * height;
        var rz = sr * lateral + cr * height;
        var rx = cp * forward + sp * rz;
        rz = -sp * forward + cp * rz;
        return (r.X + c * rx - s * ry, r.Y + s * rx + c * ry, r.ZG + rz);
    }

    private void TryAddCandidate3D(List<Candidate> list, string key, string trueLabel, bool detectable,
        double tx, double ty, double tz, double radius, double halfHeight, double aspectHeightToWidth,
        double camX, double camY, double camZ, double camYaw, double camPitch, double halfHFov, double halfVFov)
    {
        var dx = tx - camX;
        var dy = ty - camY;
        var dz = tz - camZ;
        var dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (dist < 0.05 || dist > _cfg.MaxRange + radius)
        {
            return;
        }

        var cY = Math.Cos(camYaw);
        var sY = Math.Sin(camYaw);
        var fwd = cY * dx + sY * dy;
        var left = -sY * dx + cY * dy;
        var up = dz;

        // camPitch < 0 tilts the optical axis downward toward the stage.
        var cP = Math.Cos(camPitch);
        var sP = Math.Sin(camPitch);
        var zCam = fwd * cP + up * sP;
        var xCam = -left;
        var yCam = fwd * sP - up * cP;
        if (zCam <= 0.04)
        {
            return;
        }

        var bearing = Math.Atan2(-xCam, zCam);
        var angRadius = Math.Asin(Math.Min(1.0, radius / Math.Max(0.05, dist)));
        if (Math.Abs(bearing) > halfHFov + angRadius)
        {
            return;
        }

        var vAngle = Math.Atan2(yCam, zCam);
        var vAngRadius = Math.Asin(Math.Min(1.0, halfHeight / Math.Max(0.05, dist)));
        if (Math.Abs(vAngle) > halfVFov + vAngRadius)
        {
            return;
        }

        var tanHalfH = Math.Max(1e-4, Math.Tan(halfHFov));
        var tanHalfV = Math.Max(1e-4, Math.Tan(halfVFov));
        var offsetX = Js.Clamp((xCam / zCam) / tanHalfH, -1.0, 1.0);
        var offsetY = Js.Clamp((yCam / zCam) / tanHalfV, -1.0, 1.0);

        list.Add(new Candidate(key, trueLabel, detectable, dist, bearing, angRadius, radius, aspectHeightToWidth,
            ProjectedOffsetX: offsetX, ProjectedOffsetY: offsetY));
    }

    private double Draw(long seq, string targetKey, string tag)
        => DeterministicRandom.CameraRandom(_seed, _isUs, seq, targetKey, tag);

    internal static double ComputeVisibleFraction(double lo, double hi, IReadOnlyList<(double Lo, double Hi)> occluded)
    {
        var total = hi - lo;
        if (total <= 1e-9)
        {
            return 0.0;
        }
        var covered = 0.0;
        foreach (var (oLo, oHi) in occluded)
        {
            var overlapLo = Math.Max(lo, oLo);
            var overlapHi = Math.Min(hi, oHi);
            if (overlapHi > overlapLo)
            {
                covered += overlapHi - overlapLo;
            }
        }
        return Js.Clamp((total - covered) / total, 0.0, 1.0);
    }

    internal static void MergeOccludedInterval(List<(double Lo, double Hi)> intervals, double lo, double hi)
    {
        intervals.Add((lo, hi));
        if (intervals.Count <= 1)
        {
            return;
        }
        intervals.Sort((a, b) => a.Lo.CompareTo(b.Lo));
        var write = 0;
        for (var i = 1; i < intervals.Count; i++)
        {
            var cur = intervals[i];
            if (cur.Lo <= intervals[write].Hi)
            {
                intervals[write] = (intervals[write].Lo, Math.Max(intervals[write].Hi, cur.Hi));
            }
            else
            {
                write++;
                intervals[write] = cur;
            }
        }
        if (write + 1 < intervals.Count)
        {
            intervals.RemoveRange(write + 1, intervals.Count - (write + 1));
        }
    }
}
