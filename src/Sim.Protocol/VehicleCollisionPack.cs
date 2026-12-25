using System.Buffers.Binary;

namespace Sim.Protocol;

/// <summary>
/// vehicle-pack-v1 常量与硬上限。本文件(Sim.Protocol)严格零磁盘 IO:
/// 磁盘读取只发生在 Sim.Mujoco.VehiclePackLoader, 这里只做纯字节/纯数据校验。
/// </summary>
public static class VehicleCollisionPackConstants
{
    public const string SchemaV1 = "vehicle-pack-v1";

    /// <summary>manifest 文件名(位于 vehicles/&lt;id&gt;/ 目录内)。</summary>
    public const string ManifestFileName = "vehicle-pack.json";

    /// <summary>每车最多凸块数。</summary>
    public const int MaxHulls = 16;

    /// <summary>单个 STL 文件字节上限。</summary>
    public const int MaxStlFileBytes = 4 * 1024 * 1024;

    /// <summary>整车所有凸块三角面总数上限。</summary>
    public const int MaxTotalTriangles = 80_000;

    /// <summary>车体最低点相对最低轮底允许的最小离地间隙(m); 更低 = 穿入轮底平面, 加载期拒绝。</summary>
    public const double MinAllowedClearanceMeters = -0.005;

    /// <summary>推荐最小离地间隙(m); 低于它构建工具给出托底风险警告。</summary>
    public const double RecommendedMinClearanceMeters = 0.001;

    /// <summary>四轮槽位名(固定顺序 = MuJoCo 执行器 DOF 顺序: 前左/前右/后左/后右)。</summary>
    public static readonly string[] RequiredWheelNames =
        ["front_left", "front_right", "rear_left", "rear_right"];
}

/// <summary>一个碰撞凸块: 相对 STL 文件 + 质量占比 + 可选摩擦覆写。</summary>
public sealed record CollisionHullSpec
{
    public string Name { get; init; } = "";

    /// <summary>pack 目录内的单段二进制 STL 文件名(车体局部系: +X 前 +Y 左 +Z 上, 原点 = 轮轴面)。</summary>
    public string File { get; init; } = "";

    /// <summary>质量占比(运行时按总和归一化分配到车体质量)。</summary>
    public double MassFraction { get; init; } = 1.0;

    /// <summary>部件标签: "chassis" / "shovel" (渲染配色与 F3 线框配色用)。</summary>
    public string? Role { get; init; }

    /// <summary>可选 [slide, spin, roll] 摩擦覆写; null = 使用模型默认。</summary>
    public double[]? Friction { get; init; }
}

/// <summary>四轮槽位之一(解析圆柱, 永不做网格凸分解)。</summary>
public sealed record WheelSpec
{
    /// <summary>front_left | front_right | rear_left | rear_right。</summary>
    public string Name { get; init; } = "";

    public double X { get; init; }

    public double Y { get; init; }

    public double Z { get; init; }

    public double Radius { get; init; } = 0.0325;

    public double HalfWidth { get; init; } = 0.0145;

    public double Mass { get; init; } = 0.03;
}

/// <summary>车底配重(无碰撞辅助 geom, 只用来拉低质心)。</summary>
public sealed record BallastSpec
{
    public double X { get; init; }

    public double Y { get; init; }

    public double Z { get; init; }

    public double[] HalfSize { get; init; } = [0.06, 0.08, 0.0015];

    public double Mass { get; init; } = 0.9;
}

/// <summary>可选电机覆写; 缺省沿用 2342 真值。</summary>
public sealed record MotorSpec
{
    /// <summary>堵转扭矩 N·m。</summary>
    public double StallTorque { get; init; }

    /// <summary>空载角速度 rad/s。</summary>
    public double NoLoadSpeed { get; init; }
}

/// <summary>Legacy 2D 后端用的二维投影包络。</summary>
public sealed record Footprint2DSpec
{
    public double Length { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public double FrontExtent { get; init; }

    public double RearExtent { get; init; }

    public double SideExtent { get; init; }

    public double CollisionRadius { get; init; }

    public double ShovelLength { get; init; }

    public double ShovelWidth { get; init; }

    public double ShovelHeight { get; init; }

    public double WheelBase { get; init; }

    public double TrackWidth { get; init; }
}

/// <summary>只读的传感器安装位置参考(不覆盖 VehicleProfile.Sensors)。</summary>
public sealed record SensorMountHintSpec
{
    public string Id { get; init; } = "";

