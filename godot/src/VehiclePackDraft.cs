// 纯逻辑车型碰撞包编辑草稿（无 Godot 依赖，链接进 Sim.Tests 回归）。
// 编辑态保留原始 ParsedStl 与无损 HullTransform，拖拽/旋转/撤销重做零累计浮点误差；
// 仅在保存/应用时经 BakeHulls() + VehiclePackHost.BakeAndSavePack 烘焙回二进制 STL 并重算 footprint2d。

using Sim.Protocol;

namespace Sim.GodotShell;

public enum PackClearanceSeverity
{
    Ok,
    Warning,
    Error,
}

public sealed record PackHullState(
    CollisionHullSpec Spec,
    ParsedStl OriginalStl,
    HullTransform Transform);

public sealed class VehiclePackDraft
{
    public const int MaxHistory = 64;

    private sealed record SnapshotState(
        VehicleCollisionPackManifest Manifest,
        IReadOnlyList<PackHullState> Hulls);

    private readonly List<SnapshotState> _undoStack = [];
    private readonly List<SnapshotState> _redoStack = [];
    private SnapshotState _current;
    private SnapshotState _baseline;
    private SnapshotState? _groupStart;
    private bool _groupActive;

    public VehiclePackDraft(
        VehicleCollisionPackManifest manifest,
        IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> hulls,
        string? sourceVisualGlbAbsolutePath = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(hulls);
        SourceVisualGlbAbsolutePath = sourceVisualGlbAbsolutePath;
        _current = BuildState(manifest, hulls);
        _baseline = _current;
    }

    public string? SourceVisualGlbAbsolutePath { get; }

    public VehicleCollisionPackManifest Manifest => _current.Manifest;

    public IReadOnlyList<PackHullState> Hulls => _current.Hulls;

    public IReadOnlyList<WheelSpec> Wheels => _current.Manifest.Wheels;

    public BallastSpec Ballast => _current.Manifest.Ballast;

    public bool IsDirty { get; private set; }

    public bool CanUndo => _undoStack.Count > 0;

    public bool CanRedo => _redoStack.Count > 0;

    public int UndoCount => _undoStack.Count;

    public int RedoCount => _redoStack.Count;

    public double ComputeAxleHeight() => _current.Manifest.ComputeAxleHeight();

    public double MinClearanceMeters
    {
        get
        {
            var effective = GetAllEffectiveStls();
            return Footprint2DCalculator.ComputeClearance(effective, _current.Manifest.Wheels);
        }
    }

    public PackClearanceSeverity ClearanceSeverity
    {
        get
        {
            var c = MinClearanceMeters;
            if (c < VehicleCollisionPackConstants.MinAllowedClearanceMeters)
            {
                return PackClearanceSeverity.Error;
            }
            if (c < VehicleCollisionPackConstants.RecommendedMinClearanceMeters)
            {
                return PackClearanceSeverity.Warning;
            }
            return PackClearanceSeverity.Ok;
        }
    }

    public string ClearanceText
    {
        get
        {
            var mm = MinClearanceMeters * 1000.0;
            return ClearanceSeverity switch
            {
                PackClearanceSeverity.Error => $"最低离地间隙 {mm:+0.0;-0.0;0.0} mm（严重穿地，禁止保存）",
                PackClearanceSeverity.Warning => $"最低离地间隙 {mm:+0.0;-0.0;0.0} mm（托底风险警告）",
                _ => $"最低离地间隙 {mm:+0.0;-0.0;0.0} mm（正常）",
            };
        }
    }

    public Footprint2DSpec RecomputedFootprint2d => Footprint2DCalculator.Recompute(BakeHulls(), _current.Manifest.Wheels);

    public ParsedStl GetEffectiveStl(int index)
    {
        var hull = _current.Hulls[index];
        return BinaryStlWriter.Transform(hull.OriginalStl, hull.Transform);
    }

    public IReadOnlyList<ParsedStl> GetAllEffectiveStls()
    {
        var list = new List<ParsedStl>(_current.Hulls.Count);
        foreach (var hull in _current.Hulls)
        {
            list.Add(BinaryStlWriter.Transform(hull.OriginalStl, hull.Transform));
        }
        return list;
    }

