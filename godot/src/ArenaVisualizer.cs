// 纯展示层: 把 SnapshotView 投影出的 RenderFrame 摆到场景里。所有网格由基本
// 图元程序化生成; Godot 物理只做静态摆放, 不参与判分 (design: 非权威)。
//
// 场地几何完全来自 Scenario (ArenaVisualizer.Configure): 外场/擂台/走道/围栏/
// 出发区/能量块尺寸均读取 FieldParams, 不存在第二份官方常量。场地的整体平移与
// 旋转 (field.pose) 通过 ArenaRoot 节点变换呈现; 机器人和能量块使用仿真世界
// 坐标, 挂在 ArenaVisualizer 根下, 不受 ArenaRoot 变换影响。
// 台面显示是 visual-only 官方外观 (规则第 10 页: 四角纯黑→中心纯白径向渐变,
// FieldGrayTextureMap.OfficialSurfaceLuminance) + 几何红区 (白"武"独立层);
// 传感器 0–1000 语义 (FieldModel.FieldGrayLocal) 不进入显示纹理, 也不被显示层
// 改写 — 两种灰度语义严格分离。

using Godot;
using Sim.Core;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.GodotShell;

public partial class ArenaVisualizer : Node3D
{
    private const float WallThickness = 0.04f;
    private const float SurfaceVisualLift = 0.001f;
    private const float BlockContactShadowLift = 0.0005f;
    private const float BlockContactShadowScale = 1.25f;
    // 主光 (DirectionalLight3D) 从世界上方偏 (+X,+Z) 照来; 阴影盘顺光平移到
    // 地面可见处 (块底边之外), 低角度近距观察时提供"落地"线索。
    private const float BlockShadowOffsetX = -0.12f;
    private const float BlockShadowOffsetZ = -0.22f;

    private static readonly Color FloorColor = new(0.16f, 0.18f, 0.22f);
    // 台面外观: 台面走道深灰、台面四角纯黑→中心纯白径向渐变、中央红区(白"武")。
    // 底座侧面 2026-09-27 按用户指示改为黑色 (旧值遵官方效果图用白 0.93, 要回退
    // 只需改这一个常量); 侧面与裙边同色, 整条边缘读作一个黑色基座。
    private static readonly Color PlatformSideColor = new(0.02f, 0.02f, 0.025f);
    private static readonly Color RedZoneColor = new(0.85f, 0.15f, 0.13f);
    private static readonly Color UsColor = new(0.28f, 0.48f, 0.95f);
    private static readonly Color ThemColor = new(0.92f, 0.30f, 0.28f);
    // 能量块外观取自规则 PDF 第 11 页示意图: 白色贴纸上是黄绿色闪电
    // 圆环 (增益) 或紫色警示圆环叠红色叉号 (减益), 不是语义化的 +/− 字符。
    private const string BuffTexturePath = "res://assets/energy/energy-buff-official.png";
    private const string DebuffTexturePath = "res://assets/energy/energy-debuff-official.png";
    private static readonly Color RingOn = new(0.35f, 0.92f, 0.45f);
    private static readonly Color RingOff = new(0.42f, 0.44f, 0.50f);
    private static readonly Color StartZoneUs = new(0.95f, 0.85f, 0.15f);   // 纯黄出发区
    private static readonly Color StartZoneThem = new(0.15f, 0.35f, 0.95f); // 纯蓝出发区

    private Node3D? _arenaRoot;
    private readonly List<MeshInstance3D> _blockNodes = [];
    private Node3D? _usRoot;
    private Node3D? _themRoot;
    private MeshInstance3D? _usRing;
    private MeshInstance3D? _themRing;
    private MeshInstance3D? _usShadow;
    private MeshInstance3D? _themShadow;
    private MeshInstance3D? _usTeamStrip;
    private MeshInstance3D? _themTeamStrip;
    private float _blockSize = 0.15f;
    private StandardMaterial3D? _buffBlockMaterial;
    private StandardMaterial3D? _debuffBlockMaterial;
    private StandardMaterial3D? _outBuffBlockMaterial;
    private StandardMaterial3D? _outDebuffBlockMaterial;
    private StandardMaterial3D? _blockContactShadowMaterial;
    // 登台指示环的两种状态材质：懒创建一次，ApplyRobot 只切换指向（避免逐帧新建）。
    private StandardMaterial3D? _ringMaterialOn;
    private StandardMaterial3D? _ringMaterialOff;
    private MeshInstance3D? _debugLinesNode;
    private MeshInstance3D? _debugMarkersNode;
    private ImmediateMesh? _debugLinesMesh;
    private ImmediateMesh? _debugMarkersMesh;
    private MeshInstance3D? _reviewTrailLinesNode;
    private MeshInstance3D? _reviewTrailTrianglesNode;
    private ImmediateMesh? _reviewTrailLinesMesh;
    private ImmediateMesh? _reviewTrailTrianglesMesh;
    private StandardMaterial3D? _debugOverlayMaterial;
    private Texture2D? _buffBlockTexture;
    private Texture2D? _debuffBlockTexture;
    private ArrayMesh? _energyBlockMesh;
    private float _energyBlockMeshSize = -1f;
    private float _platformTop;
    private bool _materialDetailEnabled = true;

    // 程序化细节纹理只创建一次，所有材质工厂共享。它们是 Godot 内置 NoiseTexture2D
    // 资源，不写入 Scenario/Snapshot，也不依赖外部贴图。
    private static NoiseTexture2D? _albedoDetailTexture;
    private static NoiseTexture2D? _roughnessDetailTexture;

    private Scenario? _scenario;

    private sealed record RolePackRenderData(
        string PackKey,
        ResolvedVehiclePack Pack,
        IReadOnlyList<(string Role, IReadOnlyList<StlEdge> Edges)> HullWireframes,
        double AxleHeight);

    private RolePackRenderData? _usPackData;
    private RolePackRenderData? _themPackData;
    private Node3D? _usPackVisual;
    private Node3D? _themPackVisual;

    /// <summary>The scenario the arena was last configured from (null before the first Configure).</summary>
    public Scenario? CurrentScenario => _scenario;

    /// <summary>Robot visual root node for a role (null before Configure).</summary>
    public Node3D? RobotRoot(string role) => role == RoleNames.Us ? _usRoot : _themRoot;

    /// <summary>Presentation-only material-detail toggle for visual A/B captures.
    /// Set before <see cref="Configure"/>; it never changes simulation data.</summary>
    public bool MaterialDetailEnabled
    {
        get => _materialDetailEnabled;
        set => _materialDetailEnabled = value;
    }

    private StandardMaterial3D RingMaterialOn => _ringMaterialOn ??= MakeEmissive(RingOn, 0.8f);
    private StandardMaterial3D RingMaterialOff => _ringMaterialOff ??= MakeMatte(RingOff);

    public override void _Ready()
    {
        // 机器人在 Configure 时按场景碰撞半径构建; 未配置时保持空场景。
        _arenaRoot = new Node3D { Name = "ArenaRoot" };
        AddChild(_arenaRoot);
        EnsureDebugOverlayNodes();
    }

    /// <summary>Rebuilds the static arena geometry (and robot visuals on first call) from a scenario.</summary>
    public void Configure(Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        _scenario = scenario;
        RebuildArena(scenario);

        if (_usRoot is null)
        {
            var usRadius = RobotRadiusFor(scenario, RoleNames.Us);
            var themRadius = RobotRadiusFor(scenario, RoleNames.Them);
            _usRoot = BuildRobot(UsColor, usRadius);
            _usRoot.Name = "UsRobot";
            AddChild(_usRoot);
            _usRing = _usRoot.GetNodeOrNull<MeshInstance3D>("Ring");
            _usShadow = _usRoot.GetNodeOrNull<MeshInstance3D>("ContactShadow");
            _usTeamStrip = _usRoot.GetNodeOrNull<MeshInstance3D>("TeamStrip");

            _themRoot = BuildRobot(ThemColor, themRadius);
            _themRoot.Name = "ThemRobot";
            AddChild(_themRoot);
            _themRing = _themRoot.GetNodeOrNull<MeshInstance3D>("Ring");
            _themShadow = _themRoot.GetNodeOrNull<MeshInstance3D>("ContactShadow");
            _themTeamStrip = _themRoot.GetNodeOrNull<MeshInstance3D>("TeamStrip");
        }
    }

    /// <summary>
    /// 按当前场景为 us/them 准备碰撞包自动 3D 渲染节点与 F3 预计算锐边线框；
    /// 未配置碰撞包的 role 自动清理程序化包网格，回归原有 primitive / glb 展示。
    /// </summary>
    public void ConfigureCollisionPacks(Scenario scenario, string? repoRoot = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ConfigureRoleCollisionPack(RoleNames.Us, UsColor, scenario, repoRoot, ref _usPackData, ref _usPackVisual);
        ConfigureRoleCollisionPack(RoleNames.Them, ThemColor, scenario, repoRoot, ref _themPackData, ref _themPackVisual);
    }

    public string? PackVisualGlbPath(string role)
        => (role == RoleNames.Us ? _usPackData : _themPackData)?.Pack.ResolvedVisualGlbPath;

    public bool HasPackVisual(string role)
        => (role == RoleNames.Us ? _usPackVisual : _themPackVisual) is not null;

    /// <summary>
    /// 切换“碰撞包自动 3D 模型”可见性: 开启时显示 PackVisual 并让位 primitive 分件(保留登台 Ring);
    /// 关闭时只隐藏 PackVisual (primitive 分件由 RobotModelLoader 控制)。
    /// </summary>
    public void SetPackVisualVisible(string role, bool visible)
    {
        var visual = role == RoleNames.Us ? _usPackVisual : _themPackVisual;
        if (visual is not null)
        {
            visual.Visible = visible;
        }
        var root = RobotRoot(role);
        if (root is null || !visible)
        {
            return;
        }
        foreach (var child in root.GetChildren())
        {
            if (child is Node3D part && part.HasMeta("primitivePart"))
            {
                part.Visible = false;
            }
        }
    }