    public double Forward { get; init; }

    public double Lateral { get; init; }

    public double? Height { get; init; }

    public double? Angle { get; init; }

    public string? Note { get; init; }
}

/// <summary>vehicle-pack-v1 清单(vehicle-pack.json)。</summary>
public sealed record VehicleCollisionPackManifest
{
    public string Schema { get; init; } = VehicleCollisionPackConstants.SchemaV1;

    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    public string? Description { get; init; }

    public string? Source { get; init; }

    public List<CollisionHullSpec> Hulls { get; init; } = [];

    public List<WheelSpec> Wheels { get; init; } = [];

    public BallastSpec Ballast { get; init; } = new();

    public Footprint2DSpec Footprint2d { get; init; } = new();

    public double? DefaultMass { get; init; }

    public MotorSpec? Motor { get; init; }

    public string? VisualGlb { get; init; }

    public List<SensorMountHintSpec>? SensorMountsHint { get; init; }

    /// <summary>最低轮底 Z(车体局部系)。</summary>
    public double ComputeWheelBottomZ() => Wheels.Min(w => w.Z - w.Radius);

    /// <summary>车体原点相对最低轮接地面的高度(使最低轮面精准贴地)。</summary>
    public double ComputeAxleHeight() => Wheels.Max(w => w.Radius - w.Z);

    public IEnumerable<string> Validate()
    {
        if (Schema != VehicleCollisionPackConstants.SchemaV1)
        {
            yield return $"vehicle pack: schema must be '{VehicleCollisionPackConstants.SchemaV1}', got '{Schema}'.";
        }
        if (!IsSafeId(Id))
        {
            yield return $"vehicle pack: id '{Id}' must be non-empty and only contain letters, digits, '.', '_' or '-'.";
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return $"vehicle pack '{Id}': name must not be empty.";
        }

        if (Hulls is null || Hulls.Count < 1 || Hulls.Count > VehicleCollisionPackConstants.MaxHulls)
        {
            yield return $"vehicle pack '{Id}': hulls must contain 1..{VehicleCollisionPackConstants.MaxHulls} entries.";
        }
        else
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hull in Hulls)
            {
                if (hull is null || string.IsNullOrWhiteSpace(hull.Name) || !names.Add(hull.Name))
                {
                    yield return $"vehicle pack '{Id}': hull names must be non-empty and unique.";
                    continue;
                }
                if (!IsSingleSegmentFile(hull.File, ".stl"))
                {
                    yield return $"vehicle pack '{Id}': hull '{hull.Name}' file '{hull.File}' must be a single-segment relative .stl file name.";
                }
                else if (!files.Add(hull.File))
                {
                    yield return $"vehicle pack '{Id}': hull '{hull.Name}' reuses file '{hull.File}'.";
                }
                if (!double.IsFinite(hull.MassFraction) || hull.MassFraction <= 0)
                {
                    yield return $"vehicle pack '{Id}': hull '{hull.Name}' massFraction must be a positive finite number.";
                }
                if (hull.Friction is { } friction
                    && (friction.Length != 3 || friction.Any(f => !double.IsFinite(f) || f < 0) || friction[0] <= 0))
                {
                    yield return $"vehicle pack '{Id}': hull '{hull.Name}' friction must be [slide>0, spin>=0, roll>=0].";
                }
            }
        }

