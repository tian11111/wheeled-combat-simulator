using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sim.Protocol;

/// <summary>Constants for the unified vehicle-rig-v1 sensor &amp; camera mounting manifest.</summary>
public static class VehicleRigConstants
{
    public const string SchemaV1 = "vehicle-rig-v1";
}

/// <summary>
/// Onboard main camera section inside <see cref="VehicleRig"/>.
/// Mirrors <see cref="SimulatedCameraSpec"/> 1:1 plus an explicit <see cref="Enabled"/> toggle.
/// </summary>
public sealed record VehicleRigCamera
{
    public bool Enabled { get; init; }

    public string Preset { get; init; } = CameraPresets.MbriYolo8;

    public double? FovDeg { get; init; }

    public double? MaxRange { get; init; }

    public double? MountForward { get; init; }

    public double? MountLateral { get; init; }

    public double? MountHeight { get; init; }

    public double? MountYaw { get; init; }

    public double? MountPitch { get; init; }

    public double? Fps { get; init; }

    public int? LatencyTicks { get; init; }

    public double? MaxAgeMs { get; init; }

    public int? FrameWidth { get; init; }

    public int? FrameHeight { get; init; }

    public bool? DetectOpponent { get; init; }

    public bool? IncludeOffPlatformBlocks { get; init; }

    public double? OffsetNoiseStd { get; init; }

    public double? ConfidenceNoiseStd { get; init; }

    public double? BaseDropRate { get; init; }

    public double? FarDropRate { get; init; }

    public double? MisclassRate { get; init; }

    public double? OcclusionVisibilityThreshold { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Hardware { get; init; }

    public SimulatedCameraSpec ToCameraSpec() => new()
    {
        Preset = Preset,
        FovDeg = FovDeg,
        MaxRange = MaxRange,
        MountForward = MountForward,
        MountLateral = MountLateral,
        MountHeight = MountHeight,
        MountYaw = MountYaw,
        MountPitch = MountPitch,
        Fps = Fps,
        LatencyTicks = LatencyTicks,
        MaxAgeMs = MaxAgeMs,
        FrameWidth = FrameWidth,
        FrameHeight = FrameHeight,
        DetectOpponent = DetectOpponent,
        IncludeOffPlatformBlocks = IncludeOffPlatformBlocks,
        OffsetNoiseStd = OffsetNoiseStd,
        ConfidenceNoiseStd = ConfidenceNoiseStd,
        BaseDropRate = BaseDropRate,
        FarDropRate = FarDropRate,
        MisclassRate = MisclassRate,
        OcclusionVisibilityThreshold = OcclusionVisibilityThreshold,
        Hardware = Hardware is null ? null : new Dictionary<string, JsonElement>(Hardware, StringComparer.Ordinal),
    };

    public static VehicleRigCamera FromCameraSpec(SimulatedCameraSpec spec, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new VehicleRigCamera
        {
            Enabled = enabled,
            Preset = spec.Preset,
            FovDeg = spec.FovDeg,
            MaxRange = spec.MaxRange,
            MountForward = spec.MountForward,
            MountLateral = spec.MountLateral,
            MountHeight = spec.MountHeight,
            MountYaw = spec.MountYaw,
            MountPitch = spec.MountPitch,
            Fps = spec.Fps,
            LatencyTicks = spec.LatencyTicks,
            MaxAgeMs = spec.MaxAgeMs,
            FrameWidth = spec.FrameWidth,
            FrameHeight = spec.FrameHeight,
            DetectOpponent = spec.DetectOpponent,
            IncludeOffPlatformBlocks = spec.IncludeOffPlatformBlocks,
            OffsetNoiseStd = spec.OffsetNoiseStd,
            ConfidenceNoiseStd = spec.ConfidenceNoiseStd,
            BaseDropRate = spec.BaseDropRate,
            FarDropRate = spec.FarDropRate,
            MisclassRate = spec.MisclassRate,
            OcclusionVisibilityThreshold = spec.OcclusionVisibilityThreshold,
            Hardware = spec.Hardware is null ? null : new Dictionary<string, JsonElement>(spec.Hardware, StringComparer.Ordinal),
        };
    }
}

/// <summary>
/// Pure DTO for the unified <c>vehicle-rig-v1</c> sensor &amp; camera mounting manifest shared by
/// the 3D workbench UI, simulator CLI/RL, and real-robot Python code. Zero disk IO.
/// </summary>
public sealed record VehicleRig
{
    public string Schema { get; init; } = VehicleRigConstants.SchemaV1;

    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CollisionPack { get; init; }

