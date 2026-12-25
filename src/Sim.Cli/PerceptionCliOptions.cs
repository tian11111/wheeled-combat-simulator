using Sim.Core;
using Sim.Hosting;
using Sim.Protocol;

namespace Sim.Cli;

/// <summary>
/// Shared CLI perception &amp; domain-randomization options for <c>match</c>,
/// <c>replay-record</c> and <c>batch</c>.
/// </summary>
internal sealed record PerceptionCliOptions
{
    public string? RigUs { get; init; }
    public string? RigThem { get; init; }
    public string? ObsModeUs { get; init; }
    public string? ObsModeThem { get; init; }
    public string? CameraUs { get; init; }
    public string? CameraThem { get; init; }
    public string? OdomUs { get; init; }
    public string? OdomThem { get; init; }
    public string? DrPreset { get; init; }
    public string? DrConfigPath { get; init; }

    public static readonly string[] FlagNames =
    [
        "--rig-us", "--rig-them",
        "--obs-mode-us", "--obs-mode-them",
        "--camera-us", "--camera-them",
        "--odom-us", "--odom-them",
        "--dr", "--dr-config",
    ];

    public static PerceptionCliOptions FromLookup(Func<string, string?> get) => new()
    {
        RigUs = get("--rig-us"),
        RigThem = get("--rig-them"),
        ObsModeUs = get("--obs-mode-us"),
        ObsModeThem = get("--obs-mode-them"),
        CameraUs = get("--camera-us"),
        CameraThem = get("--camera-them"),
        OdomUs = get("--odom-us"),
        OdomThem = get("--odom-them"),
        DrPreset = get("--dr"),
        DrConfigPath = get("--dr-config"),
    };

    /// <summary>Validates option spellings and resolves any DR config (failing fast before matches start).</summary>
    public string? ValidateAndResolve(out DomainRandomizationConfig? resolvedDr)
    {
        resolvedDr = null;

        foreach (var (flag, value) in new[] { ("--rig-us", RigUs), ("--rig-them", RigThem) })
        {
            if (value is null)
            {
                continue;
            }
            try
            {
                _ = VehicleRigHost.Load(value);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
            {
                return $"invalid {flag} '{value}': {ex.Message}";
            }
        }

        foreach (var (flag, value) in new[] { ("--obs-mode-us", ObsModeUs), ("--obs-mode-them", ObsModeThem) })
        {
            if (value is not null && !ObservationModes.IsKnown(value))
            {
                return $"invalid {flag} '{value}' (expected: {string.Join("|", ObservationModes.All)})";
            }
        }

        foreach (var (flag, value) in new[] { ("--camera-us", CameraUs), ("--camera-them", CameraThem) })
        {
            if (value is not null && !CameraPresets.CliChoices.Contains(value))
            {
                return $"invalid {flag} '{value}' (expected: {string.Join("|", CameraPresets.CliChoices)})";
            }
        }

        foreach (var (flag, value) in new[] { ("--odom-us", OdomUs), ("--odom-them", OdomThem) })
        {
            if (value is not null && !LocalMotionModes.IsKnown(value))
            {
                return $"invalid {flag} '{value}' (expected: {string.Join("|", LocalMotionModes.All)})";
            }
        }

        if (DrPreset is not null && DrConfigPath is not null)
        {
            return "use --dr or --dr-config, not both";
        }

        if (DrPreset is not null)
        {
            if (!DomainRandomizationPresets.CliPresets.Contains(DrPreset))
            {
                return $"invalid --dr '{DrPreset}' (expected: {string.Join("|", DomainRandomizationPresets.CliPresets)})";
            }
            if (!string.Equals(DrPreset, DomainRandomizationPresets.Off, StringComparison.Ordinal))
            {
                resolvedDr = DomainRandomizer.PresetConfig(DrPreset);
            }
        }
        else if (DrConfigPath is not null)
        {
            try
            {
                var loaded = DomainRandomizer.LoadConfigFile(DrConfigPath);
                if (!string.Equals(loaded.Preset, DomainRandomizationPresets.Off, StringComparison.Ordinal))
                {
                    resolvedDr = loaded;
                }
            }
            catch (Exception ex)
            {
                return $"invalid --dr-config '{DrConfigPath}': {ex.Message}";
            }
        }

        return null;
    }

    /// <summary>Applies per-role rig, then observationMode / camera / localMotion overrides onto a Scenario copy.</summary>
    public Scenario ApplyPerceptionOverrides(Scenario scenario)
    {
        if (RigUs is null && RigThem is null
            && ObsModeUs is null && ObsModeThem is null
            && CameraUs is null && CameraThem is null
            && OdomUs is null && OdomThem is null)
        {
            return scenario;
        }

        if (RigUs is not null)
        {
            scenario = VehicleRigHost.ApplyRig(scenario, RoleNames.Us, VehicleRigHost.Load(RigUs));
        }
        if (RigThem is not null)
        {
            scenario = VehicleRigHost.ApplyRig(scenario, RoleNames.Them, VehicleRigHost.Load(RigThem));
        }

        if (ObsModeUs is null && ObsModeThem is null
            && CameraUs is null && CameraThem is null
            && OdomUs is null && OdomThem is null)
        {
            return scenario;
        }

        var vehicles = new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal);
        ApplyRole(vehicles, RoleNames.Us, ObsModeUs, CameraUs, OdomUs);
        ApplyRole(vehicles, RoleNames.Them, ObsModeThem, CameraThem, OdomThem);
        return scenario with { Vehicles = vehicles };
    }

    private static void ApplyRole(Dictionary<string, VehicleProfile> vehicles, string role,
        string? obsMode, string? cameraPreset, string? odomMode)
    {
        if (obsMode is null && cameraPreset is null && odomMode is null)
        {
            return;
        }
        var profile = vehicles.TryGetValue(role, out var existing) && existing is not null
            ? existing
            : new VehicleProfile();

        if (obsMode is not null)
        {
            profile = profile with
            {
                ObservationMode = string.Equals(obsMode, ObservationModes.Privileged, StringComparison.Ordinal)
                    ? null
                    : obsMode,
            };
        }
        if (cameraPreset is not null)
        {
            profile = profile with
            {
                Camera = string.Equals(cameraPreset, CameraPresets.Off, StringComparison.Ordinal)
                    ? null
                    : new SimulatedCameraSpec { Preset = cameraPreset },
            };
        }
        if (odomMode is not null)
        {
            profile = profile with
            {
                LocalMotion = string.Equals(odomMode, LocalMotionModes.None, StringComparison.Ordinal)
                    ? null
                    : new LocalMotionSpec { Mode = odomMode },
            };
        }
        vehicles[role] = profile;
    }
}
