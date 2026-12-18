using System.Text.Json.Serialization;

namespace Sim.Protocol;

/// <summary>Energy block kinds.</summary>
[JsonConverter(typeof(SnakeCaseEnumConverter<BlockKind>))]
public enum BlockKind
{
    Buff,
    Debuff,
}

/// <summary>Axis-aligned rectangular region in field coordinates (m).</summary>
public sealed record Region
{
    public double MinX { get; init; }

    public double MinY { get; init; }

    public double MaxX { get; init; }

    public double MaxY { get; init; }
}

/// <summary>Planar pose: position (m) plus heading (rad).</summary>
public sealed record Pose2
{
    public double X { get; init; }

    public double Y { get; init; }

    public double Th { get; init; }
}

/// <summary>
/// Field geometry and rules parameters. The default values encode the 2026
/// official layout (CONTRACT.md section 6): 3.8 m field, 2.4 m central
/// platform (height 6 cm), 70 cm black walkway, 20 cm fence, 50x40 cm start
/// zones 20 cm from the platform edge, facing the platform.
/// </summary>
public sealed record FieldParams
{
    /// <summary>Inner field size (m): 3.8.</summary>
    public double FieldSize { get; init; } = 3.8;

    /// <summary>Walkway width around the platform (m): 0.7.</summary>
    public double AisleWidth { get; init; } = 0.7;

    /// <summary>Fence height (m): 0.2.</summary>
    public double FenceHeight { get; init; } = 0.2;

    /// <summary>Platform step height (m): 0.06.</summary>
    public double PlatformHeight { get; init; } = 0.06;

    /// <summary>Platform footprint: [0.7, 3.1] x [0.7, 3.1].</summary>
    public Region Platform { get; init; } = new() { MinX = 0.7, MinY = 0.7, MaxX = 3.1, MaxY = 3.1 };

    /// <summary>Energy block edge length (m): 0.15.</summary>
    public double BlockSize { get; init; } = 0.15;

    /// <summary>Energy block simulation radius (m): 0.075.</summary>
    public double BlockRadius { get; init; } = 0.075;

    /// <summary>Match duration in seconds: 120.</summary>
    public double MatchDuration { get; init; } = 120;

    /// <summary>Fixed simulation tick length in seconds: 0.05.</summary>
    public double TickSeconds { get; init; } = 0.05;

    /// <summary>
    /// Field-local to simulation-world pose (m, m, rad): the arena layout
    /// editor's placement of the field inside the world. Null (or exactly
    /// (0,0,0)) is the identity layout every pre-editor scenario and replay
    /// file uses; geometry stays in field-local coordinates everywhere else.
    /// </summary>
    public Pose2? Pose { get; init; }

    /// <summary>Start zones per role. Yellow (us): x in [0.7, 1.2], y in [0.1, 0.5]; blue (them): x in [2.6, 3.1], y in [3.3, 3.7].</summary>
    public Dictionary<string, Region> StartZones { get; init; } = new()
    {
        [RoleNames.Us] = new() { MinX = 0.7, MinY = 0.1, MaxX = 1.2, MaxY = 0.5 },
        [RoleNames.Them] = new() { MinX = 2.6, MinY = 3.3, MaxX = 3.1, MaxY = 3.7 },
    };

    /// <summary>
    /// Start poses per role. Us starts at (0.95, 0.3) heading -π/2 (tail facing
    /// the y=0.7 platform edge for the backward mount); them at (2.85, 3.5) heading +π/2.
    /// </summary>
    public Dictionary<string, Pose2> Starts { get; init; } = new()
    {
        [RoleNames.Us] = new() { X = 0.95, Y = 0.3, Th = -Math.PI / 2 },
        [RoleNames.Them] = new() { X = 2.85, Y = 3.5, Th = Math.PI / 2 },
    };

    /// <summary>The 2026 official field layout.</summary>
    public static FieldParams Default { get; } = new();

