// Pure-logic draft editor for vehicle-rig-v1 manifests (zero Godot dependencies; linked into Sim.Tests).
// Mirrors LayoutDraft's immutable-step undo/redo architecture so every workbench edit,
// Gizmo drag, mirror copy, and hardware metadata update stays deterministic and testable.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>Result of renaming a sensor channel inside <see cref="SensorRigDraft"/>.</summary>
public sealed record SensorRenameResult(bool Ok, string Message, IReadOnlyList<string> AffectedLogicalAliases);

/// <summary>
/// Immutable-step editor state for <see cref="VehicleRig"/> with bounded Undo/Redo history (cap 64),
/// drag grouping, symmetric mirroring, unit helpers, and Python constant code generation.
/// </summary>
public sealed class SensorRigDraft
{
    public const int MaxHistory = 64;

    private readonly List<VehicleRig> _undo = [];
    private readonly List<VehicleRig> _redo = [];
    private VehicleRig? _groupBase;
    private bool _groupDirty;

    public VehicleRig Current { get; private set; }

    public bool IsDirty { get; private set; }

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public int UndoCount => _undo.Count;

    public int RedoCount => _redo.Count;

    public SensorRigDraft(VehicleRig initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        Current = CloneRig(initial);
    }

    // ---------- lifecycle & history ----------

    /// <summary>Replaces the active rig and clears undo/redo history (e.g. loading a file or preset).</summary>
    public void Replace(VehicleRig rig, bool markDirty = false)
    {
        ArgumentNullException.ThrowIfNull(rig);
        _undo.Clear();
        _redo.Clear();
        _groupBase = null;
        _groupDirty = false;
        Current = CloneRig(rig);
        IsDirty = markDirty;
    }

    public void MarkSaved() => IsDirty = false;

    /// <summary>Starts coalescing consecutive mutations (e.g. a Gizmo drag) into one undo entry.</summary>
    public void BeginGroup()
    {
        if (_groupBase is null)
        {
            _groupBase = CloneRig(Current);
            _groupDirty = false;
        }
    }

    /// <summary>Commits the grouped mutation as a single undo step if anything changed.</summary>
    public void EndGroup()
    {
        if (_groupBase is null)
        {
            return;
        }
        var baseRig = _groupBase;
        var changed = _groupDirty;
        _groupBase = null;
        _groupDirty = false;
        if (changed)
        {
            PushUndo(baseRig);
            _redo.Clear();
            IsDirty = true;
        }
    }

    public bool Undo()
    {
        EndGroup();
        if (_undo.Count == 0)
        {
            return false;
        }
        var prev = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(CloneRig(Current));
        TrimCap(_redo);
        Current = prev;
        IsDirty = true;
        return true;
    }

    public bool Redo()
    {
        EndGroup();
        if (_redo.Count == 0)
        {
            return false;
        }
        var next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        PushUndo(CloneRig(Current));
        Current = next;
        IsDirty = true;
        return true;
    }

    public IEnumerable<string> Validate() => Current.Validate();

    private void Commit(VehicleRig next)
    {
        var cloned = CloneRig(next);
        if (_groupBase is not null)
        {
            Current = cloned;
            _groupDirty = true;
            IsDirty = true;
            return;
        }
        PushUndo(CloneRig(Current));
        _redo.Clear();
        Current = cloned;
        IsDirty = true;
    }

    private void PushUndo(VehicleRig snapshot)
    {
        _undo.Add(snapshot);
        TrimCap(_undo);
    }

    private static void TrimCap(List<VehicleRig> stack)
    {
        if (stack.Count > MaxHistory)
        {
            stack.RemoveRange(0, stack.Count - MaxHistory);
        }
    }

    // ---------- metadata & collision pack ----------

