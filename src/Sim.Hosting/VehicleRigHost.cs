using System.Text;
using Sim.Protocol;

namespace Sim.Hosting;

/// <summary>Metadata summary for a rig file discovered under <c>rigs/</c>.</summary>
public sealed record VehicleRigSummary(string Id, string Name, string Path, int SensorCount, bool CameraEnabled);

/// <summary>
/// Host-layer IO helper for <c>vehicle-rig-v1</c> manifests (<c>rigs/*.json</c> or arbitrary file paths).
/// Shared by Sim.Cli and the Godot desktop shell; keeps Sim.Protocol zero-IO.
/// </summary>
public static class VehicleRigHost
{
    public const string DefaultDirName = "rigs";

    /// <summary>Resolves a rig id (looks up <c>rigs/&lt;id&gt;.json</c>) or explicit file path.</summary>
    public static string ResolveRigPath(string pathOrId, string? repoRoot = null)
    {
        if (string.IsNullOrWhiteSpace(pathOrId))
        {
            throw new ArgumentException("rig path or id must not be empty.", nameof(pathOrId));
        }
        var trimmed = pathOrId.Trim();
        if (Path.IsPathRooted(trimmed) && File.Exists(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        var candidates = new List<string> { trimmed };
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            candidates.Add(Path.Combine(repoRoot, trimmed));
            if (!trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && VehicleRig.IsSafeId(trimmed))
            {
                candidates.Add(Path.Combine(repoRoot, DefaultDirName, trimmed + ".json"));
            }
            else if (VehicleRig.IsSafeId(Path.GetFileNameWithoutExtension(trimmed))
                     && !trimmed.Contains(Path.DirectorySeparatorChar)
                     && !trimmed.Contains(Path.AltDirectorySeparatorChar))
            {
                candidates.Add(Path.Combine(repoRoot, DefaultDirName, trimmed));
            }
        }
        foreach (var root in WalkUpCandidateRoots())
        {
            candidates.Add(Path.Combine(root, trimmed));
            if (VehicleRig.IsSafeId(trimmed))
            {
                candidates.Add(Path.Combine(root, DefaultDirName, trimmed + ".json"));
            }
        }

        foreach (var cand in candidates)
        {
            if (File.Exists(cand))
            {
                return Path.GetFullPath(cand);
            }
        }

        throw new FileNotFoundException($"vehicle rig not found: '{pathOrId}'.", trimmed);
    }

    /// <summary>Loads and strictly validates a <c>vehicle-rig-v1</c> manifest from disk.</summary>
    public static VehicleRig Load(string pathOrId, string? repoRoot = null)
    {
        var fullPath = ResolveRigPath(pathOrId, repoRoot);
        var json = File.ReadAllText(fullPath, Encoding.UTF8);
        var rig = VehicleRig.FromJson(json);
        var errors = rig.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidDataException($"invalid vehicle rig '{fullPath}': {string.Join("; ", errors)}");
        }
        return rig;
    }

    /// <summary>Validates a rig reference without throwing (returns null if empty or valid).</summary>
    public static string? ValidateReference(string? pathOrId, string? repoRoot = null)
    {
        if (string.IsNullOrWhiteSpace(pathOrId))
        {
            return null;
        }
        try
        {
            _ = Load(pathOrId, repoRoot);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
            return ex.Message;
        }
    }

    /// <summary>Validates and atomically writes a <c>vehicle-rig-v1</c> manifest as UTF-8 JSON.</summary>
    public static void Save(VehicleRig rig, string path)
    {
        ArgumentNullException.ThrowIfNull(rig);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("rig output path must not be empty.", nameof(path));
        }
        var errors = rig.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidDataException($"cannot save invalid vehicle rig '{rig.Id}': {string.Join("; ", errors)}");
        }
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = fullPath + ".tmp";
        var content = rig.ToJson(indented: true) + Environment.NewLine;
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, fullPath, overwrite: true);
    }

    /// <summary>Lists valid rig manifests discovered under <c>rigs/*.json</c>.</summary>
    public static IReadOnlyList<VehicleRigSummary> DiscoverBuiltins(string? repoRoot = null)
    {
        string? rigsDir = null;
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var cand = Path.Combine(repoRoot, DefaultDirName);
            if (Directory.Exists(cand))
            {
                rigsDir = cand;
            }
        }
        if (rigsDir is null)
        {
            foreach (var root in WalkUpCandidateRoots())
            {
                var cand = Path.Combine(root, DefaultDirName);
                if (Directory.Exists(cand))
                {
                    rigsDir = cand;
                    break;
                }
            }
        }
        if (rigsDir is null)
        {
            return [];
        }

        var result = new List<VehicleRigSummary>();
        foreach (var file in Directory.EnumerateFiles(rigsDir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var rig = Load(file, repoRoot);
                result.Add(new VehicleRigSummary(
                    rig.Id,
                    rig.Name,
                    Path.GetFullPath(file),
                    rig.Sensors.Count,
                    rig.Camera?.Enabled == true));
            }
            catch (Exception)
            {
                // Skip invalid files during discovery; explicit Load() still fails loudly.
            }
        }
        return result;
    }

    /// <summary>
    /// Applies a rig's sensors and camera onto a scenario copy for the given role.
    /// Does not modify <see cref="VehicleProfile.CollisionPack"/> so explicit pack selections remain intact.
    /// </summary>
    public static Scenario ApplyRig(Scenario scenario, string role, VehicleRig rig)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(rig);
        if (!RoleNames.IsKnownRole(role))
        {
            throw new ArgumentException($"unknown role '{role}' (expected 'us' or 'them').", nameof(role));
        }

        var vehicles = scenario.Vehicles is null
            ? new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            : new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal);
        var profile = vehicles.TryGetValue(role, out var existing) && existing is not null
            ? existing
            : VehicleProfile.Default;

        var sensorProfile = rig.ToSensorProfile();
        var nextSensors = sensorProfile ?? profile.Sensors;
        var nextCamera = rig.Camera is null
            ? profile.Camera
            : rig.ToCameraSpec();

        vehicles[role] = profile with
        {
            Sensors = nextSensors,
            Camera = nextCamera,
        };
        return scenario with { Vehicles = vehicles };
    }

    private static IEnumerable<string> WalkUpCandidateRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; dir is not null && depth < 8; depth++, dir = dir.Parent)
            {
                if (seen.Add(dir.FullName))
                {
                    yield return dir.FullName;
                }
            }
        }
    }
}