    public IEnumerable<string> Validate()
    {
        if (!(FieldSize > 0) || !double.IsFinite(FieldSize))
        {
            yield return "field: fieldSize must be a positive finite number.";
        }
        if (Platform is null)
        {
            yield return "field: platform region must be present.";
        }
        else if (Platform.MinX >= Platform.MaxX || Platform.MinY >= Platform.MaxY)
        {
            yield return "field: platform region must satisfy min < max on both axes.";
        }
        if (!(PlatformHeight >= 0) || !double.IsFinite(PlatformHeight))
        {
            yield return "field: platformHeight must be a non-negative finite number.";
        }
        if (!(BlockSize > 0) || !double.IsFinite(BlockSize))
        {
            yield return "field: blockSize must be a positive finite number.";
        }
        if (!(BlockRadius > 0) || !double.IsFinite(BlockRadius))
        {
            yield return "field: blockRadius must be a positive finite number.";
        }
        if (!(MatchDuration > 0) || !double.IsFinite(MatchDuration))
        {
            yield return "field: matchDuration must be a positive finite number.";
        }
        if (!(TickSeconds > 0) || !double.IsFinite(TickSeconds))
        {
            yield return "field: tickSeconds must be a positive finite number.";
        }
        if (Pose is { } fieldPose
            && (!double.IsFinite(fieldPose.X) || !double.IsFinite(fieldPose.Y) || !double.IsFinite(fieldPose.Th)))
        {
            yield return "field: pose x/y/th must be finite numbers.";
        }
        if (Platform is { } platform
            && (platform.MinX < 0 || platform.MinY < 0 || platform.MaxX > FieldSize || platform.MaxY > FieldSize))
        {
            yield return "field: platform region must stay inside the inner field.";
        }

        foreach (var key in new[] { RoleNames.Us, RoleNames.Them })
        {
            if (!StartZones.TryGetValue(key, out var zone) || zone is null)
            {
                yield return $"field: startZones must contain '{key}'.";
            }
            else if (zone.MinX >= zone.MaxX || zone.MinY >= zone.MaxY)
            {
                yield return $"field: start zone '{key}' must satisfy min < max on both axes.";
            }
            else if (zone.MinX < 0 || zone.MinY < 0 || zone.MaxX > FieldSize || zone.MaxY > FieldSize)
            {
                yield return $"field: start zone '{key}' must stay inside the inner field.";
            }
            if (!Starts.TryGetValue(key, out var pose) || pose is null)
            {
                yield return $"field: starts must contain '{key}'.";
            }
            else if (!double.IsFinite(pose.X) || !double.IsFinite(pose.Y) || !double.IsFinite(pose.Th))
            {
                yield return $"field: start pose '{key}' x/y/th must be finite numbers.";
            }
            else if (pose.X < 0 || pose.Y < 0 || pose.X > FieldSize || pose.Y > FieldSize)
            {
                yield return $"field: start pose '{key}' must be inside the inner field.";
            }
        }
    }
}

/// <summary>
/// One energy block in a scenario layout. When <see cref="X"/>/<see cref="Y"/>
/// are null the referee places the block deterministically from the scenario
/// seed; fixed coordinates freeze the layout for regression scenarios.
/// </summary>
public sealed record BlockSpec
{
    public BlockKind Kind { get; init; } = BlockKind.Buff;

    /// <summary>Fixed X position (m), or null for seeded referee placement.</summary>
    public double? X { get; init; }

    /// <summary>Fixed Y position (m), or null for seeded referee placement.</summary>
    public double? Y { get; init; }

    /// <summary>Optional radius override (m).</summary>
    public double? Radius { get; init; }

    public IEnumerable<string> Validate()
    {
        if (X.HasValue != Y.HasValue)
        {
            yield return $"block ({Kind}): x and y must be both set or both null.";
        }
        if (X.HasValue && Y.HasValue && (!double.IsFinite(X.Value) || !double.IsFinite(Y.Value)))
        {
            yield return $"block ({Kind}): x/y must be finite.";
        }
        if (Radius is not null && (!(Radius.Value > 0) || !double.IsFinite(Radius.Value)))
        {
            yield return $"block ({Kind}): radius must be a positive finite number.";
        }
    }
}

/// <summary>
/// The 2026 official match layout. Kept here (not in a scenario file) so the
/// headless CLI, the desktop shell and the kernel's seeded-placement defaults
/// all fall back to exactly the same frozen coordinates; the on-disk canonical
/// form is <c>scenarios/wushu-ring-2026.json</c>, which mirrors these values.
/// </summary>
public static class OfficialLayout
{
    /// <summary>Two buff blocks and one debuff block at their official coordinates.</summary>
    public static List<BlockSpec> Blocks =>
    [
        new BlockSpec { Kind = BlockKind.Buff, X = 1.35, Y = 1.35 },
        new BlockSpec { Kind = BlockKind.Buff, X = 2.5, Y = 2.6 },
        new BlockSpec { Kind = BlockKind.Debuff, X = 1.6, Y = 2.4 },
    ];
}