    private void ConfigureRoleCollisionPack(string role, Color teamColor, Scenario scenario, string? repoRoot,
        ref RolePackRenderData? cachedData, ref Node3D? cachedVisual)
    {
        var root = RobotRoot(role);
        var packRef = scenario.Vehicles is not null
            && scenario.Vehicles.TryGetValue(role, out var vehicle)
            && vehicle is not null
            && !string.IsNullOrWhiteSpace(vehicle.CollisionPack)
            ? vehicle.CollisionPack.Trim()
            : null;

        if (packRef is null || root is null)
        {
            ClearRolePackVisual(ref cachedData, ref cachedVisual);
            return;
        }

        ResolvedVehiclePack? pack;
        try
        {
            pack = VehiclePackHost.TryLoadPack(packRef, repoRoot);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            GD.PrintErr($"[models] 碰撞包加载失败 ({role}={packRef}): {ex.Message}");
            ClearRolePackVisual(ref cachedData, ref cachedVisual);
            return;
        }
        if (pack is null)
        {
            ClearRolePackVisual(ref cachedData, ref cachedVisual);
            return;
        }

        ClearRolePackVisual(ref cachedData, ref cachedVisual);
        var wireframes = new List<(string Role, IReadOnlyList<StlEdge> Edges)>(pack.Hulls.Count);
        foreach (var hull in pack.Hulls)
        {
            wireframes.Add((hull.Spec.Role ?? "chassis",
                BinaryStlReader.ExtractWireframeEdges(hull.Parsed, creaseAngleDeg: 18.0, maxEdges: 360)));
        }
        cachedData = new RolePackRenderData(
            $"{pack.DirectoryPath}|{pack.Manifest.Id}",
            pack,
            wireframes,
            pack.Manifest.ComputeAxleHeight());
        cachedVisual = BuildPackVisualRoot(pack, teamColor, cachedData.AxleHeight);
        root.AddChild(cachedVisual);
    }

    private static void ClearRolePackVisual(ref RolePackRenderData? data, ref Node3D? visual)
    {
        data = null;
        if (visual is not null)
        {
            visual.GetParent()?.RemoveChild(visual);
            visual.Free();
            visual = null;
        }
    }

    private Node3D BuildPackVisualRoot(ResolvedVehiclePack pack, Color teamColor, double axleHeight)
    {
        var axleH = (float)axleHeight;
        var root = new Node3D { Name = "PackVisual", Visible = false };
        var chassisMat = MakePaintedMetal(teamColor, 0.20f, 0.46f);
        chassisMat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        var shovelMat = MakePaintedMetal(teamColor.Lightened(0.24f), 0.56f, 0.28f);
        shovelMat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        var tireMat = MakeMatte(new Color(0.07f, 0.075f, 0.09f));
        var hubMat = MakePaintedMetal(teamColor.Darkened(0.45f), 0.35f, 0.42f);

        foreach (var hull in pack.Hulls)
        {
            var isShovel = string.Equals(hull.Spec.Role, "shovel", StringComparison.OrdinalIgnoreCase);
            var mesh = BuildHullArrayMesh(hull.Parsed, axleH);
            root.AddChild(new MeshInstance3D
            {
                Name = $"Hull_{hull.Spec.Name}",
                Mesh = mesh,
                MaterialOverride = isShovel ? shovelMat : chassisMat,
            });
        }

        foreach (var w in pack.Manifest.Wheels)
        {
            var pos = new Vector3((float)(-w.Y), (float)(w.Z + axleH), (float)w.X);
            var rot = new Vector3(0, 0, Mathf.Pi / 2);
            root.AddChild(new MeshInstance3D
            {
                Name = $"Wheel_{w.Name}",
                Mesh = new CylinderMesh
                {
                    TopRadius = (float)w.Radius,
                    BottomRadius = (float)w.Radius,
                    Height = (float)(2 * w.HalfWidth),
                    RadialSegments = 24,
                },
                Position = pos,
                Rotation = rot,
                MaterialOverride = tireMat,
            });
            root.AddChild(new MeshInstance3D
            {
                Name = $"Hub_{w.Name}",
                Mesh = new CylinderMesh
                {
                    TopRadius = (float)(w.Radius * 0.52),
                    BottomRadius = (float)(w.Radius * 0.52),
                    Height = (float)(2 * w.HalfWidth + 0.002),
                    RadialSegments = 16,
                },
                Position = pos,
                Rotation = rot,
                MaterialOverride = hubMat,
            });
        }
        return root;
    }

