using Sim.Protocol;

namespace Sim.Mujoco;

/// <summary>一个已读入内存并通过 STL 校验的凸块。</summary>
public sealed record ResolvedVehicleHull(
    CollisionHullSpec Spec, string LogicalFileName, byte[] StlBytes, ParsedStl Parsed);

/// <summary>解析后的车型碰撞包: manifest + 全部 STL 字节(参与 ModelSha256)。</summary>
public sealed record ResolvedVehiclePack(
    string SourceRef,
    string DirectoryPath,
    VehicleCollisionPackManifest Manifest,
    IReadOnlyList<ResolvedVehicleHull> Hulls,
    string? ResolvedVisualGlbPath);

/// <summary>目录枚举条目(设置页下拉用)。</summary>
public sealed record VehiclePackSummary(string Id, string Name, string Description, string DirectoryPath, int HullCount);

/// <summary>
/// 车型碰撞包磁盘加载器(磁盘 IO 只在这里, Sim.Protocol / Sim.Core 保持零 IO)。
/// 缺失/损坏一律抛带路径的明确异常 —— 绝不静默回退默认车。
/// </summary>
public static class VehiclePackLoader
{
    private const string VehiclesDirectoryName = "vehicles";
    private const long MaxManifestFileBytes = 1 * 1024 * 1024;

    /// <summary>按 内置 ID / 相对路径 / 绝对路径 解析包目录。</summary>
    public static string ResolveDirectory(string packRef, IReadOnlyList<string>? extraSearchRoots = null)
    {
        if (string.IsNullOrWhiteSpace(packRef))
        {
            throw new ArgumentException("vehicle pack reference must not be empty.", nameof(packRef));
        }
        var trimmed = packRef.Trim();
        var searched = new List<string>();

        bool IsPack(string directory)
        {
            searched.Add(directory);
            return File.Exists(Path.Combine(directory, VehicleCollisionPackConstants.ManifestFileName));
        }

        if (Path.IsPathRooted(trimmed))
        {
            var full = Path.GetFullPath(trimmed);
            if (IsPack(full))
            {
                return full;
            }
        }
        else
        {
            var roots = SearchRoots(extraSearchRoots);
            var isPlainId = trimmed.IndexOfAny(['/', '\\']) < 0;
            foreach (var root in roots)
            {
                var direct = Path.GetFullPath(Path.Combine(root, trimmed));
                if (IsPack(direct))
                {
                    return direct;
                }
                if (isPlainId)
                {
                    var underVehicles = Path.GetFullPath(Path.Combine(root, VehiclesDirectoryName, trimmed));
                    if (IsPack(underVehicles))
                    {
                        return underVehicles;
                    }
                }
            }
        }

        throw new FileNotFoundException(
            $"vehicle collision pack '{packRef}' was not found (no {VehicleCollisionPackConstants.ManifestFileName} in: "
            + $"{string.Join("; ", searched.Distinct())}).");
    }

    /// <summary>加载并严格校验一个包(manifest + 全部 STL 字节 + 离地间隙)。</summary>
    public static ResolvedVehiclePack Load(string packRef, IReadOnlyList<string>? extraSearchRoots = null)
    {
        var directory = ResolveDirectory(packRef, extraSearchRoots);
        var manifestPath = Path.Combine(directory, VehicleCollisionPackConstants.ManifestFileName);
        var manifestLength = new FileInfo(manifestPath).Length;
        if (manifestLength > MaxManifestFileBytes)
        {
            throw new InvalidDataException(
                $"vehicle pack manifest '{manifestPath}' exceeds the {MaxManifestFileBytes}-byte file limit ({manifestLength} bytes).");
        }
        VehicleCollisionPackManifest manifest;
        try
        {
            manifest = ProtocolJson.Deserialize<VehicleCollisionPackManifest>(File.ReadAllText(manifestPath));
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidDataException($"vehicle pack manifest '{manifestPath}' is not valid JSON: {ex.Message}", ex);
        }
        var errors = manifest.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidDataException($"invalid vehicle pack '{manifestPath}': {string.Join(" ", errors)}");
        }