/// <summary>Optional physics engine selection. An absent value uses the legacy engine.</summary>
public sealed record PhysicsSpec
{
    public const string Legacy = "legacy";
    public const string Mujoco = "mujoco";
    public const string MujocoModelV1 = "wushu-mjcf-v1";

    /// <summary>
    /// 真车几何物理模型(2026-09-28): 车体 = 底盘 + 后铲两个 mesh 凸体, 四个驱动轮用
    /// 模型实测尺寸(r=0.0325 / 轴距 0.150 / 轮距 0.229)。新增版本而不改 v1, 既有的
    /// v1 replay 身份校验(physicsModelSha256)才能继续逐位成立。
    /// </summary>
    public const string MujocoModelV2 = "wushu-mjcf-v2";

    /// <summary>MuJoCo 后端接受的模型版本。</summary>
    public static readonly string[] MujocoModelVersions = [MujocoModelV1, MujocoModelV2];

    public string Backend { get; init; } = Legacy;

    /// <summary>Version of the generated contact model, required for MuJoCo.</summary>
    public string? ModelVersion { get; init; }

    /// <summary>
    /// Optional MuJoCo wheel longitudinal slide-friction multiplier (additive, null = 1.0 default).
    /// Persisted in Scenario so DR-perturbed MuJoCo replays preserve exact PhysicsModelSha256.
    /// </summary>
    public double? WheelSlideFrictionScale { get; init; }

    /// <summary>
    /// Optional MuJoCo v2 wheel lateral slide-friction multiplier (additive, null = 1.0 default).
    /// Persisted in Scenario so DR-perturbed MuJoCo replays preserve exact PhysicsModelSha256.
    /// </summary>
    public double? WheelLateralFrictionScale { get; init; }

    public IEnumerable<string> Validate()
    {
        if (Backend != Legacy && Backend != Mujoco)
        {
            yield return $"physics: unsupported backend '{Backend}'.";
        }
        if (Backend == Mujoco && ModelVersion is null)
        {
            yield return $"physics: mujoco requires modelVersion '{MujocoModelV1}' or '{MujocoModelV2}'.";
        }
        else if (Backend == Mujoco && !MujocoModelVersions.Contains(ModelVersion))
        {
            yield return $"physics: unsupported mujoco modelVersion '{ModelVersion}'; "
                + $"expected '{MujocoModelV1}' or '{MujocoModelV2}'.";
        }
        if (Backend == Legacy && ModelVersion is not null)
        {
            yield return "physics: legacy backend must not specify modelVersion.";
        }
        if (Backend == Legacy && (WheelSlideFrictionScale is not null || WheelLateralFrictionScale is not null))
        {
            yield return "physics: wheel friction scales require backend 'mujoco'.";
        }
        if (WheelSlideFrictionScale is { } slideScale && (!double.IsFinite(slideScale) || slideScale <= 0.1 || slideScale > 3.0))
        {
            yield return "physics: wheelSlideFrictionScale must be in (0.1, 3.0].";
        }
        if (WheelLateralFrictionScale is { } latScale && (!double.IsFinite(latScale) || latScale <= 0.1 || latScale > 3.0))
        {
            yield return "physics: wheelLateralFrictionScale must be in (0.1, 3.0].";
        }
    }
}

/// <summary>
/// A fully specified match setup: ruleset id, seed, field parameters, vehicle
/// profiles and block layout. Everything needed to reproduce a match is in the
/// scenario plus the recorded action stream (see <see cref="ReplayHeader"/>).
/// </summary>
public sealed record Scenario : IProtocolMessage
{
    [JsonPropertyName("protocolVersion")]
    public string Version { get; init; } = ProtocolVersion.Current;

    /// <summary>Ruleset identifier, e.g. "wushu-ring-2026".</summary>
    public string Id { get; init; } = "wushu-ring-2026";

    /// <summary>
    /// Arena layout schema tag ("arena-layout-v1", see
    /// <see cref="ProtocolVersion.ArenaLayoutV1"/>). Null means the legacy
    /// identity layout (no <see cref="FieldParams.Pose"/>) and is always
    /// accepted; unknown future tags fail validation. New files written by
    /// the layout editor stamp the current tag.
    /// </summary>
    public string? LayoutVersion { get; init; }