    /// <summary>
    /// 供 3D 装配工作台复用的碰撞凸块网格构建器 (右手车体系映射: sim +X 前 -> Godot +X,
    /// sim +Y 左 -> Godot -Z, sim +Z 上 -> Godot +Y, 底部贴合 y=0)。
    /// </summary>
    public static Node3D BuildStudioPackVisual(ResolvedVehiclePack pack, Color teamColor, double axleHeight, bool translucent = false)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var axleH = (float)axleHeight;
        var alpha = translucent ? 0.36f : 1.0f;
        var root = new Node3D { Name = "StudioPackVisual" };
        var chassisMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(teamColor.R, teamColor.G, teamColor.B, alpha),
            Metallic = 0.18f,
            Roughness = 0.48f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
        };
        var shovelColor = teamColor.Lightened(0.24f);
        var shovelMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(shovelColor.R, shovelColor.G, shovelColor.B, alpha),
            Metallic = 0.50f,
            Roughness = 0.32f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
        };
        var tireMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.08f, 0.09f, 0.11f, alpha),
            Roughness = 0.90f,
            Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
        };
        var hubColor = teamColor.Darkened(0.42f);
        var hubMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(hubColor.R, hubColor.G, hubColor.B, alpha),
            Metallic = 0.35f,
            Roughness = 0.42f,
            Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
        };

        static Vector3 MapStudioPoint(float bx, float by, float bz, float h) => new(bx, bz + h, -by);
        static Vector3 MapStudioNormal(Vector3 n) => new(n.X, n.Z, -n.Y);

        foreach (var hull in pack.Hulls)
        {
            var isShovel = string.Equals(hull.Spec.Role, "shovel", StringComparison.OrdinalIgnoreCase);
            var mesh = BuildHullArrayMesh(hull.Parsed, axleH, MapStudioPoint, MapStudioNormal);
            root.AddChild(new MeshInstance3D
            {
                Name = $"Hull_{hull.Spec.Name}",
                Mesh = mesh,
                MaterialOverride = isShovel ? shovelMat : chassisMat,
            });
        }

        foreach (var w in pack.Manifest.Wheels)
        {
            var pos = MapStudioPoint((float)w.X, (float)w.Y, (float)w.Z, axleH);
            var rot = new Vector3(Mathf.Pi / 2f, 0, 0);
            root.AddChild(new MeshInstance3D
            {
                Name = $"Wheel_{w.Name}",
                Mesh = new CylinderMesh
                {
                    TopRadius = (float)w.Radius,
                    BottomRadius = (float)w.Radius,
                    Height = (float)(2 * w.HalfWidth),
                    RadialSegments = 24,
                },
                Position = pos,
                Rotation = rot,
                MaterialOverride = tireMat,
            });
            root.AddChild(new MeshInstance3D
            {
                Name = $"Hub_{w.Name}",
                Mesh = new CylinderMesh
                {
                    TopRadius = (float)(w.Radius * 0.52),
                    BottomRadius = (float)(w.Radius * 0.52),
                    Height = (float)(2 * w.HalfWidth + 0.002),
                    RadialSegments = 16,
                },
                Position = pos,
                Rotation = rot,
                MaterialOverride = hubMat,
            });
        }
        return root;
    }

    /// <summary>
    /// 供 3D 装配工作台微调模式构建单个碰撞凸块网格 (右手车体系映射: sim +X 前 -> Godot +X,
    /// sim +Y 左 -> Godot -Z, sim +Z 上 -> Godot +Y, 底部按 axleHeight 对齐地面 y=0)。
    /// </summary>
    public static ArrayMesh BuildStudioHullMesh(ParsedStl stl, double axleHeight)
    {
        ArgumentNullException.ThrowIfNull(stl);
        static Vector3 MapStudioPoint(float bx, float by, float bz, float h) => new(bx, bz + h, -by);
        static Vector3 MapStudioNormal(Vector3 n) => new(n.X, n.Z, -n.Y);
        return BuildHullArrayMesh(stl, (float)axleHeight, MapStudioPoint, MapStudioNormal);
    }

    private static Vector3 MapBodyPoint(float bx, float by, float bz, float axleH)
        => new(-by, bz + axleH, bx);

    private static ArrayMesh BuildHullArrayMesh(ParsedStl stl, float axleH)
        => BuildHullArrayMesh(stl, axleH, MapBodyPoint, n => new Vector3(-n.Y, n.Z, n.X));

    private static ArrayMesh BuildHullArrayMesh(
        ParsedStl stl,
        float axleH,
        Func<float, float, float, float, Vector3> mapPoint,
        Func<Vector3, Vector3> mapNormal)
    {
        double cx = 0, cy = 0, cz = 0;
        var triCount = stl.Triangles.Length;
        foreach (var t in stl.Triangles)
        {
            cx += t.Ax + t.Bx + t.Cx;
            cy += t.Ay + t.By + t.Cy;
            cz += t.Az + t.Bz + t.Cz;
        }
        var invVerts = 1.0 / (triCount * 3);
        var hullCenter = new Vector3((float)(cx * invVerts), (float)(cy * invVerts), (float)(cz * invVerts));

        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        foreach (var t in stl.Triangles)
        {
            var simA = new Vector3(t.Ax, t.Ay, t.Az);
            var simB = new Vector3(t.Bx, t.By, t.Bz);
            var simC = new Vector3(t.Cx, t.Cy, t.Cz);
            var simN = (simB - simA).Cross(simC - simA);
            if (simN.LengthSquared() < 1e-16f)
            {
                continue;
            }
            var triCenter = (simA + simB + simC) / 3f;
            if ((triCenter - hullCenter).Dot(simN) < 0f)
            {
                simN = -simN;
            }
            simN = simN.Normalized();

            var pA = mapPoint(simA.X, simA.Y, simA.Z, axleH);
            var pB = mapPoint(simB.X, simB.Y, simB.Z, axleH);
            var pC = mapPoint(simC.X, simC.Y, simC.Z, axleH);
            var n = mapNormal(simN).Normalized();
            if ((pB - pA).Cross(pC - pA).Dot(n) > 0f)
            {
                (pB, pC) = (pC, pB);
            }
            tool.SetNormal(n);
            tool.AddVertex(pA);
            tool.SetNormal(n);
            tool.AddVertex(pB);
            tool.SetNormal(n);
            tool.AddVertex(pC);
        }
        return tool.Commit() ?? throw new InvalidOperationException("Failed to build collision hull ArrayMesh.");
    }

    /// <summary>Render/pick footprint radius for a role: the VehicleProfile
    /// collision radius, or the primitive fallback when the profile is missing.
    /// Shared with the layout editor's analytic hit proxies so there is exactly
    /// one radius source per role (never a physics body).</summary>
    public static float RobotRadiusFor(Scenario scenario, string role)
        => scenario.Vehicles.TryGetValue(role, out var v) && v is not null && v.CollisionRadius > 0
            ? (float)v.CollisionRadius
            : 0.09f;

    // ---------- arena construction ----------

    private void RebuildArena(Scenario scenario)
    {
        var root = _arenaRoot!;
        foreach (var child in root.GetChildren())
        {
            child.QueueFree();
        }

        var field = scenario.Field;
        _blockSize = (float)field.BlockSize;
        // Keep the visual block base on the same rendered support plane as the
        // grayscale platform surface.  SnapshotView's Up is the simulation
        // height (0.06 m), while the visual surface is intentionally lifted by
        // 1 mm to avoid z-fighting with the platform body.
        _platformTop = (float)field.PlatformHeight + SurfaceVisualLift;

        // 场地位姿: field-local → 仿真世界 (与 FieldModel 同一变换)。
        var pose = field.Pose;
        root.Position = new Vector3((float)(pose?.X ?? 0), 0, (float)(pose?.Y ?? 0));
        root.Rotation = new Vector3(0, -(float)(pose?.Th ?? 0), 0);

        BuildFloor(root, field);
        BuildPlatform(root, field);
        BuildStartZones(root, field);
        BuildFence(root, field);
    }

    private void BuildFloor(Node3D root, FieldParams field)
    {
        var size = (float)field.FieldSize;
        // 黑色哑光走道地面 (整幅外场, 擂台盖在上面)。
        root.AddChild(MakeBoxMatte(FloorColor,
            new Vector3(size, 0.02f, size), new Vector3(size / 2, -0.012f, size / 2)));
    }

    private void BuildPlatform(Node3D root, FieldParams field)
    {
        var model = new FieldModel(field);
        var el = (float)field.Platform.MinX;
        var span = (float)(field.Platform.MaxX - field.Platform.MinX);
        var center = el + span / 2;
        var top = (float)field.PlatformHeight;

        // 擂台主体 (6 cm 高, 官方 2.4×2.4): 侧面黑色板材 (可被反射探针映出环境)。
        root.AddChild(MakeBoxPlatformBoard(PlatformSideColor,
            new Vector3(span, top, span), new Vector3(center, top / 2, center)));

        // 底座裙边: 比主体略宽的收边条, 与侧面同色, 给平台一个"落地"的倒角深度线索。
        root.AddChild(MakeBoxMatte(PlatformSideColor,
            new Vector3(span + 0.03f, 0.014f, span + 0.03f), new Vector3(center, 0.007f, center)));

        // 顶面灰度纹理: 官方效果图径向渐变 (四角纯黑→中心纯白, visual-only,
        // 见 FieldGrayTextureMap.OfficialSurfaceLuminance; 传感器 0–1000 语义
        // 不进入显示层)。像素↔场局部坐标的轴向契约见 FieldGrayTextureMap
        // (行 0 = 南)。中央红区在纹理内优先覆盖, 白"武"为 Label3D 独立层。
        var surface = new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(span, span) },
            // Unshaded: 调色板逐像素固定, 有向光/镜面高光不得在平面上制造
            // 随视角变化的灰度梯度 (旧版斜向灰带即源于此)。
            MaterialOverride = MakeTexturedMaterial(MakeFieldGrayTexture(model, field)),
        };
        surface.Position = new Vector3(center, top + SurfaceVisualLift, center);
        // PlaneMesh 默认 FACE_Y (朝 +Y), UV.u 随局部 +X、UV.v 随局部 +Z 增长,
        // 与 FieldGrayTextureMap 的图像轴向契约一致; 无需再翻转。
        root.AddChild(surface);

        // 中央红区上的白"武" (纯视觉, 与灰度传感器无关); 字号 ≈ 红区的 3/4,
        // 官方样式为红底白字, 不加描边。
        var wu = new Label3D
        {
            Text = "武",
            FontSize = 88,
            Modulate = new Color(0.98f, 0.98f, 0.98f),
            OutlineSize = 0,
            Position = new Vector3(center, top + 0.004f, center),
            Rotation = new Vector3(-Mathf.Pi / 2, 0, 0),
        };
        root.AddChild(wu);
    }

    private void BuildStartZones(Node3D root, FieldParams field)
    {
        foreach (var (role, color) in new[]
        {
            (RoleNames.Us, StartZoneUs), (RoleNames.Them, StartZoneThem),
        })
        {
            if (!field.StartZones.TryGetValue(role, out var zone) || zone is null)
            {
                continue;
            }
            var sx = (float)(zone.MaxX - zone.MinX);
            var sz = (float)(zone.MaxY - zone.MinY);
            root.AddChild(MakeBoxMatte(color, new Vector3(sx, 0.005f, sz),
                new Vector3((float)((zone.MinX + zone.MaxX) / 2), 0.003f, (float)((zone.MinY + zone.MaxY) / 2))));
            AddStartZoneOutline(root, zone, color);
        }
    }

    private void AddStartZoneOutline(Node3D root, Region zone, Color color)
    {
        const float height = 0.007f;
        const float thickness = 0.014f;
        var minX = (float)zone.MinX;
        var minZ = (float)zone.MinY;
        var maxX = (float)zone.MaxX;
        var maxZ = (float)zone.MaxY;
        var y = 0.009f;
        root.AddChild(MakeBoxMatte(color,
            new Vector3(maxX - minX, height, thickness),
            new Vector3((minX + maxX) / 2f, y, minZ)));
        root.AddChild(MakeBoxMatte(color,
            new Vector3(maxX - minX, height, thickness),
            new Vector3((minX + maxX) / 2f, y, maxZ)));
        root.AddChild(MakeBoxMatte(color,
            new Vector3(thickness, height, maxZ - minZ),
            new Vector3(minX, y, (minZ + maxZ) / 2f)));
        root.AddChild(MakeBoxMatte(color,
            new Vector3(thickness, height, maxZ - minZ),
            new Vector3(maxX, y, (minZ + maxZ) / 2f)));
    }

    private void BuildFence(Node3D root, FieldParams field)
    {
        var size = (float)field.FieldSize;
        var height = (float)field.FenceHeight;
        var t = WallThickness;
        foreach (var (cx, cz, sx, sz) in new[]
        {
            (size / 2, -t / 2, size + t * 2, t),
            (size / 2, size + t / 2, size + t * 2, t),
            (-t / 2, size / 2, t, size + t * 2),
            (size + t / 2, size / 2, t, size + t * 2),
        })
        {
            root.AddChild(MakeBoxMatte(FloorColor.Darkened(0.05f),
                new Vector3(sx, height, sz), new Vector3(cx, height / 2, cz)));
        }

        // 围栏立柱: 四角略高于栏板的橡胶色方柱, 纯装饰深度线索 (尺寸由场边长推导)。
        var postSide = MathF.Max(0.05f, size * 0.014f);
        var postHeight = height + postSide;
        foreach (var (px, pz) in new[] { (0f, 0f), (0f, size), (size, 0f), (size, size) })
        {
            root.AddChild(MakeBoxMatte(FloorColor.Darkened(0.35f),
                new Vector3(postSide, postHeight, postSide),
                new Vector3(px, postHeight / 2, pz)));
        }
    }

    /// <summary>
    /// Generates the platform top-surface texture with the official display
    /// gradient (visual-only: center pure white → four corners pure black,
    /// via the pure <see cref="FieldGrayTextureMap"/> mapping: row 0 = field
    /// south, column 0 = field west) and the red center square. The sensor
    /// gray model (<c>FieldModel.FieldGrayLocal</c>) is neither read nor
    /// modified here — the two gray semantics stay separate.
    /// </summary>
    private static ImageTexture MakeFieldGrayTexture(FieldModel model, FieldParams field)
    {
        const int resolution = FieldGrayTextureMap.DefaultResolution;
        var redZone = ToByteRgb(RedZoneColor);
        var buffer = FieldGrayTextureMap.BuildOfficialRgb8(
            resolution,
            field.Platform.MinX, field.Platform.MinY,
            field.Platform.MaxX, field.Platform.MaxY,
            model.Center,
            redZone);
        var image = Image.CreateEmpty(resolution, resolution, false, Image.Format.Rgb8);
        for (var py = 0; py < resolution; py++)
        {
            for (var px = 0; px < resolution; px++)
            {
                var offset = (py * resolution + px) * 3;
                image.SetPixel(px, py, Godot.Color.Color8(buffer[offset], buffer[offset + 1], buffer[offset + 2]));
            }
        }
        return ImageTexture.CreateFromImage(image);
    }

    private static (byte R, byte G, byte B) ToByteRgb(Color color)
        => ((byte)MathF.Round(Mathf.Clamp(color.R, 0f, 1f) * 255f),
            (byte)MathF.Round(Mathf.Clamp(color.G, 0f, 1f) * 255f),
            (byte)MathF.Round(Mathf.Clamp(color.B, 0f, 1f) * 255f));

    // ---------- dynamic entities ----------

    /// <summary>
    /// Primitive 机器人 fallback (render-only 分件): 车体/上盖/侧带/车轮/车头/推铲/
    /// 团队灯带/接触阴影。所有尺寸从碰撞半径推导, 不新建物理体、不改变
    /// 碰撞半径/位置/朝向/状态; glTF 模型导入成功时这些分件整体隐藏
    /// (RobotModelLoader 按 "primitivePart" meta 切换), 登台指示环始终保留。
    /// 子节点按名字查找: Configure 取 GetNodeOrNull("Ring"), 不依赖顺序。
    /// </summary>
    private Node3D BuildRobot(Color bodyColor, float radius)
    {
        const float robotHeight = 0.05f;
        var root = new Node3D();

        var body = MakeMeshPaintedMetal(new CylinderMesh
        {
            TopRadius = radius,
            BottomRadius = radius,
            Height = robotHeight,
        }, bodyColor, 0.15f, 0.5f);
        body.Name = "Body";
        body.Position = new Vector3(0, robotHeight / 2, 0);
        TagPrimitive(body);
        root.AddChild(body);

        // 车体上盖: 略小的浅色顶板, 表现舱盖分件。
        var topCap = MakeMeshPaintedMetal(new CylinderMesh
        {
            // 轻微收顶形成倒角轮廓，避免 primitive fallback 像无层次的圆柱盖子。
            TopRadius = radius * 0.54f,
            BottomRadius = radius * 0.66f,
            Height = robotHeight * 0.28f,
        }, bodyColor.Lightened(0.18f), 0.2f, 0.4f);
        topCap.Name = "TopCap";
        topCap.Position = new Vector3(0, robotHeight + robotHeight * 0.14f, 0);
        TagPrimitive(topCap);
        root.AddChild(topCap);

        // 侧带 (轮/履带暗部): 车身下缘一圈橡胶质感暗环。
        var sideBand = MakeMeshMatte(new CylinderMesh
        {
            TopRadius = radius * 1.015f,
            BottomRadius = radius * 1.015f,
            Height = robotHeight * 0.4f,
        }, new Color(0.08f, 0.08f, 0.09f));
        sideBand.Name = "SideBand";
        sideBand.Position = new Vector3(0, robotHeight * 0.24f, 0);
        TagPrimitive(sideBand);
        root.AddChild(sideBand);

        // 四只车轮暗件: 车身两侧前后各一, 只露窄边, 不参与任何物理。
        var wheelRadius = radius * 0.3f;
        foreach (var (wx, wz, name) in new[]
        {
            (-radius * 0.93f, radius * 0.5f, "WheelFL"), (radius * 0.93f, radius * 0.5f, "WheelFR"),
            (-radius * 0.93f, -radius * 0.5f, "WheelRL"), (radius * 0.93f, -radius * 0.5f, "WheelRR"),
        })
        {
            var wheel = MakeMeshMatte(new CylinderMesh
            {
                TopRadius = wheelRadius,
                BottomRadius = wheelRadius,
                Height = 0.014f,
            }, new Color(0.05f, 0.05f, 0.06f));
            wheel.Name = name;
            wheel.Position = new Vector3(wx, wheelRadius, wz);
            wheel.Rotation = new Vector3(0, 0, Mathf.Pi / 2);
            TagPrimitive(wheel);
            root.AddChild(wheel);

            // 轮面径向纹路: 仅是渲染细节，挂在机器人根节点并沿轮轴外侧布置。
            var side = wx < 0 ? -1f : 1f;
            for (var treadIndex = 0; treadIndex < 8; treadIndex++)
            {
                var angle = treadIndex * Mathf.Pi / 4f;
                var radial = wheelRadius * 0.36f;
                var tread = MakeMeshMatte(new BoxMesh
                {
                    Size = new Vector3(0.008f, 0.006f, wheelRadius * 0.62f),
                }, new Color(0.16f, 0.17f, 0.19f));
                tread.Name = $"{name}Tread{treadIndex}";
                tread.Position = new Vector3(
                    wx + side * 0.009f,
                    wheelRadius - Mathf.Sin(angle) * radial,
                    wz + Mathf.Cos(angle) * radial);
                tread.Rotation = new Vector3(angle, 0, 0);
                TagPrimitive(tread);
                root.AddChild(tread);
            }
        }

        // 车头指示: 与机身同色的短箭头, 沿 +Z (Godot 前向)。
        var nose = MakeMeshPaintedMetal(new BoxMesh
        {
            Size = new Vector3(0.05f, 0.018f, 0.12f),
        }, bodyColor.Lightened(0.25f), 0.2f, 0.45f);
        nose.Name = "Nose";
        nose.Position = new Vector3(0, robotHeight - 0.008f, radius + 0.02f);
        TagPrimitive(nose);
        root.AddChild(nose);

        // 推铲示意: 机身前缘加宽低框, 金属铲刀质感。
        var shovel = MakeMeshPaintedMetal(new BoxMesh
        {
            Size = new Vector3(radius * 1.78f, 0.02f, 0.03f),
        }, bodyColor.Darkened(0.15f), 0.6f, 0.35f);
        shovel.Name = "Shovel";
        shovel.Position = new Vector3(0, robotHeight - 0.02f, radius + 0.025f);
        TagPrimitive(shovel);
        root.AddChild(shovel);

        // 团队识别灯带: 车身上缘一圈同色自发光细环 (渲染层标识, 不承载状态)。
        var strip = MakeMeshEmissive(new CylinderMesh
        {
            TopRadius = radius * 1.02f,
            BottomRadius = radius * 1.02f,
            Height = 0.006f,
        }, bodyColor, 1f);
        strip.Name = "TeamStrip";
        strip.Position = new Vector3(0, robotHeight * 0.82f, 0);
        TagPrimitive(strip);
        root.AddChild(strip);

        // 天线与端点灯: 让 primitive fallback 在默认取景中有明确的顶部轮廓。
        var antenna = MakeMeshMatte(new CylinderMesh
        {
            TopRadius = 0.006f,
            BottomRadius = 0.006f,
            Height = 0.065f,
        }, new Color(0.12f, 0.13f, 0.16f));
        antenna.Name = "Antenna";
        antenna.Position = new Vector3(0, robotHeight + 0.0325f, -radius * 0.15f);
        TagPrimitive(antenna);
        root.AddChild(antenna);

        var antennaTip = MakeMeshEmissive(new SphereMesh
        {
            Radius = 0.012f,
            Height = 0.024f,
        }, bodyColor, 2.4f);
        antennaTip.Name = "AntennaTip";
        antennaTip.Position = new Vector3(0, robotHeight + 0.072f, -radius * 0.15f);
        TagPrimitive(antennaTip);
        root.AddChild(antennaTip);

        // 登台指示环 (绿=在台上, 灰=不在)。按名字约定供 Configure 取用;
        // 不打 primitivePart meta (glTF 模型导入后仍作为诊断层保留)。
        var ring = MakeMesh(new CylinderMesh
        {
            TopRadius = radius + 0.045f,
            BottomRadius = radius + 0.045f,
            Height = 0.004f,
        }, RingOff);
        ring.Name = "Ring";
        ring.TopLevel = true;
        ring.Position = new Vector3(0, 0.003f, 0);
        root.AddChild(ring);

        // 接触阴影承载: 脚下半透明暗盘, 补足方向光阴影的近地贴合感
        // (二轮微调: 台面中心现在更亮, 略提高不透明度让机器人在白心处"落地")。
        var shadow = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = radius * 1.22f,
                BottomRadius = radius * 1.22f,
                Height = 0.0006f,
            },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0f, 0f, 0f, 0.32f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            },
        };
        shadow.Name = "ContactShadow";
        shadow.TopLevel = true;
        // TopLevel=true 下与 Ring 严格分层：supportY+0.00035 (顶面+0.00065) < Ring 底面+0.001。
        shadow.Position = new Vector3(0, 0.00035f, 0);
        TagPrimitive(shadow);
        root.AddChild(shadow);

        return root;
    }

    /// <summary>Marks a render-only primitive part so RobotModelLoader can hide
    /// the whole set when an imported glTF model takes over.</summary>
    private static void TagPrimitive(MeshInstance3D part) => part.SetMeta("primitivePart", true);

    public void ShowFrame(RenderFrame frame)
    {
        ApplyRobot(_usRoot, frame.Us, _usRing, _usShadow, _usTeamStrip, frame.Hud.T, 0f);
        ApplyRobot(_themRoot, frame.Them, _themRing, _themShadow, _themTeamStrip, frame.Hud.T, Mathf.Pi);
        EnsureBlockNodes(frame.Blocks.Count);
        for (var i = 0; i < frame.Blocks.Count && i < _blockNodes.Count; i++)
        {
            var block = frame.Blocks[i];
            var node = _blockNodes[i];
            // SnapshotView.Up is a simulation height.  Anchor the rendered base
            // to the actual visual support plane so the sticker cube cannot read
            // as suspended when the top plane is lifted for z-fighting safety.
            var baseHeight = block.OnPlatform ? _platformTop : 0f;
            // Physical poses are world-space centres; legacy views retain the
            // support-plane projection and an upright cube.
            if (block.Rotation is { } blockRotation)
                node.Quaternion = ToGodotQuaternion(blockRotation);
            else
                node.Rotation = Vector3.Zero;
            node.Scale = Vector3.One;
            node.Position = new Vector3(
                (float)block.Position.X,
                block.HasPhysicsPose ? (float)block.Position.Up : baseHeight + _blockSize / 2,
                (float)block.Position.Z);
            if (node.GetNodeOrNull<MeshInstance3D>("ContactShadow") is { } shadow)
                shadow.Visible = !block.HasPhysicsPose;
            if (!block.HasPhysicsPose)
                PositionBlockContactShadow(node, _blockSize);
            node.Visible = true;
            // 能量块: 每个面使用同一张赛事风格标识贴图，避免只能靠纯色猜类别；
            // 材质在 EnsureBlockNodes 中缓存，不在 50 Hz 快照
            // 更新时重复创建 GPU 资源。
            node.MaterialOverride = block.Out
                ? (block.Kind == "buff" ? _outBuffBlockMaterial : _outDebuffBlockMaterial)
                : (block.Kind == "buff" ? _buffBlockMaterial : _debuffBlockMaterial);
        }
        // 2026-10-04 布局可配置后块数会变少 (设置页改数量/编辑器删块): 上一帧更大
        // 布局留下的多余节点必须隐藏, 否则幽灵块以旧位置永远挂在场上
        // (曾致 "改成 1+1 后场上仍是旧 6 块")。
        for (var i = frame.Blocks.Count; i < _blockNodes.Count; i++)
        {
            _blockNodes[i].Visible = false;
        }
    }

    /// <summary>
    /// 渲染 F3 传感器/运动调试叠加层（纯表现层，只消费只读快照投影，实况与回放通用）。
    /// 传入 null 时隐藏全部调试网格，关闭状态下零每帧开销。
    /// </summary>
    public void ShowDebugOverlay(DebugOverlayFrame? overlay, Snapshot? snapshot = null)
    {
        EnsureDebugOverlayNodes();
        if (_debugLinesNode is null || _debugMarkersNode is null
            || _debugLinesMesh is null || _debugMarkersMesh is null)
        {
            return;
        }

        if (overlay is null)
        {
            _debugLinesNode.Visible = false;
            _debugMarkersNode.Visible = false;
            return;
        }

        _debugLinesMesh.ClearSurfaces();
        _debugMarkersMesh.ClearSurfaces();

        var hasLines = false;
        var hasMarkers = false;
        var lineVertices = new List<(Vector3 Pos, Color Color)>(256);
        var markerVertices = new List<(Vector3 Pos, Color Color)>(192);

        EmitRobotDebugOverlay(overlay.Us, UsColor, lineVertices, markerVertices);
        EmitRobotDebugOverlay(overlay.Them, ThemColor, lineVertices, markerVertices);
        if (snapshot is not null)
        {
            EmitCollisionPackWireframes(_usPackData, snapshot, RoleNames.Us,
                new Color(0.15f, 0.85f, 1.00f, 0.90f), lineVertices);
            EmitCollisionPackWireframes(_themPackData, snapshot, RoleNames.Them,
                new Color(1.00f, 0.58f, 0.18f, 0.90f), lineVertices);
        }

        if (lineVertices.Count >= 2)
        {
            _debugLinesMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
            foreach (var (pos, color) in lineVertices)
            {
                _debugLinesMesh.SurfaceSetColor(color);
                _debugLinesMesh.SurfaceAddVertex(pos);
            }
            _debugLinesMesh.SurfaceEnd();
            hasLines = true;
        }

        if (markerVertices.Count >= 3)
        {
            _debugMarkersMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
            foreach (var (pos, color) in markerVertices)
            {
                _debugMarkersMesh.SurfaceSetColor(color);
                _debugMarkersMesh.SurfaceAddVertex(pos);
            }
            _debugMarkersMesh.SurfaceEnd();
            hasMarkers = true;
        }

        _debugLinesNode.Visible = hasLines;
        _debugMarkersNode.Visible = hasMarkers;
    }

    /// <summary>
    /// 渲染实车复盘的 3D 战术轨迹（独立于 F3 调试叠加层）：
    /// 已走轨迹用宽丝带 + 中心线，后续预览用半透明虚线，起点/状态切换/警戒事件用立标。
    /// 传入 null 时隐藏全部轨迹网格，退出复盘后零残留、零每帧开销。
    /// </summary>
    public void ShowRealMatchTrajectory(RealMatchTrajectoryFrame? frame)
    {
        EnsureReviewTrailNodes();
        if (_reviewTrailLinesNode is null || _reviewTrailTrianglesNode is null
            || _reviewTrailLinesMesh is null || _reviewTrailTrianglesMesh is null)
        {
            return;
        }

        if (frame is null || !frame.HasAnyPose || !frame.Options.ShowTrajectory)
        {
            _reviewTrailLinesNode.Visible = false;
            _reviewTrailTrianglesNode.Visible = false;
            return;
        }

        _reviewTrailLinesMesh.ClearSurfaces();
        _reviewTrailTrianglesMesh.ClearSurfaces();

        var lines = new List<(Vector3 Pos, Color Color)>(256);
        var triangles = new List<(Vector3 Pos, Color Color)>(512);

        EmitRealMatchRoleTrajectory(frame.Us, new Color(0.24f, 0.74f, 1.00f), lines, triangles);
        EmitRealMatchRoleTrajectory(frame.Them, new Color(1.00f, 0.36f, 0.32f), lines, triangles);

        var hasLines = false;
        var hasTriangles = false;
        if (lines.Count >= 2)
        {
            _reviewTrailLinesMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
            foreach (var (pos, color) in lines)
            {
                _reviewTrailLinesMesh.SurfaceSetColor(color);
                _reviewTrailLinesMesh.SurfaceAddVertex(pos);
            }
            _reviewTrailLinesMesh.SurfaceEnd();
            hasLines = true;
        }
        if (triangles.Count >= 3)
        {
            _reviewTrailTrianglesMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
            foreach (var (pos, color) in triangles)
            {
                _reviewTrailTrianglesMesh.SurfaceSetColor(color);
                _reviewTrailTrianglesMesh.SurfaceAddVertex(pos);
            }
            _reviewTrailTrianglesMesh.SurfaceEnd();
            hasTriangles = true;
        }

        _reviewTrailLinesNode.Visible = hasLines;
        _reviewTrailTrianglesNode.Visible = hasTriangles;
    }

    private void EnsureReviewTrailNodes()
    {
        EnsureDebugOverlayNodes();
        if (_reviewTrailLinesNode is not null)
        {
            return;
        }
        _reviewTrailLinesMesh = new ImmediateMesh();
        _reviewTrailLinesNode = new MeshInstance3D
        {
            Name = "RealMatchTrailLines",
            Mesh = _reviewTrailLinesMesh,
            MaterialOverride = _debugOverlayMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_reviewTrailLinesNode);

        _reviewTrailTrianglesMesh = new ImmediateMesh();
        _reviewTrailTrianglesNode = new MeshInstance3D
        {
            Name = "RealMatchTrailTriangles",
            Mesh = _reviewTrailTrianglesMesh,
            MaterialOverride = _debugOverlayMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_reviewTrailTrianglesNode);
    }

    private static void EmitRealMatchRoleTrajectory(
        RealMatchRoleTrajectory? roleTrail,
        Color baseColor,
        List<(Vector3 Pos, Color Color)> lines,
        List<(Vector3 Pos, Color Color)> triangles)
    {
        if (roleTrail is null) return;

        // 1) 后续轨迹淡色虚线预览（略微低 2 mm，让亮色已走轨迹始终压在上面）
        if (roleTrail.FuturePoints.Count >= 2)
        {
            var futureColor = baseColor with { A = 0.30f };
            var futureDotColor = baseColor with { A = 0.38f };
            for (int i = 1; i < roleTrail.FuturePoints.Count; i++)
            {
                var a = ToGodotVec(roleTrail.FuturePoints[i - 1].WorldPosition) - new Vector3(0, 0.002f, 0);
                var b = ToGodotVec(roleTrail.FuturePoints[i].WorldPosition) - new Vector3(0, 0.002f, 0);
                AddDashedHorizontalRibbon(triangles, a, b, 0.008f, 0.07f, 0.045f, futureColor);
                AddHorizontalDiamond(triangles, b, 0.013f, futureDotColor);
            }
        }

        // 2) 已走轨迹亮色丝带 + 方向渐亮 + 节点圆点
        var pastCount = roleTrail.PastPoints.Count;
        if (pastCount >= 1)
        {
            for (int i = 0; i < pastCount; i++)
            {
                var t = pastCount > 1 ? (float)i / (pastCount - 1) : 1f;
                var alpha = 0.56f + 0.40f * t;
                var segColor = baseColor.Lightened(0.08f * t) with { A = alpha };
                var p = ToGodotVec(roleTrail.PastPoints[i].WorldPosition);
                AddHorizontalDiamond(triangles, p, 0.015f, segColor);

                if (i > 0)
                {
                    var prev = ToGodotVec(roleTrail.PastPoints[i - 1].WorldPosition);
                    AddHorizontalRibbonSegment(triangles, prev, p, 0.014f, segColor);
                    AddSegment(lines, prev + new Vector3(0, 0.002f, 0), p + new Vector3(0, 0.002f, 0),
                        baseColor.Lightened(0.28f) with { A = MathF.Min(1f, alpha + 0.08f) });
                }
            }
        }

        // 3) 当前记录点高亮航向箭头
        if (roleTrail.CurrentPoint is { } cur)
        {
            var curPos = ToGodotVec(cur.WorldPosition) + new Vector3(0, 0.004f, 0);
            var haloColor = new Color(0.96f, 0.98f, 1.00f, 0.92f);
            AddHorizontalDiamond(triangles, curPos, 0.026f, haloColor);
            var headDir = new Vector3((float)Math.Cos(cur.WorldHeading), 0f, (float)Math.Sin(cur.WorldHeading));
            var arrowStart = curPos + new Vector3(0, 0.095f, 0);
            AddArrow(lines, arrowStart, arrowStart + headDir * 0.24f, baseColor.Lightened(0.32f) with { A = 0.98f });
        }

        // 4) 战术事件标记（起点绿 / 切状态黄 / 警戒红立标，立标高度高于车体避免被车壳遮挡）
        foreach (var marker in roleTrail.Markers)
        {
            var pos = ToGodotVec(marker.WorldPosition) + new Vector3(0, 0.004f, 0);
            var alphaScale = marker.Reached ? 1.0f : 0.36f;
            var (color, baseRadius, pinHeight, topRadius, drawCross, drawTopHalo) = marker.Kind switch
            {
                RealMatchMarkerKind.Alert => (new Color(1.00f, 0.22f, 0.18f, 0.98f * alphaScale), 0.046f, 0.24f, 0.036f, true, true),
                RealMatchMarkerKind.StateChange => (new Color(1.00f, 0.78f, 0.18f, 0.95f * alphaScale), 0.034f, 0.15f, 0.024f, true, false),
                _ => (new Color(0.20f, 0.92f, 0.48f, 0.95f * alphaScale), 0.036f, 0.11f, 0.020f, false, false),
            };
            AddHorizontalDiamond(triangles, pos, baseRadius, color);
            var top = pos + new Vector3(0, pinHeight, 0);
            AddSegment(lines, pos, top, color);
            AddHorizontalDiamond(triangles, top, topRadius, color);
            if (drawCross)
            {
                AddCrossTick(lines, pos + new Vector3(0, 0.002f, 0), baseRadius * 1.35f, color);
            }
            if (drawTopHalo)
            {
                AddCrossTick(lines, top + new Vector3(0, 0.002f, 0), topRadius * 1.65f, color);
            }
        }
    }

    private static void AddHorizontalRibbonSegment(
        List<(Vector3 Pos, Color Color)> triangles,
        Vector3 a,
        Vector3 b,
        float halfWidth,
        Color color)
    {
        var dx = b.X - a.X;
        var dz = b.Z - a.Z;
        var lenSq = dx * dx + dz * dz;
        if (lenSq < 1e-8f) return;
        var invLen = 1f / MathF.Sqrt(lenSq);
        var side = new Vector3(-dz * invLen * halfWidth, 0f, dx * invLen * halfWidth);
        var aL = a + side;
        var aR = a - side;
        var bL = b + side;
        var bR = b - side;
        triangles.Add((aL, color));
        triangles.Add((bL, color));
        triangles.Add((bR, color));
        triangles.Add((aL, color));
        triangles.Add((bR, color));
        triangles.Add((aR, color));
    }

    private static void AddDashedHorizontalRibbon(
        List<(Vector3 Pos, Color Color)> triangles,
        Vector3 a,
        Vector3 b,
        float halfWidth,
        float dashLength,
        float gapLength,
        Color color)
    {
        var delta = b - a;
        var total = delta.Length();
        if (total < 1e-4f) return;
        var stride = dashLength + gapLength;
        var cursor = 0f;
        while (cursor < total)
        {
            var end = MathF.Min(total, cursor + dashLength);
            var p0 = a + delta * (cursor / total);
            var p1 = a + delta * (end / total);
            AddHorizontalRibbonSegment(triangles, p0, p1, halfWidth, color);
            cursor += stride;
        }
    }

    private void EnsureDebugOverlayNodes()
    {
        if (_debugLinesNode is not null)
        {
            return;
        }
        _debugOverlayMaterial = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = false,
            RenderPriority = 5,
        };
        _debugLinesMesh = new ImmediateMesh();
        _debugLinesNode = new MeshInstance3D
        {
            Name = "DebugOverlayLines",
            Mesh = _debugLinesMesh,
            MaterialOverride = _debugOverlayMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_debugLinesNode);

        _debugMarkersMesh = new ImmediateMesh();
        _debugMarkersNode = new MeshInstance3D
        {
            Name = "DebugOverlayMarkers",
            Mesh = _debugMarkersMesh,
            MaterialOverride = _debugOverlayMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_debugMarkersNode);
    }

    private static void EmitRobotDebugOverlay(
        DebugRobotOverlay? robot,
        Color teamColor,
        List<(Vector3 Pos, Color Color)> lines,
        List<(Vector3 Pos, Color Color)> markers)
    {
        if (robot is null)
        {
            return;
        }

        foreach (var sensor in robot.Sensors)
        {
            var origin = ToGodotVec(sensor.Origin);
            if (sensor.RayEnd is { } rayEnd)
            {
                var end = ToGodotVec(rayEnd);
                var rayColor = sensor.Disabled
                    ? new Color(0.45f, 0.48f, 0.54f, 0.30f)
                    : sensor.Triggered
                        ? new Color(1.00f, 0.76f, 0.14f, 0.96f)
                        : new Color(0.26f, 0.78f, 0.98f, 0.48f);
                AddSegment(lines, origin, end, rayColor);
                AddHorizontalDiamond(markers, origin, 0.011f, rayColor);

                if (sensor.Triggered && !sensor.Disabled)
                {
                    AddCrossTick(lines, end, 0.022f, rayColor);
                }
                if (sensor.FovLeftEnd is { } left && sensor.FovRightEnd is { } right)
                {
                    var fovColor = rayColor with { A = sensor.Triggered ? 0.55f : 0.24f };
                    var leftV = ToGodotVec(left);
                    var rightV = ToGodotVec(right);
                    AddSegment(lines, origin, leftV, fovColor);
                    AddSegment(lines, origin, rightV, fovColor);
                    AddSegment(lines, leftV, rightV, fovColor);
                }
            }
            else
            {
                var markerColor = sensor.Disabled
                    ? new Color(0.45f, 0.48f, 0.54f, 0.45f)
                    : sensor.Type == SensorType.Gray
                        ? GrayProbeColor(sensor.RawValue)
                        : sensor.Triggered
                            ? new Color(1.00f, 0.76f, 0.14f, 0.95f)
                            : new Color(0.22f, 0.80f, 0.72f, 0.60f);
                var radius = sensor.Type == SensorType.Gray ? 0.022f : 0.018f;
                AddHorizontalDiamond(markers, origin, radius, markerColor);
            }
        }

        // 期望速度箭头 (队伍色) + 实际速度箭头 (青绿色), 方便一眼看出打滑/堵转/推挤差速。
        var cmdStart = ToGodotVec(robot.VelocityOrigin);
        var cmdEnd = ToGodotVec(robot.CommandVelocityEnd);
        AddArrow(lines, cmdStart, cmdEnd, teamColor.Lightened(0.18f) with { A = 0.95f });

        var actStart = cmdStart + new Vector3(0, 0.008f, 0);
        var actEnd = ToGodotVec(robot.ActualVelocityEnd);
        AddArrow(lines, actStart, actEnd, new Color(0.20f, 0.88f, 0.58f, 0.96f));

        // 显著角速度指令时在车顶画转向弧线，便于辨认原地旋转/纠偏方向。
        if (Math.Abs(robot.CommandW) > 0.08)
        {
            var turnColor = new Color(0.98f, 0.74f, 0.20f, 0.85f);
            var sweep = (float)Math.Clamp(robot.CommandW * 0.35, -1.6, 1.6);
            var baseDir = cmdEnd - cmdStart;
            var baseAngle = baseDir.LengthSquared() > 1e-6f
                ? Mathf.Atan2(baseDir.Z, baseDir.X)
                : 0f;
            const float arcRadius = 0.14f;
            const int segments = 6;
            var center = cmdStart + new Vector3(0, 0.014f, 0);
            var prev = center + new Vector3(Mathf.Cos(baseAngle) * arcRadius, 0, Mathf.Sin(baseAngle) * arcRadius);
            for (var i = 1; i <= segments; i++)
            {
                var ang = baseAngle + sweep * i / segments;
                var next = center + new Vector3(Mathf.Cos(ang) * arcRadius, 0, Mathf.Sin(ang) * arcRadius);
                AddSegment(lines, prev, next, turnColor);
                prev = next;
            }
        }

        // 模拟车载相机水平 FOV 视锥 + 当前帧检测方向标线（画相机所见，非真值坐标）
        if (robot.Camera is { } cam)
        {
            var isStale = string.Equals(cam.Status, CameraFrame.StatusStale, StringComparison.Ordinal);
            var frustumColor = isStale
                ? new Color(0.50f, 0.54f, 0.62f, 0.32f)
                : teamColor.Lightened(0.28f) with { A = 0.52f };
            var camOrigin = ToGodotVec(cam.Origin);
            var leftEnd = ToGodotVec(cam.LeftBoundaryEnd);
            var rightEnd = ToGodotVec(cam.RightBoundaryEnd);
            AddSegment(lines, camOrigin, leftEnd, frustumColor);
            AddSegment(lines, camOrigin, rightEnd, frustumColor);
            for (var i = 1; i < cam.ArcPoints.Count; i++)
            {
                AddSegment(lines, ToGodotVec(cam.ArcPoints[i - 1]), ToGodotVec(cam.ArcPoints[i]), frustumColor);
            }
            AddHorizontalDiamond(markers, camOrigin, 0.016f, frustumColor with { A = 0.90f });

            foreach (var det in cam.Detections)
            {
                var detColor = det.Label switch
                {
                    "buff" => new Color(0.18f, 0.88f, 0.42f, 0.96f),
                    "debuff" => new Color(0.96f, 0.30f, 0.28f, 0.96f),
                    _ => new Color(0.98f, 0.76f, 0.14f, 0.96f),
                };
                var detEnd = ToGodotVec(det.RayEnd);
                AddSegment(lines, camOrigin, detEnd, detColor);
                AddHorizontalDiamond(markers, detEnd, det.Selected ? 0.032f : 0.022f, detColor);
                if (det.Selected)
                {
                    AddCrossTick(lines, detEnd, 0.042f, detColor);
                }
            }
        }
    }

    /// <summary>
    /// F3 碰撞体线框核验层: 按当前 3D PhysicsPose(含倾仰)或 Legacy 2D 位姿变换碰撞包凸块锐边与四轮轮廓,
    /// 便于直接目视对比 .glb 外观与 MuJoCo 实际碰撞体是否一致。
    /// </summary>
    private static void EmitCollisionPackWireframes(
        RolePackRenderData? packData,
        Snapshot snapshot,
        string role,
        Color chassisColor,
        List<(Vector3 Pos, Color Color)> lines)
    {
        if (packData is null)
        {
            return;
        }
        PhysicsPose3? pose3 = null;
        snapshot.PhysicsPoses?.Robots.TryGetValue(role, out pose3);
        snapshot.Robots.TryGetValue(role, out var robot2d);
        if (pose3 is null && robot2d is null)
        {
            return;
        }

        Vector3 ToWorld(double bx, double by, double bz)
        {
            if (pose3 is not null)
            {
                // 四元数旋转 (qw, qx, qy, qz): v' = v + 2 * qv × (qv × v + qw * v)
                var qx = pose3.Qx;
                var qy = pose3.Qy;
                var qz = pose3.Qz;
                var qw = pose3.Qw;
                var len = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
                if (len > 1e-9)
                {
                    qx /= len; qy /= len; qz /= len; qw /= len;
                }
                else
                {
                    qx = 0; qy = 0; qz = 0; qw = 1;
                }
                var tx = 2.0 * (qy * bz - qz * by);
                var ty = 2.0 * (qz * bx - qx * bz);
                var tz = 2.0 * (qx * by - qy * bx);
                var wx = pose3.X + bx + qw * tx + (qy * tz - qz * ty);
                var wy = pose3.Y + by + qw * ty + (qz * tx - qx * tz);
                var wz = pose3.Z + bz + qw * tz + (qx * ty - qy * tx);
                return new Vector3((float)wx, (float)wz, (float)wy);
            }
            var c = Math.Cos(robot2d!.Th);
            var s = Math.Sin(robot2d.Th);
            var w2x = robot2d.X + c * bx - s * by;
            var w2y = robot2d.Y + s * bx + c * by;
            var w2z = robot2d.ZG + packData.AxleHeight + bz;
            return new Vector3((float)w2x, (float)w2z, (float)w2y);
        }

        var shovelColor = new Color(0.72f, 0.98f, 0.24f, 0.95f);
        foreach (var (hullRole, edges) in packData.HullWireframes)
        {
            var color = string.Equals(hullRole, "shovel", StringComparison.OrdinalIgnoreCase)
                ? shovelColor
                : chassisColor;
            foreach (var edge in edges)
            {
                AddSegment(lines, ToWorld(edge.Ax, edge.Ay, edge.Az), ToWorld(edge.Bx, edge.By, edge.Bz), color);
            }
        }

        var wheelColor = new Color(0.90f, 0.94f, 1.00f, 0.88f);
        const int segments = 16;
        foreach (var w in packData.Pack.Manifest.Wheels)
        {
            foreach (var sign in new[] { -1.0, 1.0 })
            {
                var ly = w.Y + sign * w.HalfWidth;
                var prev = ToWorld(w.X + w.Radius, ly, w.Z);
                for (var i = 1; i <= segments; i++)
                {
                    var ang = i * (2.0 * Math.PI / segments);
                    var next = ToWorld(w.X + w.Radius * Math.Cos(ang), ly, w.Z + w.Radius * Math.Sin(ang));
                    AddSegment(lines, prev, next, wheelColor);
                    prev = next;
                }
            }
            foreach (var ang in new[] { 0.0, Math.PI / 2, Math.PI, 3 * Math.PI / 2 })
            {
                var lx = w.X + w.Radius * Math.Cos(ang);
                var lz = w.Z + w.Radius * Math.Sin(ang);
                AddSegment(lines, ToWorld(lx, w.Y - w.HalfWidth, lz), ToWorld(lx, w.Y + w.HalfWidth, lz), wheelColor);
            }
        }
    }

    private static Color GrayProbeColor(double raw)
    {
        if (raw <= 200)
        {
            return new Color(0.96f, 0.34f, 0.28f, 0.95f); // 走道/掉台预警红
        }
        if (raw <= 380)
        {
            return new Color(0.98f, 0.68f, 0.16f, 0.95f); // 台沿黑带琥珀
        }
        if (raw >= 820)
        {
            return new Color(0.94f, 0.97f, 1.00f, 0.92f); // 台面白区高亮
        }
        return new Color(0.24f, 0.78f, 0.98f, 0.90f); // 过渡灰带青蓝
    }

    private static Vector3 ToGodotVec(Vec3 v) => new((float)v.X, (float)v.Up, (float)v.Z);

    private static void AddSegment(List<(Vector3 Pos, Color Color)> lines, Vector3 a, Vector3 b, Color color)
    {
        lines.Add((a, color));
        lines.Add((b, color));
    }

    private static void AddArrow(List<(Vector3 Pos, Color Color)> lines, Vector3 start, Vector3 end, Color color)
    {
        var delta = end - start;
        var len = delta.Length();
        if (len < 0.015f)
        {
            return;
        }
        AddSegment(lines, start, end, color);
        var dir = delta / len;
        var side = new Vector3(-dir.Z, 0, dir.X);
        var headLen = MathF.Min(0.06f, len * 0.35f);
        var headWidth = headLen * 0.55f;
        var wingBase = end - dir * headLen;
        AddSegment(lines, end, wingBase + side * headWidth, color);
        AddSegment(lines, end, wingBase - side * headWidth, color);
    }

    private static void AddCrossTick(List<(Vector3 Pos, Color Color)> lines, Vector3 center, float half, Color color)
    {
        AddSegment(lines, center + new Vector3(-half, 0, 0), center + new Vector3(half, 0, 0), color);
        AddSegment(lines, center + new Vector3(0, 0, -half), center + new Vector3(0, 0, half), color);
    }

    private static void AddHorizontalDiamond(
        List<(Vector3 Pos, Color Color)> triangles, Vector3 center, float radius, Color color)
    {
        var n = center + new Vector3(0, 0, radius);
        var s = center + new Vector3(0, 0, -radius);
        var e = center + new Vector3(radius, 0, 0);
        var w = center + new Vector3(-radius, 0, 0);
        triangles.Add((n, color));
        triangles.Add((e, color));
        triangles.Add((s, color));
        triangles.Add((n, color));
        triangles.Add((s, color));
        triangles.Add((w, color));
    }

    private void ApplyRobot(Node3D? root, RobotVisual robot, MeshInstance3D? ring,
        MeshInstance3D? shadow, MeshInstance3D? teamStrip, double presentationTime, float breathingPhase)
    {
        if (root is null)
        {
            return;
        }
        // 仿真 (x, y) → 世界 (x, 高度, y=z); 车头沿 +Z, 旋转 y = π/2 - th。
        root.Position = new Vector3((float)robot.Position.X, (float)robot.Position.Up, (float)robot.Position.Z);
        if (robot.Rotation is { } rotation)
            root.Quaternion = ToGodotQuaternion(rotation);
        else
            root.Rotation = new Vector3(0, (float)(Math.PI / 2 - robot.Yaw), 0);
        var supportY = robot.OnPlatform ? _platformTop : 0f;
        if (ring is not null)
        {
            // 登台指示: 在台上 = 绿色自发光状态灯; 不在台上 = 灰色哑光。
            // 材质缓存复用（与 EnsureBlockMaterials 同纪律），不逐帧新建。
            ring.MaterialOverride = robot.OnPlatform ? RingMaterialOn : RingMaterialOff;
            // TopLevel=true: 直接使用世界坐标并保持水平，避免车体翻覆时绿盘斜插穿地或与底面 Z-fighting。
            ring.Position = new Vector3((float)robot.Position.X, supportY + 0.003f, (float)robot.Position.Z);
            ring.Rotation = Vector3.Zero;
        }
        if (shadow is not null)
        {
            shadow.Position = new Vector3((float)robot.Position.X, supportY + 0.00035f, (float)robot.Position.Z);
            shadow.Rotation = Vector3.Zero;
        }
        if (teamStrip?.MaterialOverride is StandardMaterial3D stripMaterial)
        {
            // 纯表现层的确定性呼吸灯：只取固定帧时间，既不消耗 RNG 也不写回快照。
            var phase = (float)(Math.Tau * presentationTime / 2.0) + breathingPhase;
            stripMaterial.EmissionEnergyMultiplier = 2.25f + 0.35f * Mathf.Sin(phase);
        }
    }

    private static Quaternion ToGodotQuaternion(Rotation3 rotation)
        => new((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W);

    private void EnsureBlockNodes(int count)
    {
        EnsureBlockMaterials();
        EnsureBlockMesh();
        _blockContactShadowMaterial ??= MakeBlockContactShadowMaterial();
        while (_blockNodes.Count < count)
        {
            var mesh = new MeshInstance3D
            {
                // 自定义六面网格为每个面复制同一套 UV, 避免 BoxMesh 的面向
                // 展开把图案旋转/镜像成不同方向。
                Mesh = _energyBlockMesh,
                MaterialOverride = _outBuffBlockMaterial,
            };
            var shadow = new MeshInstance3D
            {
                Name = "ContactShadow",
                Mesh = MakeBlockContactShadowMesh(_blockSize),
                MaterialOverride = _blockContactShadowMaterial,
            };
            mesh.AddChild(shadow);
            AddChild(mesh);
            _blockNodes.Add(mesh);
        }
    }

    private void EnsureBlockMaterials()
    {
        _buffBlockTexture ??= LoadEnergyTexture(BuffTexturePath);
        _debuffBlockTexture ??= LoadEnergyTexture(DebuffTexturePath);
        _buffBlockMaterial ??= MakeEnergyBlockMaterial(_buffBlockTexture, Colors.White);
        _debuffBlockMaterial ??= MakeEnergyBlockMaterial(_debuffBlockTexture, Colors.White);
        // 出界块仍保留官方识别图案, 按类型各自压暗表示它已离开本局有效区域;
        // 不再绘制会被误认成规则图案的自制斜线/棋盘标记。
        var outTint = new Color(0.48f, 0.49f, 0.53f);
        _outBuffBlockMaterial ??= MakeEnergyBlockMaterial(_buffBlockTexture, outTint);
        _outDebuffBlockMaterial ??= MakeEnergyBlockMaterial(_debuffBlockTexture, outTint);
    }

    private static Texture2D LoadEnergyTexture(string resourcePath)
    {
        // 直接从 res:// 读取 PNG, 不依赖编辑器先生成 .import 文件; 这同时覆盖
        // 首次启动、headless 快速仿真和导出到 PCK 的运行方式。
        var bytes = Godot.FileAccess.GetFileAsBytes(resourcePath);
        if (bytes.Length > 0)
        {
            var image = new Image();
            if (image.LoadPngFromBuffer(bytes) == Error.Ok
                && image.GetWidth() > 0 && image.GetHeight() > 0)
            {
                return ImageTexture.CreateFromImage(image);
            }
        }

        // 导出态 PCK 若将 PNG 转为导入纹理，回退至 ResourceLoader。
        if (ResourceLoader.Load<Texture2D>(resourcePath) is { } imported)
        {
            return imported;
        }

        GD.PushError($"Energy block texture could not be loaded: {resourcePath}");
        return ImageTexture.CreateFromImage(MakeMissingEnergyTexture());
    }

    private static StandardMaterial3D MakeEnergyBlockMaterial(Texture2D texture, Color tint)
    {
        return new StandardMaterial3D
        {
            AlbedoTexture = texture,
            AlbedoColor = tint,
            Roughness = 0.72f,
            Metallic = 0f,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
        };
    }

    private static StandardMaterial3D MakeBlockContactShadowMaterial()
    {
        return new StandardMaterial3D
        {
            AlbedoColor = new Color(0.03f, 0.04f, 0.06f, 0.40f),
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        };
    }

    private static PlaneMesh MakeBlockContactShadowMesh(float size)
    {
        // A flat plane is deliberately used instead of a thin cylinder.  A
        // cylinder protrudes below an oblique camera and reads as a pointed
        // underside rather than a cube resting on the field.
        return new PlaneMesh
        {
            Size = new Vector2(size * BlockContactShadowScale, size * BlockContactShadowScale),
        };
    }

    private static void PositionBlockContactShadow(MeshInstance3D block, float blockSize)
    {
        if (block.GetNodeOrNull<MeshInstance3D>("ContactShadow") is not { } shadow)
        {
            return;
        }

        shadow.Position = new Vector3(
            BlockShadowOffsetX * blockSize,
            -blockSize / 2f + BlockContactShadowLift,
            BlockShadowOffsetZ * blockSize);
        shadow.Visible = true;
    }

    /// <summary>
    /// Builds a strict cube whose six broad faces all use the same upright UV
    /// square. 官方能量块为直角棱 (验收拍板 2026-10-06): 早期版本做过 8% 倒角 +
    /// 12 条凸出棱线的"骰子"外观, 因与实物不符被移除; 保留自定义六面网格是因为
    /// Godot 4.7 的 BoxMesh 按面展开 UV, 会把贴纸图案旋转/镜像到不同方向。
    /// 纯渲染层改动——物理碰撞与判定仍是整盒 OBB, 仿真尺寸不变。
    /// </summary>
    private static ArrayMesh MakeOfficialEnergyBlockMesh(float size)
    {
        var half = size / 2f;
        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);

        AddTexturedFace(tool, half, half,
            new Vector3(0, 0, 1), new Vector3(1, 0, 0), new Vector3(0, 1, 0));
        AddTexturedFace(tool, half, half,
            new Vector3(0, 0, -1), new Vector3(-1, 0, 0), new Vector3(0, 1, 0));
        AddTexturedFace(tool, half, half,
            new Vector3(1, 0, 0), new Vector3(0, 0, -1), new Vector3(0, 1, 0));
        AddTexturedFace(tool, half, half,
            new Vector3(-1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 1, 0));
        AddTexturedFace(tool, half, half,
            new Vector3(0, 1, 0), new Vector3(1, 0, 0), new Vector3(0, 0, -1));
        AddTexturedFace(tool, half, half,
            new Vector3(0, -1, 0), new Vector3(1, 0, 0), new Vector3(0, 0, 1));

        return tool.Commit() ?? throw new InvalidOperationException("Could not build energy block mesh");
    }

    private static void AddTexturedFace(SurfaceTool tool, float faceOffset, float faceHalf,
        Vector3 normal, Vector3 right, Vector3 up)
    {
        var center = normal * faceOffset;
        var bottomLeft = center - right * faceHalf - up * faceHalf;
        var bottomRight = center + right * faceHalf - up * faceHalf;
        var topRight = center + right * faceHalf + up * faceHalf;
        var topLeft = center - right * faceHalf + up * faceHalf;

        AddTexturedQuad(tool, bottomLeft, topLeft, topRight, bottomRight, normal);
    }

    private static void AddTexturedQuad(SurfaceTool tool, Vector3 a, Vector3 b,
        Vector3 c, Vector3 d, Vector3 normal)
    {
        // Godot's front-face convention is clockwise when viewed from outside.
        // Correct the winding defensively because signed corner normals change
        // with the octant.
        if ((b - a).Cross(c - a).Dot(normal) > 0f)
        {
            (b, d) = (d, b);
        }

        AddTexturedVertex(tool, a, normal, new Vector2(0, 1));
        AddTexturedVertex(tool, b, normal, new Vector2(0, 0));
        AddTexturedVertex(tool, c, normal, new Vector2(1, 0));
        AddTexturedVertex(tool, a, normal, new Vector2(0, 1));
        AddTexturedVertex(tool, c, normal, new Vector2(1, 0));
        AddTexturedVertex(tool, d, normal, new Vector2(1, 1));
    }

    private static void AddTexturedVertex(SurfaceTool tool, Vector3 position, Vector3 normal, Vector2 uv)
    {
        tool.SetNormal(normal);
        tool.SetUV(uv);
        tool.AddVertex(position);
    }

    private static Image MakeMissingEnergyTexture()
    {
        var image = Image.CreateEmpty(8, 8, false, Image.Format.Rgba8);
        image.Fill(new Color(0.75f, 0.75f, 0.78f));
        return image;
    }

    private void EnsureBlockMesh()
    {
        if (_energyBlockMesh is not null && Mathf.Abs(_energyBlockMeshSize - _blockSize) <= 1e-5f)
        {
            return;
        }

        _energyBlockMesh = MakeOfficialEnergyBlockMesh(_blockSize);
        _energyBlockMeshSize = _blockSize;
        foreach (var node in _blockNodes)
        {
            node.Mesh = _energyBlockMesh;
            if (node.GetNodeOrNull<MeshInstance3D>("ContactShadow") is { } shadow)
            {
                shadow.Mesh = MakeBlockContactShadowMesh(_blockSize);
                shadow.Position = new Vector3(0f,
                    -_blockSize / 2f + BlockContactShadowLift,
                    0f);
            }
        }
    }

    // ---------- helpers ----------

    private static MeshInstance3D MakeMesh(PrimitiveMesh primitive, Color color)
    {
        var mesh = new MeshInstance3D { Mesh = primitive };
        mesh.MaterialOverride = MakeMaterial(color);
        return mesh;
    }

    // ---------- reusable render material strategies ----------
    // 静态装饰/机器人分件的材质参数统一在这里表达 (喷涂金属/橡胶暗部/白色板材/
    // 发光标识), 避免每个节点各写一套互相漂移的参数。台面灰度纹理不在此列:
    // 它必须保持 Unshaded (见 MakeTexturedMaterial), 任何光照/高光都碰不到它。

    /// <summary>橡胶/深色结构件: 高粗糙度、无金属感 (走道地面、围栏、轮/履带暗部)。</summary>
    private StandardMaterial3D MakeMatte(Color color)
    {
        var material = new StandardMaterial3D
        {
            AlbedoColor = color,
            Roughness = 0.92f,
            Metallic = 0f,
        };
        ApplySurfaceDetail(material);
        return material;
    }

    /// <summary>喷涂金属: 中低粗糙度 + 少量金属感/高光 (机器人车体、推铲、平台侧面)。</summary>
    private StandardMaterial3D MakePaintedMetal(Color color, float metallic, float roughness)
    {
        var material = new StandardMaterial3D
        {
            AlbedoColor = color,
            Roughness = roughness,
            Metallic = metallic,
            MetallicSpecular = 0.5f,
        };
        ApplySurfaceDetail(material);
        return material;
    }

    /// <summary>发光标识: albedo 保持原色 (像素分桶 QA 依赖), emission 叠加同色能量。</summary>
    private static StandardMaterial3D MakeEmissive(Color color, float energy)
    {
        return new StandardMaterial3D
        {
            AlbedoColor = color,
            Roughness = 0.6f,
            Metallic = 0f,
            EmissionEnabled = true,
            Emission = color,
            EmissionEnergyMultiplier = energy,
        };
    }

    /// <summary>擂台侧面板材: 低金属感、中等粗糙度, 轻微高光 (颜色见 PlatformSideColor)。</summary>
    private StandardMaterial3D MakePlatformBoard(Color color)
        => MakePaintedMetal(color, 0.05f, 0.5f);

    private MeshInstance3D MakeBoxMatte(Color color, Vector3 size, Vector3 position)
    {
        var mesh = MakeMeshMatte(new BoxMesh { Size = size }, color);
        mesh.Position = position;
        return mesh;
    }

    private MeshInstance3D MakeBoxPlatformBoard(Color color, Vector3 size, Vector3 position)
    {
        var mesh = new MeshInstance3D { Mesh = new BoxMesh { Size = size } };
        mesh.MaterialOverride = MakePlatformBoard(color);
        mesh.Position = position;
        return mesh;
    }

    private MeshInstance3D MakeMeshMatte(PrimitiveMesh primitive, Color color)
    {
        var mesh = new MeshInstance3D { Mesh = primitive };
        mesh.MaterialOverride = MakeMatte(color);
        return mesh;
    }

    private MeshInstance3D MakeMeshPaintedMetal(PrimitiveMesh primitive, Color color, float metallic, float roughness)
    {
        var mesh = new MeshInstance3D { Mesh = primitive };
        mesh.MaterialOverride = MakePaintedMetal(color, metallic, roughness);
        return mesh;
    }

    private static MeshInstance3D MakeMeshEmissive(PrimitiveMesh primitive, Color color, float energy)
    {
        var mesh = new MeshInstance3D { Mesh = primitive };
        mesh.MaterialOverride = MakeEmissive(color, energy);
        return mesh;
    }

    private void ApplySurfaceDetail(StandardMaterial3D material)
    {
        if (!MaterialDetailEnabled)
        {
            return;
        }

        // Albedo 微变化保持在 ±4% 内，Roughness 纹理则提供低对比度的哑光变化；
        // 两者都是共享的程序化资源，避免每个节点各自产生一张噪声图。
        material.AlbedoTexture = GetAlbedoDetailTexture();
        material.RoughnessTexture = GetRoughnessDetailTexture();
        material.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps;
    }

    private static NoiseTexture2D GetAlbedoDetailTexture()
        => _albedoDetailTexture ??= MakeNoiseTexture(
            new Color(0.96f, 0.96f, 0.96f), new Color(1.04f, 1.04f, 1.04f), 20260830, 1.25f);

    private static NoiseTexture2D GetRoughnessDetailTexture()
        => _roughnessDetailTexture ??= MakeNoiseTexture(
            new Color(0.62f, 0.62f, 0.62f), new Color(0.98f, 0.98f, 0.98f), 20260831, 1.8f);

    private static NoiseTexture2D MakeNoiseTexture(Color low, Color high, int seed, float frequency)
    {
        var noise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.Perlin,
            Seed = seed,
            Frequency = frequency,
            FractalOctaves = 3,
        };
        var ramp = new Gradient
        {
            Colors = [low, high],
            Offsets = [0f, 1f],
        };
        return new NoiseTexture2D
        {
            Width = 64,
            Height = 64,
            GenerateMipmaps = true,
            Seamless = true,
            Normalize = true,
            Noise = noise,
            ColorRamp = ramp,
        };
    }

    // 动态换色材质 (能量块/指示环): 每帧按快照状态重设, 保持基础哑光参数。
    private static StandardMaterial3D MakeMaterial(Color color)
    {
        var material = new StandardMaterial3D
        {
            AlbedoColor = color,
            Roughness = 0.85f,
            Metallic = 0.0f,
        };
        return material;
    }

    private static StandardMaterial3D MakeTexturedMaterial(Texture2D texture)
    {
        var material = new StandardMaterial3D
        {
            AlbedoTexture = texture,
            // 受控着色路径: 台面灰度纯自发光显示, 方向光/高光无法制造梯度
            // (视觉 QA 的像素分桶也依赖颜色与纹理一一对应)。
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Roughness = 1f,
            Metallic = 0.0f,
            VertexColorUseAsAlbedo = false,
            // 稳定线性过滤: 128×128 无 mipmap 图像的双线性采样, 不产生硬阶梯,
            // 也不让 mipmap 层在掠射角制造假灰度 (设计 3.2)。
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
        };
        return material;
    }
}