    public IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> BakeHulls()
    {
        var list = new List<(CollisionHullSpec, ParsedStl)>(_current.Hulls.Count);
        foreach (var hull in _current.Hulls)
        {
            list.Add((CloneHullSpec(hull.Spec), BinaryStlWriter.Transform(hull.OriginalStl, hull.Transform)));
        }
        return list;
    }

    // ---------- history grouping ----------

    public void BeginGroup()
    {
        if (_groupActive)
        {
            return;
        }
        _groupActive = true;
        _groupStart = _current;
    }

    public void EndGroup()
    {
        if (!_groupActive)
        {
            return;
        }
        _groupActive = false;
        if (_groupStart is not null && !ReferenceEquals(_groupStart, _current))
        {
            PushUndo(_groupStart);
        }
        _groupStart = null;
    }

    public bool Undo()
    {
        EndGroup();
        if (_undoStack.Count == 0)
        {
            return false;
        }
        _redoStack.Add(_current);
        _current = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        IsDirty = true;
        return true;
    }

    public bool Redo()
    {
        EndGroup();
        if (_redoStack.Count == 0)
        {
            return false;
        }
        _undoStack.Add(_current);
        _current = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        IsDirty = true;
        return true;
    }

    public void MarkSaved() => IsDirty = false;

    public void ReplaceBaseline(
        VehicleCollisionPackManifest manifest,
        IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> hulls)
    {
        EndGroup();
        _undoStack.Clear();
        _redoStack.Clear();
        _current = BuildState(manifest, hulls);
        _baseline = _current;
        IsDirty = false;
    }

    // ---------- mutations ----------

    public void SetPackMeta(string? id = null, string? name = null, string? description = null)
    {
        var m = _current.Manifest;
        var next = m with
        {
            Id = id ?? m.Id,
            Name = name ?? m.Name,
            Description = description ?? m.Description,
        };
        Commit(new SnapshotState(next, _current.Hulls));
    }

    public void SetHullTransform(int index, HullTransform transform)
    {
        if (index < 0 || index >= _current.Hulls.Count)
        {
            return;
        }
        var clamped = new HullTransform(
            transform.Dx,
            transform.Dy,
            transform.Dz,
            transform.RxDeg,
            transform.RyDeg,
            transform.RzDeg,
            Math.Clamp(transform.Sx, HullTransform.MinScale, HullTransform.MaxScale),
            Math.Clamp(transform.Sy, HullTransform.MinScale, HullTransform.MaxScale),
            Math.Clamp(transform.Sz, HullTransform.MinScale, HullTransform.MaxScale));
        var hulls = _current.Hulls.ToList();
        hulls[index] = hulls[index] with { Transform = clamped };
        Commit(new SnapshotState(_current.Manifest, hulls));
    }

    public void NudgeHull(int index, double dx, double dy, double dz)
    {
        if (index < 0 || index >= _current.Hulls.Count)
        {
            return;
        }
        var t = _current.Hulls[index].Transform;
        SetHullTransform(index, t with { Dx = t.Dx + dx, Dy = t.Dy + dy, Dz = t.Dz + dz });
    }

    public void ResetHullTransform(int index)
    {
        if (index < 0 || index >= _current.Hulls.Count)
        {
            return;
        }
        SetHullTransform(index, HullTransform.Identity);
    }

    public void SetHullMeta(int index, string? role = null, double? massFraction = null, double[]? friction = null, bool clearFriction = false)
    {
        if (index < 0 || index >= _current.Hulls.Count)
        {
            return;
        }
        var hulls = _current.Hulls.ToList();
        var spec = hulls[index].Spec;
        var nextFriction = clearFriction
            ? null
            : (friction is null ? (spec.Friction is null ? null : (double[])spec.Friction.Clone()) : (double[])friction.Clone());
        var nextSpec = spec with
        {
            Role = role ?? spec.Role,
            MassFraction = massFraction is { } mf ? Math.Max(0.0001, mf) : spec.MassFraction,
            Friction = nextFriction,
        };
        hulls[index] = hulls[index] with { Spec = nextSpec };
        var nextManifest = _current.Manifest with { Hulls = hulls.Select(h => CloneHullSpec(h.Spec)).ToList() };
        Commit(new SnapshotState(nextManifest, hulls));
    }