    /// <summary>Optional physical backend; null preserves the legacy engine and wire shape.</summary>
    public PhysicsSpec? Physics { get; init; }

    /// <summary>Optional display name.</summary>
    public string? Name { get; init; }

    /// <summary>Deterministic seed; all random draws derive from it.</summary>
    public long Seed { get; init; }

    public FieldParams Field { get; init; } = new();

    /// <summary>Vehicle profiles per role ("us"/"them").</summary>
    public Dictionary<string, VehicleProfile> Vehicles { get; init; } = new()
    {
        [RoleNames.Us] = new(),
        [RoleNames.Them] = new(),
    };

    /// <summary>
    /// Block layout: 2026 rules use two buff blocks and one debuff block, but
    /// any mix in [0, <see cref="MaxBlocks"/>] is configurable (editor and JSON).
    /// </summary>
    public List<BlockSpec> Blocks { get; init; } =
    [
        new() { Kind = BlockKind.Buff },
        new() { Kind = BlockKind.Buff },
        new() { Kind = BlockKind.Debuff },
    ];

    /// <summary>Upper bound on blocks per scenario (performance guard, 2026-10-04).</summary>
    public const int MaxBlocks = 12;

    /// <summary>Optional simulation parameters (noise levels, thresholds, ...), keyed by name.</summary>
    public Dictionary<string, double>? Parameters { get; init; }

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Version))
        {
            yield return "scenario: protocolVersion must not be empty.";
        }
        if (string.IsNullOrWhiteSpace(Id))
        {
            yield return "scenario: id (ruleset id) must not be empty.";
        }
        if (LayoutVersion is not null && LayoutVersion != ProtocolVersion.ArenaLayoutV1)
        {
            yield return $"scenario: unsupported layoutVersion '{LayoutVersion}'.";
        }
        if (Physics is not null)
        {
            foreach (var error in Physics.Validate())
            {
                yield return $"scenario: {error}";
            }
        }
        if (Seed < 0)
        {
            yield return "scenario: seed must be >= 0.";
        }
        if (Field is null)
        {
            yield return "scenario: field must be present.";
        }
        else
        {
            foreach (var error in Field.Validate())
            {
                yield return $"scenario: {error}";
            }
        }

        if (Vehicles is null)
        {
            yield return "scenario: vehicles must be present.";
        }
        else
        {
            foreach (var role in new[] { RoleNames.Us, RoleNames.Them })
            {
                if (!Vehicles.TryGetValue(role, out var vehicle) || vehicle is null)
                {
                    yield return $"scenario: vehicles must contain '{role}'.";
                }
            }
            foreach (var (role, vehicle) in Vehicles)
            {
                if (vehicle is null)
                {
                    yield return $"scenario: vehicles['{role}'] must not be null.";
                    continue;
                }
                foreach (var error in vehicle.Validate())
                {
                    yield return $"scenario: vehicles['{role}']: {error}";
                }
            }
        }

        if (Blocks is not null)
        {
            // 性能护栏: MuJoCo qpos/接触对随块数线性增长, 编辑器加块也走这条校验反馈。
            // 0 块合法 (纯对抗); 上限见 MaxBlocks。
            if (Blocks.Count > MaxBlocks)
            {
                yield return $"scenario: blocks: at most {MaxBlocks} blocks are supported (got {Blocks.Count}).";
            }
            foreach (var block in Blocks)
            {
                if (block is null)
                {
                    yield return "scenario: blocks must not contain null entries.";
                    continue;
                }
                foreach (var error in block.Validate())
                {
                    yield return $"scenario: {error}";
                }
                if (Field is not null && block.X is { } bx && block.Y is { } by
                    && (bx < 0 || by < 0 || bx > Field.FieldSize || by > Field.FieldSize))
                {
                    yield return $"scenario: block ({block.Kind}) must be placed inside the inner field.";
                }
            }
        }

        if (Parameters is not null)
        {
            foreach (var (name, value) in Parameters)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    yield return "scenario: parameter names must not be empty.";
                }
                if (!double.IsFinite(value))
                {
                    yield return $"scenario: parameter '{name}' must be finite.";
                }
            }
        }
    }
}
