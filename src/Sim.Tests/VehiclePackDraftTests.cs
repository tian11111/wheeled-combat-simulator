using Sim.Core;
using Sim.GodotShell;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.Tests;

public sealed class VehiclePackDraftTests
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

    private static ResolvedVehiclePack LoadBuiltIn2027V3(out string repoRoot)
    {
        repoRoot = FindRepoRoot();
        var pack = VehiclePackHost.TryLoadPack("2027-v3", repoRoot);
        Assert.NotNull(pack);
        return pack!;
    }

    private static VehiclePackDraft CreateDraftFrom2027V3(out ResolvedVehiclePack pack, out string repoRoot)
    {
        pack = LoadBuiltIn2027V3(out repoRoot);
        var hulls = pack.Hulls.Select(h => (h.Spec, h.Parsed)).ToList();
        return new VehiclePackDraft(pack.Manifest, hulls, pack.ResolvedVisualGlbPath);
    }

    private static ParsedStl MakeBoxStl(float hx, float hy, float hz, float ox = 0f, float oy = 0f, float oz = 0f)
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

    private static List<WheelSpec> StandardWheels() =>
    [
        new WheelSpec { Name = "front_left", X = 0.07, Y = 0.11, Z = 0.0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
        new WheelSpec { Name = "front_right", X = 0.07, Y = -0.11, Z = 0.0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
        new WheelSpec { Name = "rear_left", X = -0.07, Y = 0.11, Z = 0.0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
        new WheelSpec { Name = "rear_right", X = -0.07, Y = -0.11, Z = 0.0, Radius = 0.0325, HalfWidth = 0.0145, Mass = 0.03 },
    ];

    private static GeneratedModel GenerateModelForPack(string packRef, string? repoRoot)
    {
        var baseScenario = new Scenario
        {
            Id = "vehicle-pack-draft-test",
            Seed = 42,
            Physics = new PhysicsSpec { Backend = PhysicsSpec.Mujoco, ModelVersion = PhysicsSpec.MujocoModelV2 },
            Blocks = OfficialLayout.Blocks,
            Vehicles = new Dictionary<string, VehicleProfile>(StringComparer.Ordinal)
            {
                [RoleNames.Us] = new VehicleProfile { Id = "us", CollisionPack = packRef },
                [RoleNames.Them] = new VehicleProfile { Id = "them" },
            },
        };
        var prepared = VehiclePackHost.PrepareScenario(baseScenario, out _, repoRoot);
        var field = new FieldModel(prepared.Field);
        var us = new RobotRuntime
        {
            Role = RoleNames.Us,
            Name = "Us",
            X = 1.9,
            Y = 1.5,
            Th = 0,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Us]),
            R = prepared.Vehicles[RoleNames.Us].CollisionRadius,
        };
        var them = new RobotRuntime
        {
            Role = RoleNames.Them,
            Name = "Them",
            X = 1.9,
            Y = 2.3,
            Th = Math.PI,
            Vehicle = VehicleNormalizer.Normalize(prepared.Vehicles[RoleNames.Them]),
            R = prepared.Vehicles[RoleNames.Them].CollisionRadius,
        };
        var ctx = new PhysicsBackendContext(
            prepared,
            field,
            SimParameters.FromDictionary(prepared.Parameters),
            us,
            them,
            [],
            new EventBus(),
            0,
            0);
        return MujocoModel.GenerateDetailed(ctx);
    }

    [Fact]
    public void HullTransformCrud_NudgeClampAndLosslessReset()
    {
        var draft = CreateDraftFrom2027V3(out var pack, out _);
        var originalStl = pack.Hulls[0].Parsed;
        var originalBounds = originalStl.Bounds;

        Assert.False(draft.IsDirty);
        Assert.True(draft.Hulls[0].Transform.IsIdentity);
        Assert.Equal(originalBounds, draft.GetEffectiveStl(0).Bounds);
        Assert.Same(originalStl, draft.GetEffectiveStl(0));

        // Out-of-range indices are safely ignored without pushing history.
        draft.SetHullTransform(-1, new HullTransform(Dx: 0.01));
        draft.SetHullTransform(draft.Hulls.Count, new HullTransform(Dx: 0.01));
        draft.NudgeHull(-1, 0.01, 0, 0);
        draft.ResetHullTransform(draft.Hulls.Count);
        Assert.Equal(0, draft.UndoCount);
        Assert.False(draft.IsDirty);

        // Set transform and verify non-identity + shifted bounds.
        var transform = new HullTransform(Dx: 0.01, Dy: -0.02, Dz: 0.015, RxDeg: 5, RyDeg: -3, RzDeg: 10, Sx: 1.2, Sy: 0.9, Sz: 1.1);
        draft.SetHullTransform(0, transform);
        Assert.True(draft.IsDirty);
        Assert.False(draft.Hulls[0].Transform.IsIdentity);
        Assert.NotEqual(originalBounds, draft.GetEffectiveStl(0).Bounds);

        // Nudge accumulates translation cleanly.
        draft.NudgeHull(0, 0.005, 0.004, -0.003);
        Assert.Equal(0.015, draft.Hulls[0].Transform.Dx, 9);
        Assert.Equal(-0.016, draft.Hulls[0].Transform.Dy, 9);
        Assert.Equal(0.012, draft.Hulls[0].Transform.Dz, 9);

        // Scale values are clamped to [HullTransform.MinScale, HullTransform.MaxScale] ([0.05, 5.0]).
        draft.SetHullTransform(0, new HullTransform(Sx: 0.001, Sy: 99.0, Sz: -2.0));
        Assert.Equal(HullTransform.MinScale, draft.Hulls[0].Transform.Sx, 9);
        Assert.Equal(HullTransform.MaxScale, draft.Hulls[0].Transform.Sy, 9);
        Assert.Equal(HullTransform.MinScale, draft.Hulls[0].Transform.Sz, 9);

        // Reset returns exact original ParsedStl bounds losslessly.
        draft.ResetHullTransform(0);
        Assert.True(draft.Hulls[0].Transform.IsIdentity);
        var restored = draft.GetEffectiveStl(0);
        Assert.Same(originalStl, restored);
        Assert.Equal(originalBounds, restored.Bounds);
    }

    [Fact]
    public void SetHullMeta_UpdatesRoleMassFrictionClonedAndClearsFriction()
    {
        var draft = CreateDraftFrom2027V3(out _, out _);
        var callerFriction = new[] { 0.42, 0.01, 0.002 };

        draft.SetHullMeta(0, role: "shovel", massFraction: 0.75, friction: callerFriction);
        callerFriction[0] = 9.99;

        Assert.Equal("shovel", draft.Hulls[0].Spec.Role);
        Assert.Equal("shovel", draft.Manifest.Hulls[0].Role);
        Assert.Equal(0.75, draft.Hulls[0].Spec.MassFraction, 9);
        Assert.Equal(0.75, draft.Manifest.Hulls[0].MassFraction, 9);
        Assert.Equal([0.42, 0.01, 0.002], draft.Hulls[0].Spec.Friction!);
        Assert.Equal([0.42, 0.01, 0.002], draft.Manifest.Hulls[0].Friction!);

        // Non-positive massFraction clamps to 0.0001.
        draft.SetHullMeta(0, massFraction: 0.0);
        Assert.Equal(0.0001, draft.Hulls[0].Spec.MassFraction, 9);

        // Clearing friction sets both draft hull spec and manifest hull spec to null.
        draft.SetHullMeta(0, clearFriction: true);
        Assert.Null(draft.Hulls[0].Spec.Friction);
        Assert.Null(draft.Manifest.Hulls[0].Friction);
    }

    [Fact]
    public void WheelEditing_MirrorPairIndependentResetAndAxleHeight()
    {
        var draft = CreateDraftFrom2027V3(out var pack, out _);
        var baseFl = pack.Manifest.Wheels.Single(w => w.Name == "front_left");
        var baseFr = pack.Manifest.Wheels.Single(w => w.Name == "front_right");
        var baseRl = pack.Manifest.Wheels.Single(w => w.Name == "rear_left");
        var baseRr = pack.Manifest.Wheels.Single(w => w.Name == "rear_right");
        var baseAxleHeight = draft.ComputeAxleHeight();

        Assert.Equal("front_right", VehiclePackDraft.PairedWheelName("front_left"));
        Assert.Equal("front_left", VehiclePackDraft.PairedWheelName("front_right"));
        Assert.Equal("rear_right", VehiclePackDraft.PairedWheelName("rear_left"));
        Assert.Equal("rear_left", VehiclePackDraft.PairedWheelName("rear_right"));
        Assert.Null(VehiclePackDraft.PairedWheelName("unknown"));

        // Unknown wheel name does not record undo entry.
        draft.SetWheel("middle_wheel", baseFl with { X = 0.2 }, mirrorPair: true);
        Assert.Equal(0, draft.UndoCount);

        // Mirror front pair (front_left -> front_right).
        var editedFl = new WheelSpec
        {
            Name = "ignored",
            X = baseFl.X + 0.01,
            Y = baseFl.Y + 0.008,
            Z = baseFl.Z - 0.004,
            Radius = baseFl.Radius + 0.006,
            HalfWidth = baseFl.HalfWidth + 0.002,
            Mass = baseFl.Mass + 0.01,
        };
        draft.SetWheel("front_left", editedFl, mirrorPair: true);
        var curFl = draft.Wheels.Single(w => w.Name == "front_left");
        var curFr = draft.Wheels.Single(w => w.Name == "front_right");
        Assert.Equal("front_left", curFl.Name);
        Assert.Equal("front_right", curFr.Name);
        Assert.Equal(editedFl.X, curFr.X, 9);
        Assert.Equal(-editedFl.Y, curFr.Y, 9);
        Assert.Equal(editedFl.Z, curFr.Z, 9);
        Assert.Equal(editedFl.Radius, curFr.Radius, 9);
        Assert.Equal(editedFl.HalfWidth, curFr.HalfWidth, 9);
        Assert.Equal(editedFl.Mass, curFr.Mass, 9);

        // Axle height reflects updated wheel Z and Radius (max(Radius - Z)).
        var expectedAxle = draft.Wheels.Max(w => w.Radius - w.Z);
        Assert.Equal(expectedAxle, draft.ComputeAxleHeight(), 9);
        Assert.NotEqual(baseAxleHeight, draft.ComputeAxleHeight());

        // Mirror rear pair (rear_right -> rear_left).
        var editedRr = new WheelSpec
        {
            Name = "rear_right",
            X = baseRr.X - 0.005,
            Y = baseRr.Y - 0.006,
            Z = baseRr.Z + 0.002,
            Radius = baseRr.Radius + 0.001,
            HalfWidth = baseRr.HalfWidth + 0.001,
            Mass = baseRr.Mass + 0.005,
        };
        draft.SetWheel("rear_right", editedRr, mirrorPair: true);
        var curRl = draft.Wheels.Single(w => w.Name == "rear_left");
        Assert.Equal(editedRr.X, curRl.X, 9);
        Assert.Equal(-editedRr.Y, curRl.Y, 9);
        Assert.Equal(editedRr.Z, curRl.Z, 9);
        Assert.Equal(editedRr.Radius, curRl.Radius, 9);
        Assert.Equal(editedRr.HalfWidth, curRl.HalfWidth, 9);
        Assert.Equal(editedRr.Mass, curRl.Mass, 9);

        // Reset rear pair back to baseline.
        draft.ResetWheel("rear_right", mirrorPair: true);
        Assert.Equal(baseRr, draft.Wheels.Single(w => w.Name == "rear_right"));
        Assert.Equal(baseRl.X, draft.Wheels.Single(w => w.Name == "rear_left").X, 9);
        Assert.Equal(-baseRr.Y, draft.Wheels.Single(w => w.Name == "rear_left").Y, 9);

        // Independent edit (mirrorPair: false) leaves pair untouched.
        draft.SetWheel("front_left", curFl with { X = baseFl.X + 0.03 }, mirrorPair: false);
        Assert.Equal(baseFl.X + 0.03, draft.Wheels.Single(w => w.Name == "front_left").X, 9);
        Assert.Equal(editedFl.X, draft.Wheels.Single(w => w.Name == "front_right").X, 9);

        // Reset single wheel leaves its pair unchanged; resetting with mirrorPair restores both.
        draft.ResetWheel("front_left", mirrorPair: false);
        Assert.Equal(baseFl, draft.Wheels.Single(w => w.Name == "front_left"));
        Assert.Equal(editedFl.X, draft.Wheels.Single(w => w.Name == "front_right").X, 9);
        draft.ResetWheel("front_left", mirrorPair: true);
        Assert.Equal(baseFr.X, draft.Wheels.Single(w => w.Name == "front_right").X, 9);
        Assert.Equal(baseAxleHeight, draft.ComputeAxleHeight(), 9);
    }

    [Fact]
    public void Ballast_SetClonesSafelyAndResetRestoresBaseline()
    {
        var draft = CreateDraftFrom2027V3(out var pack, out _);
        var baseline = pack.Manifest.Ballast;
        var callerHalfSize = new[] { 0.08, 0.09, 0.004 };
        var updated = new BallastSpec
        {
            X = 0.02,
            Y = -0.01,
            Z = -0.012,
            HalfSize = callerHalfSize,
            Mass = 1.4,
        };

        draft.SetBallast(updated);
        callerHalfSize[0] = 0.99;

        Assert.Equal(0.02, draft.Ballast.X, 9);
        Assert.Equal(-0.01, draft.Ballast.Y, 9);
        Assert.Equal(-0.012, draft.Ballast.Z, 9);
        Assert.Equal(1.4, draft.Ballast.Mass, 9);
        Assert.Equal([0.08, 0.09, 0.004], draft.Ballast.HalfSize);

        // Original manifest ballast stays untouched.
        Assert.NotEqual(updated.Mass, baseline.Mass);

        draft.ResetBallast();
        Assert.Equal(baseline.X, draft.Ballast.X, 9);
        Assert.Equal(baseline.Y, draft.Ballast.Y, 9);
        Assert.Equal(baseline.Z, draft.Ballast.Z, 9);
        Assert.Equal(baseline.Mass, draft.Ballast.Mass, 9);
        Assert.Equal(baseline.HalfSize, draft.Ballast.HalfSize);
    }

    [Fact]
    public void Clearance_ReportsOkWarningAndErrorTiersWithNonEmptyText()
    {
        var draft = CreateDraftFrom2027V3(out _, out _);
        var baseClearance = draft.MinClearanceMeters;

        void ShiftAllHullsToClearance(double targetClearanceMeters)
        {
            var dz = targetClearanceMeters - baseClearance;
            draft.BeginGroup();
            for (var i = 0; i < draft.Hulls.Count; i++)
            {
                draft.SetHullTransform(i, new HullTransform(Dz: dz));
            }
            draft.EndGroup();
        }

        // Ok tier: >= +1 mm
        ShiftAllHullsToClearance(0.004);
        Assert.True(draft.MinClearanceMeters >= VehicleCollisionPackConstants.RecommendedMinClearanceMeters);
        Assert.Equal(PackClearanceSeverity.Ok, draft.ClearanceSeverity);
        Assert.False(string.IsNullOrWhiteSpace(draft.ClearanceText));
        Assert.Contains("正常", draft.ClearanceText);

        // Warning tier: [-5 mm, +1 mm)
        ShiftAllHullsToClearance(-0.002);
        Assert.InRange(
            draft.MinClearanceMeters,
            VehicleCollisionPackConstants.MinAllowedClearanceMeters,
            VehicleCollisionPackConstants.RecommendedMinClearanceMeters);
        Assert.Equal(PackClearanceSeverity.Warning, draft.ClearanceSeverity);
        Assert.False(string.IsNullOrWhiteSpace(draft.ClearanceText));
        Assert.Contains("警告", draft.ClearanceText);

        // Error tier: < -5 mm
        ShiftAllHullsToClearance(-0.010);
        Assert.True(draft.MinClearanceMeters < VehicleCollisionPackConstants.MinAllowedClearanceMeters);
        Assert.Equal(PackClearanceSeverity.Error, draft.ClearanceSeverity);
        Assert.False(string.IsNullOrWhiteSpace(draft.ClearanceText));
        Assert.Contains("禁止保存", draft.ClearanceText);
    }

    [Fact]
    public void UndoRedo_CoalescesGroupsCapsHistoryAndUndoesResetAll()
    {
        var draft = CreateDraftFrom2027V3(out var pack, out _);

        // Empty group pushes nothing.
        draft.BeginGroup();
        draft.EndGroup();
        Assert.False(draft.CanUndo);
        Assert.Equal(0, draft.UndoCount);

        // Multiple drag nudges inside BeginGroup/EndGroup coalesce into 1 undo step.
        draft.BeginGroup();
        draft.BeginGroup(); // re-entrant call is ignored cleanly
        for (var i = 0; i < 5; i++)
        {
            draft.NudgeHull(0, 0.001, 0.002, 0.003);
        }
        draft.EndGroup();
        Assert.Equal(1, draft.UndoCount);
        Assert.Equal(0.005, draft.Hulls[0].Transform.Dx, 9);
        Assert.Equal(0.010, draft.Hulls[0].Transform.Dy, 9);
        Assert.Equal(0.015, draft.Hulls[0].Transform.Dz, 9);

        Assert.True(draft.Undo());
        Assert.True(draft.Hulls[0].Transform.IsIdentity);
        Assert.True(draft.CanRedo);
        Assert.Equal(1, draft.RedoCount);

        Assert.True(draft.Redo());
        Assert.Equal(0.005, draft.Hulls[0].Transform.Dx, 9);
        Assert.False(draft.CanRedo);

        // New edit clears redo stack.
        Assert.True(draft.Undo());
        Assert.True(draft.CanRedo);
        draft.SetHullTransform(0, new HullTransform(Dx: 0.02));
        Assert.False(draft.CanRedo);
        Assert.Equal(0, draft.RedoCount);

        // ResetAll is undoable.
        var editedWheel = pack.Manifest.Wheels[0] with { X = pack.Manifest.Wheels[0].X + 0.02 };
        draft.SetWheel(editedWheel.Name, editedWheel);
        draft.SetBallast(pack.Manifest.Ballast with { Mass = 2.0 });
        draft.ResetAll();
        Assert.True(draft.Hulls[0].Transform.IsIdentity);
        Assert.Equal(pack.Manifest.Wheels[0].X, draft.Wheels[0].X, 9);
        Assert.Equal(pack.Manifest.Ballast.Mass, draft.Ballast.Mass, 9);

        Assert.True(draft.Undo());
        Assert.Equal(0.02, draft.Hulls[0].Transform.Dx, 9);
        Assert.Equal(editedWheel.X, draft.Wheels[0].X, 9);
        Assert.Equal(2.0, draft.Ballast.Mass, 9);

        // MaxHistory cap (64) is enforced.
        var capDraft = CreateDraftFrom2027V3(out _, out _);
        for (var i = 1; i <= VehiclePackDraft.MaxHistory + 16; i++)
        {
            capDraft.SetHullTransform(0, new HullTransform(Dx: i * 0.001));
        }
        Assert.Equal(VehiclePackDraft.MaxHistory, capDraft.UndoCount);
        var undone = 0;
        while (capDraft.Undo())
        {
            undone++;
        }
        Assert.Equal(VehiclePackDraft.MaxHistory, undone);
        Assert.False(capDraft.CanUndo);
        Assert.False(capDraft.Undo());
        Assert.Equal(0.016, capDraft.Hulls[0].Transform.Dx, 9);
    }

    [Fact]
    public void BakeSaveReloadAndMujocoGenerate_ChangesModelShaAndRecomputesFootprint()
    {
        var draft = CreateDraftFrom2027V3(out _, out var repoRoot);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pack-draft-e2e-{Guid.NewGuid():N}");
        try
        {
            draft.SetPackMeta(id: "2027-v3-draft-e2e", name: "2027-v3 Draft E2E", description: "Unit test baked pack");
            draft.SetHullTransform(0, new HullTransform(Dz: 0.005, RzDeg: 2.0));
            draft.SetWheel("front_left", draft.Wheels.Single(w => w.Name == "front_left") with { X = draft.Wheels.Single(w => w.Name == "front_left").X + 0.008 }, mirrorPair: true);
            draft.SetBallast(draft.Ballast with { Z = draft.Ballast.Z - 0.002 });

            var expectedFootprint = draft.RecomputedFootprint2d;
            var baked = draft.BakeHulls();
            var saved = VehiclePackHost.BakeAndSavePack(
                tmpDir,
                draft.Manifest,
                baked,
                draft.SourceVisualGlbAbsolutePath);

            Assert.Equal("2027-v3-draft-e2e", saved.Manifest.Id);
            Assert.Empty(saved.Manifest.Validate());

            var reloaded = VehiclePackHost.TryLoadPack(tmpDir, repoRoot);
            Assert.NotNull(reloaded);
            Assert.Equal(expectedFootprint, reloaded!.Manifest.Footprint2d);
            Assert.True(reloaded.Manifest.Footprint2d.Length > 0);
            Assert.True(reloaded.Manifest.Footprint2d.Width > 0);
            Assert.True(reloaded.Manifest.Footprint2d.WheelBase > 0);

            var baseModel = GenerateModelForPack("2027-v3", repoRoot);
            var reloadedModel = GenerateModelForPack(tmpDir, repoRoot);
            Assert.NotEqual(baseModel.Sha256, reloadedModel.Sha256);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
            {
                Directory.Delete(tmpDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Footprint2DCalculator_RecomputeWithoutShovelHulls_SetsShovelLengthToZero()
    {
        var chassis = MakeBoxStl(hx: 0.09f, hy: 0.08f, hz: 0.03f, ox: 0.0f, oy: 0.0f, oz: 0.02f);
        var spec = new CollisionHullSpec
        {
            Name = "chassis",
            File = "hull_chassis.stl",
            MassFraction = 1.0,
            Role = "chassis",
        };
        var wheels = StandardWheels();

        var fp = Footprint2DCalculator.Recompute([(spec, chassis)], wheels);
        Assert.Equal(0.0, fp.ShovelLength);
        Assert.Equal(0.0, fp.ShovelHeight);
        Assert.Equal(fp.Width, fp.ShovelWidth);
        Assert.True(fp.Length > 0);
        Assert.True(fp.Width > 0);
        Assert.True(fp.Height > 0);
        Assert.True(fp.WheelBase > 0);
        Assert.True(fp.TrackWidth > 0);
        Assert.True(fp.CollisionRadius > 0);

        var manifest = new VehicleCollisionPackManifest
        {
            Id = "no-shovel-pack",
            Name = "无铲测试包",
            Hulls = [spec],
            Wheels = wheels,
            Ballast = new BallastSpec(),
            Footprint2d = fp,
        };
        Assert.Empty(manifest.Validate());
    }
}