        var hulls = new List<ResolvedVehicleHull>(manifest.Hulls.Count);
        var totalTriangles = 0;
        var directoryPrefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var spec in manifest.Hulls)
        {
            var path = Path.GetFullPath(Path.Combine(directory, spec.File));
            if (!path.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"vehicle pack '{manifest.Id}': hull file '{spec.File}' escapes the pack directory.");
            }
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"vehicle pack '{manifest.Id}': hull file '{spec.File}' is missing ({path}).");
            }
            var fileLength = new FileInfo(path).Length;
            if (fileLength > VehicleCollisionPackConstants.MaxStlFileBytes)
            {
                throw new InvalidDataException(
                    $"vehicle pack '{manifest.Id}': hull '{spec.File}' exceeds the {VehicleCollisionPackConstants.MaxStlFileBytes}-byte file limit ({fileLength} bytes).");
            }
            var bytes = File.ReadAllBytes(path);
            ParsedStl parsed;
            try
            {
                parsed = BinaryStlReader.Parse(bytes);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"vehicle pack '{manifest.Id}': hull '{spec.File}' is not a valid binary STL: {ex.Message}", ex);
            }
            totalTriangles += parsed.Triangles.Length;
            hulls.Add(new ResolvedVehicleHull(spec, spec.File, bytes, parsed));
        }
        if (totalTriangles > VehicleCollisionPackConstants.MaxTotalTriangles)
        {
            throw new InvalidDataException(
                $"vehicle pack '{manifest.Id}' has {totalTriangles} triangles (limit {VehicleCollisionPackConstants.MaxTotalTriangles}).");
        }

        var minHullZ = hulls.Min(h => (double)h.Parsed.Bounds.MinZ);
        var clearance = minHullZ - manifest.ComputeWheelBottomZ();
        if (clearance < VehicleCollisionPackConstants.MinAllowedClearanceMeters)
        {
            throw new InvalidDataException(
                $"vehicle pack '{manifest.Id}': hulls sit {-clearance * 1000:0.0} mm below the wheel contact plane "
                + "(the vehicle would spawn stuck in the ground).");
        }

        string? visual = null;
        if (!string.IsNullOrEmpty(manifest.VisualGlb))
        {
            visual = Path.GetFullPath(Path.Combine(directory, manifest.VisualGlb));
            if (!visual.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"vehicle pack '{manifest.Id}': visualGlb escapes the pack directory.");
            }
            if (!File.Exists(visual))
            {
                throw new FileNotFoundException($"vehicle pack '{manifest.Id}': visualGlb '{manifest.VisualGlb}' is missing ({visual}).");
            }
        }
        return new ResolvedVehiclePack(packRef, directory, manifest, hulls, visual);
    }

    /// <summary>枚举 &lt;root&gt;/vehicles/ 下全部可解析的内置包(损坏的包被跳过), 按 Id 排序。</summary>
    public static IReadOnlyList<VehiclePackSummary> DiscoverBuiltInPacks(IReadOnlyList<string>? extraSearchRoots = null)
    {
        var found = new Dictionary<string, VehiclePackSummary>(StringComparer.Ordinal);
        foreach (var root in SearchRoots(extraSearchRoots))
        {
            var vehicles = Path.Combine(root, VehiclesDirectoryName);
            if (!Directory.Exists(vehicles))
            {
                continue;
            }
            foreach (var directory in Directory.EnumerateDirectories(vehicles).OrderBy(d => d, StringComparer.Ordinal))
            {
                var manifestPath = Path.Combine(directory, VehicleCollisionPackConstants.ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    continue;
                }
                try
                {
                    if (new FileInfo(manifestPath).Length > MaxManifestFileBytes)
                    {
                        continue;
                    }
                    var manifest = ProtocolJson.Deserialize<VehicleCollisionPackManifest>(File.ReadAllText(manifestPath));
                    if (!manifest.Validate().Any() && !found.ContainsKey(manifest.Id))
                    {
                        found[manifest.Id] = new VehiclePackSummary(
                            manifest.Id, manifest.Name, manifest.Description ?? "", Path.GetFullPath(directory),
                            manifest.Hulls.Count);
                    }
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
                {
                    // 损坏的包不进下拉; 选用它时 Load 会抛出带路径的明确错误。
                }
            }
        }
        return found.Values.OrderBy(v => v.Id, StringComparer.Ordinal).ToList();
    }

    private static List<string> SearchRoots(IReadOnlyList<string>? extra)
    {
        var roots = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                var full = Path.GetFullPath(path);
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    roots.Add(full);
                }
            }
        }
        if (extra is not null)
        {
            foreach (var root in extra)
            {
                Add(root);
            }
        }
        Add(Environment.CurrentDirectory);
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; dir is not null && depth < 10; depth++, dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, VehiclesDirectoryName)))
                {
                    Add(dir.FullName);
                }
            }
        }
        return roots;
    }
}