        if (Wheels is null || Wheels.Count != 4)
        {
            yield return $"vehicle pack '{Id}': wheels must contain exactly 4 entries ({string.Join(", ", VehicleCollisionPackConstants.RequiredWheelNames)}).";
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var wheel in Wheels)
            {
                if (wheel is null
                    || !VehicleCollisionPackConstants.RequiredWheelNames.Contains(wheel.Name, StringComparer.Ordinal)
                    || !seen.Add(wheel.Name))
                {
                    yield return $"vehicle pack '{Id}': wheel names must be exactly {string.Join(", ", VehicleCollisionPackConstants.RequiredWheelNames)} without duplicates.";
                    continue;
                }
                if (!double.IsFinite(wheel.X) || !double.IsFinite(wheel.Y) || !double.IsFinite(wheel.Z))
                {
                    yield return $"vehicle pack '{Id}': wheel '{wheel.Name}' position must be finite.";
                }
                if (!double.IsFinite(wheel.Radius) || wheel.Radius < 0.01 || wheel.Radius > 0.12)
                {
                    yield return $"vehicle pack '{Id}': wheel '{wheel.Name}' radius must be in [0.01, 0.12] m.";
                }
                if (!double.IsFinite(wheel.HalfWidth) || wheel.HalfWidth < 0.004 || wheel.HalfWidth > 0.05)
                {
                    yield return $"vehicle pack '{Id}': wheel '{wheel.Name}' halfWidth must be in [0.004, 0.05] m.";
                }
                if (!double.IsFinite(wheel.Mass) || wheel.Mass < 0.005 || wheel.Mass > 0.5)
                {
                    yield return $"vehicle pack '{Id}': wheel '{wheel.Name}' mass must be in [0.005, 0.5] kg.";
                }
            }
        }

        if (Ballast is null)
        {
            yield return $"vehicle pack '{Id}': ballast must be present.";
        }
        else
        {
            if (!double.IsFinite(Ballast.X) || !double.IsFinite(Ballast.Y) || !double.IsFinite(Ballast.Z))
            {
                yield return $"vehicle pack '{Id}': ballast position must be finite.";
            }
            if (Ballast.HalfSize is null || Ballast.HalfSize.Length != 3
                || Ballast.HalfSize.Any(v => !double.IsFinite(v) || v <= 0))
            {
                yield return $"vehicle pack '{Id}': ballast halfSize must be 3 positive finite numbers.";
            }
            if (!double.IsFinite(Ballast.Mass) || Ballast.Mass < 0 || Ballast.Mass > 5.0)
            {
                yield return $"vehicle pack '{Id}': ballast mass must be in [0, 5] kg.";
            }
        }

        if (Footprint2d is null)
        {
            yield return $"vehicle pack '{Id}': footprint2d must be present.";
        }
        else
        {
            var fp = Footprint2d;
            double[] positives =
            [
                fp.Length, fp.Width, fp.Height, fp.FrontExtent, fp.RearExtent, fp.SideExtent,
                fp.CollisionRadius, fp.ShovelWidth, fp.WheelBase, fp.TrackWidth,
            ];
            if (positives.Any(v => !double.IsFinite(v) || v <= 0)
                || !double.IsFinite(fp.ShovelLength) || fp.ShovelLength < 0
                || !double.IsFinite(fp.ShovelHeight) || fp.ShovelHeight < 0)
            {
                yield return $"vehicle pack '{Id}': footprint2d dimensions must be positive finite numbers (shovelLength/shovelHeight >= 0).";
            }
        }

        if (DefaultMass is { } mass && (!double.IsFinite(mass) || mass < 0.2 || mass > 20.0))
        {
            yield return $"vehicle pack '{Id}': defaultMass must be in [0.2, 20] kg.";
        }
        if (Motor is { } motor
            && (!double.IsFinite(motor.StallTorque) || motor.StallTorque < 0.05 || motor.StallTorque > 50.0
                || !double.IsFinite(motor.NoLoadSpeed) || motor.NoLoadSpeed < 0.5 || motor.NoLoadSpeed > 200.0))
        {
            yield return $"vehicle pack '{Id}': motor stallTorque must be in [0.05, 50] N·m and noLoadSpeed in [0.5, 200] rad/s.";
        }
        if (!string.IsNullOrEmpty(VisualGlb) && !IsSafeRelativeModelPath(VisualGlb))
        {
            yield return $"vehicle pack '{Id}': visualGlb must be a relative .glb/.gltf path inside the pack directory.";
        }
    }

    private static bool IsSafeId(string id)
        => !string.IsNullOrEmpty(id) && id.Length <= 64
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            && id != "." && id != "..";

    private static bool IsSingleSegmentFile(string? file, string extension)
        => !string.IsNullOrWhiteSpace(file)
            && file.IndexOfAny(['/', '\\', ':', '\0', '&', '"', '\'', '<', '>']) < 0
            && !file.Any(c => c < 0x20)
            && !file.Contains("..", StringComparison.Ordinal)
            && file.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeRelativeModelPath(string path)
    {
        if (path.Length > 260 || path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':')
            || path.IndexOf('\0') >= 0)
        {
            return false;
        }
        var segments = path.Split('/', '\\');
        if (segments.Any(s => s.Length == 0 || s == ".."))
        {
            return false;
        }
        return path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>STL 三角面(局部系 float32)。</summary>