    public void SetMeta(string? id = null, string? name = null, string? description = null, bool clearDescription = false)
    {
        var nextId = id ?? Current.Id;
        var nextName = name ?? Current.Name;
        var nextDesc = clearDescription ? null : (description ?? Current.Description);
        if (nextId == Current.Id && nextName == Current.Name && nextDesc == Current.Description)
        {
            return;
        }
        Commit(Current with { Id = nextId, Name = nextName, Description = nextDesc });
    }

    public void SetCollisionPack(string? packIdOrPath)
    {
        var normalized = string.IsNullOrWhiteSpace(packIdOrPath) ? null : packIdOrPath.Trim();
        if (normalized == Current.CollisionPack)
        {
            return;
        }
        Commit(Current with { CollisionPack = normalized });
    }

    // ---------- sensor CRUD ----------

    public SensorChannel? FindSensor(string channelId)
        => Current.Sensors.FirstOrDefault(s => string.Equals(s.Id, channelId, StringComparison.Ordinal));

    /// <summary>Adds a sensor channel, guaranteeing a unique id; returns the assigned id.</summary>
    public string AddSensor(SensorChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var existing = new HashSet<string>(Current.Sensors.Select(s => s.Id), StringComparer.Ordinal);
        var baseId = string.IsNullOrWhiteSpace(channel.Id) ? DefaultIdForType(channel.Type) : channel.Id.Trim();
        var uniqueId = EnsureUniqueId(baseId, existing);
        var sensors = Current.Sensors.Select(CloneChannel).ToList();
        sensors.Add(CloneChannel(channel) with { Id = uniqueId });
        Commit(Current with { Sensors = sensors });
        return uniqueId;
    }

