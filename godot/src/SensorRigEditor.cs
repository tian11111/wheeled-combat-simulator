// 独立全屏 3D 传感器/相机装配工作台 (vehicle-rig-v1):
// 进入时隐藏实况场地，在原点搭建独立 3D 转台摄影棚（1 cm / 1 dm 网格 + +X前红 / +Y左绿 / +Z上蓝坐标轴）。
// 坐标系契约与 ArenaVisualizer.ToGodotVec / SnapshotView 保持右手一致:
//   sim +X (前) -> Godot +X   |   sim +Y (左) -> Godot -Z   |   sim +Z (上) -> Godot +Y
// 全部编辑仅写入纯逻辑 SensorRigDraft，支持撤销/重做、表面吸附放置、3D 轴向/偏航/俯仰 Gizmo、
// 左右镜像复制、5DoF 相机视锥与地面交线、Python 常量导出及保存/应用。

using System.Globalization;
using System.Text.Json;
using Godot;
using Sim.Hosting;
using Sim.Mujoco;
using Sim.Protocol;

namespace Sim.GodotShell;

public sealed record RigApplyEvent(string Role, VehicleRig Rig, string? SavedPath);

public sealed record CollisionPackApplyEvent(string Role, string SavedDirectoryPath, string PackId);

public partial class SensorRigEditor : Node3D
{
    private enum WorkbenchMode
    {
        SensorRig,
        CollisionTweak,
    }

    private enum PackSelectionKind
    {
        Hull,
        Wheel,
        Ballast,
    }

    private enum ModelDisplayMode
    {
        Visual,
        Collision,
        Overlay,
    }

    private enum SelectionKind
    {
        Sensor,
        Camera,
    }

    private enum GizmoHandle
    {
        None,
        MoveX,
        MoveY,
        MoveZ,
        RotateYaw,
        RotatePitch,
    }

    private readonly record struct CachedTriangle(Vector3 A, Vector3 B, Vector3 C, Vector3 Normal);

    private const string CameraOptionPresetCustom = CameraPresets.Custom;
    private const float InspectorWidth = 380f;
    private const float TopBarMinHeight = 42f;
    private const float MarginPx = 10f;

    // 3D studio nodes
    private Camera3D _studioCamera = null!;
    private Node3D _modelPivot = null!;
    private Node3D? _visualHolder;
    private Node3D? _packVisualNode;
    private Node3D? _proceduralFallbackNode;
    private MeshInstance3D _coverageLinesNode = null!;
    private MeshInstance3D _coverageTrisNode = null!;
    private ImmediateMesh _coverageLinesMesh = null!;
    private ImmediateMesh _coverageTrisMesh = null!;
    private MeshInstance3D _gizmoLinesNode = null!;
    private ImmediateMesh _gizmoLinesMesh = null!;
    private MeshInstance3D _snapPreviewNode = null!;
    private MeshInstance3D _snapPreviewStem = null!;
    private readonly List<MeshInstance3D> _sensorMarkers = [];
    private Node3D _livePackHolder = null!;
    private MeshInstance3D _packWireNode = null!;
    private ImmediateMesh _packWireMesh = null!;
    private MeshInstance3D _ballastCrosshairNode = null!;
    private ImmediateMesh _ballastCrosshairMesh = null!;
    private readonly Dictionary<int, (HullTransform Transform, double AxleH, ArrayMesh Mesh, List<StlEdge> Edges)> _hullRenderCache = [];
    private readonly List<(int HullIndex, CachedTriangle Tri)> _packHullPickTriangles = [];

    // Cached triangles of the currently visible vehicle meshes for analytical surface snap
    private readonly List<CachedTriangle> _snapTriangles = [];
    private bool _snapHitValid;
    private Vector3 _snapHitPoint;
    private Vector3 _snapHitNormal;

    // Orbit camera state
    private Vector3 _orbitTarget = new(0f, 0.06f, 0f);
    private float _orbitYawDeg = 40f;
    private float _orbitPitchDeg = 28f;
    private float _orbitDistance = 0.72f;
    private bool _orbiting;
    private bool _panning;
    private Vector2 _pointerPrev;

    // Workbench session state
    private string _repoRoot = "";
    private string _role = RoleNames.Us;
    private string? _savedRigPath;
    private Scenario _scenario = new();
    private IReadOnlyDictionary<string, RobotModelConfig> _robotModels = new Dictionary<string, RobotModelConfig>();
    private readonly Dictionary<string, string?> _roleRigPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _rolePackOverrides = new(StringComparer.Ordinal);
    private WorkbenchMode _workbenchMode = WorkbenchMode.SensorRig;
    private SensorRigDraft _draft = new(SensorRigDraft.CreateBlank());
    private VehiclePackDraft? _packDraft;
    private string? _loadedPackRef;
    private string? _savedPackDir;
    private PackSelectionKind _packSelectionKind = PackSelectionKind.Hull;
    private int _selectedHullIndex;
    private string _selectedWheelName = VehicleCollisionPackConstants.RequiredWheelNames[0];
    private bool _packMirrorSymmetry = true;
    private HullTransform _dragStartHullTransform;
    private WheelSpec? _dragStartWheelSpec;
    private BallastSpec? _dragStartBallastSpec;
    private double _dragStartAngleRad;
    private double _dragStartPitchAngleRad;
    private SelectionKind _selectionKind = SelectionKind.Camera;
    private string? _selectedSensorId;
    private ModelDisplayMode _displayMode = ModelDisplayMode.Overlay;
    private string _previewPackId = "";
    private bool _placementMode;
    private GizmoHandle _activeHandle = GizmoHandle.None;
    private Vector3 _dragPlanePoint;
    private Vector3 _dragPlaneNormal;
    private double _dragStartScalar;
    private (double Fwd, double Lat, double H, double Yaw, double Pitch) _dragStartPose;
    private double _uiScale = 1.0;
    private Vector2 _lastViewportSize;
    private double _lastLayoutScale = -1.0;

    // UI overlay nodes
    private CanvasLayer _uiLayer = null!;
    private Control _uiRoot = null!;
    private PanelContainer _topBar = null!;
    private PanelContainer _inspectorPanel = null!;
    private Control _inspectorContentHost = null!;
    private VBoxContainer _rigInspectorBody = null!;
    private VBoxContainer _packInspectorBody = null!;
    private ScrollContainer _rigListScroll = null!;
    private ScrollContainer _rigPropsScroll = null!;
    private Button _modeRigBtn = null!;
    private Button _modePackBtn = null!;
    private OptionButton _roleSelector = null!;
    private OptionButton _displayModeSelector = null!;
    private OptionButton _packSelector = null!;
    private Button _placeToggleBtn = null!;
    private Button _undoBtn = null!;
    private Button _redoBtn = null!;
    private LineEdit _rigIdEdit = null!;
    private LineEdit _rigNameEdit = null!;
    private OptionButton _presetSelector = null!;
    private VBoxContainer _sensorListBox = null!;
    private CheckButton _camEnableToggle = null!;
    private Button _camSelectBtn = null!;
    private VBoxContainer _propsBox = null!;
    private Label _statusLabel = null!;
    private Button _logicalToggleBtn = null!;
    private VBoxContainer _logicalBox = null!;
    private Button _hwToggleBtn = null!;
    private VBoxContainer _hwBox = null!;
    private FileDialog _openDialog = null!;
    private FileDialog _saveDialog = null!;
    private FileDialog _savePackDirDialog = null!;
    private bool _syncingUi;
    private bool _logicalExpanded;
    private bool _hwExpanded;

    // Collision tweak mode UI nodes
    private PanelContainer _clearanceBanner = null!;
    private Label _clearanceLabel = null!;
    private LineEdit _packIdEdit = null!;
    private LineEdit _packNameEdit = null!;
    private CheckButton _packMirrorCheck = null!;
    private Button _packResetSelBtn = null!;
    private Button _packResetAllBtn = null!;
    private VBoxContainer _packEmptyBox = null!;
    private VBoxContainer _packEmptyButtonsBox = null!;
    private HSeparator _packSplitSep = null!;
    private ScrollContainer _packListScroll = null!;
    private ScrollContainer _packPropsScroll = null!;
    private VBoxContainer _packItemListBox = null!;
    private VBoxContainer _packPropsBox = null!;
    private Label _packStatusLabel = null!;
    private Button _packSaveDirBtn = null!;
    private Button _packApplyBtn = null!;

    // Collision tweak selected-item controls
    private SpinBox? _pHullDxMm;
    private SpinBox? _pHullDyMm;
    private SpinBox? _pHullDzMm;
    private SpinBox? _pHullRxDeg;
    private SpinBox? _pHullRyDeg;
    private SpinBox? _pHullRzDeg;
    private SpinBox? _pHullSx;
    private SpinBox? _pHullSy;
    private SpinBox? _pHullSz;
    private OptionButton? _pHullRole;
    private SpinBox? _pHullMassFrac;
    private CheckButton? _pHullFrictionEnable;
    private SpinBox? _pHullFricSlide;
    private SpinBox? _pHullFricSpin;
    private SpinBox? _pHullFricRoll;
    private SpinBox? _pWheelXMm;
    private SpinBox? _pWheelYMm;
    private SpinBox? _pWheelZMm;
    private SpinBox? _pWheelRadMm;
    private SpinBox? _pWheelHalfWMm;
    private SpinBox? _pWheelMassKg;
    private SpinBox? _pBallastXMm;
    private SpinBox? _pBallastYMm;
    private SpinBox? _pBallastZMm;
    private SpinBox? _pBallastHxMm;
    private SpinBox? _pBallastHyMm;
    private SpinBox? _pBallastHzMm;
    private SpinBox? _pBallastMassKg;

    // Selected-item property controls (rebuilt cleanly on selection change)
    private LineEdit? _propId;
    private LineEdit? _propLabel;
    private OptionButton? _propType;
    private SpinBox? _propFwdMm;
    private SpinBox? _propLatMm;
    private CheckButton? _propHasHeight;
    private SpinBox? _propHeightMm;
    private SpinBox? _propYawDeg;
    private SpinBox? _propPitchDeg;
    private SpinBox? _propRange;
    private SpinBox? _propFovDeg;
    private SpinBox? _propNoise;
    private CheckButton? _propActiveHigh;
    private OptionButton? _propCamPreset;
    private SpinBox? _propCamWidth;
    private SpinBox? _propCamHeight;
    private LineEdit? _hwBus;
    private LineEdit? _hwPin;
    private LineEdit? _hwDevice;
    private LineEdit? _hwNote;
    private TextEdit? _hwRawJson;
    private TextEdit? _logicalJson;

    private List<VehicleRigSummary> _builtins = [];

    public bool Active { get; private set; }

    public string ActiveRole => _role;

    public bool IsCollisionMode => _workbenchMode == WorkbenchMode.CollisionTweak;

    public SensorRigDraft Draft => _draft;

    public VehiclePackDraft? PackDraft => _packDraft;

    public event Action<RigApplyEvent>? Applied;

    public event Action<CollisionPackApplyEvent>? CollisionPackApplied;

    public event Action? Closed;

    public override void _Ready()
    {
        Visible = false;
        ProcessMode = ProcessModeEnum.Always;
        BuildStudio3D();
        BuildUiOverlay();
        BuildFileDialogs();
    }

    public void SetUiScale(double scale)
    {
        _uiScale = Math.Clamp(scale, 0.8, 1.4);
        LayoutUi(force: true);
    }

    public void EnterCollisionMode(
        string role,
        Scenario scenario,
        IReadOnlyDictionary<string, RobotModelConfig>? robotModels,
        DesktopSettings settings,
        string repoRoot)
        => Enter(role, scenario, robotModels, settings, repoRoot, startInCollisionMode: true);

    public void Enter(
        string role,
        Scenario scenario,
        IReadOnlyDictionary<string, RobotModelConfig>? robotModels,
        DesktopSettings settings,
        string repoRoot)
        => Enter(role, scenario, robotModels, settings, repoRoot, startInCollisionMode: false);

    public void Enter(
        string role,
        Scenario scenario,
        IReadOnlyDictionary<string, RobotModelConfig>? robotModels,
        DesktopSettings settings,
        string repoRoot,
        bool startInCollisionMode)
    {
        _repoRoot = repoRoot;
        _scenario = scenario;
        _robotModels = robotModels ?? new Dictionary<string, RobotModelConfig>();
        _roleRigPaths[RoleNames.Us] = string.IsNullOrWhiteSpace(settings.Vehicle?.UsRigPath)
            ? null
            : settings.Vehicle!.UsRigPath!.Trim();
        _roleRigPaths[RoleNames.Them] = string.IsNullOrWhiteSpace(settings.Vehicle?.ThemRigPath)
            ? null
            : settings.Vehicle!.ThemRigPath!.Trim();
        _rolePackOverrides[RoleNames.Us] = string.IsNullOrWhiteSpace(settings.Vehicle?.UsCollisionPack)
            ? null
            : settings.Vehicle!.UsCollisionPack!.Trim();
        _rolePackOverrides[RoleNames.Them] = string.IsNullOrWhiteSpace(settings.Vehicle?.ThemCollisionPack)
            ? null
            : settings.Vehicle!.ThemCollisionPack!.Trim();

        _builtins = VehicleRigHost.DiscoverBuiltins(_repoRoot).ToList();
        RefreshPresetOptions();

        _role = RoleNames.IsKnownRole(role) ? role : RoleNames.Us;
        _workbenchMode = startInCollisionMode ? WorkbenchMode.CollisionTweak : WorkbenchMode.SensorRig;
        if (startInCollisionMode && _displayMode == ModelDisplayMode.Visual)
        {
            _displayMode = ModelDisplayMode.Overlay;
        }
        _placementMode = false;
        _activeHandle = GizmoHandle.None;
        _orbiting = false;
        _panning = false;

        LoadRoleRig(_role);
        if (_workbenchMode == WorkbenchMode.CollisionTweak)
        {
            _previewPackId = "";
            LoadCollisionPackForRole(_role, forceReload: true);
        }
        RefreshPackOptions();
        SetQuickViewIso();

        Active = true;
        Visible = true;
        _uiLayer.Visible = true;
        _studioCamera.Current = true;
        LayoutUi(force: true);
        SyncAllUi();
        RebuildVehicleVisuals();
        RebuildLivePack3D();
        Rebuild3DPreview();
        if (_workbenchMode == WorkbenchMode.CollisionTweak)
        {
            SetPackStatus(_packDraft is null
                ? "当前角色暂无碰撞包，请从左侧列表或顶部下拉框选择内置包开始微调"
                : "左键拖拽 Gizmo 移动/旋转 · 方向键/PgUp/PgDn 微调 · Ctrl+Z/Y 撤销重做");
        }
        else
        {
            SetStatus("右键/中键拖动旋转 · Shift+拖动平移 · 滚轮缩放 · 左键拖拽 Gizmo");
        }
        CallDeferred(MethodName.DeferredRefreshLayout);
    }

    public void Close()
    {
        if (!Active)
        {
            return;
        }
        Active = false;
        _placementMode = false;
        _activeHandle = GizmoHandle.None;
        _orbiting = false;
        _panning = false;
        _studioCamera.Current = false;
        Visible = false;
        _uiLayer.Visible = false;
        Closed?.Invoke();
    }

    // ---------- coordinate mapping (right-handed, matching ArenaVisualizer.ToGodotVec / SnapshotView) ----------

    /// <summary>Sim body frame (+X forward, +Y left, +Z up) -> Godot studio (+X, +Y up, -Z left).</summary>
    public static Vector3 BodyToStudio(double forward, double lateral, double height)
        => new((float)forward, (float)height, (float)(-lateral));

    /// <summary>Godot studio -> Sim body frame (forward, lateral, height).</summary>
    public static (double Forward, double Lateral, double Height) StudioToBody(Vector3 p)
        => (p.X, -p.Z, p.Y);

    private static Vector3 BodyDirToStudio(double fx, double ly, double uz)
        => new((float)fx, (float)uz, (float)(-ly));

    private static (double X, double Y, double Z) StudioDirToBody(Vector3 v)
        => (v.X, -v.Z, v.Y);

    // ---------- 3D studio setup ----------