public readonly record struct StlTriangle(
    float Nx, float Ny, float Nz,
    float Ax, float Ay, float Az,
    float Bx, float By, float Bz,
    float Cx, float Cy, float Cz);

/// <summary>STL 包围盒。</summary>
public readonly record struct StlBounds(float MinX, float MinY, float MinZ, float MaxX, float MaxY, float MaxZ);

/// <summary>去重后的线框边。</summary>
public readonly record struct StlEdge(float Ax, float Ay, float Az, float Bx, float By, float Bz);

/// <summary>解析后的二进制 STL。</summary>
public sealed record ParsedStl(StlTriangle[] Triangles, StlBounds Bounds);

/// <summary>
/// 零 IO 二进制 STL 读取与校验: 供 Sim.Mujoco / GodotSim / Sim.Tests 共享同一份解析器。
/// </summary>
public static class BinaryStlReader
{
    private const int HeaderBytes = 84;
    private const int RecordBytes = 50;

    /// <summary>解析并校验二进制 STL; 非法即抛 <see cref="InvalidDataException"/>。</summary>
    public static ParsedStl Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes)
        {
            throw new InvalidDataException("binary STL is shorter than the 84-byte header.");
        }
        if (bytes.Length > VehicleCollisionPackConstants.MaxStlFileBytes)
        {
            throw new InvalidDataException(
                $"binary STL exceeds the {VehicleCollisionPackConstants.MaxStlFileBytes}-byte file limit.");
        }
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        if (count == 0)
        {
            throw new InvalidDataException("binary STL contains no triangles.");
        }
        if (count > VehicleCollisionPackConstants.MaxTotalTriangles)
        {
            throw new InvalidDataException(
                $"binary STL has {count} triangles (limit {VehicleCollisionPackConstants.MaxTotalTriangles}).");
        }
        if (HeaderBytes + (long)RecordBytes * count != bytes.Length)
        {
            throw new InvalidDataException(
                $"binary STL length {bytes.Length} does not match 84 + 50 x {count} triangles.");
        }

        var triangles = new StlTriangle[count];
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        Span<float> f = stackalloc float[12];
        for (var i = 0; i < triangles.Length; i++)
        {
            var offset = HeaderBytes + i * RecordBytes;
            for (var k = 0; k < 12; k++)
            {
                var value = BitConverter.Int32BitsToSingle(
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset + k * 4, 4)));
                if (!float.IsFinite(value))
                {
                    throw new InvalidDataException($"binary STL triangle {i} contains a non-finite value.");
                }
                f[k] = value;
            }
            triangles[i] = new StlTriangle(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11]);
            for (var v = 3; v < 12; v += 3)
            {
                minX = MathF.Min(minX, f[v]);
                maxX = MathF.Max(maxX, f[v]);
                minY = MathF.Min(minY, f[v + 1]);
                maxY = MathF.Max(maxY, f[v + 1]);
                minZ = MathF.Min(minZ, f[v + 2]);
                maxZ = MathF.Max(maxZ, f[v + 2]);
            }
        }
        return new ParsedStl(triangles, new StlBounds(minX, minY, minZ, maxX, maxY, maxZ));
    }

    /// <summary>
    /// 提取线框边: 边界边 + 相邻面夹角超过 <paramref name="creaseAngleDeg"/> 的锐边,
    /// 顶点按 1e-5 m 量化去重; 超过 <paramref name="maxEdges"/> 时按边长降序截取(确定性)。
    /// </summary>
    public static List<StlEdge> ExtractWireframeEdges(ParsedStl stl, double creaseAngleDeg = 18.0, int maxEdges = 400)
    {
        ArgumentNullException.ThrowIfNull(stl);
        const float quantum = 100000f;
        var cosCrease = Math.Cos(creaseAngleDeg * Math.PI / 180.0);

        static (int, int, int) Key(float x, float y, float z)
            => ((int)MathF.Round(x * quantum), (int)MathF.Round(y * quantum), (int)MathF.Round(z * quantum));

        var edges = new Dictionary<((int, int, int), (int, int, int)), (StlEdge Edge, List<(double X, double Y, double Z)> Normals)>();

        void Add((int, int, int) ka, (int, int, int) kb, StlEdge edge, (double X, double Y, double Z) normal)
        {
            var key = Compare(ka, kb) <= 0 ? (ka, kb) : (kb, ka);
            if (!edges.TryGetValue(key, out var entry))
            {
                entry = (edge, []);
                edges[key] = entry;
            }
            entry.Normals.Add(normal);
        }

        foreach (var t in stl.Triangles)
        {
            double ux = t.Bx - t.Ax, uy = t.By - t.Ay, uz = t.Bz - t.Az;
            double vx = t.Cx - t.Ax, vy = t.Cy - t.Ay, vz = t.Cz - t.Az;
            var nx = uy * vz - uz * vy;
            var ny = uz * vx - ux * vz;
            var nz = ux * vy - uy * vx;
            var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-12)
            {
                continue;
            }
            var normal = (nx / len, ny / len, nz / len);
            var ka = Key(t.Ax, t.Ay, t.Az);
            var kb = Key(t.Bx, t.By, t.Bz);
            var kc = Key(t.Cx, t.Cy, t.Cz);
            if (ka == kb || kb == kc || ka == kc)
            {
                continue;
            }
            Add(ka, kb, new StlEdge(t.Ax, t.Ay, t.Az, t.Bx, t.By, t.Bz), normal);
            Add(kb, kc, new StlEdge(t.Bx, t.By, t.Bz, t.Cx, t.Cy, t.Cz), normal);
            Add(kc, ka, new StlEdge(t.Cx, t.Cy, t.Cz, t.Ax, t.Ay, t.Az), normal);
        }

        var kept = new List<(((int, int, int), (int, int, int)) Key, StlEdge Edge)>();
        foreach (var (key, (edge, normals)) in edges)
        {
            var sharp = normals.Count == 1;
            for (var i = 0; !sharp && i < normals.Count; i++)
            {
                for (var j = i + 1; !sharp && j < normals.Count; j++)
                {
                    var dot = normals[i].X * normals[j].X + normals[i].Y * normals[j].Y + normals[i].Z * normals[j].Z;
                    sharp = dot <= cosCrease;
                }
            }
            if (sharp)
            {
                kept.Add((key, edge));
            }
        }

        static double LengthSquared(StlEdge e)
        {
            double dx = e.Bx - e.Ax, dy = e.By - e.Ay, dz = e.Bz - e.Az;
            return dx * dx + dy * dy + dz * dz;
        }

        kept.Sort((a, b) =>
        {
            var byLength = LengthSquared(b.Edge).CompareTo(LengthSquared(a.Edge));
            if (byLength != 0)
            {
                return byLength;
            }
            var byFirst = Compare(a.Key.Item1, b.Key.Item1);
            return byFirst != 0 ? byFirst : Compare(a.Key.Item2, b.Key.Item2);
        });
        if (maxEdges > 0 && kept.Count > maxEdges)
        {
            kept.RemoveRange(maxEdges, kept.Count - maxEdges);
        }
        return kept.Select(k => k.Edge).ToList();
    }

    private static int Compare((int, int, int) a, (int, int, int) b)
    {
        var c = a.Item1.CompareTo(b.Item1);
        if (c != 0)
        {
            return c;
        }
        c = a.Item2.CompareTo(b.Item2);
        return c != 0 ? c : a.Item3.CompareTo(b.Item3);
    }
}