    public void SetWheel(string name, WheelSpec updated, bool mirrorPair = false)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var idx = _current.Manifest.Wheels.FindIndex(w => string.Equals(w.Name, name, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }
        var wheels = _current.Manifest.Wheels.ToList();
        var normalized = updated with { Name = name };
        wheels[idx] = normalized;

        if (mirrorPair)
        {
            var pairName = PairedWheelName(name);
            var pairIdx = pairName is null
                ? -1
                : wheels.FindIndex(w => string.Equals(w.Name, pairName, StringComparison.Ordinal));
            if (pairIdx >= 0)
            {
                wheels[pairIdx] = new WheelSpec
                {
                    Name = pairName!,
                    X = normalized.X,
                    Y = -normalized.Y,
                    Z = normalized.Z,
                    Radius = normalized.Radius,
                    HalfWidth = normalized.HalfWidth,
                    Mass = normalized.Mass,
                };
            }
        }

        Commit(new SnapshotState(_current.Manifest with { Wheels = wheels }, _current.Hulls));
    }

    public void ResetWheel(string name, bool mirrorPair = false)
    {
        var baseWheel = _baseline.Manifest.Wheels.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.Ordinal));
        if (baseWheel is not null)
        {
            SetWheel(name, baseWheel, mirrorPair);
        }
    }

    public void SetBallast(BallastSpec ballast)
    {
        ArgumentNullException.ThrowIfNull(ballast);
        var cloned = new BallastSpec
        {
            X = ballast.X,
            Y = ballast.Y,
            Z = ballast.Z,
            HalfSize = (double[])ballast.HalfSize.Clone(),
            Mass = ballast.Mass,
        };
        Commit(new SnapshotState(_current.Manifest with { Ballast = cloned }, _current.Hulls));
    }

    public void ResetBallast() => SetBallast(_baseline.Manifest.Ballast);

    public void ResetAll()
    {
        Commit(_baseline);
    }

    public static string? PairedWheelName(string name) => name switch
    {
        "front_left" => "front_right",
        "front_right" => "front_left",
        "rear_left" => "rear_right",
        "rear_right" => "rear_left",
        _ => null,
    };

    // ---------- internals ----------

    private void Commit(SnapshotState next)
    {
        if (!_groupActive)
        {
            PushUndo(_current);
        }
        _current = next;
        IsDirty = true;
    }

    private void PushUndo(SnapshotState state)
    {
        _undoStack.Add(state);
        if (_undoStack.Count > MaxHistory)
        {
            _undoStack.RemoveAt(0);
        }
        _redoStack.Clear();
    }

    private static SnapshotState BuildState(
        VehicleCollisionPackManifest manifest,
        IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> hulls)
    {
        var clonedManifest = manifest with
        {
            Hulls = manifest.Hulls.Select(CloneHullSpec).ToList(),
            Wheels = manifest.Wheels.Select(w => w with { }).ToList(),
            Ballast = new BallastSpec
            {
                X = manifest.Ballast.X,
                Y = manifest.Ballast.Y,
                Z = manifest.Ballast.Z,
                HalfSize = (double[])manifest.Ballast.HalfSize.Clone(),
                Mass = manifest.Ballast.Mass,
            },
        };
        var hullStates = hulls
            .Select(h => new PackHullState(CloneHullSpec(h.Spec), h.Stl, HullTransform.Identity))
            .ToList();
        return new SnapshotState(clonedManifest, hullStates);
    }

    private static CollisionHullSpec CloneHullSpec(CollisionHullSpec spec) => spec with
    {
        Friction = spec.Friction is null ? null : (double[])spec.Friction.Clone(),
    };
}