    public List<SensorChannel> Sensors { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VehicleRigCamera? Camera { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, LogicalSensorMap>? Logical { get; init; }

    /// <summary>Validates schema, identity, channels (unique ids), camera spec and optional logical map keys.</summary>
    public IEnumerable<string> Validate()
    {
        if (Schema != VehicleRigConstants.SchemaV1)
        {
            yield return $"vehicle rig: schema must be '{VehicleRigConstants.SchemaV1}', got '{Schema}'.";
        }
        if (!IsSafeId(Id))
        {
            yield return $"vehicle rig: id '{Id}' must be non-empty and only contain letters, digits, '.', '_' or '-'.";
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return $"vehicle rig '{Id}': name must not be empty.";
        }
        if (CollisionPack is not null && !IsSafeId(CollisionPack))
        {
            yield return $"vehicle rig '{Id}': collisionPack '{CollisionPack}' is not a valid pack id.";
        }
        if (Sensors.Count == 0 && Camera?.Enabled != true)
        {
            yield return $"vehicle rig '{Id}': must declare at least one sensor or an enabled camera.";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in Sensors)
        {
            foreach (var err in ch.Validate())
            {
                yield return $"vehicle rig '{Id}': {err}";
            }
            if (!seen.Add(ch.Id))
            {
                yield return $"vehicle rig '{Id}': duplicate sensor id '{ch.Id}'.";
            }
        }

        if (Camera is { Enabled: true } cam)
        {
            foreach (var err in cam.ToCameraSpec().Validate())
            {
                yield return $"vehicle rig '{Id}': {err}";
            }
        }

        if (Logical is not null)
        {
            foreach (var (alias, map) in Logical)
            {
                if (string.IsNullOrWhiteSpace(alias))
                {
                    yield return $"vehicle rig '{Id}': logical map contains an empty alias key.";
                }
                if (map is null)
                {
                    yield return $"vehicle rig '{Id}': logical map entry '{alias}' must not be null.";
                }
            }
        }
    }

    /// <summary>
    /// Converts sensors and optional logical map to a <see cref="SensorProfile"/>.
    /// Returns null for camera-only rigs so <see cref="SensorProfile.Validate"/> is never violated.
    /// </summary>
    public SensorProfile? ToSensorProfile()
    {
        if (Sensors.Count == 0)
        {
            return null;
        }
        var clonedChannels = Sensors.Select(CloneChannel).ToList();
        var clonedLogical = Logical is null
            ? null
            : Logical.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return new SensorProfile
        {
            Id = $"rig:{Id}",
            Label = Name,
            Channels = clonedChannels,
            Logical = clonedLogical,
        };
    }

    /// <summary>Converts the main camera block into a <see cref="SimulatedCameraSpec"/> when enabled.</summary>
    public SimulatedCameraSpec? ToCameraSpec()
        => Camera is { Enabled: true } cam ? cam.ToCameraSpec() : null;

    /// <summary>Builds a rig from a built-in/existing <see cref="SensorProfile"/> and optional camera spec.</summary>
    public static VehicleRig FromPreset(
        SensorProfile profile,
        SimulatedCameraSpec? camera = null,
        string? id = null,
        string? name = null,
        string? collisionPack = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var rigId = string.IsNullOrWhiteSpace(id) ? profile.Id : id;
        var rigName = string.IsNullOrWhiteSpace(name) ? (profile.Label ?? profile.Id) : name;
        return new VehicleRig
        {
            Schema = VehicleRigConstants.SchemaV1,
            Id = rigId,
            Name = rigName,
            Description = description,
            CollisionPack = string.IsNullOrWhiteSpace(collisionPack) ? null : collisionPack,
            Sensors = profile.Channels.Select(CloneChannel).ToList(),
            Camera = camera is null ? null : VehicleRigCamera.FromCameraSpec(camera, enabled: true),
            Logical = profile.Logical is null
                ? null
                : profile.Logical.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>Serializes this rig using the canonical protocol JSON settings.</summary>
    public string ToJson(bool indented = true)
    {
        if (!indented)
        {
            return ProtocolJson.Serialize(this);
        }
        var opts = new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true };
        return JsonSerializer.Serialize(this, opts);
    }

    /// <summary>Deserializes a rig from JSON without disk IO (caller runs <see cref="Validate"/>).</summary>
    public static VehicleRig FromJson(string json)
        => ProtocolJson.Deserialize<VehicleRig>(json)
            ?? throw new InvalidDataException("vehicle rig JSON deserialized to null.");

    public static bool IsSafeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }
        foreach (var ch in id)
        {
            var ok = (ch is >= 'a' and <= 'z')
                || (ch is >= 'A' and <= 'Z')
                || (ch is >= '0' and <= '9')
                || ch is '.' or '_' or '-';
            if (!ok)
            {
                return false;
            }
        }
        return !id.Contains("..", StringComparison.Ordinal);
    }

    private static SensorChannel CloneChannel(SensorChannel ch) => ch with
    {
        Hardware = ch.Hardware is null
            ? null
            : new Dictionary<string, JsonElement>(ch.Hardware, StringComparer.Ordinal),
    };
}