/// <summary>
/// 碰撞凸块无损编辑态局部变换 (绕凸块自身 AABB 中心执行 Scale -> ZYX Euler Rotate -> Translate)。
/// 仅用于编辑草稿与烘焙导出; 不修改 vehicle-pack-v1 manifest schema。
/// </summary>
public readonly record struct HullTransform(
    double Dx = 0.0,
    double Dy = 0.0,
    double Dz = 0.0,
    double RxDeg = 0.0,
    double RyDeg = 0.0,
    double RzDeg = 0.0,
    double Sx = 1.0,
    double Sy = 1.0,
    double Sz = 1.0)
{
    public const double MinScale = 0.05;
    public const double MaxScale = 5.0;

    public static HullTransform Identity { get; } = new(0, 0, 0, 0, 0, 0, 1, 1, 1);

    public bool IsIdentity
        => Math.Abs(Dx) < 1e-12
            && Math.Abs(Dy) < 1e-12
            && Math.Abs(Dz) < 1e-12
            && Math.Abs(RxDeg) < 1e-12
            && Math.Abs(RyDeg) < 1e-12
            && Math.Abs(RzDeg) < 1e-12
            && Math.Abs(Sx - 1.0) < 1e-12
            && Math.Abs(Sy - 1.0) < 1e-12
            && Math.Abs(Sz - 1.0) < 1e-12;

    public IEnumerable<string> Validate()
    {
        if (!double.IsFinite(Dx) || !double.IsFinite(Dy) || !double.IsFinite(Dz))
        {
            yield return "hull transform translation must be finite.";
        }
        if (!double.IsFinite(RxDeg) || !double.IsFinite(RyDeg) || !double.IsFinite(RzDeg))
        {
            yield return "hull transform rotation angles must be finite.";
        }
        if (!double.IsFinite(Sx) || Sx is < MinScale or > MaxScale
            || !double.IsFinite(Sy) || Sy is < MinScale or > MaxScale
            || !double.IsFinite(Sz) || Sz is < MinScale or > MaxScale)
        {
            yield return $"hull transform scale must be finite and in [{MinScale}, {MaxScale}] (positive to preserve winding).";
        }
    }
}