    private void BuildStudio3D()
    {
        _studioCamera = new Camera3D
        {
            Name = "RigStudioCamera",
            Fov = 45f,
            Near = 0.01f,
            Far = 50f,
            Current = false,
        };
        AddChild(_studioCamera);

        // Three-point studio lighting so dark hulls and chassis crevices read clearly.
        AddChild(new DirectionalLight3D
        {
            Name = "StudioKeyLight",
            LightEnergy = 1.35f,
            RotationDegrees = new Vector3(-48f, -35f, 0f),
            ShadowEnabled = true,
        });
        AddChild(new DirectionalLight3D
        {
            Name = "StudioFillLight",
            LightColor = new Color(0.76f, 0.85f, 1.0f),
            LightEnergy = 0.65f,
            RotationDegrees = new Vector3(-25f, 145f, 0f),
            ShadowEnabled = false,
        });
        AddChild(new DirectionalLight3D
        {
            Name = "StudioRimLight",
            LightColor = new Color(1.0f, 0.96f, 0.88f),
            LightEnergy = 0.45f,
            RotationDegrees = new Vector3(-15f, 105f, 0f),
            ShadowEnabled = false,
        });

        // Turntable slab slightly below y=0 so grid & shadows sit cleanly at y=0.
        AddChild(new MeshInstance3D
        {
            Name = "TurntableDisc",
            Mesh = new CylinderMesh
            {
                TopRadius = 0.62f,
                BottomRadius = 0.64f,
                Height = 0.016f,
                RadialSegments = 64,
            },
            Position = new Vector3(0f, -0.009f, 0f),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.085f, 0.102f, 0.132f),
                Roughness = 0.82f,
                Metallic = 0.08f,
            },
        });
        AddChild(new MeshInstance3D
        {
            Name = "StudioGroundPlane",
            Mesh = new CylinderMesh
            {
                TopRadius = 4.2f,
                BottomRadius = 4.2f,
                Height = 0.004f,
                RadialSegments = 64,
            },
            Position = new Vector3(0f, -0.018f, 0f),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.048f, 0.058f, 0.078f),
                Roughness = 0.96f,
            },
        });

        BuildGridAndAxes();

        _modelPivot = new Node3D { Name = "VehicleModelPivot" };
        AddChild(_modelPivot);

        _livePackHolder = new Node3D { Name = "LivePackHolder", Visible = false };
        AddChild(_livePackHolder);

        var wireMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            RenderPriority = 7,
        };
        _packWireMesh = new ImmediateMesh();
        _packWireNode = new MeshInstance3D
        {
            Name = "PackWireframeLines",
            Mesh = _packWireMesh,
            MaterialOverride = wireMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_packWireNode);

        var crossMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            NoDepthTest = true,
            RenderPriority = 11,
        };
        _ballastCrosshairMesh = new ImmediateMesh();
        _ballastCrosshairNode = new MeshInstance3D
        {
            Name = "BallastCrosshair",
            Mesh = _ballastCrosshairMesh,
            MaterialOverride = crossMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_ballastCrosshairNode);

        var lineMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            RenderPriority = 8,
        };
        var gizmoMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = true,
            RenderPriority = 12,
        };

        _coverageLinesMesh = new ImmediateMesh();
        _coverageLinesNode = new MeshInstance3D
        {
            Name = "CoverageLines",
            Mesh = _coverageLinesMesh,
            MaterialOverride = lineMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_coverageLinesNode);

        _coverageTrisMesh = new ImmediateMesh();
        _coverageTrisNode = new MeshInstance3D
        {
            Name = "CoverageTriangles",
            Mesh = _coverageTrisMesh,
            MaterialOverride = lineMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_coverageTrisNode);

        _gizmoLinesMesh = new ImmediateMesh();
        _gizmoLinesNode = new MeshInstance3D
        {
            Name = "GizmoLines",
            Mesh = _gizmoLinesMesh,
            MaterialOverride = gizmoMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_gizmoLinesNode);

        _snapPreviewNode = new MeshInstance3D
        {
            Name = "SnapPreviewProbe",
            Mesh = new SphereMesh { Radius = 0.008f, Height = 0.016f, RadialSegments = 14, Rings = 8 },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.20f, 0.96f, 1.0f, 0.90f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true,
            },
            Visible = false,
        };
        AddChild(_snapPreviewNode);

        _snapPreviewStem = new MeshInstance3D
        {
            Name = "SnapPreviewNormal",
            Mesh = new CylinderMesh { TopRadius = 0.0018f, BottomRadius = 0.0018f, Height = 0.05f },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.20f, 0.96f, 1.0f, 0.85f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                NoDepthTest = true,
            },
            Visible = false,
        };
        AddChild(_snapPreviewStem);
    }

    private void BuildGridAndAxes()
    {
        var gridMesh = new ImmediateMesh();
        var gridMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        };
        var fineCol = new Color(0.28f, 0.36f, 0.48f, 0.24f);
        var majorCol = new Color(0.42f, 0.56f, 0.74f, 0.52f);
        var outerCol = new Color(0.32f, 0.44f, 0.60f, 0.22f);
        const float yGrid = 0.0008f;

        gridMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        for (var i = -50; i <= 50; i++)
        {
            var coord = i * 0.01f;
            var isMajor = i % 10 == 0;
            var col = isMajor ? majorCol : fineCol;
            var half = isMajor ? 0.50f : 0.40f;
            if (MathF.Abs(coord) <= 0.401f || isMajor)
            {
                AddLine(gridMesh, new Vector3(coord, yGrid, -half), new Vector3(coord, yGrid, half), col);
                AddLine(gridMesh, new Vector3(-half, yGrid, coord), new Vector3(half, yGrid, coord), col);
            }
        }
        // Outer 0.5 m reference lines out to ±3.0 m so the camera ground footprint is legible.
        for (var k = -6; k <= 6; k++)
        {
            if (Math.Abs(k) <= 1) continue;
            var c = k * 0.5f;
            AddLine(gridMesh, new Vector3(c, yGrid, -3.0f), new Vector3(c, yGrid, 3.0f), outerCol);
            AddLine(gridMesh, new Vector3(-3.0f, yGrid, c), new Vector3(3.0f, yGrid, c), outerCol);
        }
        // Body-frame reference axes: +X fwd (Red), +Y left (Green -> Godot -Z), +Z up (Blue -> Godot +Y).
        const float axisLen = 0.32f;
        const float ay = 0.002f;
        AddLine(gridMesh, new Vector3(0f, ay, 0f), new Vector3(axisLen, ay, 0f), new Color(1.0f, 0.28f, 0.26f));
        AddLine(gridMesh, new Vector3(axisLen, ay, 0f), new Vector3(axisLen - 0.025f, ay, 0.012f), new Color(1.0f, 0.28f, 0.26f));
        AddLine(gridMesh, new Vector3(axisLen, ay, 0f), new Vector3(axisLen - 0.025f, ay, -0.012f), new Color(1.0f, 0.28f, 0.26f));

        AddLine(gridMesh, new Vector3(0f, ay, 0f), new Vector3(0f, ay, -axisLen), new Color(0.28f, 0.92f, 0.42f));
        AddLine(gridMesh, new Vector3(0f, ay, -axisLen), new Vector3(0.012f, ay, -axisLen + 0.025f), new Color(0.28f, 0.92f, 0.42f));
        AddLine(gridMesh, new Vector3(0f, ay, -axisLen), new Vector3(-0.012f, ay, -axisLen + 0.025f), new Color(0.28f, 0.92f, 0.42f));

        AddLine(gridMesh, new Vector3(0f, 0f, 0f), new Vector3(0f, axisLen * 0.8f, 0f), new Color(0.32f, 0.62f, 1.0f));
        AddLine(gridMesh, new Vector3(0f, axisLen * 0.8f, 0f), new Vector3(0.012f, axisLen * 0.8f - 0.025f, 0f), new Color(0.32f, 0.62f, 1.0f));
        AddLine(gridMesh, new Vector3(0f, axisLen * 0.8f, 0f), new Vector3(-0.012f, axisLen * 0.8f - 0.025f, 0f), new Color(0.32f, 0.62f, 1.0f));
        gridMesh.SurfaceEnd();

        AddChild(new MeshInstance3D
        {
            Name = "StudioGridAndAxes",
            Mesh = gridMesh,
            MaterialOverride = gridMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });

        AddAxisTag("+X 前", new Vector3(axisLen + 0.045f, 0.018f, 0f), new Color(1.0f, 0.42f, 0.40f));
        AddAxisTag("+Y 左", new Vector3(0f, 0.018f, -axisLen - 0.045f), new Color(0.42f, 0.95f, 0.54f));
        AddAxisTag("+Z 上", new Vector3(0f, axisLen * 0.8f + 0.032f, 0f), new Color(0.48f, 0.74f, 1.0f));
    }

    private void AddAxisTag(string text, Vector3 pos, Color color)
    {
        AddChild(new Label3D
        {
            Text = text,
            Position = pos,
            Modulate = color,
            FontSize = 26,
            PixelSize = 0.0012f,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            NoDepthTest = true,
            OutlineSize = 4,
            OutlineModulate = new Color(0.02f, 0.03f, 0.05f, 0.85f),
        });
    }

    // ---------- vehicle visual & collision-pack loading ----------

    private void RebuildVehicleVisuals()
    {
        foreach (var child in _modelPivot.GetChildren())
        {
            _modelPivot.RemoveChild(child);
            child.Free();
        }
        _visualHolder = null;
        _packVisualNode = null;
        _proceduralFallbackNode = null;
        _snapTriangles.Clear();

        var teamColor = _role == RoleNames.Us ? UiTheme.AccentBlue : UiTheme.AccentRed;
        var hasVisualGlb = false;
        var hasPack = false;

        // 1. Try collision pack first so overlay / collision mode always works.
        var packRef = CurrentEffectivePackRef();
        ResolvedVehiclePack? resolvedPack = null;
        if (!string.IsNullOrWhiteSpace(packRef) && (!IsCollisionMode || _packDraft is null))
        {
            try
            {
                resolvedPack = VehiclePackHost.TryLoadPack(packRef, _repoRoot);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                GD.PrintErr($"[rig-editor] 碰撞包加载失败 ({packRef}): {ex.Message}");
            }
        }

        // 2. Try configured .glb appearance (or collision pack's paired VisualGlb).
        RobotModelConfig? modelCfg = null;
        if (_robotModels.TryGetValue(_role, out var manual) && manual is { IsEmpty: false })
        {
            modelCfg = manual;
        }
        else if (IsCollisionMode && !string.IsNullOrWhiteSpace(_packDraft?.SourceVisualGlbAbsolutePath))
        {
            modelCfg = new RobotModelConfig { Path = _packDraft!.SourceVisualGlbAbsolutePath! };
        }
        else if (resolvedPack?.ResolvedVisualGlbPath is { } packGlb)
        {
            modelCfg = new RobotModelConfig { Path = packGlb };
        }

        if (modelCfg is not null)
        {
            // glTF models follow +Z forward, +X left, +Y up; Ry(+π/2) maps to Studio (+X fwd, -Z left, +Y up).
            var holder = new Node3D
            {
                Name = "VisualModelHolder",
                Rotation = new Vector3(0f, Mathf.Pi / 2f, 0f),
            };
            _modelPivot.AddChild(holder);
            var err = RobotModelLoader.Apply(holder, modelCfg);
            if (err is null)
            {
                _visualHolder = holder;
                hasVisualGlb = true;
            }
            else
            {
                GD.PrintErr($"[rig-editor] 外观模型加载失败 ({modelCfg.Path}): {err}");
                _modelPivot.RemoveChild(holder);
                holder.Free();
            }
        }

        if (!IsCollisionMode && resolvedPack is not null)
        {
            var translucent = _displayMode == ModelDisplayMode.Overlay && hasVisualGlb;
            _packVisualNode = ArenaVisualizer.BuildStudioPackVisual(
                resolvedPack,
                teamColor,
                resolvedPack.Manifest.ComputeAxleHeight(),
                translucent);
            _modelPivot.AddChild(_packVisualNode);
            hasPack = true;
        }
        else if (IsCollisionMode && _packDraft is not null)
        {
            hasPack = true;
        }

        if (!hasVisualGlb && !hasPack && !IsCollisionMode)
        {
            _proceduralFallbackNode = BuildProceduralVehicle(teamColor);
            _modelPivot.AddChild(_proceduralFallbackNode);
        }

        ApplyDisplayModeVisibility(hasVisualGlb, hasPack);
        RebuildSnapTriangleCache();
    }

    private void ApplyDisplayModeVisibility(bool hasVisualGlb, bool hasPack)
    {
        var showCollision = _displayMode != ModelDisplayMode.Visual || !hasVisualGlb;
        var showVisual = _displayMode != ModelDisplayMode.Collision;

        if (_visualHolder is not null) _visualHolder.Visible = showVisual;
        if (_packVisualNode is not null) _packVisualNode.Visible = !IsCollisionMode && showCollision;
        if (_proceduralFallbackNode is not null) _proceduralFallbackNode.Visible = !IsCollisionMode && !hasVisualGlb && !hasPack;

        var showLivePack = IsCollisionMode && _packDraft is not null && showCollision;
        _livePackHolder.Visible = showLivePack;
        _packWireNode.Visible = showLivePack;
        _ballastCrosshairNode.Visible = showLivePack;
    }

    private string? CurrentEffectivePackRef()
    {
        if (!string.IsNullOrWhiteSpace(_previewPackId))
        {
            return _previewPackId.Trim();
        }
        if (_rolePackOverrides.TryGetValue(_role, out var ov) && !string.IsNullOrWhiteSpace(ov))
        {
            return ov!.Trim();
        }
        if (_scenario.Vehicles.TryGetValue(_role, out var vp) && !string.IsNullOrWhiteSpace(vp?.CollisionPack))
        {
            return vp!.CollisionPack!.Trim();
        }
        return null;
    }

    private Node3D BuildProceduralVehicle(Color teamColor)
    {
        var profile = _scenario.Vehicles.TryGetValue(_role, out var vp) && vp is not null
            ? vp
            : VehicleProfile.Default;
        var len = (float)Math.Clamp(profile.Length, 0.14, 0.45);
        var wid = (float)Math.Clamp(profile.Width, 0.12, 0.40);
        var hgt = (float)Math.Clamp(profile.Height, 0.04, 0.25);
        const float wheelR = 0.0325f;

        var root = new Node3D { Name = "ProceduralVehicle" };
        var bodyMat = new StandardMaterial3D { AlbedoColor = teamColor, Roughness = 0.50f, Metallic = 0.18f };
        var shovelMat = new StandardMaterial3D { AlbedoColor = teamColor.Lightened(0.25f), Roughness = 0.35f, Metallic = 0.50f };
        var tireMat = new StandardMaterial3D { AlbedoColor = new Color(0.08f, 0.09f, 0.11f), Roughness = 0.90f };

        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(len, hgt, wid) },
            Position = new Vector3(0f, wheelR * 0.6f + hgt * 0.5f, 0f),
            MaterialOverride = bodyMat,
        });
        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.045f, 0.045f, (float)Math.Clamp(profile.ShovelWidth, 0.12, 0.36)) },
            Position = new Vector3(len * 0.5f + 0.02f, 0.032f, 0f),
            MaterialOverride = shovelMat,
        });
        foreach (var (sx, sy) in new[] { (1f, 1f), (1f, -1f), (-1f, 1f), (-1f, -1f) })
        {
            root.AddChild(new MeshInstance3D
            {
                Mesh = new CylinderMesh { TopRadius = wheelR, BottomRadius = wheelR, Height = 0.026f, RadialSegments = 20 },
                Position = new Vector3(sx * len * 0.32f, wheelR, -sy * (wid * 0.5f + 0.01f)),
                Rotation = new Vector3(Mathf.Pi / 2f, 0f, 0f),
                MaterialOverride = tireMat,
            });
        }
        return root;
    }

    private void RebuildSnapTriangleCache()
    {
        _snapTriangles.Clear();
        CollectMeshTriangles(_modelPivot, Transform3D.Identity);
    }

    private void CollectMeshTriangles(Node node, Transform3D parentXform)
    {
        if (node is Node3D n3)
        {
            if (!n3.Visible)
            {
                return;
            }
            var xform = parentXform * n3.Transform;
            if (n3 is MeshInstance3D mi && mi.Mesh is not null)
            {
                var faces = mi.Mesh.GetFaces();
                for (var i = 0; i + 2 < faces.Length; i += 3)
                {
                    var a = xform * faces[i];
                    var b = xform * faces[i + 1];
                    var c = xform * faces[i + 2];
                    var n = (c - a).Cross(b - a);
                    if (n.LengthSquared() < 1e-12f)
                    {
                        n = (b - a).Cross(c - a);
                    }
                    if (n.LengthSquared() < 1e-12f)
                    {
                        continue;
                    }
                    _snapTriangles.Add(new CachedTriangle(a, b, c, n.Normalized()));
                }
            }
            foreach (var child in n3.GetChildren())
            {
                CollectMeshTriangles(child, xform);
            }
            return;
        }
        foreach (var child in node.GetChildren())
        {
            CollectMeshTriangles(child, parentXform);
        }
    }

    // ---------- 3D preview (markers, FOV fans, 5DoF camera frustum, Gizmo) ----------

    private void RebuildLivePack3D()
    {
        foreach (var child in _livePackHolder.GetChildren())
        {
            _livePackHolder.RemoveChild(child);
            child.Free();
        }
        _packWireMesh.ClearSurfaces();
        _ballastCrosshairMesh.ClearSurfaces();
        _packHullPickTriangles.Clear();

        if (!IsCollisionMode || _packDraft is null)
        {
            _livePackHolder.Visible = false;
            _packWireNode.Visible = false;
            _ballastCrosshairNode.Visible = false;
            return;
        }

        var hasVisualGlb = _visualHolder is not null;
        var translucent = _displayMode == ModelDisplayMode.Overlay && hasVisualGlb;
        var teamColor = _role == RoleNames.Us ? UiTheme.AccentBlue : UiTheme.AccentRed;
        var selColor = new Color(1.0f, 0.85f, 0.22f);
        var axleH = _packDraft.ComputeAxleHeight();

        _packWireMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        for (var i = 0; i < _packDraft.Hulls.Count; i++)
        {
            var hullState = _packDraft.Hulls[i];
            if (!_hullRenderCache.TryGetValue(i, out var cached)
                || cached.Transform != hullState.Transform
                || Math.Abs(cached.AxleH - axleH) > 1e-7)
            {
                var eff = _packDraft.GetEffectiveStl(i);
                var mesh = ArenaVisualizer.BuildStudioHullMesh(eff, axleH);
                var edges = BinaryStlReader.ExtractWireframeEdges(eff, creaseAngleDeg: 18.0, maxEdges: 320);
                cached = (hullState.Transform, axleH, mesh, edges);
                _hullRenderCache[i] = cached;
            }

            var isSel = _packSelectionKind == PackSelectionKind.Hull && _selectedHullIndex == i;
            var isShovel = string.Equals(hullState.Spec.Role, "shovel", StringComparison.OrdinalIgnoreCase);
            var baseCol = isSel ? selColor : (isShovel ? teamColor.Lightened(0.24f) : teamColor);
            var alpha = translucent ? (isSel ? 0.62f : 0.34f) : 1.0f;
            var mat = new StandardMaterial3D
            {
                AlbedoColor = new Color(baseCol.R, baseCol.G, baseCol.B, alpha),
                Metallic = isSel ? 0.28f : (isShovel ? 0.50f : 0.18f),
                Roughness = isShovel ? 0.32f : 0.46f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
            };
            _livePackHolder.AddChild(new MeshInstance3D
            {
                Name = $"LiveHull_{i}_{hullState.Spec.Name}",
                Mesh = cached.Mesh,
                MaterialOverride = mat,
            });

            var wireCol = isSel
                ? new Color(1.0f, 0.94f, 0.48f, 0.96f)
                : new Color(0.84f, 0.92f, 1.0f, translucent ? 0.65f : 0.48f);
            foreach (var e in cached.Edges)
            {
                var a = BodyToStudio(e.Ax, e.Ay, e.Az + axleH);
                var b = BodyToStudio(e.Bx, e.By, e.Bz + axleH);
                AddLine(_packWireMesh, a, b, wireCol);
            }

            var faces = cached.Mesh.GetFaces();
            for (var f = 0; f + 2 < faces.Length; f += 3)
            {
                var a = faces[f];
                var b = faces[f + 1];
                var c = faces[f + 2];
                var n = (c - a).Cross(b - a);
                if (n.LengthSquared() < 1e-12f) continue;
                _packHullPickTriangles.Add((i, new CachedTriangle(a, b, c, n.Normalized())));
            }
        }
        _packWireMesh.SurfaceEnd();

        var pairWheel = _packSelectionKind == PackSelectionKind.Wheel && _packMirrorSymmetry
            ? VehiclePackDraft.PairedWheelName(_selectedWheelName)
            : null;
        foreach (var w in _packDraft.Wheels)
        {
            var isSel = _packSelectionKind == PackSelectionKind.Wheel && string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal);
            var isPair = pairWheel is not null && string.Equals(w.Name, pairWheel, StringComparison.Ordinal);
            var pos = BodyToStudio(w.X, w.Y, w.Z + axleH);
            var rot = new Vector3(Mathf.Pi / 2f, 0f, 0f);
            var wheelAlpha = translucent ? (isSel ? 0.85f : 0.55f) : 1.0f;
            var tireCol = isSel
                ? new Color(1.0f, 0.78f, 0.18f, wheelAlpha)
                : isPair
                    ? new Color(0.95f, 0.58f, 0.18f, wheelAlpha)
                    : new Color(0.08f, 0.09f, 0.11f, wheelAlpha);
            var hubBase = isSel ? selColor : teamColor.Darkened(0.42f);
            var tireMat = new StandardMaterial3D
            {
                AlbedoColor = tireCol,
                Roughness = 0.88f,
                Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
            };
            var hubMat = new StandardMaterial3D
            {
                AlbedoColor = new Color(hubBase.R, hubBase.G, hubBase.B, wheelAlpha),
                Metallic = 0.35f,
                Roughness = 0.42f,
                Transparency = translucent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
            };
            _livePackHolder.AddChild(new MeshInstance3D
            {
                Name = $"LiveWheel_{w.Name}",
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
            _livePackHolder.AddChild(new MeshInstance3D
            {
                Name = $"LiveHub_{w.Name}",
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

        // Translucent amber ballast box + center-of-mass crosshair marker.
        var bal = _packDraft.Ballast;
        var balPos = BodyToStudio(bal.X, bal.Y, bal.Z + axleH);
        var hx = bal.HalfSize.Length > 0 ? Math.Max(0.0005, bal.HalfSize[0]) : 0.06;
        var hy = bal.HalfSize.Length > 1 ? Math.Max(0.0005, bal.HalfSize[1]) : 0.08;
        var hz = bal.HalfSize.Length > 2 ? Math.Max(0.0005, bal.HalfSize[2]) : 0.0015;
        var balSel = _packSelectionKind == PackSelectionKind.Ballast;
        var balCol = balSel
            ? new Color(1.0f, 0.72f, 0.10f, 0.72f)
            : new Color(0.98f, 0.64f, 0.14f, 0.44f);
        _livePackHolder.AddChild(new MeshInstance3D
        {
            Name = "LiveBallastBox",
            Mesh = new BoxMesh { Size = new Vector3((float)(2 * hx), (float)(2 * hz), (float)(2 * hy)) },
            Position = balPos,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = balCol,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                Roughness = 0.35f,
                RenderPriority = 5,
            },
        });

        _ballastCrosshairMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        var arm = balSel ? 0.032f : 0.022f;
        var crossCol = balSel ? new Color(1.0f, 0.94f, 0.36f, 1.0f) : new Color(1.0f, 0.74f, 0.22f, 0.92f);
        AddLine(_ballastCrosshairMesh, balPos - new Vector3(arm, 0, 0), balPos + new Vector3(arm, 0, 0), crossCol);
        AddLine(_ballastCrosshairMesh, balPos - new Vector3(0, arm, 0), balPos + new Vector3(0, arm, 0), crossCol);
        AddLine(_ballastCrosshairMesh, balPos - new Vector3(0, 0, arm), balPos + new Vector3(0, 0, arm), crossCol);
        _ballastCrosshairMesh.SurfaceEnd();

        ApplyDisplayModeVisibility(hasVisualGlb, hasPack: true);
    }

    private void Rebuild3DPreview()
    {
        _coverageLinesMesh.ClearSurfaces();
        _coverageTrisMesh.ClearSurfaces();
        _gizmoLinesMesh.ClearSurfaces();

        foreach (var m in _sensorMarkers)
        {
            RemoveChild(m);
            m.QueueFree();
        }
        _sensorMarkers.Clear();

        if (IsCollisionMode)
        {
            EmitSelectionGizmo();
            return;
        }

        var lines = new List<(Vector3 A, Vector3 B, Color Color)>(256);
        var tris = new List<(Vector3 A, Vector3 B, Vector3 C, Color Color)>(128);

        foreach (var ch in _draft.Current.Sensors)
        {
            var selected = _selectionKind == SelectionKind.Sensor
                && string.Equals(_selectedSensorId, ch.Id, StringComparison.Ordinal);
            EmitSensorPreview(ch, selected, lines, tris);
        }

        if (_draft.Current.Camera is { } cam)
        {
            var selected = _selectionKind == SelectionKind.Camera;
            EmitCameraPreview(cam, selected, lines, tris);
        }

        if (lines.Count > 0)
        {
            _coverageLinesMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
            foreach (var (a, b, c) in lines)
            {
                AddLine(_coverageLinesMesh, a, b, c);
            }
            _coverageLinesMesh.SurfaceEnd();
        }
        if (tris.Count > 0)
        {
            _coverageTrisMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
            foreach (var (a, b, c, col) in tris)
            {
                _coverageTrisMesh.SurfaceSetColor(col);
                _coverageTrisMesh.SurfaceAddVertex(a);
                _coverageTrisMesh.SurfaceSetColor(col);
                _coverageTrisMesh.SurfaceAddVertex(b);
                _coverageTrisMesh.SurfaceSetColor(col);
                _coverageTrisMesh.SurfaceAddVertex(c);
            }
            _coverageTrisMesh.SurfaceEnd();
        }

        EmitSelectionGizmo();
    }

    private void EmitSensorPreview(
        SensorChannel ch,
        bool selected,
        List<(Vector3 A, Vector3 B, Color Color)> lines,
        List<(Vector3 A, Vector3 B, Vector3 C, Color Color)> tris)
    {
        var h = ch.Height ?? 0.05;
        var origin = BodyToStudio(ch.Forward, ch.Lateral, h);
        var baseColor = ch.Disabled
            ? new Color(0.50f, 0.54f, 0.62f, 0.45f)
            : selected
                ? new Color(1.0f, 0.84f, 0.22f, 1.0f)
                : SensorTypeColor(ch.Type);

        var marker = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = selected ? 0.011f : 0.008f, Height = selected ? 0.022f : 0.016f, RadialSegments = 12, Rings = 8 },
            Position = origin,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = baseColor,
                EmissionEnabled = !ch.Disabled,
                Emission = baseColor,
                EmissionEnergyMultiplier = selected ? 1.4f : 0.6f,
                Transparency = ch.Disabled ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
        };
        AddChild(marker);
        _sensorMarkers.Add(marker);

        if (ch.Type is SensorType.Gray or SensorType.IrGround)
        {
            // Vertical drop line to y=0 + ground spot ring.
            var ground = new Vector3(origin.X, 0.003f, origin.Z);
            lines.Add((origin, ground, baseColor with { A = ch.Disabled ? 0.25f : 0.90f }));
            AddCircleLines(lines, ground, ch.Type == SensorType.Gray ? 0.020f : 0.028f, 20, baseColor with { A = ch.Disabled ? 0.25f : 0.85f });
            return;
        }

        // Ranging / digital / edge IR: central ray + 3D horizontal FOV fan.
        var range = (float)Math.Clamp(ch.Range, 0.05, 3.0);
        var dir = BodyDirToStudio(Math.Cos(ch.Angle), Math.Sin(ch.Angle), 0.0);
        var end = origin + dir * range;
        lines.Add((origin, end, baseColor with { A = ch.Disabled ? 0.20f : 0.95f }));

        if (ch.Fov > 0.01)
        {
            const int segs = 12;
            var lo = ch.Angle - ch.Fov;
            var hi = ch.Angle + ch.Fov;
            var fanColor = baseColor with { A = ch.Disabled ? 0.06f : (selected ? 0.22f : 0.12f) };
            var edgeColor = baseColor with { A = ch.Disabled ? 0.18f : 0.62f };
            Vector3 prev = origin;
            for (var i = 0; i <= segs; i++)
            {
                var ang = lo + (hi - lo) * i / segs;
                var pt = origin + BodyDirToStudio(Math.Cos(ang), Math.Sin(ang), 0.0) * range;
                if (i == 0 || i == segs)
                {
                    lines.Add((origin, pt, edgeColor));
                }
                if (i > 0)
                {
                    lines.Add((prev, pt, edgeColor));
                    tris.Add((origin, prev, pt, fanColor));
                }
                prev = pt;
            }
        }
    }

    private void EmitCameraPreview(
        VehicleRigCamera cam,
        bool selected,
        List<(Vector3 A, Vector3 B, Color Color)> lines,
        List<(Vector3 A, Vector3 B, Vector3 C, Color Color)> tris)
    {
        var spec = cam.ToCameraSpec();
        var fwdOffset = spec.MountForward ?? 0.09;
        var latOffset = spec.MountLateral ?? 0.0;
        var height = spec.MountHeight ?? 0.12;
        var yaw = spec.MountYaw ?? 0.0;
        var pitch = spec.MountPitch ?? 0.0;
        var fovDeg = (float)(spec.FovDeg ?? 90.0);
        var maxRange = (float)Math.Clamp(spec.MaxRange ?? 2.6, 0.2, 4.0);
        var frameW = Math.Max(1, spec.FrameWidth ?? 320);
        var frameH = Math.Max(1, spec.FrameHeight ?? 240);

        var origin = BodyToStudio(fwdOffset, latOffset, height);
        var cY = Math.Cos(yaw);
        var sY = Math.Sin(yaw);
        var cP = Math.Cos(pitch);
        var sP = Math.Sin(pitch);
        var fwd = BodyDirToStudio(cP * cY, cP * sY, sP).Normalized();
        var right = BodyDirToStudio(sY, -cY, 0.0).Normalized();
        var up = BodyDirToStudio(-sP * cY, -sP * sY, cP).Normalized();

        var color = !cam.Enabled
            ? new Color(0.50f, 0.54f, 0.62f, 0.40f)
            : selected
                ? new Color(0.35f, 0.94f, 1.0f, 1.0f)
                : new Color(0.28f, 0.78f, 0.98f, 0.85f);

        // Camera body box aligned to yaw/pitch.
        var bodyBasis = new Basis(fwd, up, right);
        var marker = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.026f, 0.020f, 0.032f) },
            Transform = new Transform3D(bodyBasis, origin),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = color,
                EmissionEnabled = cam.Enabled,
                Emission = color,
                EmissionEnergyMultiplier = selected ? 0.9f : 0.35f,
                Transparency = cam.Enabled ? BaseMaterial3D.TransparencyEnum.Disabled : BaseMaterial3D.TransparencyEnum.Alpha,
            },
        };
        AddChild(marker);
        _sensorMarkers.Add(marker);

        if (!cam.Enabled)
        {
            return;
        }

        var tanH = MathF.Tan(fovDeg * MathF.PI / 360f);
        var tanV = tanH * frameH / frameW;
        var farCorners = new Vector3[4];
        var nearCorners = new Vector3[4];
        const float nearDist = 0.06f;
        (float Sx, float Sy)[] signs = [(-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f)];
        for (var i = 0; i < 4; i++)
        {
            var dir = (fwd + right * (signs[i].Sx * tanH) + up * (signs[i].Sy * tanV)).Normalized();
            farCorners[i] = origin + dir * maxRange;
            nearCorners[i] = origin + dir * MathF.Min(nearDist, maxRange * 0.2f);
            lines.Add((origin, farCorners[i], color with { A = 0.62f }));
        }
        for (var i = 0; i < 4; i++)
        {
            var j = (i + 1) % 4;
            lines.Add((farCorners[i], farCorners[j], color with { A = 0.55f }));
            lines.Add((nearCorners[i], nearCorners[j], color with { A = 0.72f }));
        }
        // Optical axis centerline.
        lines.Add((origin, origin + fwd * maxRange, new Color(0.95f, 0.98f, 1.0f, 0.72f)));

        // Exact ground-plane (y=0) intersection polygon of the frustum pyramid + blind-spot vector.
        var footprint = ComputeFrustumGroundFootprint(origin, farCorners);
        if (footprint.Count >= 2)
        {
            var fpColor = new Color(0.24f, 0.92f, 0.68f, 0.95f);
            var fpFill = new Color(0.24f, 0.92f, 0.68f, 0.14f);
            Vector3 centroid = Vector3.Zero;
            foreach (var p in footprint) centroid += p;
            centroid /= footprint.Count;
            centroid.Y = 0.004f;

            for (var i = 0; i < footprint.Count; i++)
            {
                var a = footprint[i] with { Y = 0.004f };
                var b = footprint[(i + 1) % footprint.Count] with { Y = 0.004f };
                lines.Add((a, b, fpColor));
                if (footprint.Count >= 3)
                {
                    tris.Add((centroid, a, b, fpFill));
                }
            }

            // Highlight near blind spot from directly beneath lens to closest footprint point.
            var underCam = new Vector3(origin.X, 0.005f, origin.Z);
            var closest = footprint[0] with { Y = 0.005f };
            var bestDistSq = underCam.DistanceSquaredTo(closest);
            for (var i = 0; i < footprint.Count; i++)
            {
                var a = footprint[i] with { Y = 0.005f };
                var b = footprint[(i + 1) % footprint.Count] with { Y = 0.005f };
                var ab = b - a;
                var abLenSq = ab.LengthSquared();
                var t = abLenSq > 1e-8f ? Mathf.Clamp((underCam - a).Dot(ab) / abLenSq, 0f, 1f) : 0f;
                var cand = a + ab * t;
                var dSq = underCam.DistanceSquaredTo(cand);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    closest = cand;
                }
            }
            if (bestDistSq > 1e-5f)
            {
                lines.Add((underCam, closest, new Color(1.0f, 0.42f, 0.36f, 0.92f)));
                AddCircleLines(lines, underCam, 0.015f, 12, new Color(1.0f, 0.42f, 0.36f, 0.85f));
            }
        }
    }

    private static List<Vector3> ComputeFrustumGroundFootprint(Vector3 origin, Vector3[] farCorners)
    {
        var pts = new List<Vector3>(8);
        void CheckSegment(Vector3 a, Vector3 b)
        {
            var da = a.Y;
            var db = b.Y;
            if (MathF.Abs(da) < 1e-5f)
            {
                pts.Add(new Vector3(a.X, 0f, a.Z));
            }
            if ((da > 0f && db < 0f) || (da < 0f && db > 0f))
            {
                var t = da / (da - db);
                var p = a.Lerp(b, t);
                pts.Add(new Vector3(p.X, 0f, p.Z));
            }
        }
        for (var i = 0; i < 4; i++)
        {
            CheckSegment(origin, farCorners[i]);
            CheckSegment(farCorners[i], farCorners[(i + 1) % 4]);
        }
        // Deduplicate near-identical intersections.
        var unique = new List<Vector3>(pts.Count);
        foreach (var p in pts)
        {
            if (unique.All(u => u.DistanceSquaredTo(p) > 1e-5f))
            {
                unique.Add(p);
            }
        }
        if (unique.Count >= 3)
        {
            var c = Vector3.Zero;
            foreach (var p in unique) c += p;
            c /= unique.Count;
            unique.Sort((a, b) => MathF.Atan2(a.Z - c.Z, a.X - c.X).CompareTo(MathF.Atan2(b.Z - c.Z, b.X - c.X)));
        }
        return unique;
    }

    private void EmitSelectionGizmo()
    {
        if (!TryGetSelectedPose(out var fwd, out var lat, out var height, out var yaw, out var pitch, out var showYaw, out var showPitch))
        {
            return;
        }
        var origin = BodyToStudio(fwd, lat, height);
        var scale = GizmoScale(origin);
        var axisLen = 0.11f * scale;
        var ringR = 0.085f * scale;

        _gizmoLinesMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        // Translation handles: +X fwd (Red), +Y left (Green -> Godot -Z), +Z up (Blue -> Godot +Y).
        DrawGizmoAxis(origin, new Vector3(1, 0, 0), axisLen, new Color(1.0f, 0.25f, 0.25f, _activeHandle == GizmoHandle.MoveX ? 1f : 0.9f));
        DrawGizmoAxis(origin, new Vector3(0, 0, -1), axisLen, new Color(0.25f, 0.95f, 0.42f, _activeHandle == GizmoHandle.MoveY ? 1f : 0.9f));
        DrawGizmoAxis(origin, new Vector3(0, 1, 0), axisLen, new Color(0.32f, 0.66f, 1.0f, _activeHandle == GizmoHandle.MoveZ ? 1f : 0.9f));

        // Horizontal yaw ring + handle marker at current yaw angle.
        if (showYaw)
        {
            var yawCol = _activeHandle == GizmoHandle.RotateYaw ? new Color(1.0f, 0.95f, 0.40f) : new Color(0.98f, 0.74f, 0.20f, 0.88f);
            const int segs = 36;
            for (var i = 0; i < segs; i++)
            {
                var a0 = i * Mathf.Tau / segs;
                var a1 = (i + 1) * Mathf.Tau / segs;
                var p0 = origin + BodyDirToStudio(Math.Cos(a0), Math.Sin(a0), 0.0) * ringR;
                var p1 = origin + BodyDirToStudio(Math.Cos(a1), Math.Sin(a1), 0.0) * ringR;
                AddLine(_gizmoLinesMesh, p0, p1, yawCol);
            }
            var yawTip = origin + BodyDirToStudio(Math.Cos(yaw), Math.Sin(yaw), 0.0) * (ringR + 0.024f * scale);
            AddLine(_gizmoLinesMesh, origin + BodyDirToStudio(Math.Cos(yaw), Math.Sin(yaw), 0.0) * ringR, yawTip, yawCol);
        }

        // Vertical pitch arc [-90°, +90°] in the yawed vertical plane.
        if (showPitch)
        {
            var pitchCol = _activeHandle == GizmoHandle.RotatePitch ? new Color(0.65f, 1.0f, 1.0f) : new Color(0.28f, 0.92f, 1.0f, 0.88f);
            var pitchR = ringR * 0.82f;
            var cY = Math.Cos(yaw);
            var sY = Math.Sin(yaw);
            for (var i = 0; i < 24; i++)
            {
                var pA0 = -Math.PI * 0.5 + Math.PI * i / 24.0;
                var pA1 = -Math.PI * 0.5 + Math.PI * (i + 1) / 24.0;
                var q0 = origin + BodyDirToStudio(Math.Cos(pA0) * cY, Math.Cos(pA0) * sY, Math.Sin(pA0)) * pitchR;
                var q1 = origin + BodyDirToStudio(Math.Cos(pA1) * cY, Math.Cos(pA1) * sY, Math.Sin(pA1)) * pitchR;
                AddLine(_gizmoLinesMesh, q0, q1, pitchCol);
            }
            var pTip = origin + BodyDirToStudio(Math.Cos(pitch) * cY, Math.Cos(pitch) * sY, Math.Sin(pitch)) * (pitchR + 0.024f * scale);
            AddLine(_gizmoLinesMesh, origin + BodyDirToStudio(Math.Cos(pitch) * cY, Math.Cos(pitch) * sY, Math.Sin(pitch)) * pitchR, pTip, pitchCol);
        }
        _gizmoLinesMesh.SurfaceEnd();
    }

    private void DrawGizmoAxis(Vector3 origin, Vector3 dir, float len, Color col)
    {
        var tip = origin + dir * len;
        AddLine(_gizmoLinesMesh, origin, tip, col);
        var perp = MathF.Abs(dir.Y) > 0.9f ? new Vector3(1, 0, 0) : new Vector3(0, 1, 0);
        var side1 = dir.Cross(perp).Normalized() * (len * 0.12f);
        var side2 = dir.Cross(side1).Normalized() * (len * 0.12f);
        var basePt = tip - dir * (len * 0.22f);
        AddLine(_gizmoLinesMesh, tip, basePt + side1, col);
        AddLine(_gizmoLinesMesh, tip, basePt - side1, col);
        AddLine(_gizmoLinesMesh, tip, basePt + side2, col);
        AddLine(_gizmoLinesMesh, tip, basePt - side2, col);
    }

    private float GizmoScale(Vector3 origin)
        => Mathf.Clamp(_studioCamera.GlobalPosition.DistanceTo(origin) / 0.75f, 0.45f, 2.2f);

    private static Color SensorTypeColor(SensorType type) => type switch
    {
        SensorType.Gray => new Color(0.92f, 0.95f, 1.0f, 0.92f),
        SensorType.IrGround => new Color(0.32f, 0.88f, 0.72f, 0.92f),
        SensorType.IrEdge => new Color(1.0f, 0.62f, 0.22f, 0.92f),
        SensorType.Digital => new Color(0.76f, 0.48f, 1.0f, 0.92f),
        _ => new Color(0.32f, 0.72f, 1.0f, 0.92f),
    };

    private static void AddLine(ImmediateMesh mesh, Vector3 a, Vector3 b, Color c)
    {
        mesh.SurfaceSetColor(c);
        mesh.SurfaceAddVertex(a);
        mesh.SurfaceSetColor(c);
        mesh.SurfaceAddVertex(b);
    }

    private static void AddCircleLines(List<(Vector3 A, Vector3 B, Color Color)> lines, Vector3 center, float radius, int segs, Color c)
    {
        for (var i = 0; i < segs; i++)
        {
            var a0 = i * Mathf.Tau / segs;
            var a1 = (i + 1) * Mathf.Tau / segs;
            lines.Add((
                center + new Vector3(MathF.Cos(a0) * radius, 0f, MathF.Sin(a0) * radius),
                center + new Vector3(MathF.Cos(a1) * radius, 0f, MathF.Sin(a1) * radius),
                c));
        }
    }

    // ---------- camera & input ----------

    private void UpdateOrbitCamera()
    {
        var yaw = Mathf.DegToRad(_orbitYawDeg);
        var pitch = Mathf.DegToRad(_orbitPitchDeg);
        var dir = new Vector3(
            Mathf.Sin(yaw) * Mathf.Cos(pitch),
            Mathf.Sin(pitch),
            Mathf.Cos(yaw) * Mathf.Cos(pitch));
        _studioCamera.Position = _orbitTarget + dir * _orbitDistance;
        _studioCamera.LookAt(_orbitTarget, Vector3.Up);
    }

    private void SetQuickViewIso()
    {
        _orbitTarget = new Vector3(0f, 0.06f, 0f);
        _orbitYawDeg = 42f;
        _orbitPitchDeg = 28f;
        _orbitDistance = 0.78f;
        UpdateOrbitCamera();
    }

    private void SetQuickViewTop()
    {
        _orbitTarget = new Vector3(0f, 0.04f, 0f);
        _orbitYawDeg = 0f;
        _orbitPitchDeg = 88f;
        _orbitDistance = 0.92f;
        UpdateOrbitCamera();
    }

    private void SetQuickViewFront()
    {
        _orbitTarget = new Vector3(0f, 0.07f, 0f);
        _orbitYawDeg = 90f;
        _orbitPitchDeg = 6f;
        _orbitDistance = 0.72f;
        UpdateOrbitCamera();
    }

    private void SetQuickViewSide()
    {
        _orbitTarget = new Vector3(0f, 0.07f, 0f);
        _orbitYawDeg = 0f;
        _orbitPitchDeg = 6f;
        _orbitDistance = 0.72f;
        UpdateOrbitCamera();
    }

    public override void _Process(double delta)
    {
        _ = delta;
        if (Active)
        {
            LayoutUi();
        }
    }

    private bool IsPointerOverUi(Vector2 viewportPos)
    {
        var scale = (float)Math.Clamp(_uiScale, 0.8, 1.4);
        var localPos = viewportPos / scale;
        if (_topBar.Visible && _topBar.GetRect().HasPoint(localPos))
        {
            return true;
        }
        if (_inspectorPanel.Visible && _inspectorPanel.GetRect().HasPoint(localPos))
        {
            return true;
        }
        if (GetViewport().GuiGetHoveredControl() is Control hovered
            && hovered != _uiRoot
            && hovered.IsVisibleInTree())
        {
            return true;
        }
        return false;
    }

    public override void _Input(InputEvent @event)
    {
        if (!Active || _openDialog.Visible || _saveDialog.Visible || _savePackDirDialog.Visible)
        {
            return;
        }
        if (@event is InputEventMouseButton mb
            && mb.Pressed
            && mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown
            && TryHandleInspectorWheel(mb))
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        if (@event is not InputEventKey key || !key.Pressed)
        {
            return;
        }
        if (IsTextInputFocused())
        {
            if (key.Keycode == Key.Escape)
            {
                GetViewport().GuiReleaseFocus();
                GetViewport().SetInputAsHandled();
            }
            return;
        }
        if (key.Keycode == Key.Escape)
        {
            if (_placementMode)
            {
                SetPlacementMode(false);
            }
            else
            {
                Close();
            }
            GetViewport().SetInputAsHandled();
            return;
        }
        if (key.CtrlPressed && key.Keycode == Key.Z)
        {
            if (key.ShiftPressed) Redo();
            else Undo();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (key.CtrlPressed && key.Keycode == Key.Y)
        {
            Redo();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (key.Keycode is Key.Up or Key.Down or Key.Left or Key.Right or Key.Pageup or Key.Pagedown)
        {
            var step = key.ShiftPressed ? 0.001 : key.AltPressed ? 0.020 : 0.005;
            var df = key.Keycode == Key.Up ? step : key.Keycode == Key.Down ? -step : 0.0;
            var dl = key.Keycode == Key.Left ? step : key.Keycode == Key.Right ? -step : 0.0;
            var dh = key.Keycode == Key.Pageup ? step : key.Keycode == Key.Pagedown ? -step : 0.0;
            NudgeSelected(df, dl, dh);
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!Active || _openDialog.Visible || _saveDialog.Visible || _savePackDirDialog.Visible)
        {
            return;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.Pressed && IsPointerOverUi(mb.Position))
            {
                return;
            }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp)
            {
                _orbitDistance = Mathf.Clamp(_orbitDistance / 1.12f, 0.16f, 5.0f);
                UpdateOrbitCamera();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelDown)
            {
                _orbitDistance = Mathf.Clamp(_orbitDistance * 1.12f, 0.16f, 5.0f);
                UpdateOrbitCamera();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (mb.ButtonIndex is MouseButton.Right or MouseButton.Middle)
            {
                if (mb.Pressed)
                {
                    _pointerPrev = mb.Position;
                    if (mb.ShiftPressed) _panning = true;
                    else _orbiting = true;
                }
                else
                {
                    _orbiting = false;
                    _panning = false;
                }
                GetViewport().SetInputAsHandled();
                return;
            }
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    if (mb.ShiftPressed)
                    {
                        _panning = true;
                        _pointerPrev = mb.Position;
                        GetViewport().SetInputAsHandled();
                        return;
                    }
                    OnLeftPointerDown(mb.Position);
                    GetViewport().SetInputAsHandled();
                }
                else
                {
                    _panning = false;
                    if (_activeHandle != GizmoHandle.None)
                    {
                        _activeHandle = GizmoHandle.None;
                        if (IsCollisionMode)
                        {
                            _packDraft?.EndGroup();
                            SyncHistoryButtons();
                            SyncPackItemList();
                            SyncPackPropertyValues();
                            UpdateClearanceBanner();
                            RebuildLivePack3D();
                            Rebuild3DPreview();
                        }
                        else
                        {
                            _draft.EndGroup();
                            SyncHistoryButtons();
                            SyncPropertyValues();
                            Rebuild3DPreview();
                        }
                        GetViewport().SetInputAsHandled();
                    }
                }
            }
        }
        else if (@event is InputEventMouseMotion motion)
        {
            if (_orbiting)
            {
                var delta = motion.Position - _pointerPrev;
                _pointerPrev = motion.Position;
                _orbitYawDeg = Mathf.Wrap(_orbitYawDeg - delta.X * 0.35f, -180f, 180f);
                _orbitPitchDeg = Mathf.Clamp(_orbitPitchDeg + delta.Y * 0.30f, -8f, 88f);
                UpdateOrbitCamera();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_panning)
            {
                var delta = motion.Position - _pointerPrev;
                _pointerPrev = motion.Position;
                var scale = _orbitDistance * 0.0014f;
                var right = _studioCamera.GlobalTransform.Basis.X;
                var up = _studioCamera.GlobalTransform.Basis.Y;
                _orbitTarget -= right * (delta.X * scale) - up * (delta.Y * scale);
                UpdateOrbitCamera();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_activeHandle != GizmoHandle.None)
            {
                UpdateGizmoDrag(motion.Position);
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_placementMode)
            {
                if (IsPointerOverUi(motion.Position))
                {
                    _snapPreviewNode.Visible = false;
                    _snapPreviewStem.Visible = false;
                    return;
                }
                UpdateSnapPreview(motion.Position);
            }
        }
    }

    private void OnLeftPointerDown(Vector2 screenPos)
    {
        var origin = _studioCamera.ProjectRayOrigin(screenPos);
        var dir = _studioCamera.ProjectRayNormal(screenPos);

        if (_placementMode && !IsCollisionMode)
        {
            if (RaycastSnapTriangles(origin, dir, out var hit, out var normal))
            {
                PlaceNewSensorOnSurface(hit, normal);
            }
            return;
        }

        // 1. Check Gizmo handles for current selection first.
        var handle = HitTestGizmoHandle(origin, dir);
        if (handle != GizmoHandle.None && TryBeginGizmoDrag(handle, origin, dir))
        {
            return;
        }

        // 2. Otherwise pick sensor / camera markers or collision pack elements.
        if (IsCollisionMode)
        {
            TryPickPackItem(origin, dir);
            return;
        }
        if (TryPickMarker(origin, dir))
        {
            return;
        }
    }

    private bool TryPickPackItem(Vector3 origin, Vector3 dir)
    {
        if (_packDraft is null || !_livePackHolder.Visible)
        {
            return false;
        }
        var bestT = float.MaxValue;
        PackSelectionKind? hitKind = null;
        int hitHull = 0;
        string? hitWheel = null;
        var axleH = _packDraft.ComputeAxleHeight();

        // Check wheels first (often smaller / harder to hit behind chassis)
        foreach (var w in _packDraft.Wheels)
        {
            var pos = BodyToStudio(w.X, w.Y, w.Z + axleH);
            if (RayNearPoint(origin, dir, pos, (float)Math.Max(0.022, w.Radius * 1.1), out var t) && t < bestT)
            {
                bestT = t;
                hitKind = PackSelectionKind.Wheel;
                hitWheel = w.Name;
            }
        }
        var bal = _packDraft.Ballast;
        var balPos = BodyToStudio(bal.X, bal.Y, bal.Z + axleH);
        if (RayNearPoint(origin, dir, balPos, 0.024f, out var bt) && bt < bestT)
        {
            bestT = bt;
            hitKind = PackSelectionKind.Ballast;
        }
        foreach (var (hullIdx, tri) in _packHullPickTriangles)
        {
            if (RayTriangle(origin, dir, tri.A, tri.B, tri.C, out var t) && t < bestT)
            {
                bestT = t;
                hitKind = PackSelectionKind.Hull;
                hitHull = hullIdx;
            }
        }
        if (hitKind is null)
        {
            return false;
        }
        _packSelectionKind = hitKind.Value;
        if (hitKind == PackSelectionKind.Hull) _selectedHullIndex = hitHull;
        if (hitKind == PackSelectionKind.Wheel && hitWheel is not null) _selectedWheelName = hitWheel;
        SyncPackItemList();
        RebuildPackPropertyEditor();
        RebuildLivePack3D();
        Rebuild3DPreview();
        return true;
    }

    private bool RaycastSnapTriangles(Vector3 origin, Vector3 dir, out Vector3 hitPoint, out Vector3 hitNormal)
    {
        hitPoint = Vector3.Zero;
        hitNormal = Vector3.Up;
        var bestT = float.MaxValue;
        var found = false;
        foreach (var tri in _snapTriangles)
        {
            if (RayTriangle(origin, dir, tri.A, tri.B, tri.C, out var t) && t < bestT)
            {
                bestT = t;
                hitPoint = origin + dir * t;
                hitNormal = tri.Normal.Dot(dir) <= 0f ? tri.Normal : -tri.Normal;
                found = true;
            }
        }
        return found;
    }

    private static bool RayTriangle(Vector3 orig, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
    {
        t = 0f;
        const float eps = 1e-7f;
        var e1 = v1 - v0;
        var e2 = v2 - v0;
        var h = dir.Cross(e2);
        var a = e1.Dot(h);
        if (MathF.Abs(a) < eps)
        {
            return false;
        }
        var f = 1f / a;
        var s = orig - v0;
        var u = f * s.Dot(h);
        if (u is < 0f or > 1f)
        {
            return false;
        }
        var q = s.Cross(e1);
        var v = f * dir.Dot(q);
        if (v < 0f || u + v > 1f)
        {
            return false;
        }
        t = f * e2.Dot(q);
        return t > 1e-4f;
    }

    private void UpdateSnapPreview(Vector2 screenPos)
    {
        var origin = _studioCamera.ProjectRayOrigin(screenPos);
        var dir = _studioCamera.ProjectRayNormal(screenPos);
        _snapHitValid = RaycastSnapTriangles(origin, dir, out _snapHitPoint, out _snapHitNormal);
        _snapPreviewNode.Visible = _snapHitValid;
        _snapPreviewStem.Visible = _snapHitValid;
        if (!_snapHitValid)
        {
            return;
        }
        _snapPreviewNode.Position = _snapHitPoint;
        var up = _snapHitNormal.Normalized();
        var refVec = MathF.Abs(up.X) > 0.9f ? Vector3.Forward : Vector3.Right;
        var xAxis = up.Cross(refVec).Normalized();
        var zAxis = xAxis.Cross(up).Normalized();
        _snapPreviewStem.Transform = new Transform3D(new Basis(xAxis, up, zAxis), _snapHitPoint + up * 0.025f);
    }

    private void PlaceNewSensorOnSurface(Vector3 hit, Vector3 normal)
    {
        var (fwd, lat, hgt) = StudioToBody(hit);
        var (nx, ny, _) = StudioDirToBody(normal);
        var horizLen = Math.Sqrt(nx * nx + ny * ny);
        var yaw = horizLen > 0.15 ? Math.Atan2(ny, nx) : 0.0;

        var type = _selectionKind == SelectionKind.Sensor && _selectedSensorId is not null
            ? (_draft.FindSensor(_selectedSensorId)?.Type ?? SensorType.IrDistance)
            : SensorType.IrDistance;
        var isGround = type is SensorType.Gray or SensorType.IrGround;
        var newCh = new SensorChannel
        {
            Id = type switch
            {
                SensorType.Gray => "gray_new",
                SensorType.IrGround => "ir_ground_new",
                SensorType.IrEdge => "ir_edge_new",
                SensorType.Digital => "digital_new",
                _ => "ir_dist_new",
            },
            Label = "新传感器",
            Type = type,
            Forward = Math.Round(fwd, 5),
            Lateral = Math.Round(lat, 5),
            Height = Math.Round(Math.Clamp(hgt, -0.2, 0.5), 5),
            Angle = isGround ? 0.0 : Math.Round(SensorRigDraft.NormAngle(yaw), 5),
            Range = isGround ? 0.0 : 1.2,
            Fov = isGround ? 0.0 : 0.45,
            Mode = isGround ? "ground" : (type == SensorType.IrEdge ? "edge" : "target"),
            Min = 0,
            Max = type == SensorType.Gray ? 1000 : (type == SensorType.Digital ? 1 : 1.2),
            ActiveHigh = true,
        };
        var assignedId = _draft.AddSensor(newCh);
        _selectionKind = SelectionKind.Sensor;
        _selectedSensorId = assignedId;
        SetPlacementMode(false);
        SyncSensorList();
        RebuildPropertyEditor();
        SyncHistoryButtons();
        Rebuild3DPreview();
        SetStatus($"已在车体表面放置 {assignedId}（前 {fwd * 1000:0.0} / 横 {lat * 1000:0.0} / 高 {hgt * 1000:0.0} mm）");
    }

    private bool TryPickMarker(Vector3 origin, Vector3 dir)
    {
        var bestDist = float.MaxValue;
        SelectionKind bestKind = _selectionKind;
        string? bestId = null;

        foreach (var ch in _draft.Current.Sensors)
        {
            var pos = BodyToStudio(ch.Forward, ch.Lateral, ch.Height ?? 0.05);
            if (RayNearPoint(origin, dir, pos, 0.022f, out var t) && t < bestDist)
            {
                bestDist = t;
                bestKind = SelectionKind.Sensor;
                bestId = ch.Id;
            }
        }
        if (_draft.Current.Camera is { } cam)
        {
            var s = cam.ToCameraSpec();
            var pos = BodyToStudio(s.MountForward ?? 0.09, s.MountLateral ?? 0.0, s.MountHeight ?? 0.12);
            if (RayNearPoint(origin, dir, pos, 0.028f, out var t) && t < bestDist)
            {
                bestDist = t;
                bestKind = SelectionKind.Camera;
                bestId = null;
            }
        }
        if (bestDist == float.MaxValue)
        {
            return false;
        }
        _selectionKind = bestKind;
        _selectedSensorId = bestId;
        SyncSensorList();
        RebuildPropertyEditor();
        RebuildHardwareAndLogicalEditors();
        Rebuild3DPreview();
        return true;
    }

    private static bool RayNearPoint(Vector3 orig, Vector3 dir, Vector3 pt, float radius, out float t)
    {
        t = (pt - orig).Dot(dir);
        if (t < 0f) return false;
        var closest = orig + dir * t;
        return closest.DistanceTo(pt) <= radius;
    }

    private GizmoHandle HitTestGizmoHandle(Vector3 origin, Vector3 dir)
    {
        if (!TryGetSelectedPose(out var fwd, out var lat, out var h, out var yaw, out _, out var showYaw, out var showPitch))
        {
            return GizmoHandle.None;
        }
        var center = BodyToStudio(fwd, lat, h);
        var scale = GizmoScale(center);
        var axisLen = 0.11f * scale;
        var ringR = 0.085f * scale;
        var hitRad = 0.014f * scale;

        if (RayNearSegment(origin, dir, center, center + new Vector3(axisLen, 0, 0), hitRad))
            return GizmoHandle.MoveX;
        if (RayNearSegment(origin, dir, center, center + new Vector3(0, 0, -axisLen), hitRad))
            return GizmoHandle.MoveY;
        if (RayNearSegment(origin, dir, center, center + new Vector3(0, axisLen, 0), hitRad))
            return GizmoHandle.MoveZ;

        // Horizontal yaw ring intersection check.
        if (showYaw && MathF.Abs(dir.Y) > 1e-5f)
        {
            var t = (center.Y - origin.Y) / dir.Y;
            if (t > 0f)
            {
                var p = origin + dir * t;
                var d = p.DistanceTo(center);
                if (MathF.Abs(d - ringR) <= 0.016f * scale)
                    return GizmoHandle.RotateYaw;
            }
        }
        // Vertical pitch arc check (camera or collision hull).
        if (showPitch)
        {
            var pitchR = ringR * 0.82f;
            var planeNormal = BodyDirToStudio(Math.Sin(yaw), -Math.Cos(yaw), 0.0).Normalized();
            var denom = dir.Dot(planeNormal);
            if (MathF.Abs(denom) > 1e-5f)
            {
                var t = (center - origin).Dot(planeNormal) / denom;
                if (t > 0f)
                {
                    var p = origin + dir * t;
                    var d = p.DistanceTo(center);
                    var relFwd = p - center;
                    var fwdAxis = BodyDirToStudio(Math.Cos(yaw), Math.Sin(yaw), 0.0).Normalized();
                    if (relFwd.Dot(fwdAxis) >= -0.01f && MathF.Abs(d - pitchR) <= 0.016f * scale)
                        return GizmoHandle.RotatePitch;
                }
            }
        }
        return GizmoHandle.None;
    }

    private static bool RayNearSegment(Vector3 rayOrig, Vector3 rayDir, Vector3 a, Vector3 b, float tol)
    {
        var ab = b - a;
        var len = ab.Length();
        if (len < 1e-5f) return false;
        var u = ab / len;
        var w0 = rayOrig - a;
        var bDot = rayDir.Dot(u);
        var dDot = rayDir.Dot(w0);
        var eDot = u.Dot(w0);
        var denom = 1f - bDot * bDot;
        float tRay, sSeg;
        if (MathF.Abs(denom) < 1e-5f)
        {
            tRay = 0f;
            sSeg = Mathf.Clamp(eDot, 0f, len);
        }
        else
        {
            tRay = (bDot * eDot - dDot) / denom;
            sSeg = (eDot - bDot * dDot) / denom;
            if (sSeg < 0f || sSeg > len || tRay < 0f)
            {
                sSeg = Mathf.Clamp(sSeg, 0f, len);
                tRay = Mathf.Max(0f, ((a + u * sSeg) - rayOrig).Dot(rayDir));
            }
        }
        var pRay = rayOrig + rayDir * tRay;
        var pSeg = a + u * sSeg;
        return pRay.DistanceTo(pSeg) <= tol;
    }

    private bool TryBeginGizmoDrag(GizmoHandle handle, Vector3 rayOrig, Vector3 rayDir)
    {
        if (!TryGetSelectedPose(out var fwd, out var lat, out var h, out var yaw, out var pitch, out _, out _))
        {
            return false;
        }
        var center = BodyToStudio(fwd, lat, h);
        _dragStartPose = (fwd, lat, h, yaw, pitch);
        _dragPlanePoint = center;
        _dragPlaneNormal = handle switch
        {
            GizmoHandle.RotateYaw => Vector3.Up,
            GizmoHandle.RotatePitch => BodyDirToStudio(Math.Sin(yaw), -Math.Cos(yaw), 0.0).Normalized(),
            GizmoHandle.MoveZ => new Vector3(-_studioCamera.GlobalTransform.Basis.Z.X, 0f, -_studioCamera.GlobalTransform.Basis.Z.Z).Normalized(),
            _ => Vector3.Up,
        };
        if (_dragPlaneNormal.LengthSquared() < 1e-5f)
        {
            _dragPlaneNormal = -_studioCamera.GlobalTransform.Basis.Z;
        }
        if (!IntersectPlane(rayOrig, rayDir, _dragPlanePoint, _dragPlaneNormal, out var hit))
        {
            return false;
        }
        _dragStartScalar = handle switch
        {
            GizmoHandle.MoveX => hit.X,
            GizmoHandle.MoveY => -hit.Z,
            GizmoHandle.MoveZ => hit.Y,
            _ => 0.0,
        };
        var (hbf, hbl, hbh) = StudioToBody(hit);
        _dragStartAngleRad = Math.Atan2(hbl - lat, hbf - fwd);
        var along0 = (hbf - fwd) * Math.Cos(yaw) + (hbl - lat) * Math.Sin(yaw);
        _dragStartPitchAngleRad = Math.Atan2(hbh - h, Math.Max(1e-4, along0));

        _activeHandle = handle;
        if (IsCollisionMode && _packDraft is not null)
        {
            _dragStartHullTransform = _packSelectionKind == PackSelectionKind.Hull && _selectedHullIndex >= 0 && _selectedHullIndex < _packDraft.Hulls.Count
                ? _packDraft.Hulls[_selectedHullIndex].Transform
                : HullTransform.Identity;
            _dragStartWheelSpec = _packSelectionKind == PackSelectionKind.Wheel
                ? _packDraft.Wheels.FirstOrDefault(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal))
                : null;
            _dragStartBallastSpec = _packSelectionKind == PackSelectionKind.Ballast ? _packDraft.Ballast : null;
            _packDraft.BeginGroup();
        }
        else
        {
            _draft.BeginGroup();
        }
        return true;
    }

    private void UpdateGizmoDrag(Vector2 screenPos)
    {
        var orig = _studioCamera.ProjectRayOrigin(screenPos);
        var dir = _studioCamera.ProjectRayNormal(screenPos);
        if (!IntersectPlane(orig, dir, _dragPlanePoint, _dragPlaneNormal, out var hit))
        {
            return;
        }
        if (IsCollisionMode)
        {
            UpdatePackGizmoDrag(hit);
            return;
        }
        var (f, l, h, y, p) = _dragStartPose;
        switch (_activeHandle)
        {
            case GizmoHandle.MoveX:
                f = Math.Clamp(f + (hit.X - _dragStartScalar), -0.35, 0.50);
                break;
            case GizmoHandle.MoveY:
                l = Math.Clamp(l + ((-hit.Z) - _dragStartScalar), -0.35, 0.35);
                break;
            case GizmoHandle.MoveZ:
                h = Math.Clamp(h + (hit.Y - _dragStartScalar), _selectionKind == SelectionKind.Camera ? 0.01 : -0.20, 0.50);
                break;
            case GizmoHandle.RotateYaw:
            {
                var (bf, bl, _) = StudioToBody(hit);
                y = SensorRigDraft.NormAngle(Math.Atan2(bl - l, bf - f));
                break;
            }
            case GizmoHandle.RotatePitch:
            {
                var (bf, bl, bh) = StudioToBody(hit);
                var df = bf - f;
                var dl = bl - l;
                var along = df * Math.Cos(y) + dl * Math.Sin(y);
                p = Math.Clamp(Math.Atan2(bh - h, Math.Max(1e-4, along)), -Math.PI * 0.5, Math.PI * 0.5);
                break;
            }
        }
        ApplyPoseToSelected(f, l, h, y, p);
        SyncPropertyValues();
        Rebuild3DPreview();
    }

    private void UpdatePackGizmoDrag(Vector3 hit)
    {
        if (_packDraft is null)
        {
            return;
        }
        var (f, l, h, y, _) = _dragStartPose;
        switch (_packSelectionKind)
        {
            case PackSelectionKind.Hull when _selectedHullIndex >= 0 && _selectedHullIndex < _packDraft.Hulls.Count:
            {
                var t0 = _dragStartHullTransform;
                var next = t0;
                switch (_activeHandle)
                {
                    case GizmoHandle.MoveX:
                        next = t0 with { Dx = Math.Round(Math.Clamp(t0.Dx + (hit.X - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveY:
                        next = t0 with { Dy = Math.Round(Math.Clamp(t0.Dy + ((-hit.Z) - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveZ:
                        next = t0 with { Dz = Math.Round(Math.Clamp(t0.Dz + (hit.Y - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.RotateYaw:
                    {
                        var (bf, bl, _) = StudioToBody(hit);
                        var deltaDeg = SensorRigDraft.RadToDeg(SensorRigDraft.NormAngle(Math.Atan2(bl - l, bf - f) - _dragStartAngleRad));
                        next = t0 with { RzDeg = Math.Round(SensorRigDraft.RadToDeg(SensorRigDraft.NormAngle(SensorRigDraft.DegToRad(t0.RzDeg + deltaDeg))), 2) };
                        break;
                    }
                    case GizmoHandle.RotatePitch:
                    {
                        var (bf, bl, bh) = StudioToBody(hit);
                        var along = (bf - f) * Math.Cos(y) + (bl - l) * Math.Sin(y);
                        var curPitch = Math.Atan2(bh - h, Math.Max(1e-4, along));
                        // BinaryStlWriter Ry rotation satisfies z' = -sin(ry)*x + cos(ry)*z, so positive ry pitches +X nose down.
                        var deltaDeg = -SensorRigDraft.RadToDeg(curPitch - _dragStartPitchAngleRad);
                        next = t0 with { RyDeg = Math.Round(Math.Clamp(t0.RyDeg + deltaDeg, -180.0, 180.0), 2) };
                        break;
                    }
                }
                _packDraft.SetHullTransform(_selectedHullIndex, next);
                break;
            }
            case PackSelectionKind.Wheel when _dragStartWheelSpec is { } w0:
            {
                var next = w0;
                switch (_activeHandle)
                {
                    case GizmoHandle.MoveX:
                        next = w0 with { X = Math.Round(Math.Clamp(w0.X + (hit.X - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveY:
                        next = w0 with { Y = Math.Round(Math.Clamp(w0.Y + ((-hit.Z) - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveZ:
                        next = w0 with { Z = Math.Round(Math.Clamp(w0.Z + (hit.Y - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                }
                _packDraft.SetWheel(_selectedWheelName, next, mirrorPair: _packMirrorSymmetry);
                break;
            }
            case PackSelectionKind.Ballast when _dragStartBallastSpec is { } b0:
            {
                var next = b0;
                switch (_activeHandle)
                {
                    case GizmoHandle.MoveX:
                        next = b0 with { X = Math.Round(Math.Clamp(b0.X + (hit.X - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveY:
                        next = b0 with { Y = Math.Round(Math.Clamp(b0.Y + ((-hit.Z) - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                    case GizmoHandle.MoveZ:
                        next = b0 with { Z = Math.Round(Math.Clamp(b0.Z + (hit.Y - _dragStartScalar), -0.5, 0.5), 5) };
                        break;
                }
                _packDraft.SetBallast(next);
                break;
            }
        }
        SyncPackPropertyValues();
        UpdateClearanceBanner();
        RebuildLivePack3D();
        Rebuild3DPreview();
    }

    private static bool IntersectPlane(Vector3 orig, Vector3 dir, Vector3 pt, Vector3 normal, out Vector3 hit)
    {
        hit = Vector3.Zero;
        var denom = dir.Dot(normal);
        if (MathF.Abs(denom) < 1e-6f)
        {
            return false;
        }
        var t = (pt - orig).Dot(normal) / denom;
        if (t <= 0f)
        {
            return false;
        }
        hit = orig + dir * t;
        return true;
    }

    private bool TryGetSelectedPose(out double fwd, out double lat, out double height, out double yaw, out double pitch, out bool showYaw, out bool showPitch)
    {
        if (IsCollisionMode)
        {
            if (_packDraft is not null)
            {
                var axleH = _packDraft.ComputeAxleHeight();
                if (_packSelectionKind == PackSelectionKind.Hull && _selectedHullIndex >= 0 && _selectedHullIndex < _packDraft.Hulls.Count)
                {
                    var hs = _packDraft.Hulls[_selectedHullIndex];
                    var ob = hs.OriginalStl.Bounds;
                    fwd = (ob.MinX + ob.MaxX) * 0.5 + hs.Transform.Dx;
                    lat = (ob.MinY + ob.MaxY) * 0.5 + hs.Transform.Dy;
                    height = (ob.MinZ + ob.MaxZ) * 0.5 + hs.Transform.Dz + axleH;
                    yaw = SensorRigDraft.DegToRad(hs.Transform.RzDeg);
                    // Display pitch marker inverted to match Ry sign convention (positive Ry tilts +X nose down).
                    pitch = Math.Clamp(-SensorRigDraft.DegToRad(hs.Transform.RyDeg), -Math.PI * 0.5, Math.PI * 0.5);
                    showYaw = true;
                    showPitch = true;
                    return true;
                }
                if (_packSelectionKind == PackSelectionKind.Wheel
                    && _packDraft.Wheels.FirstOrDefault(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal)) is { } ws)
                {
                    fwd = ws.X;
                    lat = ws.Y;
                    height = ws.Z + axleH;
                    yaw = 0.0;
                    pitch = 0.0;
                    showYaw = false;
                    showPitch = false;
                    return true;
                }
                if (_packSelectionKind == PackSelectionKind.Ballast)
                {
                    var bal = _packDraft.Ballast;
                    fwd = bal.X;
                    lat = bal.Y;
                    height = bal.Z + axleH;
                    yaw = 0.0;
                    pitch = 0.0;
                    showYaw = false;
                    showPitch = false;
                    return true;
                }
            }
            fwd = lat = height = yaw = pitch = 0.0;
            showYaw = showPitch = false;
            return false;
        }
        if (_selectionKind == SelectionKind.Camera && _draft.Current.Camera is { } cam)
        {
            var s = cam.ToCameraSpec();
            fwd = s.MountForward ?? 0.09;
            lat = s.MountLateral ?? 0.0;
            height = s.MountHeight ?? 0.12;
            yaw = s.MountYaw ?? 0.0;
            pitch = s.MountPitch ?? 0.0;
            showYaw = true;
            showPitch = true;
            return true;
        }
        if (_selectionKind == SelectionKind.Sensor && _selectedSensorId is not null && _draft.FindSensor(_selectedSensorId) is { } ch)
        {
            fwd = ch.Forward;
            lat = ch.Lateral;
            height = ch.Height ?? 0.05;
            yaw = ch.Angle;
            pitch = 0.0;
            showYaw = true;
            showPitch = false;
            return true;
        }
        fwd = lat = height = yaw = pitch = 0.0;
        showYaw = showPitch = false;
        return false;
    }

    private void ApplyPoseToSelected(double fwd, double lat, double height, double yaw, double pitch)
    {
        if (_selectionKind == SelectionKind.Camera && _draft.Current.Camera is { } cam)
        {
            _draft.SetCamera(cam with
            {
                MountForward = Math.Round(Math.Clamp(fwd, -0.3, 0.5), 5),
                MountLateral = Math.Round(Math.Clamp(lat, -0.3, 0.3), 5),
                MountHeight = Math.Round(Math.Clamp(height, 0.01, 0.5), 5),
                MountYaw = Math.Round(SensorRigDraft.NormAngle(yaw), 5),
                MountPitch = Math.Round(Math.Clamp(pitch, -Math.PI * 0.5, Math.PI * 0.5), 5),
            });
            return;
        }
        if (_selectionKind == SelectionKind.Sensor && _selectedSensorId is not null && _draft.FindSensor(_selectedSensorId) is { } ch)
        {
            _draft.UpdateSensor(ch.Id, ch with
            {
                Forward = Math.Round(fwd, 5),
                Lateral = Math.Round(lat, 5),
                Height = Math.Round(Math.Clamp(height, -0.2, 0.5), 5),
                Angle = Math.Round(SensorRigDraft.NormAngle(yaw), 5),
            });
        }
    }

    private void NudgeSelected(double df, double dl, double dh)
    {
        if (IsCollisionMode)
        {
            if (_packDraft is null)
            {
                return;
            }
            switch (_packSelectionKind)
            {
                case PackSelectionKind.Hull when _selectedHullIndex >= 0 && _selectedHullIndex < _packDraft.Hulls.Count:
                    _packDraft.NudgeHull(_selectedHullIndex, df, dl, dh);
                    break;
                case PackSelectionKind.Wheel when _packDraft.Wheels.FirstOrDefault(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal)) is { } ws:
                    _packDraft.SetWheel(ws.Name, ws with
                    {
                        X = Math.Round(Math.Clamp(ws.X + df, -0.5, 0.5), 5),
                        Y = Math.Round(Math.Clamp(ws.Y + dl, -0.5, 0.5), 5),
                        Z = Math.Round(Math.Clamp(ws.Z + dh, -0.5, 0.5), 5),
                    }, mirrorPair: _packMirrorSymmetry);
                    break;
                case PackSelectionKind.Ballast:
                {
                    var b = _packDraft.Ballast;
                    _packDraft.SetBallast(b with
                    {
                        X = Math.Round(Math.Clamp(b.X + df, -0.5, 0.5), 5),
                        Y = Math.Round(Math.Clamp(b.Y + dl, -0.5, 0.5), 5),
                        Z = Math.Round(Math.Clamp(b.Z + dh, -0.5, 0.5), 5),
                    });
                    break;
                }
            }
            SyncHistoryButtons();
            SyncPackItemList();
            SyncPackPropertyValues();
            UpdateClearanceBanner();
            RebuildLivePack3D();
            Rebuild3DPreview();
            return;
        }
        if (!TryGetSelectedPose(out var f, out var l, out var h, out var y, out var p, out _, out _))
        {
            return;
        }
        ApplyPoseToSelected(f + df, l + dl, h + dh, y, p);
        SyncPropertyValues();
        SyncHistoryButtons();
        Rebuild3DPreview();
    }

    // ---------- UI construction ----------

    private void BuildUiOverlay()
    {
        _uiLayer = new CanvasLayer { Layer = 20, Visible = false };
        AddChild(_uiLayer);

        _uiRoot = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Theme = UiTheme.GetSharedTheme(),
        };
        _uiRoot.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        _uiRoot.Position = Vector2.Zero;
        _uiLayer.AddChild(_uiRoot);

        // Top toolbar (auto-wrapping HFlowContainer so nothing clips past the inspector edge)
        _topBar = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = true,
        };
        _topBar.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        _topBar.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceBase, UiTheme.AccentBlue, UiTheme.RadiusCard, 8, 5));
        _uiRoot.AddChild(_topBar);

        var topRow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        topRow.AddThemeConstantOverride("h_separation", 5);
        topRow.AddThemeConstantOverride("v_separation", 4);
        _topBar.AddChild(topRow);

        UiTheme.CreateBadge(topRow, "工作台", UiTheme.AccentBlue, 11);

        _modeRigBtn = MakeButton("传感器装配", UiButtonVariant.ToggleChip, UiTheme.AccentBlue, new Vector2(0, 28), active: true, padX: 7);
        _modeRigBtn.TooltipText = "切换至传感器/相机装配模式";
        _modeRigBtn.Pressed += () => SwitchWorkbenchMode(WorkbenchMode.SensorRig);
        topRow.AddChild(_modeRigBtn);

        _modePackBtn = MakeButton("碰撞体微调", UiButtonVariant.ToggleChip, UiTheme.AccentAmber, new Vector2(0, 28), active: false, padX: 7);
        _modePackBtn.TooltipText = "切换至 3D 碰撞凸块 / 四轮 / 配重微调模式";
        _modePackBtn.Pressed += () => SwitchWorkbenchMode(WorkbenchMode.CollisionTweak);
        topRow.AddChild(_modePackBtn);

        topRow.AddChild(new VSeparator());

        _roleSelector = MakeOption(("蓝车 US", RoleNames.Us), ("红车 THEM", RoleNames.Them));
        _roleSelector.CustomMinimumSize = new Vector2(84, 28);
        _roleSelector.SizeFlagsHorizontal = Control.SizeFlags.Fill;
        _roleSelector.ItemSelected += _ =>
        {
            if (_syncingUi) return;
            SwitchRole(GetSelectedId(_roleSelector, RoleNames.Us));
        };
        topRow.AddChild(_roleSelector);

        _displayModeSelector = MakeOption(
            ("双叠加", "overlay"),
            ("外观", "visual"),
            ("碰撞凸块", "collision"));
        _displayModeSelector.CustomMinimumSize = new Vector2(78, 28);
        _displayModeSelector.SizeFlagsHorizontal = Control.SizeFlags.Fill;
        _displayModeSelector.ItemSelected += _ =>
        {
            if (_syncingUi) return;
            _displayMode = GetSelectedId(_displayModeSelector, "overlay") switch
            {
                "visual" => ModelDisplayMode.Visual,
                "collision" => ModelDisplayMode.Collision,
                _ => ModelDisplayMode.Overlay,
            };
            RebuildVehicleVisuals();
            RebuildLivePack3D();
        };
        topRow.AddChild(_displayModeSelector);

        _packSelector = MakeDynamicOption(148, 28);
        _packSelector.SizeFlagsHorizontal = Control.SizeFlags.Fill;
        _packSelector.TooltipText = "切换展台预览使用的车型碰撞包";
        _packSelector.ItemSelected += _ =>
        {
            if (_syncingUi) return;
            _previewPackId = GetSelectedId(_packSelector, "");
            UpdatePackSelectorTooltip();
            if (IsCollisionMode)
            {
                LoadCollisionPackByRef(_previewPackId);
                SyncAllUi();
                RebuildVehicleVisuals();
                RebuildLivePack3D();
                Rebuild3DPreview();
                SetPackStatus(_packDraft is null
                    ? "已清空选择，请选定内置或自定义碰撞包进行微调"
                    : $"已载入碰撞包：{_packDraft.Manifest.Name}（{_packDraft.Hulls.Count} 个凸块）");
            }
            else
            {
                _draft.SetCollisionPack(_previewPackId.Length == 0 ? null : _previewPackId);
                SyncHistoryButtons();
                RebuildVehicleVisuals();
            }
        };
        topRow.AddChild(_packSelector);

        topRow.AddChild(new VSeparator());
        AddTopBtn(topRow, "等轴", SetQuickViewIso);
        AddTopBtn(topRow, "俯视", SetQuickViewTop);
        AddTopBtn(topRow, "正视", SetQuickViewFront);
        AddTopBtn(topRow, "侧视", SetQuickViewSide);
        topRow.AddChild(new VSeparator());

        _placeToggleBtn = MakeButton("放置传感器", UiButtonVariant.ToggleChip, UiTheme.AccentGreen, new Vector2(0, 28), padX: 7);
        _placeToggleBtn.TooltipText = "开启后在车身表面点击吸附放置新传感器（Esc 取消）";
        _placeToggleBtn.Pressed += () => SetPlacementMode(!_placementMode);
        topRow.AddChild(_placeToggleBtn);

        _undoBtn = MakeButton("撤销", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(46, 28), padX: 6);
        _undoBtn.TooltipText = "撤销 (Ctrl+Z)";
        _undoBtn.Pressed += Undo;
        topRow.AddChild(_undoBtn);

        _redoBtn = MakeButton("重做", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(46, 28), padX: 6);
        _redoBtn.TooltipText = "重做 (Ctrl+Y)";
        _redoBtn.Pressed += Redo;
        topRow.AddChild(_redoBtn);

        // Right inspector panel (fixed header + split non-nested sensor/property scrollers + fixed footer)
        _inspectorPanel = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = true,
        };
        _inspectorPanel.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        _inspectorPanel.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceModal, UiTheme.AccentGreen, UiTheme.RadiusCard, 10, 10));
        _uiRoot.AddChild(_inspectorPanel);

        // Plain Control host blocks child VBox/Label minimum-size spikes from expanding PanelContainer past the viewport.
        _inspectorContentHost = new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = Vector2.Zero,
            ClipContents = true,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _inspectorPanel.AddChild(_inspectorContentHost);

        var inspRoot = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        inspRoot.AddThemeConstantOverride("separation", 5);
        _inspectorContentHost.AddChild(inspRoot);
        inspRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _rigInspectorBody = inspRoot;

        // 1. Metadata + Preset (fixed)
        UiTheme.CreateLabel(inspRoot, "装配清单（vehicle-rig-v1）", 12, UiTheme.AccentBlue, UiTheme.SansSemiBold, clipText: true);
        var metaGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        metaGrid.AddThemeConstantOverride("h_separation", 6);
        metaGrid.AddThemeConstantOverride("v_separation", 4);
        inspRoot.AddChild(metaGrid);
        UiTheme.CreateLabel(metaGrid, "ID", 11, UiTheme.TextSecondary, minimumSize: new Vector2(36, 0), expandX: false, clipText: false);
        _rigIdEdit = MakeLineEdit("custom-rig");
        _rigIdEdit.TextSubmitted += text => { _draft.SetMeta(id: text.Trim()); SyncHistoryButtons(); };
        _rigIdEdit.FocusExited += () => { if (!_syncingUi) { _draft.SetMeta(id: _rigIdEdit.Text.Trim()); SyncHistoryButtons(); } };
        metaGrid.AddChild(_rigIdEdit);
        UiTheme.CreateLabel(metaGrid, "名称", 11, UiTheme.TextSecondary, minimumSize: new Vector2(36, 0), expandX: false, clipText: false);
        _rigNameEdit = MakeLineEdit("装配名称");
        _rigNameEdit.TextSubmitted += text => { _draft.SetMeta(name: text.Trim()); SyncHistoryButtons(); };
        _rigNameEdit.FocusExited += () => { if (!_syncingUi) { _draft.SetMeta(name: _rigNameEdit.Text.Trim()); SyncHistoryButtons(); } };
        metaGrid.AddChild(_rigNameEdit);

        var presetRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        presetRow.AddThemeConstantOverride("separation", 6);
        inspRoot.AddChild(presetRow);
        _presetSelector = MakeDynamicOption(0, 28);
        _presetSelector.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _presetSelector.ItemSelected += _ => UpdatePresetSelectorTooltip();
        presetRow.AddChild(_presetSelector);
        var loadPresetBtn = MakeButton("载入", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(54, 28), padX: 6);
        loadPresetBtn.TooltipText = "载入所选内置模板";
        loadPresetBtn.Pressed += LoadSelectedPreset;
        presetRow.AddChild(loadPresetBtn);

        inspRoot.AddChild(new HSeparator());

        // 2. Sensor & Camera list (independent scroller, top half)
        var listHdr = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        listHdr.AddThemeConstantOverride("separation", 4);
        inspRoot.AddChild(listHdr);
        var listTitle = UiTheme.CreateLabel(listHdr, "传感器通道", 12, UiTheme.AccentGreen, UiTheme.SansSemiBold, clipText: true);
        listTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var addBtn = MakeButton("+ 新增", UiButtonVariant.Secondary, UiTheme.AccentGreen, new Vector2(0, 26), padX: 6);
        addBtn.Pressed += AddDefaultSensor;
        listHdr.AddChild(addBtn);
        var mirrorBtn = MakeButton("镜像", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 26), padX: 6);
        mirrorBtn.TooltipText = "一键左右镜像复制选中传感器（lateral 取反，yaw 取反）";
        mirrorBtn.Pressed += MirrorSelectedSensor;
        listHdr.AddChild(mirrorBtn);

        var camRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        camRow.AddThemeConstantOverride("separation", 4);
        inspRoot.AddChild(camRow);
        _camEnableToggle = new CheckButton { TooltipText = "启用/禁用主相机", FocusMode = Control.FocusModeEnum.None };
        _camEnableToggle.Toggled += pressed =>
        {
            if (_syncingUi) return;
            _draft.SetCameraEnabled(pressed);
            SyncHistoryButtons();
            RebuildPropertyEditor();
            Rebuild3DPreview();
        };
        camRow.AddChild(_camEnableToggle);
        _camSelectBtn = MakeButton("主相机（5DoF）", UiButtonVariant.ToggleChip, UiTheme.AccentBlue, new Vector2(0, 26), padX: 8);
        _camSelectBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _camSelectBtn.Alignment = HorizontalAlignment.Left;
        _camSelectBtn.ClipText = true;
        _camSelectBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _camSelectBtn.Pressed += () =>
        {
            _selectionKind = SelectionKind.Camera;
            _selectedSensorId = null;
            SyncSensorList();
            RebuildPropertyEditor();
            RebuildHardwareAndLogicalEditors();
            Rebuild3DPreview();
        };
        camRow.AddChild(_camSelectBtn);

        _rigListScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.36f,
            CustomMinimumSize = new Vector2(0, 88),
        };
        inspRoot.AddChild(_rigListScroll);

        _sensorListBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _sensorListBox.AddThemeConstantOverride("separation", 3);
        _rigListScroll.AddChild(_sensorListBox);

        inspRoot.AddChild(new HSeparator());

        // 3. Selected properties + collapsible logical/hardware sections (independent scroller, bottom half)
        _rigPropsScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.64f,
            CustomMinimumSize = new Vector2(0, 120),
        };
        inspRoot.AddChild(_rigPropsScroll);

        var propsBody = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        propsBody.AddThemeConstantOverride("separation", 6);
        _rigPropsScroll.AddChild(propsBody);

        _propsBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _propsBox.AddThemeConstantOverride("separation", 5);
        propsBody.AddChild(_propsBox);

        propsBody.AddChild(new HSeparator());

        // Collapsible logical mapping section
        _logicalToggleBtn = MakeButton("▸ 内置 FSM 逻辑映射（可选）", UiButtonVariant.Ghost, UiTheme.AccentAmber, new Vector2(0, 26), padX: 6);
        _logicalToggleBtn.Alignment = HorizontalAlignment.Left;
        _logicalToggleBtn.ClipText = true;
        _logicalToggleBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _logicalToggleBtn.Pressed += () =>
        {
            _logicalExpanded = !_logicalExpanded;
            _logicalBox.Visible = _logicalExpanded;
            _logicalToggleBtn.Text = _logicalExpanded ? "▾ 内置 FSM 逻辑映射（可选）" : "▸ 内置 FSM 逻辑映射（可选）";
        };
        propsBody.AddChild(_logicalToggleBtn);
        _logicalBox = new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _logicalBox.AddThemeConstantOverride("separation", 4);
        propsBody.AddChild(_logicalBox);
        UiTheme.CreateNoteLabel(_logicalBox, "可选 JSON 对象（如 {\"gF\":\"gray_front\",\"r\":null}）；留空不改动。", 10, UiTheme.TextMuted);
        _logicalJson = new TextEdit { CustomMinimumSize = new Vector2(0, 80), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _logicalJson.AddThemeFontOverride("font", UiTheme.MonoRegular);
        _logicalJson.AddThemeFontSizeOverride("font_size", 10);
        _logicalBox.AddChild(_logicalJson);
        var applyLogicalBtn = MakeButton("应用逻辑映射 JSON", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 26), padX: 6);
        applyLogicalBtn.Pressed += ApplyLogicalJsonFromUi;
        _logicalBox.AddChild(applyLogicalBtn);

        // Collapsible hardware passthrough section
        _hwToggleBtn = MakeButton("▸ 实车硬件透传（bus / pin / note）", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(0, 26), padX: 6);
        _hwToggleBtn.Alignment = HorizontalAlignment.Left;
        _hwToggleBtn.ClipText = true;
        _hwToggleBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _hwToggleBtn.Pressed += () =>
        {
            _hwExpanded = !_hwExpanded;
            _hwBox.Visible = _hwExpanded;
            _hwToggleBtn.Text = _hwExpanded ? "▾ 实车硬件透传（bus / pin / note）" : "▸ 实车硬件透传（bus / pin / note）";
        };
        propsBody.AddChild(_hwToggleBtn);
        _hwBox = new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _hwBox.AddThemeConstantOverride("separation", 4);
        propsBody.AddChild(_hwBox);
        var hwGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        hwGrid.AddThemeConstantOverride("h_separation", 6);
        hwGrid.AddThemeConstantOverride("v_separation", 4);
        _hwBox.AddChild(hwGrid);
        UiTheme.CreateLabel(hwGrid, "bus", 11, UiTheme.TextSecondary, minimumSize: new Vector2(44, 0), expandX: false, clipText: false);
        _hwBus = MakeLineEdit("gpio / i2c / usb");
        hwGrid.AddChild(_hwBus);
        UiTheme.CreateLabel(hwGrid, "pin", 11, UiTheme.TextSecondary, minimumSize: new Vector2(44, 0), expandX: false, clipText: false);
        _hwPin = MakeLineEdit("17 / 0x48");
        hwGrid.AddChild(_hwPin);
        UiTheme.CreateLabel(hwGrid, "device", 11, UiTheme.TextSecondary, minimumSize: new Vector2(44, 0), expandX: false, clipText: false);
        _hwDevice = MakeLineEdit("/dev/video0");
        hwGrid.AddChild(_hwDevice);
        UiTheme.CreateLabel(hwGrid, "note", 11, UiTheme.TextSecondary, minimumSize: new Vector2(44, 0), expandX: false, clipText: false);
        _hwNote = MakeLineEdit("实车接线备注");
        hwGrid.AddChild(_hwNote);
        _hwRawJson = new TextEdit { CustomMinimumSize = new Vector2(0, 56), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "可选完整 JSON（优先）" };
        _hwRawJson.AddThemeFontOverride("font", UiTheme.MonoRegular);
        _hwRawJson.AddThemeFontSizeOverride("font_size", 10);
        _hwBox.AddChild(_hwRawJson);
        var applyHwBtn = MakeButton("保存硬件字段到当前项", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 26), padX: 6);
        applyHwBtn.Pressed += ApplyHardwareFromUi;
        _hwBox.AddChild(applyHwBtn);

        // 4. Status note + Fixed footer actions
        inspRoot.AddChild(new HSeparator());
        _statusLabel = UiTheme.CreateNoteLabel(inspRoot, "", 10, UiTheme.TextSecondary);

        var fileRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        fileRow.AddThemeConstantOverride("separation", 5);
        inspRoot.AddChild(fileRow);
        var openBtn = MakeButton("打开 Rig", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6);
        openBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        openBtn.ClipText = true;
        openBtn.Pressed += OpenRigDialog;
        fileRow.AddChild(openBtn);
        var saveBtn = MakeButton("保存", UiButtonVariant.Ghost, UiTheme.AccentGreen, new Vector2(0, 28), padX: 6);
        saveBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        saveBtn.ClipText = true;
        saveBtn.Pressed += SaveRig;
        fileRow.AddChild(saveBtn);
        var saveAsBtn = MakeButton("另存为", UiButtonVariant.Ghost, UiTheme.AccentGreen, new Vector2(0, 28), padX: 6);
        saveAsBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        saveAsBtn.ClipText = true;
        saveAsBtn.Pressed += OpenSaveAsDialog;
        fileRow.AddChild(saveAsBtn);

        var copyPyBtn = MakeButton("复制 Python 常量", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 28), padX: 6);
        copyPyBtn.Pressed += () =>
        {
            DisplayServer.ClipboardSet(_draft.GeneratePythonConstants());
            SetStatus("已复制 Python 通道与相机常量到剪贴板");
        };
        inspRoot.AddChild(copyPyBtn);

        var footerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        footerRow.AddThemeConstantOverride("separation", 6);
        inspRoot.AddChild(footerRow);
        var cancelBtn = MakeButton("取消返回", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 32), padX: 6);
        cancelBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        cancelBtn.ClipText = true;
        cancelBtn.Pressed += Close;
        footerRow.AddChild(cancelBtn);
        var applyBtn = MakeButton("应用到当前角色", UiButtonVariant.Primary, UiTheme.AccentGreen, new Vector2(0, 32), padX: 6);
        applyBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        applyBtn.ClipText = true;
        applyBtn.Pressed += ApplyToCurrentRole;
        footerRow.AddChild(applyBtn);

        BuildPackInspectorPanel();
    }

    private void BuildPackInspectorPanel()
    {
        _packInspectorBody = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            Visible = false,
        };
        _packInspectorBody.AddThemeConstantOverride("separation", 4);
        _inspectorContentHost.AddChild(_packInspectorBody);
        _packInspectorBody.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        UiTheme.CreateLabel(_packInspectorBody, "碰撞包微调（vehicle-pack-v1）", 12, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: true);

        // Live clearance banner pinned near top
        _clearanceBanner = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _clearanceBanner.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceBase, UiTheme.AccentGreen, UiTheme.RadiusControl, 8, 5));
        _packInspectorBody.AddChild(_clearanceBanner);
        _clearanceLabel = UiTheme.CreateNoteLabel(_clearanceBanner, "尚未载入碰撞包", 11, UiTheme.AccentGreen);

        // Pack meta
        var metaGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        metaGrid.AddThemeConstantOverride("h_separation", 6);
        metaGrid.AddThemeConstantOverride("v_separation", 4);
        _packInspectorBody.AddChild(metaGrid);
        UiTheme.CreateLabel(metaGrid, "ID", 11, UiTheme.TextSecondary, minimumSize: new Vector2(36, 0), expandX: false, clipText: false);
        _packIdEdit = MakeLineEdit("custom-pack");
        _packIdEdit.TextSubmitted += text => { _packDraft?.SetPackMeta(id: text.Trim()); SyncHistoryButtons(); };
        _packIdEdit.FocusExited += () => { if (!_syncingUi && _packDraft is not null) { _packDraft.SetPackMeta(id: _packIdEdit.Text.Trim()); SyncHistoryButtons(); } };
        metaGrid.AddChild(_packIdEdit);
        UiTheme.CreateLabel(metaGrid, "名称", 11, UiTheme.TextSecondary, minimumSize: new Vector2(36, 0), expandX: false, clipText: false);
        _packNameEdit = MakeLineEdit("碰撞包名称");
        _packNameEdit.TextSubmitted += text => { _packDraft?.SetPackMeta(name: text.Trim()); SyncHistoryButtons(); };
        _packNameEdit.FocusExited += () => { if (!_syncingUi && _packDraft is not null) { _packDraft.SetPackMeta(name: _packNameEdit.Text.Trim()); SyncHistoryButtons(); } };
        metaGrid.AddChild(_packNameEdit);

        _packMirrorCheck = new CheckButton
        {
            Text = "左右轮对称联动",
            ButtonPressed = true,
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
        };
        _packMirrorCheck.TooltipText = "开启后修改任意一轮会自动镜像同步其对称轮（Y 取反，X/Z/半径/半宽/质量一致）";
        _packMirrorCheck.Toggled += pressed =>
        {
            _packMirrorSymmetry = pressed;
            if (IsCollisionMode)
            {
                RebuildPackPropertyEditor();
                RebuildLivePack3D();
            }
        };
        _packInspectorBody.AddChild(_packMirrorCheck);

        var resetRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        resetRow.AddThemeConstantOverride("separation", 6);
        _packInspectorBody.AddChild(resetRow);
        _packResetSelBtn = MakeButton("重置选中", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 26), padX: 6);
        _packResetSelBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _packResetSelBtn.ClipText = true;
        _packResetSelBtn.Pressed += ResetSelectedPackItem;
        resetRow.AddChild(_packResetSelBtn);
        _packResetAllBtn = MakeButton("全部还原", UiButtonVariant.Secondary, UiTheme.AccentRed, new Vector2(0, 26), padX: 6);
        _packResetAllBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _packResetAllBtn.ClipText = true;
        _packResetAllBtn.Pressed += ResetAllPackItems;
        resetRow.AddChild(_packResetAllBtn);

        _packInspectorBody.AddChild(new HSeparator());

        // Friendly empty state when role has no collision pack selected yet
        _packEmptyBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, Visible = false };
        _packEmptyBox.AddThemeConstantOverride("separation", 6);
        _packInspectorBody.AddChild(_packEmptyBox);
        UiTheme.CreateNoteLabel(_packEmptyBox, "当前角色尚未绑定碰撞包。请选择一个内置碰撞包作为微调起点（不会覆盖内置目录）：", 11, UiTheme.TextSecondary);
        _packEmptyButtonsBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _packEmptyButtonsBox.AddThemeConstantOverride("separation", 4);
        _packEmptyBox.AddChild(_packEmptyButtonsBox);

        // Two non-nested sibling ScrollContainers (0.36 / 0.64)
        _packListScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.36f,
            CustomMinimumSize = new Vector2(0, 88),
        };
        _packInspectorBody.AddChild(_packListScroll);

        _packItemListBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _packItemListBox.AddThemeConstantOverride("separation", 3);
        _packListScroll.AddChild(_packItemListBox);

        _packSplitSep = new HSeparator();
        _packInspectorBody.AddChild(_packSplitSep);

        _packPropsScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.64f,
            CustomMinimumSize = new Vector2(0, 120),
        };
        _packInspectorBody.AddChild(_packPropsScroll);

        _packPropsBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _packPropsBox.AddThemeConstantOverride("separation", 5);
        _packPropsScroll.AddChild(_packPropsBox);

        // Fixed footer bar
        _packInspectorBody.AddChild(new HSeparator());
        _packStatusLabel = UiTheme.CreateNoteLabel(_packInspectorBody, "", 10, UiTheme.TextSecondary);

        _packSaveDirBtn = MakeButton("另存碰撞包目录", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6);
        _packSaveDirBtn.ClipText = true;
        _packSaveDirBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _packSaveDirBtn.Pressed += OpenSavePackDirDialog;
        _packInspectorBody.AddChild(_packSaveDirBtn);

        var packFooterRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        packFooterRow.AddThemeConstantOverride("separation", 6);
        _packInspectorBody.AddChild(packFooterRow);
        var packCancelBtn = MakeButton("取消返回", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 32), padX: 6);
        packCancelBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        packCancelBtn.ClipText = true;
        packCancelBtn.Pressed += Close;
        packFooterRow.AddChild(packCancelBtn);
        _packApplyBtn = MakeButton("应用到当前角色", UiButtonVariant.Primary, UiTheme.AccentGreen, new Vector2(0, 32), padX: 6);
        _packApplyBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _packApplyBtn.ClipText = true;
        _packApplyBtn.Pressed += ApplyCollisionPackToCurrentRole;
        packFooterRow.AddChild(_packApplyBtn);
    }

    private void BuildFileDialogs()
    {
        // FileMode setter overwrites Title in Godot — always assign Title AFTER FileMode.
        _openDialog = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Title = "打开传感器装配清单（vehicle-rig-v1）",
            Filters = ["*.json ; 传感器装配清单 (vehicle-rig-v1)"],
            UseNativeDialog = true,
        };
        _openDialog.FileSelected += OnOpenRigFileSelected;
        AddChild(_openDialog);

        _saveDialog = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.SaveFile,
            Title = "保存传感器装配清单（vehicle-rig-v1）",
            Filters = ["*.json ; 传感器装配清单 (vehicle-rig-v1)"],
            UseNativeDialog = true,
        };
        _saveDialog.FileSelected += OnSaveRigFileSelected;
        AddChild(_saveDialog);

        _savePackDirDialog = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir,
            Title = "选择碰撞包导出目录（vehicle-pack-v1）",
            UseNativeDialog = true,
        };
        _savePackDirDialog.DirSelected += OnSavePackDirSelected;
        AddChild(_savePackDirDialog);
    }

    private void LayoutUi(bool force = false)
    {
        if (!IsInsideTree())
        {
            return;
        }
        var vp = GetViewport().GetVisibleRect().Size;
        if (!force && vp == _lastViewportSize && Math.Abs(_uiScale - _lastLayoutScale) < 1e-4)
        {
            return;
        }
        _lastViewportSize = vp;
        _lastLayoutScale = _uiScale;

        var scale = (float)Math.Clamp(_uiScale, 0.8, 1.4);
        var localW = vp.X / scale;
        var localH = vp.Y / scale;
        _uiRoot.Scale = new Vector2(scale, scale);
        _uiRoot.Size = new Vector2(localW, localH);

        var rightW = Math.Clamp(localW * 0.30f, 320f, InspectorWidth);
        var topW = MathF.Max(280f, localW - rightW - MarginPx * 3f);

        _topBar.Position = new Vector2(MarginPx, MarginPx);
        _topBar.CustomMinimumSize = new Vector2(topW, TopBarMinHeight);
        _topBar.Size = new Vector2(topW, TopBarMinHeight);
        var topH = MathF.Max(TopBarMinHeight, _topBar.GetCombinedMinimumSize().Y);
        _topBar.Size = new Vector2(topW, topH);

        _inspectorPanel.Position = new Vector2(localW - rightW - MarginPx, MarginPx);
        _inspectorPanel.CustomMinimumSize = new Vector2(rightW, 0);
        _inspectorPanel.Size = new Vector2(rightW, MathF.Max(220f, localH - MarginPx * 2f));
        SyncInspectorBodyBounds();
    }

    private void SyncInspectorBodyBounds()
    {
        if (_inspectorContentHost is null)
        {
            return;
        }
        _rigInspectorBody.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _packInspectorBody.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }

    private void DeferredRefreshLayout()
    {
        if (!Active || !IsInsideTree())
        {
            return;
        }
        LayoutUi(force: true);
    }

    private bool TryHandleInspectorWheel(InputEventMouseButton mb)
    {
        if (IsAnyOptionPopupVisible() || GetViewport().GuiGetHoveredControl() is TextEdit)
        {
            return false;
        }
        var listScroll = IsCollisionMode ? _packListScroll : _rigListScroll;
        var propsScroll = IsCollisionMode ? _packPropsScroll : _rigPropsScroll;
        ScrollContainer? target = HitTestControl(listScroll, mb.Position)
            ? listScroll
            : HitTestControl(propsScroll, mb.Position)
                ? propsScroll
                : null;
        if (target is null)
        {
            return false;
        }
        var factor = mb.Factor > 0f ? mb.Factor : 1f;
        var delta = Math.Max(1, (int)Math.Round(36f * factor));
        var next = target.ScrollVertical + (mb.ButtonIndex == MouseButton.WheelDown ? delta : -delta);
        var vbar = target.GetVScrollBar();
        var maxScroll = vbar is null ? int.MaxValue : Math.Max(0, (int)Math.Ceiling(vbar.MaxValue - vbar.Page));
        target.ScrollVertical = Math.Clamp(next, 0, maxScroll);
        return true;
    }

    private static bool HitTestControl(Control control, Vector2 viewportPos)
    {
        if (!control.Visible || !control.IsVisibleInTree())
        {
            return false;
        }
        var localPos = control.GetGlobalTransformWithCanvas().AffineInverse() * viewportPos;
        return new Rect2(Vector2.Zero, control.Size).HasPoint(localPos);
    }

    private bool IsAnyOptionPopupVisible() => HasVisibleOptionPopup(_uiRoot);

    private static bool HasVisibleOptionPopup(Node node)
    {
        if (node is OptionButton ob && ob.GetPopup().Visible)
        {
            return true;
        }
        foreach (var child in node.GetChildren())
        {
            if (HasVisibleOptionPopup(child))
            {
                return true;
            }
        }
        return false;
    }

    // ---------- role / preset / file actions ----------

    private void SwitchWorkbenchMode(WorkbenchMode mode)
    {
        if (_workbenchMode == mode)
        {
            return;
        }
        _workbenchMode = mode;
        _activeHandle = GizmoHandle.None;
        if (mode == WorkbenchMode.CollisionTweak)
        {
            SetPlacementMode(false);
            if (_displayMode == ModelDisplayMode.Visual)
            {
                _displayMode = ModelDisplayMode.Overlay;
            }
            LoadCollisionPackForRole(_role, forceReload: false);
            RefreshPackOptions();
            SetPackStatus(_packDraft is null
                ? "当前角色暂无碰撞包，请选择一个内置包作为微调起点"
                : "左键拖拽 Gizmo 移动/旋转 · 方向键/PgUp/PgDn 微调 · Ctrl+Z/Y 撤销重做");
        }
        else
        {
            RefreshPackOptions();
            SetStatus("右键/中键拖动旋转 · Shift+拖动平移 · 滚轮缩放 · 左键拖拽 Gizmo");
        }
        SyncAllUi();
        RebuildVehicleVisuals();
        RebuildLivePack3D();
        Rebuild3DPreview();
        LayoutUi(force: true);
        CallDeferred(MethodName.DeferredRefreshLayout);
    }

    private void SwitchRole(string role)
    {
        _role = RoleNames.IsKnownRole(role) ? role : RoleNames.Us;
        LoadRoleRig(_role);
        if (IsCollisionMode)
        {
            _previewPackId = "";
            LoadCollisionPackForRole(_role, forceReload: true);
        }
        RefreshPackOptions();
        SyncAllUi();
        RebuildVehicleVisuals();
        RebuildLivePack3D();
        Rebuild3DPreview();
        if (IsCollisionMode)
        {
            SetPackStatus($"已切换到 {(_role == RoleNames.Us ? "蓝车 US" : "红车 THEM")}");
        }
        else
        {
            SetStatus($"已切换到 {(_role == RoleNames.Us ? "蓝车 US" : "红车 THEM")}");
        }
    }

    private void LoadRoleRig(string role)
    {
        _savedRigPath = null;
        if (_roleRigPaths.TryGetValue(role, out var rigRef) && !string.IsNullOrWhiteSpace(rigRef))
        {
            try
            {
                var full = VehicleRigHost.ResolveRigPath(rigRef, _repoRoot);
                var loaded = VehicleRigHost.Load(full, _repoRoot);
                _savedRigPath = full;
                _draft.Replace(loaded, markDirty: false);
                SelectDefaultItem();
                _previewPackId = loaded.CollisionPack ?? "";
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                GD.PrintErr($"[rig-editor] 无法加载角色 {role} 的 Rig '{rigRef}': {ex.Message}");
            }
        }

        // Fall back to the role's active SensorProfile + CameraSpec in the live scenario.
        var vp = _scenario.Vehicles.TryGetValue(role, out var profile) && profile is not null
            ? profile
            : VehicleProfile.Default;
        var baseSensors = vp.Sensors ?? SensorProfiles.Legacy14;
        var rig = SensorRigDraft.LoadFromPreset(
            baseSensors,
            vp.Camera,
            id: $"{role}-rig",
            name: role == RoleNames.Us ? "蓝车当前装配" : "红车当前装配");
        _draft.Replace(rig, markDirty: false);
        _previewPackId = vp.CollisionPack ?? "";
        SelectDefaultItem();
    }

    private void SelectDefaultItem()
    {
        if (_draft.Current.Camera?.Enabled == true)
        {
            _selectionKind = SelectionKind.Camera;
            _selectedSensorId = null;
        }
        else if (_draft.Current.Sensors.Count > 0)
        {
            _selectionKind = SelectionKind.Sensor;
            _selectedSensorId = _draft.Current.Sensors[0].Id;
        }
        else
        {
            _selectionKind = SelectionKind.Camera;
            _selectedSensorId = null;
        }
    }

    private void RefreshPresetOptions()
    {
        var items = new List<(string Label, string Id)>
        {
            ("空白模板", "__blank__"),
        };
        foreach (var b in _builtins)
        {
            items.Add(($"{b.Name} ({b.Id})", b.Id));
        }
        PopulateDynamicOption(_presetSelector, items);
        if (_builtins.Any(b => b.Id == "wheeled-combat-11"))
        {
            SelectById(_presetSelector, "wheeled-combat-11");
        }
    }

    private void RefreshPackOptions()
    {
        var items = new List<(string Label, string Id)>
        {
            ("默认车体（无包覆写）", ""),
        };
        var builtins = VehiclePackHost.DiscoverBuiltInPacks(_repoRoot);
        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in builtins)
        {
            items.Add(($"{pack.Name} ({pack.Id})", pack.Id));
            knownIds.Add(pack.Id);
        }
        foreach (var extraRef in new[] { _previewPackId, _loadedPackRef, _savedPackDir, CurrentEffectivePackRef() })
        {
            if (string.IsNullOrWhiteSpace(extraRef) || knownIds.Contains(extraRef!))
            {
                continue;
            }
            var trimmed = extraRef!.Trim();
            var label = Path.IsPathRooted(trimmed)
                ? $"自定义: {Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}"
                : $"自定义: {trimmed}";
            items.Add((label, trimmed));
            knownIds.Add(trimmed);
        }
        PopulateDynamicOption(_packSelector, items);
        UpdatePackSelectorTooltip();
    }

    private void UpdatePackSelectorTooltip()
    {
        if (_packSelector.ItemCount == 0 || _packSelector.Selected < 0)
        {
            _packSelector.TooltipText = "切换展台预览使用的车型碰撞包";
            return;
        }
        _packSelector.TooltipText = _packSelector.GetItemText(_packSelector.Selected);
    }

    private void UpdatePresetSelectorTooltip()
    {
        if (_presetSelector.ItemCount == 0 || _presetSelector.Selected < 0)
        {
            _presetSelector.TooltipText = "";
            return;
        }
        _presetSelector.TooltipText = _presetSelector.GetItemText(_presetSelector.Selected);
    }

    private void LoadSelectedPreset()
    {
        var id = GetSelectedId(_presetSelector, "__blank__");
        VehicleRig rig;
        if (id == "__blank__")
        {
            rig = SensorRigDraft.CreateBlank($"{_role}-custom", "自定义传感器配置");
        }
        else
        {
            try
            {
                rig = VehicleRigHost.Load(id, _repoRoot);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                SetStatus($"载入模板失败：{ex.Message}", isError: true);
                return;
            }
        }
        _savedRigPath = null;
        _draft.Replace(rig, markDirty: true);
        SelectDefaultItem();
        SyncAllUi();
        Rebuild3DPreview();
        SetStatus($"已载入模板：{rig.Name}");
    }

    private void OpenRigDialog()
    {
        var rigsDir = Path.Combine(_repoRoot, VehicleRigHost.DefaultDirName);
        if (Directory.Exists(rigsDir))
        {
            _openDialog.CurrentDir = rigsDir;
        }
        _openDialog.PopupCentered(new Vector2I(820, 560));
    }

    private void OnOpenRigFileSelected(string path)
    {
        try
        {
            var rig = VehicleRigHost.Load(path, _repoRoot);
            _savedRigPath = Path.GetFullPath(path);
            _draft.Replace(rig, markDirty: false);
            _previewPackId = rig.CollisionPack ?? _previewPackId;
            SelectDefaultItem();
            SyncAllUi();
            RebuildVehicleVisuals();
            Rebuild3DPreview();
            SetStatus($"已打开：{Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException)
        {
            SetStatus($"打开 Rig 失败：{ex.Message}", isError: true);
        }
    }

    private void SaveRig()
    {
        if (!string.IsNullOrWhiteSpace(_savedRigPath))
        {
            SaveRigToPath(_savedRigPath!);
            return;
        }
        OpenSaveAsDialog();
    }

    private void OpenSaveAsDialog()
    {
        var rigsDir = Path.Combine(_repoRoot, VehicleRigHost.DefaultDirName);
        if (Directory.Exists(rigsDir))
        {
            _saveDialog.CurrentDir = rigsDir;
        }
        var safeId = VehicleRig.IsSafeId(_draft.Current.Id) ? _draft.Current.Id : $"{_role}-rig";
        _saveDialog.CurrentFile = $"{safeId}.json";
        _saveDialog.PopupCentered(new Vector2I(820, 560));
    }

    private void OnSaveRigFileSelected(string path)
    {
        SaveRigToPath(path);
    }

    private void SaveRigToPath(string path)
    {
        var errors = _draft.Validate().ToList();
        if (errors.Count > 0)
        {
            SetStatus($"校验失败：{errors[0]}", isError: true);
            return;
        }
        try
        {
            VehicleRigHost.Save(_draft.Current, path);
            _savedRigPath = Path.GetFullPath(path);
            _draft.MarkSaved();
            SetStatus($"已保存：{_savedRigPath}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            SetStatus($"保存失败：{ex.Message}", isError: true);
        }
    }

    private void ApplyToCurrentRole()
    {
        var errors = _draft.Validate().ToList();
        if (errors.Count > 0)
        {
            SetStatus($"校验失败，无法应用：{errors[0]}", isError: true);
            return;
        }
        // If already saved on disk and clean, apply that exact file; otherwise let Main persist to user://rigs/<id>.json.
        EmitApplyAndClose();
    }

    private void EmitApplyAndClose()
    {
        var appliedPath = _draft.IsDirty ? null : _savedRigPath;
        var appliedRig = _draft.Current;
        var appliedRole = _role;
        Active = false;
        _placementMode = false;
        _activeHandle = GizmoHandle.None;
        _studioCamera.Current = false;
        Visible = false;
        _uiLayer.Visible = false;
        Applied?.Invoke(new RigApplyEvent(appliedRole, appliedRig, appliedPath));
    }

    // ---------- sensor actions ----------

    private void AddDefaultSensor()
    {
        var id = _draft.AddSensor(new SensorChannel
        {
            Id = "ir_new",
            Label = "新红外",
            Type = SensorType.IrDistance,
            Forward = 0.08,
            Lateral = 0.0,
            Height = 0.06,
            Angle = 0.0,
            Range = 1.2,
            Fov = 0.45,
            Mode = "target",
            Min = 0,
            Max = 1.2,
            ActiveHigh = true,
        });
        _selectionKind = SelectionKind.Sensor;
        _selectedSensorId = id;
        SyncSensorList();
        RebuildPropertyEditor();
        RebuildHardwareAndLogicalEditors();
        SyncHistoryButtons();
        Rebuild3DPreview();
        SetStatus($"已新增传感器：{id}");
    }

    private void MirrorSelectedSensor()
    {
        if (_selectionKind != SelectionKind.Sensor || _selectedSensorId is null)
        {
            SetStatus("请先在列表中选择一个传感器再进行镜像复制", isError: true);
            return;
        }
        var mirrorId = _draft.MirrorSensor(_selectedSensorId);
        if (mirrorId is null)
        {
            return;
        }
        _selectedSensorId = mirrorId;
        SyncSensorList();
        RebuildPropertyEditor();
        RebuildHardwareAndLogicalEditors();
        SyncHistoryButtons();
        Rebuild3DPreview();
        SetStatus($"已左右镜像复制：{mirrorId}");
    }

    private void Undo()
    {
        if (IsCollisionMode)
        {
            if (_packDraft is null || !_packDraft.Undo()) return;
            EnsureValidPackSelection();
            _hullRenderCache.Clear();
            SyncAllUi();
            RebuildLivePack3D();
            Rebuild3DPreview();
            SetPackStatus("已撤销");
            return;
        }
        if (!_draft.Undo()) return;
        EnsureValidSelection();
        SyncAllUi();
        Rebuild3DPreview();
        SetStatus("已撤销");
    }

    private void Redo()
    {
        if (IsCollisionMode)
        {
            if (_packDraft is null || !_packDraft.Redo()) return;
            EnsureValidPackSelection();
            _hullRenderCache.Clear();
            SyncAllUi();
            RebuildLivePack3D();
            Rebuild3DPreview();
            SetPackStatus("已重做");
            return;
        }
        if (!_draft.Redo()) return;
        EnsureValidSelection();
        SyncAllUi();
        Rebuild3DPreview();
        SetStatus("已重做");
    }

    private void EnsureValidPackSelection()
    {
        if (_packDraft is null)
        {
            return;
        }
        if (_packSelectionKind == PackSelectionKind.Hull && (_selectedHullIndex < 0 || _selectedHullIndex >= _packDraft.Hulls.Count))
        {
            _selectedHullIndex = 0;
        }
        else if (_packSelectionKind == PackSelectionKind.Wheel
            && !_packDraft.Wheels.Any(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal)))
        {
            _selectedWheelName = _packDraft.Wheels.FirstOrDefault()?.Name ?? VehicleCollisionPackConstants.RequiredWheelNames[0];
        }
    }

    private void EnsureValidSelection()
    {
        if (_selectionKind == SelectionKind.Sensor && (_selectedSensorId is null || _draft.FindSensor(_selectedSensorId) is null))
        {
            SelectDefaultItem();
        }
    }

    private void SetPlacementMode(bool active)
    {
        _placementMode = active;
        _snapPreviewNode.Visible = false;
        _snapPreviewStem.Visible = false;
        UiTheme.StyleButton(_placeToggleBtn, UiButtonVariant.ToggleChip, UiTheme.AccentGreen, active: active, padX: 7, padY: 4);
        _placeToggleBtn.Text = active ? "点击车身放置" : "放置传感器";
        if (active)
        {
            SetStatus("移动鼠标至车体表面预览吸附点，左键点击放置（Esc 退出放置模式）");
        }
        LayoutUi(force: true);
    }

    // ---------- UI synchronization ----------

    private void SyncAllUi()
    {
        _syncingUi = true;
        try
        {
            var isCollision = IsCollisionMode;
            UiTheme.StyleButton(_modeRigBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: !isCollision, padX: 7, padY: 4);
            UiTheme.StyleButton(_modePackBtn, UiButtonVariant.ToggleChip, UiTheme.AccentAmber, active: isCollision, padX: 7, padY: 4);
            _placeToggleBtn.Visible = !isCollision;
            _rigInspectorBody.Visible = !isCollision;
            _packInspectorBody.Visible = isCollision;

            SelectById(_roleSelector, _role);
            SelectById(_displayModeSelector, _displayMode switch
            {
                ModelDisplayMode.Visual => "visual",
                ModelDisplayMode.Collision => "collision",
                _ => "overlay",
            });
            SelectById(_packSelector, isCollision ? (_loadedPackRef ?? _previewPackId) : _previewPackId);
            UpdatePackSelectorTooltip();
            UpdatePresetSelectorTooltip();
            _rigIdEdit.Text = _draft.Current.Id;
            _rigNameEdit.Text = _draft.Current.Name;
            _camEnableToggle.SetPressedNoSignal(_draft.Current.Camera?.Enabled == true);

            _packIdEdit.Text = _packDraft?.Manifest.Id ?? "";
            _packNameEdit.Text = _packDraft?.Manifest.Name ?? "";
            _packIdEdit.Editable = _packDraft is not null;
            _packNameEdit.Editable = _packDraft is not null;
            _packMirrorCheck.SetPressedNoSignal(_packMirrorSymmetry);
            _packResetSelBtn.Disabled = _packDraft is null;
            _packResetAllBtn.Disabled = _packDraft is null;
        }
        finally
        {
            _syncingUi = false;
        }
        SyncHistoryButtons();
        if (IsCollisionMode)
        {
            SyncPackInspector();
        }
        else
        {
            SyncSensorList();
            RebuildPropertyEditor();
            RebuildHardwareAndLogicalEditors();
        }
    }

    private void SyncHistoryButtons()
    {
        if (IsCollisionMode)
        {
            _undoBtn.Disabled = _packDraft is null || !_packDraft.CanUndo;
            _redoBtn.Disabled = _packDraft is null || !_packDraft.CanRedo;
        }
        else
        {
            _undoBtn.Disabled = !_draft.CanUndo;
            _redoBtn.Disabled = !_draft.CanRedo;
        }
    }

    private void SyncSensorList()
    {
        foreach (var child in _sensorListBox.GetChildren())
        {
            _sensorListBox.RemoveChild(child);
            child.QueueFree();
        }

        UiTheme.StyleButton(_camSelectBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue,
            active: _selectionKind == SelectionKind.Camera, padX: 8, padY: 4);
        _camEnableToggle.SetPressedNoSignal(_draft.Current.Camera?.Enabled == true);

        foreach (var ch in _draft.Current.Sensors)
        {
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 4);
            _sensorListBox.AddChild(row);

            var chId = ch.Id;
            var toggle = new CheckButton
            {
                ButtonPressed = !ch.Disabled,
                TooltipText = "启用/禁用通道",
                FocusMode = Control.FocusModeEnum.None,
            };
            toggle.Toggled += pressed =>
            {
                if (_syncingUi) return;
                _draft.SetSensorEnabled(chId, pressed);
                SyncHistoryButtons();
                Rebuild3DPreview();
            };
            row.AddChild(toggle);

            var isSel = _selectionKind == SelectionKind.Sensor && string.Equals(_selectedSensorId, chId, StringComparison.Ordinal);
            var selBtn = MakeButton($"{ch.Id}  [{ShortType(ch.Type)}]", UiButtonVariant.ToggleChip, SensorTypeColor(ch.Type), new Vector2(0, 26), active: isSel, padX: 6);
            selBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            selBtn.Alignment = HorizontalAlignment.Left;
            selBtn.ClipText = true;
            selBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            selBtn.TooltipText = $"{ch.Id} · {ch.Label} [{ShortType(ch.Type)}]";
            selBtn.Pressed += () =>
            {
                _selectionKind = SelectionKind.Sensor;
                _selectedSensorId = chId;
                SyncSensorList();
                RebuildPropertyEditor();
                RebuildHardwareAndLogicalEditors();
                Rebuild3DPreview();
            };
            row.AddChild(selBtn);

            var delBtn = MakeButton("×", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(26, 26));
            delBtn.TooltipText = $"删除 {chId}";
            delBtn.Pressed += () =>
            {
                _draft.RemoveSensor(chId);
                if (string.Equals(_selectedSensorId, chId, StringComparison.Ordinal))
                {
                    SelectDefaultItem();
                }
                SyncSensorList();
                RebuildPropertyEditor();
                RebuildHardwareAndLogicalEditors();
                SyncHistoryButtons();
                Rebuild3DPreview();
                SetStatus($"已删除传感器：{chId}");
            };
            row.AddChild(delBtn);
        }
    }

    private void RebuildPropertyEditor()
    {
        foreach (var child in _propsBox.GetChildren())
        {
            _propsBox.RemoveChild(child);
            child.QueueFree();
        }
        _propId = _propLabel = null;
        _propType = _propCamPreset = null;
        _propFwdMm = _propLatMm = _propHeightMm = _propYawDeg = _propPitchDeg = null;
        _propRange = _propFovDeg = _propNoise = _propCamWidth = _propCamHeight = null;
        _propHasHeight = _propActiveHigh = null;

        if (_selectionKind == SelectionKind.Camera)
        {
            var cam = _draft.Current.Camera ?? new VehicleRigCamera { Enabled = false, Preset = CameraPresets.MbriYolo8 };
            var spec = cam.ToCameraSpec();
            UiTheme.CreateLabel(_propsBox, "属性：主相机（5DoF）", 12, UiTheme.AccentBlue, UiTheme.SansSemiBold, clipText: false);
            var grid = MakePropGrid(_propsBox);

            AddGridLabel(grid, "预设");
            _propCamPreset = MakeOption(
                ("MBri YOLO8", CameraPresets.MbriYolo8),
                ("快机 15fps", CameraPresets.FastCam15),
                ("理想针孔", CameraPresets.IdealPinhole),
                ("自定义", CameraOptionPresetCustom));
            SelectById(_propCamPreset, cam.Preset);
            _propCamPreset.ItemSelected += _ => ApplyCameraPropsFromUi();
            grid.AddChild(_propCamPreset);

            _propFwdMm = AddPropSpin(grid, "前向", -300, 500, 1, "mm", SensorRigDraft.MetersToMm(spec.MountForward ?? 0.09), ApplyCameraPropsFromUi);
            _propLatMm = AddPropSpin(grid, "横向", -300, 300, 1, "mm", SensorRigDraft.MetersToMm(spec.MountLateral ?? 0.0), ApplyCameraPropsFromUi);
            _propHeightMm = AddPropSpin(grid, "离地高", 10, 500, 1, "mm", SensorRigDraft.MetersToMm(spec.MountHeight ?? 0.12), ApplyCameraPropsFromUi);
            _propYawDeg = AddPropSpin(grid, "偏航", -180, 180, 1, "°", SensorRigDraft.RadToDeg(spec.MountYaw ?? 0.0), ApplyCameraPropsFromUi);
            _propPitchDeg = AddPropSpin(grid, "俯仰", -90, 90, 1, "°", SensorRigDraft.RadToDeg(spec.MountPitch ?? 0.0), ApplyCameraPropsFromUi);
            _propFovDeg = AddPropSpin(grid, "水平 FOV", 11, 170, 1, "°", spec.FovDeg ?? 90.0, ApplyCameraPropsFromUi);
            _propRange = AddPropSpin(grid, "最大距离", 0.2, 10.0, 0.05, "m", spec.MaxRange ?? 2.6, ApplyCameraPropsFromUi);
            _propCamWidth = AddPropSpin(grid, "图像宽", 32, 4096, 16, "px", spec.FrameWidth ?? 320, ApplyCameraPropsFromUi);
            _propCamHeight = AddPropSpin(grid, "图像高", 32, 4096, 16, "px", spec.FrameHeight ?? 240, ApplyCameraPropsFromUi);
            return;
        }

        if (_selectedSensorId is null || _draft.FindSensor(_selectedSensorId) is not { } ch)
        {
            UiTheme.CreateNoteLabel(_propsBox, "请在列表或 3D 视图中选择传感器或主相机。", 11, UiTheme.TextMuted);
            return;
        }

        UiTheme.CreateLabel(_propsBox, $"属性：{ch.Id}", 12, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: false);
        var idRow = new HBoxContainer();
        idRow.AddThemeConstantOverride("separation", 4);
        _propsBox.AddChild(idRow);
        _propId = MakeLineEdit(ch.Id);
        _propId.Text = ch.Id;
        idRow.AddChild(_propId);
        var renameBtn = MakeButton("重命名", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(58, 28));
        renameBtn.Pressed += () =>
        {
            var result = _draft.RenameSensor(ch.Id, _propId.Text, updateLogicalRefs: true);
            if (!result.Ok)
            {
                SetStatus(result.Message, isError: true);
                return;
            }
            _selectedSensorId = _propId.Text.Trim();
            SyncSensorList();
            RebuildPropertyEditor();
            RebuildHardwareAndLogicalEditors();
            SyncHistoryButtons();
            if (!string.IsNullOrEmpty(result.Message))
            {
                SetStatus(result.Message);
            }
        };
        idRow.AddChild(renameBtn);

        var sGrid = MakePropGrid(_propsBox);
        AddGridLabel(sGrid, "标签");
        _propLabel = MakeLineEdit("显示名");
        _propLabel.Text = ch.Label ?? "";
        _propLabel.FocusExited += () => { if (!_syncingUi) ApplySensorPropsFromUi(); };
        _propLabel.TextSubmitted += _ => ApplySensorPropsFromUi();
        sGrid.AddChild(_propLabel);

        AddGridLabel(sGrid, "类型");
        _propType = MakeOption(
            ("灰度 gray", "gray"),
            ("地红外 ir_ground", "ir_ground"),
            ("边红外 ir_edge", "ir_edge"),
            ("测距 ir_distance", "ir_distance"),
            ("数字 digital", "digital"));
        SelectById(_propType, TypeToWire(ch.Type));
        _propType.ItemSelected += _ => ApplySensorPropsFromUi();
        sGrid.AddChild(_propType);

        _propFwdMm = AddPropSpin(sGrid, "前向", -500, 500, 1, "mm", SensorRigDraft.MetersToMm(ch.Forward), ApplySensorPropsFromUi);
        _propLatMm = AddPropSpin(sGrid, "横向", -500, 500, 1, "mm", SensorRigDraft.MetersToMm(ch.Lateral), ApplySensorPropsFromUi);

        AddGridLabel(sGrid, "离地高");
        var hRow = new HBoxContainer();
        hRow.AddThemeConstantOverride("separation", 4);
        _propHasHeight = new CheckButton { ButtonPressed = ch.Height is not null, TooltipText = "勾选启用 3D 高度；取消为 2D 平面兼容模式", FocusMode = Control.FocusModeEnum.None };
        _propHasHeight.Toggled += _ => ApplySensorPropsFromUi();
        hRow.AddChild(_propHasHeight);
        _propHeightMm = MakeSpin(-200, 500, 1, "mm", SensorRigDraft.MetersToMm(ch.Height ?? 50.0));
        _propHeightMm.Editable = ch.Height is not null;
        _propHeightMm.ValueChanged += _ => { if (!_syncingUi) ApplySensorPropsFromUi(); };
        hRow.AddChild(_propHeightMm);
        sGrid.AddChild(hRow);

        _propYawDeg = AddPropSpin(sGrid, "偏航", -180, 180, 1, "°", SensorRigDraft.RadToDeg(ch.Angle), ApplySensorPropsFromUi);
        _propRange = AddPropSpin(sGrid, "量程", 0, 4.0, 0.05, "m", ch.Range, ApplySensorPropsFromUi);
        _propFovDeg = AddPropSpin(sGrid, "半视场", 0, 90, 1, "°", SensorRigDraft.RadToDeg(ch.Fov), ApplySensorPropsFromUi);
        _propNoise = AddPropSpin(sGrid, "噪声", 0, 100, 0.01, "", ch.Noise ?? 0.0, ApplySensorPropsFromUi);

        AddGridLabel(sGrid, "高有效");
        _propActiveHigh = new CheckButton { Text = "activeHigh", ButtonPressed = ch.ActiveHigh, FocusMode = Control.FocusModeEnum.None };
        _propActiveHigh.Toggled += _ => ApplySensorPropsFromUi();
        sGrid.AddChild(_propActiveHigh);
    }

    private void SyncPropertyValues()
    {
        if (!TryGetSelectedPose(out var f, out var l, out var h, out var y, out var p, out _, out var showPitch))
        {
            return;
        }
        _syncingUi = true;
        try
        {
            if (_propFwdMm is not null) _propFwdMm.Value = Math.Round(SensorRigDraft.MetersToMm(f), 2);
            if (_propLatMm is not null) _propLatMm.Value = Math.Round(SensorRigDraft.MetersToMm(l), 2);
            if (_propHeightMm is not null) _propHeightMm.Value = Math.Round(SensorRigDraft.MetersToMm(h), 2);
            if (_propYawDeg is not null) _propYawDeg.Value = Math.Round(SensorRigDraft.RadToDeg(y), 2);
            if (showPitch && _propPitchDeg is not null) _propPitchDeg.Value = Math.Round(SensorRigDraft.RadToDeg(p), 2);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    // ---------- collision pack tweak logic & UI ----------

    private void LoadCollisionPackForRole(string role, bool forceReload)
    {
        var packRef = !string.IsNullOrWhiteSpace(_previewPackId)
            ? _previewPackId.Trim()
            : (_rolePackOverrides.TryGetValue(role, out var ov) && !string.IsNullOrWhiteSpace(ov)
                ? ov!.Trim()
                : (_scenario.Vehicles.TryGetValue(role, out var vp) ? vp?.CollisionPack?.Trim() : null));
        if (!forceReload && _packDraft is not null && string.Equals(_loadedPackRef, packRef, StringComparison.Ordinal))
        {
            return;
        }
        LoadCollisionPackByRef(packRef);
    }

    private void LoadCollisionPackByRef(string? packRef)
    {
        _hullRenderCache.Clear();
        _savedPackDir = null;
        if (string.IsNullOrWhiteSpace(packRef))
        {
            _packDraft = null;
            _loadedPackRef = null;
            return;
        }
        try
        {
            var pack = VehiclePackHost.TryLoadPack(packRef, _repoRoot);
            if (pack is null)
            {
                _packDraft = null;
                _loadedPackRef = null;
                return;
            }
            var hulls = pack.Hulls.Select(h => (h.Spec, h.Parsed)).ToList();
            _packDraft = new VehiclePackDraft(pack.Manifest, hulls, pack.ResolvedVisualGlbPath);
            _loadedPackRef = packRef.Trim();
            _previewPackId = _loadedPackRef;
            _savedPackDir = IsBuiltInPackDir(pack.DirectoryPath) ? null : pack.DirectoryPath;
            _packSelectionKind = PackSelectionKind.Hull;
            _selectedHullIndex = 0;
            _selectedWheelName = pack.Manifest.Wheels.FirstOrDefault()?.Name ?? VehicleCollisionPackConstants.RequiredWheelNames[0];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            GD.PrintErr($"[pack-tweak] 碰撞包加载失败 ({packRef}): {ex.Message}");
            _packDraft = null;
            _loadedPackRef = null;
            SetPackStatus($"碰撞包加载失败：{ex.Message}", isError: true);
        }
    }

    private bool IsBuiltInPackDir(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(_repoRoot) || string.IsNullOrWhiteSpace(dirPath))
        {
            return false;
        }
        var builtInRoot = Path.GetFullPath(Path.Combine(_repoRoot, "vehicles"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(dirPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return full.StartsWith(builtInRoot, StringComparison.OrdinalIgnoreCase);
    }

    private string BuildSafePackId(string rawId, bool forceCustomSuffix)
    {
        var chars = (rawId ?? "").Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray();
        var clean = new string(chars).Trim('.', '-', ' ');
        if (string.IsNullOrEmpty(clean) || clean == "." || clean == "..")
        {
            clean = $"{_role}-pack";
        }
        var builtInIds = VehiclePackHost.DiscoverBuiltInPacks(_repoRoot)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var needSuffix = (forceCustomSuffix || builtInIds.Contains(clean))
            && !clean.EndsWith("-custom", StringComparison.OrdinalIgnoreCase);
        if (needSuffix)
        {
            const string suffix = "-custom";
            if (clean.Length > 64 - suffix.Length)
            {
                clean = clean[..(64 - suffix.Length)].TrimEnd('.', '-');
            }
            clean += suffix;
        }
        else if (clean.Length > 64)
        {
            clean = clean[..64];
        }
        return clean;
    }

    private VehicleCollisionPackManifest BuildManifestForSave(bool forceCustomSuffix)
    {
        var draft = _packDraft!;
        var safeId = BuildSafePackId(draft.Manifest.Id, forceCustomSuffix);
        var name = string.IsNullOrWhiteSpace(draft.Manifest.Name) ? safeId : draft.Manifest.Name.Trim();
        return draft.Manifest with { Id = safeId, Name = name };
    }

    private void SyncPackInspector()
    {
        UpdateClearanceBanner();
        var hasDraft = _packDraft is not null;
        _packEmptyBox.Visible = !hasDraft;
        _packListScroll.Visible = hasDraft;
        _packSplitSep.Visible = hasDraft;
        _packPropsScroll.Visible = hasDraft;

        if (!hasDraft)
        {
            RebuildPackEmptyButtons();
            return;
        }
        SyncPackItemList();
        RebuildPackPropertyEditor();
    }

    private void RebuildPackEmptyButtons()
    {
        foreach (var child in _packEmptyButtonsBox.GetChildren())
        {
            _packEmptyButtonsBox.RemoveChild(child);
            child.QueueFree();
        }
        foreach (var pack in VehiclePackHost.DiscoverBuiltInPacks(_repoRoot))
        {
            var packId = pack.Id;
            var btn = MakeButton($"{pack.Name} ({pack.Id})", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 30), padX: 8);
            btn.Alignment = HorizontalAlignment.Left;
            btn.ClipText = true;
            btn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            btn.TooltipText = $"载入 {pack.Name} ({pack.Id})";
            btn.Pressed += () =>
            {
                LoadCollisionPackByRef(packId);
                RefreshPackOptions();
                SyncAllUi();
                RebuildVehicleVisuals();
                RebuildLivePack3D();
                Rebuild3DPreview();
                if (_packDraft is not null)
                {
                    SetPackStatus($"已载入内置包：{_packDraft.Manifest.Name}（保存时将输出为自定义副本）");
                }
            };
            _packEmptyButtonsBox.AddChild(btn);
        }
    }

    private void UpdateClearanceBanner()
    {
        if (_clearanceBanner is null || _clearanceLabel is null)
        {
            return;
        }
        if (_packDraft is null)
        {
            _clearanceLabel.Text = "尚未载入碰撞包";
            _clearanceLabel.AddThemeColorOverride("font_color", UiTheme.TextSecondary);
            _clearanceBanner.AddThemeStyleboxOverride("panel",
                UiTheme.MakeCardStyle(UiTheme.SurfaceBase, UiTheme.BorderSubtle, UiTheme.RadiusControl, 8, 5));
            _packSaveDirBtn.Disabled = true;
            _packApplyBtn.Disabled = true;
            return;
        }
        var sev = _packDraft.ClearanceSeverity;
        var accent = sev switch
        {
            PackClearanceSeverity.Error => UiTheme.AccentRed,
            PackClearanceSeverity.Warning => UiTheme.AccentAmber,
            _ => UiTheme.AccentGreen,
        };
        _clearanceLabel.Text = _packDraft.ClearanceText;
        _clearanceLabel.AddThemeColorOverride("font_color", accent);
        _clearanceBanner.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceBase, accent, UiTheme.RadiusControl, 8, 5));
        var blocked = sev == PackClearanceSeverity.Error;
        _packSaveDirBtn.Disabled = blocked;
        _packApplyBtn.Disabled = blocked;
    }

    private void SyncPackItemList()
    {
        foreach (var child in _packItemListBox.GetChildren())
        {
            _packItemListBox.RemoveChild(child);
            child.QueueFree();
        }
        if (_packDraft is null)
        {
            return;
        }

        UiTheme.CreateLabel(_packItemListBox, "碰撞凸块 (hulls)", 11, UiTheme.AccentBlue, UiTheme.SansSemiBold, clipText: true);
        for (var i = 0; i < _packDraft.Hulls.Count; i++)
        {
            var idx = i;
            var hs = _packDraft.Hulls[i];
            var isShovel = string.Equals(hs.Spec.Role, "shovel", StringComparison.OrdinalIgnoreCase);
            var roleTag = isShovel ? "铲" : "底盘";
            var dirtyTag = hs.Transform.IsIdentity ? "" : " *";
            var isSel = _packSelectionKind == PackSelectionKind.Hull && _selectedHullIndex == idx;
            var accent = isShovel ? UiTheme.AccentAmber : UiTheme.AccentBlue;
            var btn = MakeButton($"{hs.Spec.Name}  [{roleTag}]{dirtyTag}", UiButtonVariant.ToggleChip, accent, new Vector2(0, 26), active: isSel, padX: 6);
            btn.Alignment = HorizontalAlignment.Left;
            btn.ClipText = true;
            btn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            btn.TooltipText = $"{hs.Spec.Name} ({hs.Spec.File}) · {roleTag}";
            btn.Pressed += () =>
            {
                _packSelectionKind = PackSelectionKind.Hull;
                _selectedHullIndex = idx;
                SyncPackItemList();
                RebuildPackPropertyEditor();
                RebuildLivePack3D();
                Rebuild3DPreview();
            };
            _packItemListBox.AddChild(btn);
        }

        UiTheme.CreateLabel(_packItemListBox, "四轮 (wheels)", 11, UiTheme.AccentGreen, UiTheme.SansSemiBold, clipText: true);
        foreach (var w in _packDraft.Wheels)
        {
            var wName = w.Name;
            var isSel = _packSelectionKind == PackSelectionKind.Wheel && string.Equals(_selectedWheelName, wName, StringComparison.Ordinal);
            var zh = wName switch
            {
                "front_left" => "前左",
                "front_right" => "前右",
                "rear_left" => "后左",
                "rear_right" => "后右",
                _ => wName,
            };
            var btn = MakeButton($"{wName}  [{zh}]", UiButtonVariant.ToggleChip, UiTheme.AccentGreen, new Vector2(0, 26), active: isSel, padX: 6);
            btn.Alignment = HorizontalAlignment.Left;
            btn.ClipText = true;
            btn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            btn.TooltipText = $"{wName} ({zh})";
            btn.Pressed += () =>
            {
                _packSelectionKind = PackSelectionKind.Wheel;
                _selectedWheelName = wName;
                SyncPackItemList();
                RebuildPackPropertyEditor();
                RebuildLivePack3D();
                Rebuild3DPreview();
            };
            _packItemListBox.AddChild(btn);
        }

        UiTheme.CreateLabel(_packItemListBox, "车底配重 (ballast)", 11, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: true);
        var balSel = _packSelectionKind == PackSelectionKind.Ballast;
        var balBtn = MakeButton("配重块 (ballast)", UiButtonVariant.ToggleChip, UiTheme.AccentAmber, new Vector2(0, 26), active: balSel, padX: 6);
        balBtn.Alignment = HorizontalAlignment.Left;
        balBtn.ClipText = true;
        balBtn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        balBtn.Pressed += () =>
        {
            _packSelectionKind = PackSelectionKind.Ballast;
            SyncPackItemList();
            RebuildPackPropertyEditor();
            RebuildLivePack3D();
            Rebuild3DPreview();
        };
        _packItemListBox.AddChild(balBtn);
    }

    private void RebuildPackPropertyEditor()
    {
        foreach (var child in _packPropsBox.GetChildren())
        {
            _packPropsBox.RemoveChild(child);
            child.QueueFree();
        }
        _pHullDxMm = _pHullDyMm = _pHullDzMm = null;
        _pHullRxDeg = _pHullRyDeg = _pHullRzDeg = null;
        _pHullSx = _pHullSy = _pHullSz = null;
        _pHullRole = null;
        _pHullMassFrac = null;
        _pHullFrictionEnable = null;
        _pHullFricSlide = _pHullFricSpin = _pHullFricRoll = null;
        _pWheelXMm = _pWheelYMm = _pWheelZMm = _pWheelRadMm = _pWheelHalfWMm = _pWheelMassKg = null;
        _pBallastXMm = _pBallastYMm = _pBallastZMm = _pBallastHxMm = _pBallastHyMm = _pBallastHzMm = _pBallastMassKg = null;

        if (_packDraft is null)
        {
            return;
        }

        _syncingUi = true;
        try
        {
            if (_packSelectionKind == PackSelectionKind.Hull
                && _selectedHullIndex >= 0
                && _selectedHullIndex < _packDraft.Hulls.Count)
            {
                var hs = _packDraft.Hulls[_selectedHullIndex];
                var t = hs.Transform;
                UiTheme.CreateLabel(_packPropsBox, $"凸块：{hs.Spec.Name}", 12, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: true);
                var grid = MakePropGrid(_packPropsBox);
                _pHullDxMm = AddPropSpin(grid, "dx", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(t.Dx), ApplyHullPropsFromUi);
                _pHullDyMm = AddPropSpin(grid, "dy", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(t.Dy), ApplyHullPropsFromUi);
                _pHullDzMm = AddPropSpin(grid, "dz", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(t.Dz), ApplyHullPropsFromUi);
                _pHullRxDeg = AddPropSpin(grid, "rx", -180, 180, 0.5, "°", t.RxDeg, ApplyHullPropsFromUi);
                _pHullRyDeg = AddPropSpin(grid, "ry", -180, 180, 0.5, "°", t.RyDeg, ApplyHullPropsFromUi);
                _pHullRzDeg = AddPropSpin(grid, "rz", -180, 180, 0.5, "°", t.RzDeg, ApplyHullPropsFromUi);
                _pHullSx = AddPropSpin(grid, "sx", HullTransform.MinScale, HullTransform.MaxScale, 0.01, "", t.Sx, ApplyHullPropsFromUi);
                _pHullSy = AddPropSpin(grid, "sy", HullTransform.MinScale, HullTransform.MaxScale, 0.01, "", t.Sy, ApplyHullPropsFromUi);
                _pHullSz = AddPropSpin(grid, "sz", HullTransform.MinScale, HullTransform.MaxScale, 0.01, "", t.Sz, ApplyHullPropsFromUi);

                AddGridLabel(grid, "role");
                _pHullRole = MakeOption(("底盘 chassis", "chassis"), ("铲 shovel", "shovel"));
                SelectById(_pHullRole, string.Equals(hs.Spec.Role, "shovel", StringComparison.OrdinalIgnoreCase) ? "shovel" : "chassis");
                _pHullRole.ItemSelected += _ => ApplyHullPropsFromUi();
                grid.AddChild(_pHullRole);

                _pHullMassFrac = AddPropSpin(grid, "质量占比", 0.001, 100.0, 0.05, "", hs.Spec.MassFraction, ApplyHullPropsFromUi);

                var hasFric = hs.Spec.Friction is { Length: 3 };
                _pHullFrictionEnable = new CheckButton
                {
                    Text = "覆写摩擦 (slide / spin / roll)",
                    ButtonPressed = hasFric,
                    FocusMode = Control.FocusModeEnum.None,
                    ClipText = true,
                };
                _pHullFrictionEnable.Toggled += _ => ApplyHullPropsFromUi();
                _packPropsBox.AddChild(_pHullFrictionEnable);

                var fricGrid = MakePropGrid(_packPropsBox);
                _pHullFricSlide = AddPropSpin(fricGrid, "slide", 0.01, 10.0, 0.05, "", hasFric ? hs.Spec.Friction![0] : 0.6, ApplyHullPropsFromUi);
                _pHullFricSpin = AddPropSpin(fricGrid, "spin", 0.0, 10.0, 0.005, "", hasFric ? hs.Spec.Friction![1] : 0.005, ApplyHullPropsFromUi);
                _pHullFricRoll = AddPropSpin(fricGrid, "roll", 0.0, 10.0, 0.001, "", hasFric ? hs.Spec.Friction![2] : 0.001, ApplyHullPropsFromUi);
                _pHullFricSlide.Editable = hasFric;
                _pHullFricSpin.Editable = hasFric;
                _pHullFricRoll.Editable = hasFric;
                return;
            }

            if (_packSelectionKind == PackSelectionKind.Wheel
                && _packDraft.Wheels.FirstOrDefault(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal)) is { } ws)
            {
                UiTheme.CreateLabel(_packPropsBox, $"车轮：{ws.Name}", 12, UiTheme.AccentGreen, UiTheme.SansSemiBold, clipText: true);
                if (_packMirrorSymmetry && VehiclePackDraft.PairedWheelName(ws.Name) is { } pair)
                {
                    UiTheme.CreateNoteLabel(_packPropsBox, $"对称联动开启：同步更新 {pair}（Y 取反）", 10, UiTheme.AccentGreen);
                }
                var grid = MakePropGrid(_packPropsBox);
                _pWheelXMm = AddPropSpin(grid, "X 前向", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(ws.X), ApplyWheelPropsFromUi);
                _pWheelYMm = AddPropSpin(grid, "Y 横向", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(ws.Y), ApplyWheelPropsFromUi);
                _pWheelZMm = AddPropSpin(grid, "Z 轴高", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(ws.Z), ApplyWheelPropsFromUi);
                _pWheelRadMm = AddPropSpin(grid, "radius", 10, 120, 0.5, "mm", SensorRigDraft.MetersToMm(ws.Radius), ApplyWheelPropsFromUi);
                _pWheelHalfWMm = AddPropSpin(grid, "halfWidth", 4, 50, 0.5, "mm", SensorRigDraft.MetersToMm(ws.HalfWidth), ApplyWheelPropsFromUi);
                _pWheelMassKg = AddPropSpin(grid, "mass", 0.005, 0.5, 0.005, "kg", ws.Mass, ApplyWheelPropsFromUi);
                return;
            }

            if (_packSelectionKind == PackSelectionKind.Ballast)
            {
                var bal = _packDraft.Ballast;
                UiTheme.CreateLabel(_packPropsBox, "车底配重 (ballast)", 12, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: true);
                var grid = MakePropGrid(_packPropsBox);
                _pBallastXMm = AddPropSpin(grid, "X 前向", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(bal.X), ApplyBallastPropsFromUi);
                _pBallastYMm = AddPropSpin(grid, "Y 横向", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(bal.Y), ApplyBallastPropsFromUi);
                _pBallastZMm = AddPropSpin(grid, "Z 高度", -500, 500, 0.5, "mm", SensorRigDraft.MetersToMm(bal.Z), ApplyBallastPropsFromUi);
                _pBallastHxMm = AddPropSpin(grid, "hx 半长", 0.5, 300, 0.5, "mm", SensorRigDraft.MetersToMm(bal.HalfSize.Length > 0 ? bal.HalfSize[0] : 0.06), ApplyBallastPropsFromUi);
                _pBallastHyMm = AddPropSpin(grid, "hy 半宽", 0.5, 300, 0.5, "mm", SensorRigDraft.MetersToMm(bal.HalfSize.Length > 1 ? bal.HalfSize[1] : 0.08), ApplyBallastPropsFromUi);
                _pBallastHzMm = AddPropSpin(grid, "hz 半高", 0.5, 300, 0.5, "mm", SensorRigDraft.MetersToMm(bal.HalfSize.Length > 2 ? bal.HalfSize[2] : 0.0015), ApplyBallastPropsFromUi);
                _pBallastMassKg = AddPropSpin(grid, "mass", 0.0, 5.0, 0.05, "kg", bal.Mass, ApplyBallastPropsFromUi);
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void SyncPackPropertyValues()
    {
        if (_packDraft is null)
        {
            return;
        }
        _syncingUi = true;
        try
        {
            if (_packSelectionKind == PackSelectionKind.Hull && _selectedHullIndex >= 0 && _selectedHullIndex < _packDraft.Hulls.Count)
            {
                var t = _packDraft.Hulls[_selectedHullIndex].Transform;
                if (_pHullDxMm is not null) _pHullDxMm.Value = Math.Round(SensorRigDraft.MetersToMm(t.Dx), 2);
                if (_pHullDyMm is not null) _pHullDyMm.Value = Math.Round(SensorRigDraft.MetersToMm(t.Dy), 2);
                if (_pHullDzMm is not null) _pHullDzMm.Value = Math.Round(SensorRigDraft.MetersToMm(t.Dz), 2);
                if (_pHullRxDeg is not null) _pHullRxDeg.Value = Math.Round(t.RxDeg, 2);
                if (_pHullRyDeg is not null) _pHullRyDeg.Value = Math.Round(t.RyDeg, 2);
                if (_pHullRzDeg is not null) _pHullRzDeg.Value = Math.Round(t.RzDeg, 2);
                if (_pHullSx is not null) _pHullSx.Value = Math.Round(t.Sx, 3);
                if (_pHullSy is not null) _pHullSy.Value = Math.Round(t.Sy, 3);
                if (_pHullSz is not null) _pHullSz.Value = Math.Round(t.Sz, 3);
            }
            else if (_packSelectionKind == PackSelectionKind.Wheel
                && _packDraft.Wheels.FirstOrDefault(w => string.Equals(w.Name, _selectedWheelName, StringComparison.Ordinal)) is { } ws)
            {
                if (_pWheelXMm is not null) _pWheelXMm.Value = Math.Round(SensorRigDraft.MetersToMm(ws.X), 2);
                if (_pWheelYMm is not null) _pWheelYMm.Value = Math.Round(SensorRigDraft.MetersToMm(ws.Y), 2);
                if (_pWheelZMm is not null) _pWheelZMm.Value = Math.Round(SensorRigDraft.MetersToMm(ws.Z), 2);
            }
            else if (_packSelectionKind == PackSelectionKind.Ballast)
            {
                var bal = _packDraft.Ballast;
                if (_pBallastXMm is not null) _pBallastXMm.Value = Math.Round(SensorRigDraft.MetersToMm(bal.X), 2);
                if (_pBallastYMm is not null) _pBallastYMm.Value = Math.Round(SensorRigDraft.MetersToMm(bal.Y), 2);
                if (_pBallastZMm is not null) _pBallastZMm.Value = Math.Round(SensorRigDraft.MetersToMm(bal.Z), 2);
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void ApplyHullPropsFromUi()
    {
        if (_syncingUi || _packDraft is null || _packSelectionKind != PackSelectionKind.Hull
            || _selectedHullIndex < 0 || _selectedHullIndex >= _packDraft.Hulls.Count)
        {
            return;
        }
        var nextXform = new HullTransform(
            SensorRigDraft.MmToMeters(_pHullDxMm?.Value ?? 0.0),
            SensorRigDraft.MmToMeters(_pHullDyMm?.Value ?? 0.0),
            SensorRigDraft.MmToMeters(_pHullDzMm?.Value ?? 0.0),
            _pHullRxDeg?.Value ?? 0.0,
            _pHullRyDeg?.Value ?? 0.0,
            _pHullRzDeg?.Value ?? 0.0,
            _pHullSx?.Value ?? 1.0,
            _pHullSy?.Value ?? 1.0,
            _pHullSz?.Value ?? 1.0);
        var role = GetSelectedId(_pHullRole, "chassis");
        var massFrac = Math.Max(0.001, _pHullMassFrac?.Value ?? 1.0);
        var useFric = _pHullFrictionEnable?.ButtonPressed ?? false;
        if (_pHullFricSlide is not null) _pHullFricSlide.Editable = useFric;
        if (_pHullFricSpin is not null) _pHullFricSpin.Editable = useFric;
        if (_pHullFricRoll is not null) _pHullFricRoll.Editable = useFric;

        _packDraft.BeginGroup();
        _packDraft.SetHullTransform(_selectedHullIndex, nextXform);
        _packDraft.SetHullMeta(
            _selectedHullIndex,
            role: role,
            massFraction: massFrac,
            friction: useFric
                ? [Math.Max(0.01, _pHullFricSlide?.Value ?? 0.6), Math.Max(0.0, _pHullFricSpin?.Value ?? 0.005), Math.Max(0.0, _pHullFricRoll?.Value ?? 0.001)]
                : null,
            clearFriction: !useFric);
        _packDraft.EndGroup();
        SyncHistoryButtons();
        SyncPackItemList();
        UpdateClearanceBanner();
        RebuildLivePack3D();
        Rebuild3DPreview();
    }

    private void ApplyWheelPropsFromUi()
    {
        if (_syncingUi || _packDraft is null || _packSelectionKind != PackSelectionKind.Wheel)
        {
            return;
        }
        var updated = new WheelSpec
        {
            Name = _selectedWheelName,
            X = SensorRigDraft.MmToMeters(_pWheelXMm?.Value ?? 0.0),
            Y = SensorRigDraft.MmToMeters(_pWheelYMm?.Value ?? 0.0),
            Z = SensorRigDraft.MmToMeters(_pWheelZMm?.Value ?? 0.0),
            Radius = Math.Clamp(SensorRigDraft.MmToMeters(_pWheelRadMm?.Value ?? 32.5), 0.01, 0.12),
            HalfWidth = Math.Clamp(SensorRigDraft.MmToMeters(_pWheelHalfWMm?.Value ?? 14.5), 0.004, 0.05),
            Mass = Math.Clamp(_pWheelMassKg?.Value ?? 0.03, 0.005, 0.5),
        };
        _packDraft.SetWheel(_selectedWheelName, updated, mirrorPair: _packMirrorSymmetry);
        SyncHistoryButtons();
        UpdateClearanceBanner();
        RebuildLivePack3D();
        Rebuild3DPreview();
    }

    private void ApplyBallastPropsFromUi()
    {
        if (_syncingUi || _packDraft is null || _packSelectionKind != PackSelectionKind.Ballast)
        {
            return;
        }
        var updated = new BallastSpec
        {
            X = SensorRigDraft.MmToMeters(_pBallastXMm?.Value ?? 0.0),
            Y = SensorRigDraft.MmToMeters(_pBallastYMm?.Value ?? 0.0),
            Z = SensorRigDraft.MmToMeters(_pBallastZMm?.Value ?? 0.0),
            HalfSize =
            [
                Math.Max(0.0005, SensorRigDraft.MmToMeters(_pBallastHxMm?.Value ?? 60.0)),
                Math.Max(0.0005, SensorRigDraft.MmToMeters(_pBallastHyMm?.Value ?? 80.0)),
                Math.Max(0.0005, SensorRigDraft.MmToMeters(_pBallastHzMm?.Value ?? 1.5)),
            ],
            Mass = Math.Clamp(_pBallastMassKg?.Value ?? 0.9, 0.0, 5.0),
        };
        _packDraft.SetBallast(updated);
        SyncHistoryButtons();
        RebuildLivePack3D();
        Rebuild3DPreview();
    }

    private void ResetSelectedPackItem()
    {
        if (_packDraft is null)
        {
            return;
        }
        switch (_packSelectionKind)
        {
            case PackSelectionKind.Hull:
                _packDraft.ResetHullTransform(_selectedHullIndex);
                break;
            case PackSelectionKind.Wheel:
                _packDraft.ResetWheel(_selectedWheelName, mirrorPair: _packMirrorSymmetry);
                break;
            case PackSelectionKind.Ballast:
                _packDraft.ResetBallast();
                break;
        }
        _hullRenderCache.Clear();
        SyncAllUi();
        RebuildLivePack3D();
        Rebuild3DPreview();
        SetPackStatus("已重置当前选中项");
    }

    private void ResetAllPackItems()
    {
        if (_packDraft is null)
        {
            return;
        }
        _packDraft.ResetAll();
        _hullRenderCache.Clear();
        SyncAllUi();
        RebuildLivePack3D();
        Rebuild3DPreview();
        SetPackStatus("已全部还原至载入基线");
    }

    private void OpenSavePackDirDialog()
    {
        if (_packDraft is null || _packDraft.ClearanceSeverity == PackClearanceSeverity.Error)
        {
            return;
        }
        var defaultRoot = !string.IsNullOrWhiteSpace(_savedPackDir) && Directory.Exists(_savedPackDir)
            ? Path.GetDirectoryName(_savedPackDir) ?? _savedPackDir!
            : ProjectSettings.GlobalizePath("user://vehicles");
        Directory.CreateDirectory(defaultRoot);
        _savePackDirDialog.CurrentDir = defaultRoot;
        _savePackDirDialog.PopupCentered(new Vector2I(820, 560));
    }

    private void OnSavePackDirSelected(string dir)
    {
        if (_packDraft is null)
        {
            return;
        }
        if (_packDraft.ClearanceSeverity == PackClearanceSeverity.Error)
        {
            SetPackStatus(_packDraft.ClearanceText, isError: true);
            return;
        }
        var fullDir = Path.GetFullPath(dir);
        if (IsBuiltInPackDir(fullDir))
        {
            SetPackStatus("禁止覆盖仓库内置 vehicles/ 目录，请选择其他导出目录", isError: true);
            return;
        }
        try
        {
            var manifest = BuildManifestForSave(forceCustomSuffix: false);
            var saved = VehiclePackHost.BakeAndSavePack(
                fullDir,
                manifest,
                _packDraft.BakeHulls(),
                _packDraft.SourceVisualGlbAbsolutePath);
            _savedPackDir = saved.DirectoryPath;
            _loadedPackRef = saved.DirectoryPath;
            _previewPackId = saved.DirectoryPath;
            _packDraft.MarkSaved();
            RefreshPackOptions();
            SyncAllUi();
            SetPackStatus($"已导出碰撞包：{saved.DirectoryPath}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            SetPackStatus($"导出碰撞包失败：{ex.Message}", isError: true);
        }
    }

    private void ApplyCollisionPackToCurrentRole()
    {
        if (_packDraft is null)
        {
            return;
        }
        if (_packDraft.ClearanceSeverity == PackClearanceSeverity.Error)
        {
            SetPackStatus(_packDraft.ClearanceText, isError: true);
            return;
        }
        var manifest = BuildManifestForSave(forceCustomSuffix: true);
        var targetDir = Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("user://vehicles"), manifest.Id));
        if (IsBuiltInPackDir(targetDir))
        {
            SetPackStatus("拒绝写入内置 vehicles/ 目录", isError: true);
            return;
        }
        try
        {
            var saved = VehiclePackHost.BakeAndSavePack(
                targetDir,
                manifest,
                _packDraft.BakeHulls(),
                _packDraft.SourceVisualGlbAbsolutePath);
            _savedPackDir = saved.DirectoryPath;
            _loadedPackRef = saved.DirectoryPath;
            _rolePackOverrides[_role] = saved.DirectoryPath;
            _packDraft.MarkSaved();
            var appliedRole = _role;
            Active = false;
            _placementMode = false;
            _activeHandle = GizmoHandle.None;
            _studioCamera.Current = false;
            Visible = false;
            _uiLayer.Visible = false;
            CollisionPackApplied?.Invoke(new CollisionPackApplyEvent(appliedRole, saved.DirectoryPath, saved.Manifest.Id));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            SetPackStatus($"烘焙并应用碰撞包失败：{ex.Message}", isError: true);
        }
    }

    private void SetPackStatus(string message, bool isError = false)
    {
        if (_packStatusLabel is null) return;
        _packStatusLabel.Text = message;
        _packStatusLabel.AddThemeColorOverride("font_color", isError ? UiTheme.AccentRed : UiTheme.TextSecondary);
    }

    private void ApplySensorPropsFromUi()
    {
        if (_syncingUi || _selectionKind != SelectionKind.Sensor || _selectedSensorId is null)
        {
            return;
        }
        var ch = _draft.FindSensor(_selectedSensorId);
        if (ch is null)
        {
            return;
        }
        var nextType = WireToType(GetSelectedId(_propType, TypeToWire(ch.Type)));
        var hasHeight = _propHasHeight?.ButtonPressed ?? (ch.Height is not null);
        if (_propHeightMm is not null) _propHeightMm.Editable = hasHeight;

        var noise = _propNoise?.Value ?? 0.0;
        var next = ch with
        {
            Label = string.IsNullOrWhiteSpace(_propLabel?.Text) ? null : _propLabel!.Text.Trim(),
            Type = nextType,
            Forward = SensorRigDraft.MmToMeters(_propFwdMm?.Value ?? 0.0),
            Lateral = SensorRigDraft.MmToMeters(_propLatMm?.Value ?? 0.0),
            Height = hasHeight ? SensorRigDraft.MmToMeters(_propHeightMm?.Value ?? 0.0) : null,
            Angle = SensorRigDraft.NormAngle(SensorRigDraft.DegToRad(_propYawDeg?.Value ?? 0.0)),
            Range = _propRange?.Value ?? ch.Range,
            Fov = SensorRigDraft.DegToRad(_propFovDeg?.Value ?? 0.0),
            Noise = noise > 1e-9 ? noise : null,
            ActiveHigh = _propActiveHigh?.ButtonPressed ?? ch.ActiveHigh,
            Max = nextType == SensorType.Gray ? Math.Max(1.0, ch.Max == 1.2 || ch.Max == 1.0 ? 1000.0 : ch.Max)
                : nextType == SensorType.Digital ? 1.0
                : (ch.Max == 1000.0 ? 1.2 : Math.Max(ch.Min + 0.01, ch.Max)),
            Mode = nextType is SensorType.Gray or SensorType.IrGround ? "ground"
                : nextType == SensorType.IrEdge ? "edge"
                : (ch.Mode == "ground" ? "target" : ch.Mode),
        };
        _draft.UpdateSensor(ch.Id, next);
        SyncSensorList();
        SyncHistoryButtons();
        Rebuild3DPreview();
    }

    private void ApplyCameraPropsFromUi()
    {
        if (_syncingUi || _selectionKind != SelectionKind.Camera)
        {
            return;
        }
        var existing = _draft.Current.Camera ?? new VehicleRigCamera { Enabled = true, Preset = CameraPresets.MbriYolo8 };
        var next = existing with
        {
            Preset = GetSelectedId(_propCamPreset, CameraPresets.MbriYolo8),
            MountForward = SensorRigDraft.MmToMeters(_propFwdMm?.Value ?? 90.0),
            MountLateral = SensorRigDraft.MmToMeters(_propLatMm?.Value ?? 0.0),
            MountHeight = SensorRigDraft.MmToMeters(_propHeightMm?.Value ?? 120.0),
            MountYaw = SensorRigDraft.NormAngle(SensorRigDraft.DegToRad(_propYawDeg?.Value ?? 0.0)),
            MountPitch = Math.Clamp(SensorRigDraft.DegToRad(_propPitchDeg?.Value ?? 0.0), -Math.PI * 0.5, Math.PI * 0.5),
            FovDeg = _propFovDeg?.Value ?? 90.0,
            MaxRange = _propRange?.Value ?? 2.6,
            FrameWidth = (int)Math.Round(_propCamWidth?.Value ?? 320),
            FrameHeight = (int)Math.Round(_propCamHeight?.Value ?? 240),
        };
        _draft.SetCamera(next);
        SyncHistoryButtons();
        Rebuild3DPreview();
    }

    private void RebuildHardwareAndLogicalEditors()
    {
        if (_logicalJson is not null)
        {
            _logicalJson.Text = _draft.Current.Logical is null
                ? ""
                : JsonSerializer.Serialize(_draft.Current.Logical, new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true });
        }
        var hw = _selectionKind == SelectionKind.Camera
            ? _draft.Current.Camera?.Hardware
            : (_selectedSensorId is not null ? _draft.FindSensor(_selectedSensorId)?.Hardware : null);

        string ReadStr(string key) => hw is not null && hw.TryGetValue(key, out var e)
            ? (e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText())
            : "";

        if (_hwBus is not null) _hwBus.Text = ReadStr("bus");
        if (_hwPin is not null) _hwPin.Text = ReadStr("pin");
        if (_hwDevice is not null) _hwDevice.Text = ReadStr("device");
        if (_hwNote is not null) _hwNote.Text = ReadStr("note");
        if (_hwRawJson is not null)
        {
            _hwRawJson.Text = hw is null
                ? ""
                : JsonSerializer.Serialize(hw, new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true });
        }
    }

    private void ApplyLogicalJsonFromUi()
    {
        if (_logicalJson is null) return;
        var raw = _logicalJson.Text.Trim();
        if (raw.Length == 0)
        {
            foreach (var key in (_draft.Current.Logical?.Keys.ToList() ?? []))
            {
                _draft.SetLogical(key, null);
            }
            SyncHistoryButtons();
            SetStatus("已清空逻辑映射");
            return;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, LogicalSensorMap>>(raw, ProtocolJson.Options);
            if (parsed is null)
            {
                SetStatus("逻辑映射 JSON 解析为空", isError: true);
                return;
            }
            _draft.BeginGroup();
            foreach (var key in (_draft.Current.Logical?.Keys.ToList() ?? []))
            {
                if (!parsed.ContainsKey(key)) _draft.SetLogical(key, null);
            }
            foreach (var (alias, map) in parsed)
            {
                _draft.SetLogical(alias, map);
            }
            _draft.EndGroup();
            SyncHistoryButtons();
            SetStatus($"已更新 {parsed.Count} 条逻辑别名");
        }
        catch (JsonException ex)
        {
            SetStatus($"逻辑映射 JSON 无效：{ex.Message}", isError: true);
        }
    }

    private void ApplyHardwareFromUi()
    {
        Dictionary<string, JsonElement>? dict = null;
        var raw = _hwRawJson?.Text.Trim() ?? "";
        if (raw.Length > 0)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw, ProtocolJson.Options);
                dict = parsed is { Count: > 0 } ? parsed : null;
            }
            catch (JsonException ex)
            {
                SetStatus($"硬件透传 JSON 无效：{ex.Message}", isError: true);
                return;
            }
        }
        else
        {
            var built = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            void PutStr(string key, string? val)
            {
                if (!string.IsNullOrWhiteSpace(val))
                {
                    built[key] = JsonDocument.Parse(JsonSerializer.Serialize(val.Trim())).RootElement.Clone();
                }
            }
            PutStr("bus", _hwBus?.Text);
            if (!string.IsNullOrWhiteSpace(_hwPin?.Text))
            {
                var pinTxt = _hwPin!.Text.Trim();
                if (int.TryParse(pinTxt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pinNum))
                {
                    built["pin"] = JsonDocument.Parse(pinNum.ToString(CultureInfo.InvariantCulture)).RootElement.Clone();
                }
                else
                {
                    PutStr("pin", pinTxt);
                }
            }
            PutStr("device", _hwDevice?.Text);
            PutStr("note", _hwNote?.Text);
            dict = built.Count > 0 ? built : null;
        }

        if (_selectionKind == SelectionKind.Camera)
        {
            _draft.SetCameraHardware(dict);
        }
        else if (_selectedSensorId is not null)
        {
            _draft.SetSensorHardware(_selectedSensorId, dict);
        }
        SyncHistoryButtons();
        RebuildHardwareAndLogicalEditors();
        SetStatus("已保存硬件透传元数据");
    }

    private void SetStatus(string message, bool isError = false)
    {
        if (_statusLabel is null) return;
        _statusLabel.Text = message;
        _statusLabel.AddThemeColorOverride("font_color", isError ? UiTheme.AccentRed : UiTheme.TextSecondary);
    }

    private bool IsTextInputFocused()
        => GetViewport().GuiGetFocusOwner() is LineEdit or TextEdit;

    // ---------- control factories (MakeOption ID rule via SettingsOptionIds) ----------

    private static void AddTopBtn(Container parent, string text, Action onClick)
    {
        var btn = MakeButton(text, UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(0, 28), padX: 7);
        btn.Pressed += onClick;
        parent.AddChild(btn);
    }

    private static Button MakeButton(string text, UiButtonVariant variant, Color accent, Vector2 minSize, bool active = false, int padX = 8)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = minSize,
            FocusMode = Control.FocusModeEnum.None,
        };
        UiTheme.StyleButton(btn, variant, accent, active: active, padX: padX, padY: 4);
        return btn;
    }

    private static LineEdit MakeLineEdit(string placeholder) => new()
    {
        PlaceholderText = placeholder,
        CustomMinimumSize = new Vector2(0, 28),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
    };

    private static GridContainer MakePropGrid(Container parent)
    {
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 6);
        grid.AddThemeConstantOverride("v_separation", 4);
        parent.AddChild(grid);
        return grid;
    }

    private static void AddGridLabel(Container grid, string text)
        => UiTheme.CreateLabel(grid, text, 11, UiTheme.TextSecondary, minimumSize: new Vector2(58, 0), expandX: false, clipText: false);

    private SpinBox AddPropSpin(GridContainer grid, string label, double min, double max, double step, string suffix, double value, Action onChanged)
    {
        AddGridLabel(grid, label);
        var spin = MakeSpin(min, max, step, suffix, value);
        spin.ValueChanged += _ => { if (!_syncingUi) onChanged(); };
        grid.AddChild(spin);
        return spin;
    }

    private static SpinBox MakeSpin(double min, double max, double step, string suffix, double value) => new()
    {
        MinValue = min,
        MaxValue = max,
        Step = step,
        Value = Math.Clamp(value, min, max),
        Suffix = suffix,
        CustomMinimumSize = new Vector2(0, 26),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
    };

    private static OptionButton MakeOption(params (string Label, string Id)[] items)
    {
        var option = new OptionButton
        {
            CustomMinimumSize = new Vector2(0, 28),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.All,
            ClipText = true,
            FitToLongestItem = false,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        PopulateDynamicOption(option, items);
        return option;
    }

    private static OptionButton MakeDynamicOption(float minWidth, float minHeight = 28) => new()
    {
        CustomMinimumSize = new Vector2(minWidth, minHeight),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        FocusMode = Control.FocusModeEnum.All,
        ClipText = true,
        FitToLongestItem = false,
        TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
    };

    private static void PopulateDynamicOption(OptionButton option, IReadOnlyList<(string Label, string Id)> items)
    {
        option.Clear();
        var ids = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            option.AddItem(items[i].Label);
            ids[i] = items[i].Id;
        }
        option.SetMeta(SettingsOptionIds.MetaKey, ids);
    }

    private static string[] OptionIds(OptionButton? option)
        => option is not null && option.HasMeta(SettingsOptionIds.MetaKey)
            ? option.GetMeta(SettingsOptionIds.MetaKey).AsStringArray()
            : [];

    private static string GetSelectedId(OptionButton? option, string fallback)
        => SettingsOptionIds.IdAt(OptionIds(option), option?.Selected ?? 0, fallback);

    private static void SelectById(OptionButton? option, string? id)
        => option?.Select(SettingsOptionIds.IndexOf(OptionIds(option), id));

    private static string ShortType(SensorType type) => type switch
    {
        SensorType.Gray => "灰度",
        SensorType.IrGround => "地红",
        SensorType.IrEdge => "边红",
        SensorType.Digital => "数字",
        _ => "测距",
    };

    private static string TypeToWire(SensorType type) => type switch
    {
        SensorType.Gray => "gray",
        SensorType.IrGround => "ir_ground",
        SensorType.IrEdge => "ir_edge",
        SensorType.Digital => "digital",
        _ => "ir_distance",
    };

    private static SensorType WireToType(string wire) => wire switch
    {
        "gray" => SensorType.Gray,
        "ir_ground" => SensorType.IrGround,
        "ir_edge" => SensorType.IrEdge,
        "digital" => SensorType.Digital,
        _ => SensorType.IrDistance,
    };
}
