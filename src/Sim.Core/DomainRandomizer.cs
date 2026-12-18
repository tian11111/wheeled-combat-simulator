using System.Text.Json;
using Sim.Protocol;

namespace Sim.Core;

/// <summary>
/// Deterministic Scenario -> Scenario domain randomizer.
/// Given a base scenario, a <see cref="DomainRandomizationConfig"/> (preset or custom JSON),
/// a seed and a matchIndex, produces a fully self-contained derived <see cref="Scenario"/>
/// plus an audit <see cref="DomainRandomizationSummary"/>.
///
/// Key invariants:
/// 1. Preset "off" returns the base scenario untouched and summary == null.
/// 2. Uses only <see cref="DeterministicRandom.DomainRandom"/> (never touches Mulberry32).
/// 3. Every derived scenario passes <see cref="Scenario.Validate"/> (start poses stay safely
///    clamped inside their start zones; all physical parameters stay within valid ranges).
/// 4. Because perturbations live inside the derived Scenario, any recorded replay reproduces
///    bit-for-bit on both legacy and MuJoCo backends (including MuJoCo PhysicsModelSha256).
/// </summary>
public static class DomainRandomizer
{
    private const double StartZoneMargin = 0.02;

    public static DomainRandomizationConfig PresetConfig(string preset) => preset switch
    {
        DomainRandomizationPresets.Off => new DomainRandomizationConfig { Preset = DomainRandomizationPresets.Off },
        DomainRandomizationPresets.Mild => new DomainRandomizationConfig
        {
            Preset = DomainRandomizationPresets.Mild,
            MaxSpeedScale = new(0.92, 1.08),
            AccelKScale = new(0.85, 1.15),
            MassScale = new(0.95, 1.05),
            LatFrictionScale = new(0.80, 1.25),
            WheelSlideFrictionScale = new(0.85, 1.15),
            AngDampingScale = new(0.85, 1.15),
            BlockMuKScale = new(0.85, 1.20),
            RestitutionOffset = new(-0.05, 0.05),
            TurnBias = new(-0.08, 0.08),
            CmdLatencyMaxTicks = 1,
            GrayNoiseScale = new(0.80, 1.50),
            GrayBias = new(-35.0, 35.0),
            IrNoiseScale = new(0.80, 1.50),
            IrBias = new(-0.04, 0.04),
            StartPosJitterM = 0.02,
            StartHeadingJitterRad = 0.06,
            CameraDropRateScale = new(0.80, 1.50),
            CameraLatencyExtraTicks = 1,
        },
        DomainRandomizationPresets.Heavy => new DomainRandomizationConfig
        {
            Preset = DomainRandomizationPresets.Heavy,
            MaxSpeedScale = new(0.82, 1.15),
            AccelKScale = new(0.70, 1.30),
            MassScale = new(0.88, 1.12),
            LatFrictionScale = new(0.60, 1.50),
            WheelSlideFrictionScale = new(0.70, 1.30),
            AngDampingScale = new(0.70, 1.35),
            BlockMuKScale = new(0.70, 1.40),
            RestitutionOffset = new(-0.10, 0.10),
            TurnBias = new(-0.18, 0.18),
            CmdLatencyMaxTicks = 2,
            GrayNoiseScale = new(0.70, 2.20),
            GrayBias = new(-80.0, 80.0),
            IrNoiseScale = new(0.70, 2.20),
            IrBias = new(-0.08, 0.08),
            StartPosJitterM = 0.04,
            StartHeadingJitterRad = 0.12,
            CameraDropRateScale = new(0.75, 2.00),
            CameraLatencyExtraTicks = 2,
        },
        _ => throw new ArgumentException($"Unsupported domain-randomization preset '{preset}'.", nameof(preset)),
    };