/// <summary>
/// 零 IO 二进制 STL 变换与写出器: 与 <see cref="BinaryStlReader"/> 共享同一布局。
/// </summary>
public static class BinaryStlWriter
{
    private const int HeaderBytes = 84;
    private const int RecordBytes = 50;

    /// <summary>
    /// 绕凸块自身 AABB 中心执行 Scale -> ZYX Euler Rotate -> Translate 并重算面法线与包围盒。
    /// <see cref="HullTransform.IsIdentity"/> 时原样返回同一实例。
    /// </summary>
    public static ParsedStl Transform(ParsedStl stl, HullTransform transform)
    {
        ArgumentNullException.ThrowIfNull(stl);
        var errors = transform.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(transform));
        }
        if (transform.IsIdentity)
        {
            return stl;
        }

        var b = stl.Bounds;
        var cx = (b.MinX + b.MaxX) * 0.5;
        var cy = (b.MinY + b.MaxY) * 0.5;
        var cz = (b.MinZ + b.MaxZ) * 0.5;

        var rx = transform.RxDeg * Math.PI / 180.0;
        var ry = transform.RyDeg * Math.PI / 180.0;
        var rz = transform.RzDeg * Math.PI / 180.0;
        double cr = Math.Cos(rx), sr = Math.Sin(rx);
        double cp = Math.Cos(ry), sp = Math.Sin(ry);
        double cyaw = Math.Cos(rz), syaw = Math.Sin(rz);

        (float X, float Y, float Z) Map(float px, float py, float pz)
        {
            var x = (px - cx) * transform.Sx;
            var y = (py - cy) * transform.Sy;
            var z = (pz - cz) * transform.Sz;

            // Rx
            var y1 = cr * y - sr * z;
            var z1 = sr * y + cr * z;
            var x1 = x;
            // Ry
            var x2 = cp * x1 + sp * z1;
            var y2 = y1;
            var z2 = -sp * x1 + cp * z1;
            // Rz
            var x3 = cyaw * x2 - syaw * y2;
            var y3 = syaw * x2 + cyaw * y2;
            var z3 = z2;

            return ((float)(x3 + cx + transform.Dx), (float)(y3 + cy + transform.Dy), (float)(z3 + cz + transform.Dz));
        }

        var tris = new StlTriangle[stl.Triangles.Length];
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;

        for (var i = 0; i < stl.Triangles.Length; i++)
        {
            var t = stl.Triangles[i];
            var a = Map(t.Ax, t.Ay, t.Az);
            var bb = Map(t.Bx, t.By, t.Bz);
            var c = Map(t.Cx, t.Cy, t.Cz);

            double ux = bb.X - a.X, uy = bb.Y - a.Y, uz = bb.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            var nx = uy * vz - uz * vy;
            var ny = uz * vx - ux * vz;
            var nz = ux * vy - uy * vx;
            var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len > 1e-12)
            {
                nx /= len;
                ny /= len;
                nz /= len;
            }
            else
            {
                nx = ny = nz = 0.0;
            }

            tris[i] = new StlTriangle((float)nx, (float)ny, (float)nz, a.X, a.Y, a.Z, bb.X, bb.Y, bb.Z, c.X, c.Y, c.Z);

            minX = MathF.Min(minX, MathF.Min(a.X, MathF.Min(bb.X, c.X)));
            maxX = MathF.Max(maxX, MathF.Max(a.X, MathF.Max(bb.X, c.X)));
            minY = MathF.Min(minY, MathF.Min(a.Y, MathF.Min(bb.Y, c.Y)));
            maxY = MathF.Max(maxY, MathF.Max(a.Y, MathF.Max(bb.Y, c.Y)));
            minZ = MathF.Min(minZ, MathF.Min(a.Z, MathF.Min(bb.Z, c.Z)));
            maxZ = MathF.Max(maxZ, MathF.Max(a.Z, MathF.Max(bb.Z, c.Z)));
        }

        return new ParsedStl(tris, new StlBounds(minX, minY, minZ, maxX, maxY, maxZ));
    }

    /// <summary>写出标准小端二进制 STL 字节 (84 字节头 + 50 × N 三角面)。</summary>
    public static byte[] Write(ParsedStl stl, string? headerText = null)
    {
        ArgumentNullException.ThrowIfNull(stl);
        if (stl.Triangles.Length == 0)
        {
            throw new ArgumentException("cannot write an empty STL (must contain at least one triangle).", nameof(stl));
        }
        if (stl.Triangles.Length > VehicleCollisionPackConstants.MaxTotalTriangles)
        {
            throw new ArgumentException(
                $"STL triangle count {stl.Triangles.Length} exceeds limit {VehicleCollisionPackConstants.MaxTotalTriangles}.",
                nameof(stl));
        }

        var buffer = new byte[HeaderBytes + RecordBytes * stl.Triangles.Length];
        if (!string.IsNullOrEmpty(headerText))
        {
            var headerBytes = System.Text.Encoding.ASCII.GetBytes(headerText);
            Array.Copy(headerBytes, 0, buffer, 0, Math.Min(80, headerBytes.Length));
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(80, 4), (uint)stl.Triangles.Length);

        for (var i = 0; i < stl.Triangles.Length; i++)
        {
            var t = stl.Triangles[i];
            var off = HeaderBytes + i * RecordBytes;
            WriteFloat(buffer, off + 0, t.Nx);
            WriteFloat(buffer, off + 4, t.Ny);
            WriteFloat(buffer, off + 8, t.Nz);
            WriteFloat(buffer, off + 12, t.Ax);
            WriteFloat(buffer, off + 16, t.Ay);
            WriteFloat(buffer, off + 20, t.Az);
            WriteFloat(buffer, off + 24, t.Bx);
            WriteFloat(buffer, off + 28, t.By);
            WriteFloat(buffer, off + 32, t.Bz);
            WriteFloat(buffer, off + 36, t.Cx);
            WriteFloat(buffer, off + 40, t.Cy);
            WriteFloat(buffer, off + 44, t.Cz);
        }
        return buffer;
    }

    private static void WriteFloat(byte[] buffer, int offset, float value)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentException($"STL contains non-finite value at byte offset {offset}.");
        }
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), BitConverter.SingleToInt32Bits(value));
    }
}

