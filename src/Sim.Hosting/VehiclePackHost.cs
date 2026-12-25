using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.Hosting;

/// <summary>
/// 车型碰撞包(vehicle-pack-v1)的宿主入口: 目录枚举、预校验、场景准备(2D 包络投影)。
/// CLI 与 Godot 桌面共用; 未配置任何碰撞包时 <see cref="PrepareScenario"/> 原样返回同一场景(零开销、位不变)。
/// </summary>
public static class VehiclePackHost
{
    private const double V2BaselineMass = 3.5;

    /// <summary>Legacy 2D 后端只能用二维投影包络, 必须向用户明确披露。</summary>
    public const string LegacyFootprintNotice =
        "Legacy 2D 后端仅应用车型碰撞包的二维投影包络（footprint2d）；真实 3D 凹铲/多凸块碰撞请切换 MuJoCo 后端。";

    private static IReadOnlyList<string>? Roots(string? repoRoot)
        => string.IsNullOrWhiteSpace(repoRoot) ? null : [repoRoot];

    /// <summary>枚举 vehicles/ 下可用的内置包。</summary>
    public static IReadOnlyList<VehiclePackSummary> DiscoverBuiltInPacks(string? repoRoot = null)
        => VehiclePackLoader.DiscoverBuiltInPacks(Roots(repoRoot));

    /// <summary>空引用返回 null; 否则严格加载(缺失/损坏抛出带路径的异常)。</summary>
    public static ResolvedVehiclePack? TryLoadPack(string? packRef, string? repoRoot = null)
        => string.IsNullOrWhiteSpace(packRef) ? null : VehiclePackLoader.Load(packRef, Roots(repoRoot));

    /// <summary>预校验一个包引用: null = 合法(或空); 否则返回错误说明。</summary>
    public static string? ValidatePackReference(string? packRef, string? repoRoot = null)
    {
        if (string.IsNullOrWhiteSpace(packRef))
        {
            return null;
        }
        try
        {
            _ = VehiclePackLoader.Load(packRef, Roots(repoRoot));
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 烘焙微调后的凸块 STL + 自动重算 footprint2d 并保存至目标目录 (自检加载后返回)。
    /// </summary>
    public static ResolvedVehiclePack BakeAndSavePack(
        string targetDirectory,
        VehicleCollisionPackManifest manifest,
        IReadOnlyList<(CollisionHullSpec Spec, ParsedStl Stl)> bakedHulls,
        string? sourceVisualGlbAbsolutePath = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(bakedHulls);

        var footprint = Footprint2DCalculator.Recompute(bakedHulls, manifest.Wheels);
        var updatedManifest = manifest with
        {
            Hulls = bakedHulls.Select(h => h.Spec).ToList(),
            Footprint2d = footprint,
        };
        var files = bakedHulls
            .Select(h => (h.Spec.File, BinaryStlWriter.Write(h.Stl, $"vehicle-pack:{updatedManifest.Id}:{h.Spec.Name}")))
            .ToList();
        return VehiclePackLoader.Save(targetDirectory, updatedManifest, files, sourceVisualGlbAbsolutePath);
    }

    /// <summary>
    /// 场景准备: 严格加载每个角色配置的碰撞包(失败即抛, 绝不静默回退默认车), 并把其
    /// footprint2d 投影到该角色 VehicleProfile 的二维包络/轴距轮距(MuJoCo 的在台/半悬判定与差速
    /// 折算也读这些字段)。pack 声明 defaultMass 时，若车辆质量仍为内置基线(VehicleProfile 默认 1.0 kg，
    /// 或 MuJoCo v2 场景默认 3.5 kg)则自动采用包声明质量，用户显式改写的质量保持不变。
    /// 无碰撞包时返回同一场景实例。
    /// </summary>
    public static Scenario PrepareScenario(Scenario scenario, out IReadOnlyList<string> notices, string? repoRoot = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        notices = [];
        if (scenario.Vehicles is null
            || !scenario.Vehicles.Values.Any(v => v is not null && !string.IsNullOrWhiteSpace(v.CollisionPack)))
        {
            return scenario;
        }

        var vehicles = new Dictionary<string, VehicleProfile>(scenario.Vehicles, StringComparer.Ordinal);
        var defaultMass = new VehicleProfile().Mass;
        var isMujocoV2 = MatchEngineHost.UsesMujocoFactory(scenario)
            && scenario.Physics?.ModelVersion == PhysicsSpec.MujocoModelV2;
        foreach (var role in new[] { RoleNames.Us, RoleNames.Them })
        {
            if (!vehicles.TryGetValue(role, out var profile) || profile is null
                || string.IsNullOrWhiteSpace(profile.CollisionPack))
            {
                continue;
            }
            var pack = VehiclePackLoader.Load(profile.CollisionPack, Roots(repoRoot));
            var fp = pack.Manifest.Footprint2d;
            var keepDefaultMass = Math.Abs(profile.Mass - defaultMass) < 1e-12
                || (isMujocoV2 && Math.Abs(profile.Mass - V2BaselineMass) < 1e-12);
            vehicles[role] = profile with
            {
                Length = fp.Length,
                Width = fp.Width,
                Height = fp.Height,
                FrontExtent = fp.FrontExtent,
                RearExtent = fp.RearExtent,
                SideExtent = fp.SideExtent,
                CollisionRadius = fp.CollisionRadius,
                // VehicleProfile.Validate / MuJoCo v1 box 几何要求 ShovelLength 严格 > 0；对称无铲车下限夹到 0.1 mm。
                ShovelLength = Math.Max(fp.ShovelLength, 1e-4),
                ShovelWidth = fp.ShovelWidth,
                ShovelHeight = fp.ShovelHeight,
                WheelBase = fp.WheelBase,
                TrackWidth = fp.TrackWidth,
                Mass = pack.Manifest.DefaultMass is { } mass && keepDefaultMass
                    ? mass
                    : profile.Mass,
            };
        }
        if (!MatchEngineHost.UsesMujocoFactory(scenario))
        {
            notices = [LegacyFootprintNotice];
        }
        return scenario with { Vehicles = vehicles };
    }
}
