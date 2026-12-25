using Sim.Core;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.Tests;

public class VehiclePackTweakTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "vehicles", "2027-v3"))
                && File.Exists(Path.Combine(dir.FullName, "replays", "seed-42.json")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("repo root not found");
    }

    private static ParsedStl MakeBoxStl(float hx, float hy, float hz, float ox = 0, float oy = 0, float oz = 0)
    {
        (float X, float Y, float Z)[] v =
        [
            (ox - hx, oy - hy, oz - hz),
            (ox + hx, oy - hy, oz - hz),
            (ox + hx, oy + hy, oz - hz),
            (ox - hx, oy + hy, oz - hz),
            (ox - hx, oy - hy, oz + hz),
            (ox + hx, oy - hy, oz + hz),
            (ox + hx, oy + hy, oz + hz),
            (ox - hx, oy + hy, oz + hz),
        ];
        int[][] faces =
        [
            [0, 2, 1], [0, 3, 2],
            [4, 5, 6], [4, 6, 7],
            [0, 1, 5], [0, 5, 4],
            [2, 3, 7], [2, 7, 6],
            [0, 4, 7], [0, 7, 3],
            [1, 2, 6], [1, 6, 5],
        ];
        var tris = faces.Select(f =>
        {
            var a = v[f[0]];
            var b = v[f[1]];
            var c = v[f[2]];
            return new StlTriangle(0, 0, 1, a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z);
        }).ToArray();
        return BinaryStlReader.Parse(BinaryStlWriter.Write(
            new ParsedStl(tris, new StlBounds(ox - hx, oy - hy, oz - hz, ox + hx, oy + hy, oz + hz))));
    }

    [Fact]
    public void BinaryStlWriter_RoundTripsAndTransformsAroundAabbCenter()
    {
        var box = MakeBoxStl(0.05f, 0.04f, 0.02f, ox: 0.10f, oy: 0.0f, oz: 0.03f);
        var bytes = BinaryStlWriter.Write(box, "roundtrip-test");
        var parsed = BinaryStlReader.Parse(bytes);
        Assert.Equal(box.Triangles.Length, parsed.Triangles.Length);
        Assert.Equal(0.05f, parsed.Bounds.MinX, 5);
        Assert.Equal(0.15f, parsed.Bounds.MaxX, 5);

        // Scale X by 2 around center (0.10) -> [0.00, 0.20], then yaw 90 deg -> Y in [-0.10, +0.10], X in [0.06, 0.14], shift Dz=+0.01.
        var t = new HullTransform(Dx: 0.0, Dy: 0.0, Dz: 0.01, RxDeg: 0, RyDeg: 0, RzDeg: 90, Sx: 2.0, Sy: 1.0, Sz: 1.0);
        var transformed = BinaryStlWriter.Transform(box, t);
        Assert.Equal(0.06f, transformed.Bounds.MinX, 4);
        Assert.Equal(0.14f, transformed.Bounds.MaxX, 4);
        Assert.Equal(-0.10f, transformed.Bounds.MinY, 4);
        Assert.Equal(0.10f, transformed.Bounds.MaxY, 4);
        Assert.Equal(0.02f, transformed.Bounds.MinZ, 4);
        Assert.Equal(0.06f, transformed.Bounds.MaxZ, 4);
        Assert.All(transformed.Triangles, tri =>
        {
            var len = Math.Sqrt(tri.Nx * tri.Nx + tri.Ny * tri.Ny + tri.Nz * tri.Nz);
            Assert.InRange(len, 0.99, 1.01);
        });
    }

    [Fact]
    public void BakeAndSavePack_UpdatesMujocoSha_AndRejectsDeepGroundPenetration()
    {
        var root = FindRepoRoot();
        var original = VehiclePackHost.TryLoadPack("2027-v3", root)!;
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pack-tweak-{Guid.NewGuid():N}");
        var badDir = Path.Combine(Path.GetTempPath(), $"pack-bad-{Guid.NewGuid():N}");
        try
        {
            var tweakedHulls = original.Hulls
                .Select((h, i) => (
                    h.Spec,
                    i == 0
                        ? BinaryStlWriter.Transform(h.Parsed, new HullTransform(Dz: 0.005))
                        : h.Parsed))
                .ToList();
            var tweakedManifest = original.Manifest with { Id = "2027-v3-tweak-test", Name = "Tweaked Test" };
            var saved = VehiclePackHost.BakeAndSavePack(tmpDir, tweakedManifest, tweakedHulls, original.ResolvedVisualGlbPath);
            Assert.Equal("2027-v3-tweak-test", saved.Manifest.Id);
            Assert.True(saved.Manifest.Footprint2d.Length > 0);

            var baseScenario = new Scenario
            {
                Id = "pack-tweak-test",
                Seed = 42,
                Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
                Blocks = OfficialLayout.Blocks,
                Vehicles = new Dictionary<string, VehicleProfile>
                {
                    [RoleNames.Us] = new VehicleProfile { Id = "us", CollisionPack = "2027-v3" },
                    [RoleNames.Them] = new VehicleProfile { Id = "them" },
                },
            };
            var tweakedScenario = baseScenario with
            {
                Vehicles = new Dictionary<string, VehicleProfile>(baseScenario.Vehicles, StringComparer.Ordinal)
                {
                    [RoleNames.Us] = baseScenario.Vehicles[RoleNames.Us] with { CollisionPack = tmpDir },
                },
            };
            static GeneratedModel GenFor(Scenario s)
            {
                var prepared = VehiclePackHost.PrepareScenario(s, out _);
                var field = new FieldModel(prepared.Field);
                var us = new RobotRuntime
                {
                    Role = RoleNames.Us, Name = "Us", X = 1.9, Y = 1.5, Th = 0,
                    Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Us]),
                    R = prepared.Vehicles[RoleNames.Us].CollisionRadius,
                };
                var them = new RobotRuntime
                {
                    Role = RoleNames.Them, Name = "Them", X = 1.9, Y = 2.3, Th = Math.PI,
                    Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Them]),
                    R = prepared.Vehicles[RoleNames.Them].CollisionRadius,
                };
                var ctx = new PhysicsBackendContext(prepared, field, SimParameters.FromDictionary(prepared.Parameters),
                    us, them, [], new EventBus(), 0, 0);
                return MujocoModel.GenerateDetailed(ctx);
            }
            var baseGen = GenFor(baseScenario);
            var tweakedGen = GenFor(tweakedScenario);
            Assert.NotEqual(baseGen.Sha256, tweakedGen.Sha256);

            // Deep ground penetration (< -5 mm) must be refused on save.
            var sinkingHulls = original.Hulls
                .Select(h => (h.Spec, BinaryStlWriter.Transform(h.Parsed, new HullTransform(Dz: -0.080))))
                .ToList();
            Assert.Throws<InvalidDataException>(() =>
                VehiclePackHost.BakeAndSavePack(badDir, tweakedManifest, sinkingHulls));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(badDir)) Directory.Delete(badDir, recursive: true);
        }
    }
}