/// <summary>
/// 离地间隙与 Legacy 2D 包络重算器 (供微调草稿与保存烘焙共用, 零 IO)。
/// </summary>
public static class Footprint2DCalculator
{
    public static double ComputeClearance(IReadOnlyList<ParsedStl> hulls, IReadOnlyList<WheelSpec> wheels)
    {
        if (hulls.Count == 0 || wheels.Count == 0)
        {
            return 0.0;
        }
        var minHullZ = hulls.Min(h => (double)h.Bounds.MinZ);
        var minWheelBottomZ = wheels.Min(w => w.Z - w.Radius);
        return minHullZ - minWheelBottomZ;
    }

    public static Footprint2DSpec Recompute(
        IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> hulls,
        IReadOnlyList<WheelSpec> wheels)
    {
        if (hulls.Count == 0)
        {
            throw new ArgumentException("hulls must not be empty.", nameof(hulls));
        }
        if (wheels.Count == 0)
        {
            throw new ArgumentException("wheels must not be empty.", nameof(wheels));
        }

        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        double minZ = double.MaxValue, maxZ = double.MinValue;

        double shMinX = double.MaxValue, shMaxX = double.MinValue;
        double shMinY = double.MaxValue, shMaxY = double.MinValue;
        double shMinZ = double.MaxValue, shMaxZ = double.MinValue;
        var hasShovel = false;

        foreach (var (spec, stl) in hulls)
        {
            var b = stl.Bounds;
            minX = Math.Min(minX, b.MinX);
            maxX = Math.Max(maxX, b.MaxX);
            minY = Math.Min(minY, b.MinY);
            maxY = Math.Max(maxY, b.MaxY);
            minZ = Math.Min(minZ, b.MinZ);
            maxZ = Math.Max(maxZ, b.MaxZ);

            if (string.Equals(spec.Role, "shovel", StringComparison.OrdinalIgnoreCase))
            {
                hasShovel = true;
                shMinX = Math.Min(shMinX, b.MinX);
                shMaxX = Math.Max(shMaxX, b.MaxX);
                shMinY = Math.Min(shMinY, b.MinY);
                shMaxY = Math.Max(shMaxY, b.MaxY);
                shMinZ = Math.Min(shMinZ, b.MinZ);
                shMaxZ = Math.Max(shMaxZ, b.MaxZ);
            }
        }

        foreach (var w in wheels)
        {
            minX = Math.Min(minX, w.X - w.Radius);
            maxX = Math.Max(maxX, w.X + w.Radius);
            minY = Math.Min(minY, w.Y - w.HalfWidth);
            maxY = Math.Max(maxY, w.Y + w.HalfWidth);
            minZ = Math.Min(minZ, w.Z - w.Radius);
            maxZ = Math.Max(maxZ, w.Z + w.Radius);
        }

        var frontExtent = Math.Max(0.02, maxX);
        var rearExtent = Math.Max(0.02, -minX);
        var sideExtent = Math.Max(0.02, Math.Max(maxY, -minY));
        var length = Math.Max(0.04, maxX - minX);
        var width = Math.Max(0.04, maxY - minY);
        var height = Math.Max(0.02, maxZ - minZ);
        var collisionRadius = Math.Max(0.05, Math.Max(
            Math.Sqrt(frontExtent * frontExtent + sideExtent * sideExtent),
            Math.Sqrt(rearExtent * rearExtent + sideExtent * sideExtent)));

        var fronts = wheels.Where(w => w.Name.StartsWith("front_", StringComparison.Ordinal)).ToList();
        var rears = wheels.Where(w => w.Name.StartsWith("rear_", StringComparison.Ordinal)).ToList();
        var lefts = wheels.Where(w => w.Name.EndsWith("_left", StringComparison.Ordinal)).ToList();
        var rights = wheels.Where(w => w.Name.EndsWith("_right", StringComparison.Ordinal)).ToList();

        var wheelBase = fronts.Count > 0 && rears.Count > 0
            ? Math.Max(0.02, Math.Abs(fronts.Average(w => w.X) - rears.Average(w => w.X)))
            : Math.Max(0.02, length * 0.6);
        var trackWidth = lefts.Count > 0 && rights.Count > 0
            ? Math.Max(0.02, Math.Abs(lefts.Average(w => w.Y) - rights.Average(w => w.Y)))
            : Math.Max(0.02, width * 0.85);

        static double R6(double v) => Math.Round(v, 6);
        return new Footprint2DSpec
        {
            Length = R6(length),
            Width = R6(width),
            Height = R6(height),
            FrontExtent = R6(frontExtent),
            RearExtent = R6(rearExtent),
            SideExtent = R6(sideExtent),
            CollisionRadius = R6(collisionRadius),
            ShovelLength = hasShovel ? R6(Math.Max(0.0, shMaxX - shMinX)) : 0.0,
            ShovelWidth = hasShovel ? R6(Math.Max(0.01, shMaxY - shMinY)) : R6(width),
            ShovelHeight = hasShovel ? R6(Math.Max(0.0, shMaxZ - shMinZ)) : 0.0,
            WheelBase = R6(wheelBase),
            TrackWidth = R6(trackWidth),
        };
    }
}