    public bool RemoveSensor(string channelId)
    {
        var idx = Current.Sensors.FindIndex(s => string.Equals(s.Id, channelId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return false;
        }
        var sensors = Current.Sensors.Select(CloneChannel).ToList();
        sensors.RemoveAt(idx);
        Commit(Current with { Sensors = sensors });
        return true;
    }

    public bool UpdateSensor(string channelId, SensorChannel updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var idx = Current.Sensors.FindIndex(s => string.Equals(s.Id, channelId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return false;
        }
        var existing = Current.Sensors[idx];
        var nextId = string.IsNullOrWhiteSpace(updated.Id) ? existing.Id : updated.Id.Trim();
        if (!string.Equals(nextId, channelId, StringComparison.Ordinal))
        {
            var others = new HashSet<string>(
                Current.Sensors.Where((_, i) => i != idx).Select(s => s.Id),
                StringComparer.Ordinal);
            nextId = EnsureUniqueId(nextId, others);
        }
        var sensors = Current.Sensors.Select(CloneChannel).ToList();
        sensors[idx] = CloneChannel(updated) with { Id = nextId };
        Commit(Current with { Sensors = sensors });
        return true;
    }

    public bool SetSensorEnabled(string channelId, bool enabled)
    {
        var existing = FindSensor(channelId);
        if (existing is null)
        {
            return false;
        }
        var nextDisabled = !enabled;
        if (existing.Disabled == nextDisabled)
        {
            return true;
        }
        return UpdateSensor(channelId, existing with { Disabled = nextDisabled });
    }

    /// <summary>
    /// Renames a sensor channel while enforcing uniqueness. When <paramref name="updateLogicalRefs"/> is true,
    /// matching entries in <see cref="VehicleRig.Logical"/> are updated atomically; otherwise affected aliases
    /// are returned in the warning message.
    /// </summary>
    public SensorRenameResult RenameSensor(string oldId, string newId, bool updateLogicalRefs = true)
    {
        var idx = Current.Sensors.FindIndex(s => string.Equals(s.Id, oldId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return new SensorRenameResult(false, $"未找到传感器 '{oldId}'。", []);
        }
        var trimmed = (newId ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new SensorRenameResult(false, "传感器 ID 不能为空。", []);
        }
        if (string.Equals(oldId, trimmed, StringComparison.Ordinal))
        {
            return new SensorRenameResult(true, "", []);
        }
        if (Current.Sensors.Any(s => string.Equals(s.Id, trimmed, StringComparison.Ordinal)))
        {
            return new SensorRenameResult(false, $"传感器 ID '{trimmed}' 已存在。", []);
        }

        var sensors = Current.Sensors.Select(CloneChannel).ToList();
        sensors[idx] = sensors[idx] with { Id = trimmed };

        var affected = new List<string>();
        Dictionary<string, LogicalSensorMap>? nextLogical = null;
        if (Current.Logical is not null)
        {
            nextLogical = new Dictionary<string, LogicalSensorMap>(StringComparer.Ordinal);
            foreach (var (alias, map) in Current.Logical)
            {
                var singleHit = string.Equals(map.Channel, oldId, StringComparison.Ordinal);
                var listHit = map.Channels is not null
                    && map.Channels.Any(c => string.Equals(c, oldId, StringComparison.Ordinal));
                if (singleHit || listHit)
                {
                    affected.Add(alias);
                    if (updateLogicalRefs)
                    {
                        nextLogical[alias] = new LogicalSensorMap
                        {
                            Channel = singleHit ? trimmed : map.Channel,
                            Channels = map.Channels is null
                                ? null
                                : map.Channels.Select(c => string.Equals(c, oldId, StringComparison.Ordinal) ? trimmed : c).ToList(),
                            Reducer = map.Reducer,
                            Virtual = map.Virtual,
                            IsNull = map.IsNull,
                        };
                        continue;
                    }
                }
                nextLogical[alias] = CloneLogicalMap(map);
            }
        }

        Commit(Current with { Sensors = sensors, Logical = nextLogical });
        if (!updateLogicalRefs && affected.Count > 0)
        {
            return new SensorRenameResult(
                true,
                $"已重命名为 '{trimmed}'，但以下逻辑别名仍引用旧 ID '{oldId}'：{string.Join(", ", affected)}。",
                affected);
        }
        if (affected.Count > 0)
        {
            return new SensorRenameResult(
                true,
                $"已重命名为 '{trimmed}'，并同步更新逻辑别名：{string.Join(", ", affected)}。",
                affected);
        }
        return new SensorRenameResult(true, "", []);
    }

    /// <summary>
    /// Copies <paramref name="channelId"/> across the vehicle longitudinal axis (lateral = -lateral,
    /// yaw = NormAngle(-yaw)) and assigns a guaranteed-unique symmetric id.
    /// </summary>
    public string? MirrorSensor(string channelId)
    {
        var source = FindSensor(channelId);
        if (source is null)
        {
            return null;
        }
        var existing = new HashSet<string>(Current.Sensors.Select(s => s.Id), StringComparer.Ordinal);
        var mirrorId = DeriveMirrorId(source.Id, existing);
        var mirrorLabel = DeriveMirrorLabel(source.Label);
        var mirrored = CloneChannel(source) with
        {
            Id = mirrorId,
            Label = mirrorLabel,
            Lateral = NormalizeZero(-source.Lateral),
            Angle = NormalizeZero(NormAngle(-source.Angle)),
        };
        var sensors = Current.Sensors.Select(CloneChannel).ToList();
        var srcIdx = Current.Sensors.FindIndex(s => string.Equals(s.Id, channelId, StringComparison.Ordinal));
        if (srcIdx >= 0 && srcIdx + 1 < sensors.Count)
        {
            sensors.Insert(srcIdx + 1, mirrored);
        }
        else
        {
            sensors.Add(mirrored);
        }
        Commit(Current with { Sensors = sensors });
        return mirrorId;
    }

    // ---------- camera, logical & hardware ----------

    public void SetCamera(VehicleRigCamera? camera)
    {
        Commit(Current with { Camera = camera is null ? null : CloneCamera(camera) });
    }

    public void SetCameraEnabled(bool enabled)
    {
        if (Current.Camera is { } cam)
        {
            if (cam.Enabled == enabled)
            {
                return;
            }
            Commit(Current with { Camera = CloneCamera(cam) with { Enabled = enabled } });
            return;
        }
        if (!enabled)
        {
            return;
        }
        Commit(Current with
        {
            Camera = new VehicleRigCamera
            {
                Enabled = true,
                Preset = CameraPresets.MbriYolo8,
                MountForward = 0.09,
                MountLateral = 0.0,
                MountHeight = 0.12,
                MountYaw = 0.0,
                MountPitch = -0.15,
                FovDeg = 90,
                MaxRange = 2.6,
                FrameWidth = 320,
                FrameHeight = 240,
                Fps = 8,
                LatencyTicks = 2,
                MaxAgeMs = 500,
                DetectOpponent = false,
                IncludeOffPlatformBlocks = false,
            },
        });
    }

    public void SetLogical(string alias, LogicalSensorMap? map)
    {
        var key = (alias ?? "").Trim();
        if (key.Length == 0)
        {
            return;
        }
        var logical = Current.Logical is null
            ? new Dictionary<string, LogicalSensorMap>(StringComparer.Ordinal)
            : Current.Logical.ToDictionary(kv => kv.Key, kv => CloneLogicalMap(kv.Value), StringComparer.Ordinal);
        if (map is null)
        {
            if (!logical.Remove(key))
            {
                return;
            }
            Commit(Current with { Logical = logical.Count > 0 ? logical : null });
            return;
        }
        logical[key] = CloneLogicalMap(map);
        Commit(Current with { Logical = logical });
    }

    public bool SetSensorHardware(string channelId, Dictionary<string, JsonElement>? hardware)
    {
        var existing = FindSensor(channelId);
        if (existing is null)
        {
            return false;
        }
        var cloned = CloneHardware(hardware);
        return UpdateSensor(channelId, existing with { Hardware = cloned });
    }

    public void SetCameraHardware(Dictionary<string, JsonElement>? hardware)
    {
        var cam = Current.Camera ?? new VehicleRigCamera { Enabled = false, Preset = CameraPresets.MbriYolo8 };
        Commit(Current with { Camera = CloneCamera(cam) with { Hardware = CloneHardware(hardware) } });
    }

    // ---------- preset & factory helpers ----------

    public static VehicleRig LoadFromPreset(
        SensorProfile profile,
        SimulatedCameraSpec? camera = null,
        string? id = null,
        string? name = null)
        => VehicleRig.FromPreset(profile, camera, id, name);

    public static VehicleRig CreateBlank(string id = "custom-rig", string name = "自定义传感器配置") => new()
    {
        Schema = VehicleRigConstants.SchemaV1,
        Id = id,
        Name = name,
        Sensors = [],
        Camera = new VehicleRigCamera
        {
            Enabled = true,
            Preset = CameraPresets.MbriYolo8,
            MountForward = 0.09,
            MountLateral = 0.0,
            MountHeight = 0.12,
            MountYaw = 0.0,
            MountPitch = -0.15,
            FovDeg = 90,
            MaxRange = 2.6,
            FrameWidth = 320,
            FrameHeight = 240,
            Fps = 8,
            LatencyTicks = 2,
            MaxAgeMs = 500,
        },
    };

    // ---------- unit helpers ----------

    public static double MetersToMm(double meters) => meters * 1000.0;

    public static double MmToMeters(double mm) => mm / 1000.0;

    public static double RadToDeg(double radians) => radians * 180.0 / Math.PI;

    public static double DegToRad(double degrees) => degrees * Math.PI / 180.0;

    /// <summary>Wraps radians into (-π, π].</summary>
    public static double NormAngle(double rad)
    {
        if (!double.IsFinite(rad))
        {
            return 0.0;
        }
        var wrapped = rad % (2.0 * Math.PI);
        if (wrapped <= -Math.PI)
        {
            wrapped += 2.0 * Math.PI;
        }
        else if (wrapped > Math.PI)
        {
            wrapped -= 2.0 * Math.PI;
        }
        return NormalizeZero(wrapped);
    }

    // ---------- Python constant export (matching tools/rig/sim_rig.py contract) ----------

    public string GeneratePythonConstants()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Generated from vehicle-rig-v1 manifest — keep aligned with obs.rawSensors & obs.cameraMount.");
        sb.Append("RIG_ID = ").AppendLine(PyQuote(Current.Id));
        sb.AppendLine();

        sb.Append("SENSOR_IDS = (");
        if (Current.Sensors.Count > 0)
        {
            sb.AppendLine();
            foreach (var ch in Current.Sensors)
            {
                sb.Append("    ").Append(PyQuote(ch.Id)).AppendLine(",");
            }
        }
        sb.AppendLine(")");
        sb.AppendLine();

        sb.AppendLine("class Sensors:");
        if (Current.Sensors.Count == 0)
        {
            sb.AppendLine("    pass");
        }
        else
        {
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ch in Current.Sensors)
            {
                var baseName = ToPythonConstName(ch.Id);
                var name = baseName;
                var suffix = 2;
                while (!usedNames.Add(name))
                {
                    name = $"{baseName}_{suffix++}";
                }
                sb.Append("    ").Append(name).Append(" = ").AppendLine(PyQuote(ch.Id));
            }
        }
        sb.AppendLine();

        sb.AppendLine("SENSOR_HARDWARE = {");
        foreach (var ch in Current.Sensors)
        {
            if (ch.Hardware is null || ch.Hardware.Count == 0)
            {
                continue;
            }
            sb.Append("    ").Append(PyQuote(ch.Id)).Append(": ").Append(FormatPyDict(ch.Hardware)).AppendLine(",");
        }
        sb.AppendLine("}");
        sb.AppendLine();

        if (Current.Camera is { Enabled: true } cam)
        {
            var spec = cam.ToCameraSpec();
            var fovDeg = spec.FovDeg ?? 90.0;
            var maxRange = spec.MaxRange ?? 2.6;
            var frameW = spec.FrameWidth ?? 320;
            var frameH = spec.FrameHeight ?? 240;
            sb.AppendLine("CAMERA_MOUNT = {");
            sb.Append("    \"preset\": ").Append(PyQuote(cam.Preset)).AppendLine(",");
            sb.Append("    \"enabled\": True,").AppendLine();
            sb.Append("    \"mountForward\": ").Append(FormatPyFloat(spec.MountForward ?? 0.0)).AppendLine(",");
            sb.Append("    \"mountLateral\": ").Append(FormatPyFloat(spec.MountLateral ?? 0.0)).AppendLine(",");
            sb.Append("    \"mountHeight\": ").Append(FormatPyFloat(spec.MountHeight ?? 0.12)).AppendLine(",");
            sb.Append("    \"mountYaw\": ").Append(FormatPyFloat(spec.MountYaw ?? 0.0)).AppendLine(",");
            sb.Append("    \"mountPitch\": ").Append(FormatPyFloat(spec.MountPitch ?? 0.0)).AppendLine(",");
            sb.Append("    \"fovDeg\": ").Append(FormatPyFloat(fovDeg)).AppendLine(",");
            sb.Append("    \"maxRange\": ").Append(FormatPyFloat(maxRange)).AppendLine(",");
            sb.Append("    \"frameWidth\": ").Append(frameW.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("    \"frameHeight\": ").Append(frameH.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            if (cam.Hardware is { Count: > 0 } camHw)
            {
                sb.Append("    \"hardware\": ").Append(FormatPyDict(camHw)).AppendLine(",");
            }
            sb.AppendLine("}");
        }
        else
        {
            sb.AppendLine("CAMERA_MOUNT = None");
        }

        return sb.ToString();
    }

    // ---------- mirror & id helpers ----------

    public static string DeriveMirrorId(string id, IReadOnlySet<string> existing)
    {
        var candidate = MirrorIdToken(id);
        if (string.Equals(candidate, id, StringComparison.Ordinal))
        {
            candidate = $"{id}_mirror";
        }
        return EnsureUniqueId(candidate, existing);
    }

    private static string MirrorIdToken(string id)
    {
        // Word replacements preserving common case patterns.
        var replaced = ReplaceCaseSensitive(id, "left", "right");
        if (replaced != id) return replaced;
        replaced = ReplaceCaseSensitive(id, "right", "left");
        if (replaced != id) return replaced;
        replaced = ReplaceCaseSensitive(id, "Left", "Right");
        if (replaced != id) return replaced;
        replaced = ReplaceCaseSensitive(id, "Right", "Left");
        if (replaced != id) return replaced;
        replaced = ReplaceCaseSensitive(id, "LEFT", "RIGHT");
        if (replaced != id) return replaced;
        replaced = ReplaceCaseSensitive(id, "RIGHT", "LEFT");
        if (replaced != id) return replaced;

        // Suffix / token _l <-> _r and _L <-> _R.
        if (id.EndsWith("_l", StringComparison.Ordinal)) return id[..^2] + "_r";
        if (id.EndsWith("_r", StringComparison.Ordinal)) return id[..^2] + "_l";
        if (id.EndsWith("_L", StringComparison.Ordinal)) return id[..^2] + "_R";
        if (id.EndsWith("_R", StringComparison.Ordinal)) return id[..^2] + "_L";
        if (id.Contains("_l_", StringComparison.Ordinal)) return id.Replace("_l_", "_r_", StringComparison.Ordinal);
        if (id.Contains("_r_", StringComparison.Ordinal)) return id.Replace("_r_", "_l_", StringComparison.Ordinal);

        // Compact legacy aliases: LF<->RF, LB<->RB, FL<->FR, BL<->BR, uL<->uR, gL<->gR.
        if (id.Contains("LF", StringComparison.Ordinal)) return id.Replace("LF", "RF", StringComparison.Ordinal);
        if (id.Contains("RF", StringComparison.Ordinal)) return id.Replace("RF", "LF", StringComparison.Ordinal);
        if (id.Contains("LB", StringComparison.Ordinal)) return id.Replace("LB", "RB", StringComparison.Ordinal);
        if (id.Contains("RB", StringComparison.Ordinal)) return id.Replace("RB", "LB", StringComparison.Ordinal);
        if (id.Contains("FL", StringComparison.Ordinal)) return id.Replace("FL", "FR", StringComparison.Ordinal);
        if (id.Contains("FR", StringComparison.Ordinal)) return id.Replace("FR", "FL", StringComparison.Ordinal);
        if (id.Contains("BL", StringComparison.Ordinal)) return id.Replace("BL", "BR", StringComparison.Ordinal);
        if (id.Contains("BR", StringComparison.Ordinal)) return id.Replace("BR", "BL", StringComparison.Ordinal);
        if (id.Length >= 2 && id[^1] == 'L' && char.IsLower(id[^2])) return id[..^1] + 'R';
        if (id.Length >= 2 && id[^1] == 'R' && char.IsLower(id[^2])) return id[..^1] + 'L';

        return $"{id}_mirror";
    }

    private static string? DeriveMirrorLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }
        if (label.Contains('左', StringComparison.Ordinal))
        {
            return label.Replace('左', '右');
        }
        if (label.Contains('右', StringComparison.Ordinal))
        {
            return label.Replace('右', '左');
        }
        if (label.EndsWith("·L", StringComparison.Ordinal)) return label[..^1] + "R";
        if (label.EndsWith("·R", StringComparison.Ordinal)) return label[..^1] + "L";
        return $"{label} (镜像)";
    }

    private static string ReplaceCaseSensitive(string input, string from, string to)
        => input.Contains(from, StringComparison.Ordinal)
            ? input.Replace(from, to, StringComparison.Ordinal)
            : input;

    private static string EnsureUniqueId(string candidate, IReadOnlySet<string> existing)
    {
        if (!existing.Contains(candidate))
        {
            return candidate;
        }
        var n = 2;
        while (existing.Contains($"{candidate}_{n}"))
        {
            n++;
        }
        return $"{candidate}_{n}";
    }

    private static string DefaultIdForType(SensorType type) => type switch
    {
        SensorType.Gray => "gray",
        SensorType.IrGround => "ir_ground",
        SensorType.IrEdge => "ir_edge",
        SensorType.Digital => "digital_ir",
        _ => "ir_dist",
    };

    private static double NormalizeZero(double value) => Math.Abs(value) < 1e-12 ? 0.0 : value;

    private static string ToPythonConstName(string id)
    {
        var raw = Regex.Replace(id, @"[^A-Za-z0-9]+", "_").Trim('_').ToUpperInvariant();
        if (raw.Length == 0)
        {
            return "SENSOR";
        }
        return char.IsDigit(raw[0]) ? "S_" + raw : raw;
    }

    private static string PyQuote(string value) => JsonSerializer.Serialize(value);

    private static string FormatPyFloat(double value)
    {
        if (!double.IsFinite(value))
        {
            return "0.0";
        }
        var rounded = NormalizeZero(Math.Round(value, 6));
        var text = rounded.ToString("0.######", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('e') || text.Contains('E') ? text : text + ".0";
    }

    private static string FormatPyDict(IReadOnlyDictionary<string, JsonElement> dict)
    {
        var entries = dict
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{PyQuote(kv.Key)}: {FormatPyJson(kv.Value)}");
        return "{" + string.Join(", ", entries) + "}";
    }

    private static string FormatPyJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => PyQuote(element.GetString() ?? ""),
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Null or JsonValueKind.Undefined => "None",
        JsonValueKind.Array => "[" + string.Join(", ", element.EnumerateArray().Select(FormatPyJson)) + "]",
        JsonValueKind.Object => "{" + string.Join(", ", element.EnumerateObject().Select(p => $"{PyQuote(p.Name)}: {FormatPyJson(p.Value)}")) + "}",
        _ => "None",
    };

    // ---------- deep cloning ----------

    private static VehicleRig CloneRig(VehicleRig rig) => rig with
    {
        Sensors = rig.Sensors.Select(CloneChannel).ToList(),
        Camera = rig.Camera is null ? null : CloneCamera(rig.Camera),
        Logical = rig.Logical is null
            ? null
            : rig.Logical.ToDictionary(kv => kv.Key, kv => CloneLogicalMap(kv.Value), StringComparer.Ordinal),
    };

    private static SensorChannel CloneChannel(SensorChannel ch) => ch with
    {
        Hardware = CloneHardware(ch.Hardware),
    };

    private static VehicleRigCamera CloneCamera(VehicleRigCamera cam) => cam with
    {
        Hardware = CloneHardware(cam.Hardware),
    };

    private static LogicalSensorMap CloneLogicalMap(LogicalSensorMap map) => new()
    {
        Channel = map.Channel,
        Channels = map.Channels is null ? null : new List<string>(map.Channels),
        Reducer = map.Reducer,
        Virtual = map.Virtual,
        IsNull = map.IsNull,
    };

    private static Dictionary<string, JsonElement>? CloneHardware(IReadOnlyDictionary<string, JsonElement>? hardware)
    {
        if (hardware is null || hardware.Count == 0)
        {
            return null;
        }
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in hardware)
        {
            var key = k?.Trim() ?? "";
            if (key.Length == 0)
            {
                continue;
            }
            copy[key] = v.Clone();
        }
        return copy.Count > 0 ? copy : null;
    }
}