    /// <summary>Loads and validates a custom DR JSON file; merges unspecified fields from its declared preset (or mild).</summary>
    public static DomainRandomizationConfig LoadConfigFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("DR config path must not be empty.", nameof(path));
        }
        var json = File.ReadAllText(path);
        var raw = JsonSerializer.Deserialize<DomainRandomizationConfig>(json, ProtocolJson.Options)
            ?? throw new InvalidDataException($"DR config file '{path}' deserialized to null.");
        var errors = raw.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidDataException($"Invalid DR config '{path}': {string.Join(" ", errors)}");
        }
        return ResolveConfig(raw);
    }

    /// <summary>Merges any omitted fields of a custom config with its preset defaults (custom defaults to mild baseline).</summary>
    public static DomainRandomizationConfig ResolveConfig(DomainRandomizationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = config.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid DR config: {string.Join(" ", errors)}", nameof(config));
        }
        if (config.Preset == DomainRandomizationPresets.Off)
        {
            return PresetConfig(DomainRandomizationPresets.Off);
        }
        var basePreset = config.Preset is DomainRandomizationPresets.Mild or DomainRandomizationPresets.Heavy
            ? PresetConfig(config.Preset)
            : PresetConfig(DomainRandomizationPresets.Mild);

        return new DomainRandomizationConfig
        {
            Preset = config.Preset,
            MaxSpeedScale = config.MaxSpeedScale ?? basePreset.MaxSpeedScale,
            AccelKScale = config.AccelKScale ?? basePreset.AccelKScale,
            MassScale = config.MassScale ?? basePreset.MassScale,
            LatFrictionScale = config.LatFrictionScale ?? basePreset.LatFrictionScale,
            WheelSlideFrictionScale = config.WheelSlideFrictionScale ?? basePreset.WheelSlideFrictionScale,
            AngDampingScale = config.AngDampingScale ?? basePreset.AngDampingScale,
            BlockMuKScale = config.BlockMuKScale ?? basePreset.BlockMuKScale,
            RestitutionOffset = config.RestitutionOffset ?? basePreset.RestitutionOffset,
            TurnBias = config.TurnBias ?? basePreset.TurnBias,
            CmdLatencyMaxTicks = config.CmdLatencyMaxTicks ?? basePreset.CmdLatencyMaxTicks,
            GrayNoiseScale = config.GrayNoiseScale ?? basePreset.GrayNoiseScale,
            GrayBias = config.GrayBias ?? basePreset.GrayBias,
            IrNoiseScale = config.IrNoiseScale ?? basePreset.IrNoiseScale,
            IrBias = config.IrBias ?? basePreset.IrBias,
            StartPosJitterM = config.StartPosJitterM ?? basePreset.StartPosJitterM,
            StartHeadingJitterRad = config.StartHeadingJitterRad ?? basePreset.StartHeadingJitterRad,
            CameraDropRateScale = config.CameraDropRateScale ?? basePreset.CameraDropRateScale,
            CameraLatencyExtraTicks = config.CameraLatencyExtraTicks ?? basePreset.CameraLatencyExtraTicks,
        };
    }

    public static (Scenario Scenario, DomainRandomizationSummary? Summary) Apply(
        Scenario baseScenario, string preset, long seed, int matchIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(baseScenario);
        if (string.IsNullOrWhiteSpace(preset) || string.Equals(preset, DomainRandomizationPresets.Off, StringComparison.Ordinal))
        {
            return (baseScenario, null);
        }
        return Apply(baseScenario, PresetConfig(preset), seed, matchIndex);
    }

    public static (Scenario Scenario, DomainRandomizationSummary? Summary) Apply(
        Scenario baseScenario, DomainRandomizationConfig config, long seed, int matchIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(baseScenario);
        ArgumentNullException.ThrowIfNull(config);

        if (string.Equals(config.Preset, DomainRandomizationPresets.Off, StringComparison.Ordinal))
        {
            return (baseScenario, null);
        }

        var cfg = ResolveConfig(config);
        var applied = new Dictionary<string, double>(StringComparer.Ordinal);
        double Sample(RangeSpec? range, string key, double fallback = 1.0)
        {
            if (range is null)
            {
                return fallback;
            }
            var u = DeterministicRandom.DomainRandom(seed, matchIndex, key);
            var val = range.Min + u * (range.Max - range.Min);
            applied[key] = Math.Round(val, 5);
            return val;
        }
        int SampleInt(int? maxInclusive, string key)
        {
            if (maxInclusive is null || maxInclusive <= 0)
            {
                return 0;
            }
            var u = DeterministicRandom.DomainRandom(seed, matchIndex, key);
            var val = Math.Min(maxInclusive.Value, (int)Math.Floor(u * (maxInclusive.Value + 1)));
            applied[key] = val;
            return val;
        }

        // 1. Arena-wide parameters (shared physical surface & ambient noise scale).
        var parameters = baseScenario.Parameters is null
            ? new Dictionary<string, double>(StringComparer.Ordinal)
            : new Dictionary<string, double>(baseScenario.Parameters, StringComparer.Ordinal);
        var baseParams = SimParameters.FromDictionary(baseScenario.Parameters);

        var blockMuScale = Sample(cfg.BlockMuKScale, "field.blockMuKScale");
        parameters["BLOCK_MU_K"] = Math.Round(Js.Clamp(baseParams.BlockMuK * blockMuScale, 0.05, 2.0), 5);

        var restOffset = Sample(cfg.RestitutionOffset, "field.restitutionOffset", 0.0);
        var baseRest = baseParams.CollisionRestitution ?? 0.35;
        parameters["COLLISION_RESTITUTION"] = Math.Round(Js.Clamp(baseRest + restOffset, 0.05, 0.85), 5);

        var extraCmdLat = SampleInt(cfg.CmdLatencyMaxTicks, "control.cmdLatencyFrames");
        var totalCmdLat = (int)Math.Clamp(Math.Floor(baseParams.CmdLatencyFrames) + extraCmdLat, 0, 10);
        parameters["cmdLatencyFrames"] = totalCmdLat;

        var grayNoiseScale = Sample(cfg.GrayNoiseScale, "sensors.grayNoiseScale");
        parameters["grayNoise"] = Math.Round(Js.Clamp(baseParams.GrayNoise * grayNoiseScale, 0, 200), 4);

        var irNoiseScale = Sample(cfg.IrNoiseScale, "sensors.irNoiseScale");
        parameters["irNoise"] = Math.Round(Js.Clamp(baseParams.IrNoise * irNoiseScale, 0, 0.25), 5);

        // 2. MuJoCo wheel friction scales (persisted in PhysicsSpec for exact replay hash reproduction).
        var physics = baseScenario.Physics;
        if (physics is not null && physics.Backend == PhysicsSpec.Mujoco)
        {
            var slideScale = Sample(cfg.WheelSlideFrictionScale, "physics.wheelSlideFrictionScale");
            var latScale = Sample(cfg.LatFrictionScale, "physics.wheelLateralFrictionScale");
            var effSlide = Js.Clamp((physics.WheelSlideFrictionScale ?? 1.0) * slideScale, 0.2, 2.5);
            var effLat = Js.Clamp((physics.WheelLateralFrictionScale ?? 1.0) * latScale, 0.2, 2.5);
            physics = physics with
            {
                WheelSlideFrictionScale = Math.Round(effSlide, 5),
                WheelLateralFrictionScale = physics.ModelVersion == PhysicsSpec.MujocoModelV2 ? Math.Round(effLat, 5) : null,
            };
        }

        // 3. Per-role vehicle dynamics, chassis steering pull, sensor bias, and camera degradation.
        var vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal);
        foreach (var role in new[] { RoleNames.Us, RoleNames.Them })
        {
            var v = baseScenario.Vehicles.TryGetValue(role, out var existing) && existing is not null
                ? existing
                : new VehicleProfile();

            var speedScale = Sample(cfg.MaxSpeedScale, $"{role}.maxSpeedScale");
            var accelScale = Sample(cfg.AccelKScale, $"{role}.accelKScale");
            var massScale = Sample(cfg.MassScale, $"{role}.massScale");
            var latFScale = Sample(cfg.LatFrictionScale, $"{role}.latFrictionScale");
            var angDScale = Sample(cfg.AngDampingScale, $"{role}.angDampingScale");
            var turnBias = Sample(cfg.TurnBias, $"{role}.turnBias", 0.0);
            var grayBias = Sample(cfg.GrayBias, $"{role}.grayBias", 0.0);
            var irBias = Sample(cfg.IrBias, $"{role}.irBias", 0.0);

            var camera = v.Camera;
            if (CameraPresets.IsEnabled(camera))
            {
                var resolved = SimulatedCameraDefaults.Resolve(camera!, v);
                var dropScale = Sample(cfg.CameraDropRateScale, $"{role}.cameraDropRateScale");
                var extraCamLat = SampleInt(cfg.CameraLatencyExtraTicks, $"{role}.cameraLatencyExtraTicks");
                camera = camera! with
                {
                    BaseDropRate = Math.Round(Js.Clamp(resolved.BaseDropRate * dropScale, 0.0, 0.85), 5),
                    FarDropRate = Math.Round(Js.Clamp(resolved.FarDropRate * dropScale, 0.0, 0.90), 5),
                    LatencyTicks = Math.Clamp(resolved.LatencyTicks + extraCamLat, 0, 20),
                };
            }

            vehicles[role] = v with
            {
                MaxSpeed = Math.Round(Js.Clamp(v.MaxSpeed * speedScale, 0.05, 3.0), 5),
                AccelK = Math.Round(Js.Clamp(v.AccelK * accelScale, 1.0, 40.0), 5),
                Mass = Math.Round(Js.Clamp(v.Mass * massScale, 0.05, 10.0), 5),
                LatFrictionK = Math.Round(Js.Clamp(v.LatFrictionK * latFScale, 0.5, 60.0), 5),
                AngDamping = Math.Round(Js.Clamp(v.AngDamping * angDScale, 0.0, 40.0), 5),
                TurnBias = Math.Round(Js.Clamp((v.TurnBias ?? 0.0) + turnBias, -1.0, 1.0), 5),
                GrayBias = Math.Round(Js.Clamp((v.GrayBias ?? 0.0) + grayBias, -200.0, 200.0), 3),
                IrBias = Math.Round(Js.Clamp((v.IrBias ?? 0.0) + irBias, -0.25, 0.25), 5),
                Camera = camera,
            };
        }

        // 4. Per-role start pose jitter, safely clamped inside StartZone.
        var starts = new Dictionary<string, Pose2>(baseScenario.Field.Starts, StringComparer.Ordinal);
        var posJitter = cfg.StartPosJitterM ?? 0.0;
        var headJitter = cfg.StartHeadingJitterRad ?? 0.0;
        if (posJitter > 0 || headJitter > 0)
        {
            foreach (var role in new[] { RoleNames.Us, RoleNames.Them })
            {
                if (!starts.TryGetValue(role, out var start))
                {
                    continue;
                }
                var dx = posJitter > 0 ? Sample(new(-posJitter, posJitter), $"{role}.startDx", 0.0) : 0.0;
                var dy = posJitter > 0 ? Sample(new(-posJitter, posJitter), $"{role}.startDy", 0.0) : 0.0;
                var dth = headJitter > 0 ? Sample(new(-headJitter, headJitter), $"{role}.startDth", 0.0) : 0.0;
                var nx = start.X + dx;
                var ny = start.Y + dy;
                if (baseScenario.Field.StartZones.TryGetValue(role, out var zone) && zone is not null)
                {
                    var minX = Math.Min(zone.MaxX, zone.MinX + StartZoneMargin);
                    var maxX = Math.Max(zone.MinX, zone.MaxX - StartZoneMargin);
                    var minY = Math.Min(zone.MaxY, zone.MinY + StartZoneMargin);
                    var maxY = Math.Max(zone.MinY, zone.MaxY - StartZoneMargin);
                    nx = Js.Clamp(nx, minX, maxX);
                    ny = Js.Clamp(ny, minY, maxY);
                }
                else
                {
                    nx = Js.Clamp(nx, 0.05, baseScenario.Field.FieldSize - 0.05);
                    ny = Js.Clamp(ny, 0.05, baseScenario.Field.FieldSize - 0.05);
                }
                starts[role] = new Pose2
                {
                    X = Math.Round(nx, 5),
                    Y = Math.Round(ny, 5),
                    Th = Math.Round(Js.Norm(start.Th + dth), 5),
                };
            }
        }

        var derived = baseScenario with
        {
            Physics = physics,
            Field = baseScenario.Field with { Starts = starts },
            Vehicles = vehicles,
            Parameters = parameters,
        };

        var validationErrors = derived.Validate().ToList();
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException($"Derived DR scenario failed validation: {string.Join(" ", validationErrors)}");
        }

        var summary = new DomainRandomizationSummary
        {
            Preset = cfg.Preset,
            Seed = seed,
            MatchIndex = matchIndex,
            Applied = applied,
        };
        return (derived, summary);
    }
}
