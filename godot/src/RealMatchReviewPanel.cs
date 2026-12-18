// 独立实车记录复盘面板: 只读展示历史巡台 CSV、real-match-v1 JSON 与灰度/铲下采样 CSV；
// 绝不驱动 MatchEngine、不写入模拟回放、不插值或外推未记录位姿。
// 视觉全面接入 UiTheme (深色精密赛控台)，打开期间由 Main 隐藏原比赛 HUD 并展示顶部复盘模式条。

using Godot;
using System.Globalization;
using System.Text;
using Sim.Protocol;
using Sim.Core;

namespace Sim.GodotShell;

/// <summary>Independent viewer of recorded real-world data; never drives the match.</summary>
public partial class RealMatchReviewPanel : Control
{
    private PanelContainer _dialog = null!;
    private PanelContainer _waveformDock = null!;
    private VBoxContainer _waveformBody = null!;
    private HBoxContainer _waveformGroupBar = null!;
    private HBoxContainer _waveformChannelBar = null!;
    private Label _waveformTimeLabel = null!;
    private Button _waveformScaleBtn = null!, _waveformCollapseBtn = null!;
    private SyncedWaveformPlot _waveformPlot = null!;
    private readonly Dictionary<string, Button> _waveformChannelButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Color> _waveformChannelColors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeWaveformChannels = new(StringComparer.Ordinal);
    private RealMatchWaveformDataset? _waveformDataset;
    private WaveformScaleMode _waveformScaleMode = WaveformScaleMode.NormalizedPerChannel;
    private bool _waveformCollapsed;
    private Label _status = null!, _step = null!, _stats = null!, _referenceDetail = null!;
    private TextEdit _details = null!, _log = null!;
    private HSlider _timeline = null!;
    private Button _play = null!;
    private Button _prevStateBtn = null!, _nextStateBtn = null!, _prevAlertBtn = null!, _nextAlertBtn = null!;
    private Button _showTrailBtn = null!, _showFutureBtn = null!, _showMarkersBtn = null!;
    private Button _recordTabBtn = null!, _sampleTabBtn = null!;
    private TabContainer _tabs = null!;
    private LineEdit _name = null!, _start = null!, _end = null!, _x = null!, _y = null!, _heading = null!;
    private CheckBox _stationary = null!;
    private ReviewChart _chart = null!;
    private ReviewMap _map = null!;
    private ArenaVisualizer _arena = null!;
    private Scenario _scenario = null!;
    private Label _poseStatus = null!;
    private FileDialog _picker = null!;
    private Action<string>? _selected;
    private ReviewRecording? _recording;
    private ReviewSeries? _series;
    private readonly List<ReviewReference> _references = [];
    private readonly List<int> _steps = [];
    private RealMatchKeyEvents _keyEvents = new([], []);
    private IReadOnlyList<ReviewPose> _poses = [];
    private bool _showTrajectory = true;
    private bool _showFuturePreview = true;
    private bool _showEventMarkers = true;
    private bool _trajectoryDirty = true;
    private int _index;
    private bool _sync, _playing;
    private double _elapsed;

    public bool IsOpen => Visible;
    public float DrawerWidth => _dialog is not null ? _dialog.Size.X : 430f;

    public override void _Ready()
    {
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        Theme = UiTheme.GetSharedTheme();
        Build();
        SyncRect();
    }

    public void SetUiScale(double value)
    {
        var scale = Mathf.Clamp((float)value, 0.8f, 1.4f);
        Scale = new Vector2(scale, scale);
        if (IsInsideTree()) SyncRect();
    }

    public void Open(Scenario scenario, ArenaVisualizer arena)
    {
        _scenario = scenario;
        _arena = arena;
        var field = scenario.Field;
        _map.FieldSize = field.FieldSize;
        _map.PlatformMinX = field.Platform.MinX;
        _map.PlatformMinY = field.Platform.MinY;
        _map.PlatformMaxX = field.Platform.MaxX;
        _map.PlatformMaxY = field.Platform.MaxY;
        _trajectoryDirty = true;
        UpdatePoses();
        _map.QueueRedraw();
        Visible = true;
        SyncRect();
    }

    /// <summary>Programmatic close entry (wired to the top review-mode banner button).</summary>
    public void RequestClose() => Close();

    /// <summary>QA/capture helper: loads a recording file via the exact user-import path.</summary>
    public void LoadRecordingForQa(string path) => LoadRecording(path);

    /// <summary>QA/capture helper: switches active review sub-tab (0=记录复盘, 1=采样与参考点).</summary>
    public void SelectSubTab(int index)
    {
        var clamped = Mathf.Clamp(index, 0, 1);
        _tabs.CurrentTab = clamped;
        UiTheme.StyleButton(_recordTabBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: clamped == 0, padX: 10, padY: 5);
        UiTheme.StyleButton(_sampleTabBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: clamped == 1, padX: 10, padY: 5);
        SyncRect();
    }

    /// <summary>QA/capture helper: advances to a specific event index (clamped).</summary>
    public void JumpToEventForQa(int index)
    {
        SetPlaying(false);
        SetStep(index);
    }

    /// <summary>QA/capture helper: collapses or expands the bottom waveform dock.</summary>
    public void SetWaveformCollapsedForQa(bool collapsed)
    {
        _waveformCollapsed = collapsed;
        ApplyWaveformCollapseState();
    }

    /// <summary>QA/capture helper: switches waveform Y-axis scaling mode.</summary>
    public void SetWaveformScaleModeForQa(WaveformScaleMode mode)
    {
        _waveformScaleMode = mode;
        SyncWaveformScaleButton();
        RefreshWaveformVisuals();
    }

    public override void _Process(double delta)
    {
        if (!Visible) return;
        SyncRect();
        if (!_playing || _recording is null) return;
        _elapsed += delta;
        while (_playing && _index < _recording.Events.Count - 1)
        {
            var delay = _recording.Events[_index + 1].Time - _recording.Events[_index].Time;
            if (_elapsed < delay) break;
            _elapsed -= delay;
            SetStep(_index + 1);
        }
        if (_index >= _recording.Events.Count - 1) SetPlaying(false);
    }

    public override void _Input(InputEvent e)
    {
        if (Visible && e is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } && !_picker.Visible)
        {
            Close();
            GetViewport().SetInputAsHandled();
        }
    }

    public event Action? Closed;
    private void Close()
    {
        SetPlaying(false);
        _waveformPlot?.CancelScrub();
        _arena?.ShowRealMatchTrajectory(null);
        _trajectoryDirty = true;
        Visible = false;
        Closed?.Invoke();
    }

    private void SyncRect()
    {
        var size = GetViewport().GetVisibleRect().Size;
        AnchorLeft = AnchorTop = AnchorRight = AnchorBottom = 0;
        Position = Vector2.Zero;
        Size = size;
        PivotOffset = Vector2.Zero;
        const float margin = 12f;
        var viewW = size.X / Scale.X;
        var viewH = size.Y / Scale.Y;
        var w = Math.Min(430f, viewW * 0.42f);
        var h = Math.Max(220f, viewH - margin * 2);
        _dialog.Position = new Vector2(viewW - w - margin, margin);
        _dialog.Size = new Vector2(w, h);

        if (_waveformDock is not null)
        {
            var dockW = viewW - w - margin * 3;
            var shouldShow = Visible && _tabs.CurrentTab == 0 && _recording is not null && dockW >= 320f;
            _waveformDock.Visible = shouldShow;
            if (shouldShow)
            {
                var dockH = _waveformCollapsed ? 40f : Math.Min(196f, Math.Max(156f, viewH * 0.275f));
                _waveformDock.Position = new Vector2(margin, Math.Max(margin, viewH - dockH - margin));
                _waveformDock.Size = new Vector2(dockW, dockH);
            }
        }
    }

    private void Build()
    {
        _dialog = new PanelContainer { MouseFilter = MouseFilterEnum.Stop };
        _dialog.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceModal, UiTheme.AccentAmber, UiTheme.RadiusModal, 14, 12, shadowSize: 16));
        AddChild(_dialog);

        var outer = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _dialog.AddChild(outer);

        var root = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        root.AddThemeConstantOverride("separation", 8);
        outer.AddChild(root);

        // 页头
        var header = Row(root, 8);
        var titleCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 1);
        header.AddChild(titleCol);
        UiTheme.CreateLabel(titleCol, "REAL MATCH REVIEW  ·  独立查看", 10, UiTheme.AccentAmber, UiTheme.MonoBold, clipText: false);
        UiTheme.CreateLabel(titleCol, "实车记录复盘", 18, UiTheme.TextPrimary, UiTheme.SansBold, clipText: false);
        var closeBtn = ActionButton(header, "×", UiButtonVariant.Ghost, UiTheme.TextSecondary, Close, new Vector2(34, 32));
        closeBtn.AddThemeFontSizeOverride("font_size", 15);
        closeBtn.TooltipText = "关闭复盘并恢复原比赛 (Esc)";

        // 状态条
        var statusCard = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        statusCard.AddThemeStyleboxOverride("panel",
            UiTheme.MakeBox(UiTheme.SurfaceInset, UiTheme.BorderSubtle, UiTheme.RadiusControl, 8, 6));
        root.AddChild(statusCard);
        _status = UiTheme.CreateNoteLabel(statusCard, "请选择实车记录或采样 CSV 文件（只读查看，不驱动仿真）。", 11, UiTheme.TextSecondary);

        // 自定义分段页签切换器
        var segRow = Row(root, 6);
        _recordTabBtn = ActionButton(segRow, "记录复盘", UiButtonVariant.ToggleChip, UiTheme.AccentBlue, () => SelectSubTab(0), new Vector2(0, 30), expand: true, active: true);
        _sampleTabBtn = ActionButton(segRow, "采样与参考点", UiButtonVariant.ToggleChip, UiTheme.AccentBlue, () => SelectSubTab(1), new Vector2(0, 30), expand: true, active: false);

        _tabs = new TabContainer
        {
            CustomMinimumSize = new Vector2(0, 320),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            TabsVisible = false,
        };
        root.AddChild(_tabs);

        // ---------- 页 1: 记录复盘 ----------
        var record = Page(_tabs, "记录复盘");

        var importCard = SectionCard(record, "导入数据", UiTheme.AccentBlue);
        var row = Row(importCard, 6);
        ActionButton(row, "导入记录…", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => Pick("导入小车日志或实车记录", false, ["*.log,*.jsonl,*.ndjson,*.csv,*.json ; 小车日志与实车记录"], LoadRecording), new Vector2(0, 30), expand: true);
        ActionButton(row, "打开独立日志…", UiButtonVariant.Ghost, UiTheme.AccentBlue,
            () => Pick("打开无时间戳日志", false, ["*.log,*.txt ; 纯文本日志"], LoadLog), new Vector2(0, 30), expand: true);

        var playbackCard = SectionCard(record, "时间轴与单步", UiTheme.AccentBlue);
        row = Row(playbackCard, 6);
        ActionButton(row, "‹ 上一条", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => { SetPlaying(false); StepDecision(-1); }, new Vector2(0, 30), expand: true);
        _play = ActionButton(row, "▶ 播放", UiButtonVariant.Primary, UiTheme.AccentBlue,
            () => SetPlaying(!_playing), new Vector2(0, 30), expand: true);
        ActionButton(row, "下一条 ›", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => { SetPlaying(false); StepDecision(1); }, new Vector2(0, 30), expand: true);
        var jumpRow = Row(playbackCard, 4);
        _prevStateBtn = ActionButton(jumpRow, "‹ 切状态", UiButtonVariant.Ghost, UiTheme.AccentAmber,
            () => { SetPlaying(false); JumpInList(_keyEvents.StateChangeIndices, -1, "无更早的状态切换事件"); }, new Vector2(0, 26), expand: true);
        _nextStateBtn = ActionButton(jumpRow, "切状态 ›", UiButtonVariant.Ghost, UiTheme.AccentAmber,
            () => { SetPlaying(false); JumpInList(_keyEvents.StateChangeIndices, 1, "无后续状态切换事件"); }, new Vector2(0, 26), expand: true);
        _prevAlertBtn = ActionButton(jumpRow, "‹ 警戒", UiButtonVariant.Ghost, UiTheme.AccentRed,
            () => { SetPlaying(false); JumpInList(_keyEvents.AlertIndices, -1, "无更早的警戒事件"); }, new Vector2(0, 26), expand: true);
        _nextAlertBtn = ActionButton(jumpRow, "警戒 ›", UiButtonVariant.Ghost, UiTheme.AccentRed,
            () => { SetPlaying(false); JumpInList(_keyEvents.AlertIndices, 1, "无后续警戒事件"); }, new Vector2(0, 26), expand: true);
        _step = UiTheme.CreateLabel(playbackCard, "未载入记录", 11, UiTheme.TextPrimary, UiTheme.MonoBold, clipText: false);
        _timeline = new HSlider
        {
            MinValue = 0,
            MaxValue = 1,
            Step = 1,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(100, 24),
            FocusMode = FocusModeEnum.None,
        };
        _timeline.ValueChanged += value => { if (!_sync) { SetPlaying(false); SetStep((int)value); } };
        playbackCard.AddChild(_timeline);

        var poseCard = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        poseCard.AddThemeStyleboxOverride("panel",
            UiTheme.MakeSideAccentCardStyle(UiTheme.AccentAmber, UiTheme.SurfaceRaised, UiTheme.RadiusCard, 10, 8));
        record.AddChild(poseCard);
        var poseBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        poseBox.AddThemeConstantOverride("separation", 5);
        poseCard.AddChild(poseBox);
        UiTheme.CreateLabel(poseBox, "3D 场地投影位姿与轨迹", 11, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: false);
        var trailToggleRow = Row(poseBox, 4);
        _showTrailBtn = ActionButton(trailToggleRow, "3D 轨迹", UiButtonVariant.ToggleChip, UiTheme.AccentBlue,
            () => ToggleTrailOption(ref _showTrajectory), new Vector2(0, 26), expand: true, active: _showTrajectory);
        _showFutureBtn = ActionButton(trailToggleRow, "后续预览", UiButtonVariant.ToggleChip, UiTheme.AccentBlue,
            () => ToggleTrailOption(ref _showFuturePreview), new Vector2(0, 26), expand: true, active: _showFuturePreview);
        _showMarkersBtn = ActionButton(trailToggleRow, "事件标记", UiButtonVariant.ToggleChip, UiTheme.AccentAmber,
            () => ToggleTrailOption(ref _showEventMarkers), new Vector2(0, 26), expand: true, active: _showEventMarkers);
        UiTheme.CreateNoteLabel(poseBox, "图例：蓝/红 已走轨迹 · 虚线 后续预览 · 绿 起点 · 黄 切状态 · 红 警戒", 10, UiTheme.TextMuted);
        _poseStatus = UiTheme.CreateNoteLabel(poseBox, "未记录位姿", 11, UiTheme.TextSecondary);
        UpdateJumpButtons();
        SyncTrailToggleStyles();

        var detailCard = SectionCard(record, "事件详情（▶ 当前 · [后续] 后续记录）", UiTheme.TextSecondary);
        _details = TextWell(detailCard, 172);

        var logCard = SectionCard(record, "原始日志文本（.log 导入自动同步显示；独立日志不对齐时间轴）", UiTheme.TextSecondary);
        _log = TextWell(logCard, 112);

        // ---------- 页 2: 采样与参考点 ----------
        var sample = Page(_tabs, "采样与参考点");

        var sampleFileCard = SectionCard(sample, "采样与参考点文件", UiTheme.AccentBlue);
        row = Row(sampleFileCard, 6);
        ActionButton(row, "导入采样 CSV…", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => Pick("导入采样 CSV", false, ["*.csv ; 采样 CSV"], LoadSeries), new Vector2(0, 30), expand: true);
        ActionButton(row, "打开参考点…", UiButtonVariant.Ghost, UiTheme.AccentBlue,
            () => Pick("打开参考点", false, ["*.json ; 参考点 JSON"], LoadReferences), new Vector2(0, 30), expand: true);
        row = Row(sampleFileCard, 6);
        ActionButton(row, "保存参考点…", UiButtonVariant.Primary, UiTheme.AccentGreen,
            () => Pick("保存参考点", true, ["*.json ; 参考点 JSON"], SaveReferences), new Vector2(0, 30), expand: true);
        UiTheme.CreateNoteLabel(sampleFileCard, "按原列名展示；两版左右通道映射待核实。曲线横轴为相对时间，按行降采样，缺失处断开。", 11, UiTheme.TextSecondary);

        var chartCard = SectionCard(sample, "通道采样曲线与统计", UiTheme.AccentBlue);
        _chart = new ReviewChart { CustomMinimumSize = new Vector2(260, 196), SizeFlagsHorizontal = SizeFlags.ExpandFill };
        chartCard.AddChild(_chart);
        _stats = UiTheme.CreateNoteLabel(chartCard, "未载入采样", 11, UiTheme.TextSecondary, font: UiTheme.MonoRegular);

        var refFormCard = SectionCard(sample, "建立静止区间参考点", UiTheme.AccentAmber);
        row = Row(refFormCard, 6);
        _start = Field(row, "起始行", "0");
        _end = Field(row, "结束行", "0");
        _stationary = new CheckBox { Text = "确认所选区间小车静止", FocusMode = FocusModeEnum.None };
        refFormCard.AddChild(_stationary);
        row = Row(refFormCard, 6);
        _name = Field(row, "点名", "");
        _x = Field(row, "X (m)", "");
        row = Row(refFormCard, 6);
        _y = Field(row, "Y (m)", "");
        _heading = Field(row, "航向(rad)", "");
        ActionButton(refFormCard, "建立参考点", UiButtonVariant.Primary, UiTheme.AccentBlue, AddReference, new Vector2(0, 32), expand: true);

        var mapCard = SectionCard(sample, "场地参考地图（原点左下角 · 无真实轨迹）", UiTheme.AccentBlue);
        _map = new ReviewMap { CustomMinimumSize = new Vector2(260, 270), SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _map.Selected += ShowReference;
        mapCard.AddChild(_map);
        var refDetailBox = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        refDetailBox.AddThemeStyleboxOverride("panel",
            UiTheme.MakeBox(UiTheme.SurfaceInset, UiTheme.BorderSubtle, UiTheme.RadiusControl, 8, 6));
        mapCard.AddChild(refDetailBox);
        _referenceDetail = UiTheme.CreateNoteLabel(refDetailBox, "尚未选择参考点（点击地图上的标注点查看详情）", 11, UiTheme.TextSecondary, font: UiTheme.MonoRegular);

        _picker = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true };
        AddChild(_picker);
        _picker.FileSelected += path => _selected?.Invoke(path);
        BuildWaveformDock();
        SelectSubTab(0);
    }

    private void BuildWaveformDock()
    {
        _waveformDock = new PanelContainer
        {
            Name = "RealMatchWaveformDock",
            MouseFilter = MouseFilterEnum.Stop,
            Visible = false,
        };
        _waveformDock.AddThemeStyleboxOverride("panel",
            UiTheme.MakeCardStyle(UiTheme.SurfaceModal, UiTheme.AccentBlue, UiTheme.RadiusCard, 10, 7, shadowSize: 12));
        AddChild(_waveformDock);

        var root = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        root.AddThemeConstantOverride("separation", 5);
        _waveformDock.AddChild(root);

        var topBar = Row(root, 6);
        UiTheme.CreateLabel(topBar, "多通道波形", 11, UiTheme.AccentBlue, UiTheme.SansSemiBold, expandX: false, clipText: false);
        _waveformTimeLabel = UiTheme.CreateLabel(topBar, "t = 0.000 s", 11, UiTheme.TextPrimary, UiTheme.MonoBold, expandX: false, clipText: false);
        _waveformScaleBtn = ActionButton(topBar, "纵轴: 独立归一化", UiButtonVariant.ToggleChip, UiTheme.AccentBlue,
            ToggleWaveformScaleMode, new Vector2(0, 24), active: true);
        _waveformScaleBtn.AddThemeFontSizeOverride("font_size", 11);
        _waveformScaleBtn.TooltipText = "在“独立归一化 (0–100%，异量纲同屏)”与“共享原值纵轴（同量纲比幅值）”间切换";

        topBar.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _waveformGroupBar = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _waveformGroupBar.AddThemeConstantOverride("separation", 4);
        topBar.AddChild(_waveformGroupBar);

        _waveformCollapseBtn = ActionButton(topBar, "收起 ▾", UiButtonVariant.Ghost, UiTheme.TextSecondary,
            () => { _waveformCollapsed = !_waveformCollapsed; ApplyWaveformCollapseState(); }, new Vector2(62, 24));
        _waveformCollapseBtn.AddThemeFontSizeOverride("font_size", 11);

        _waveformBody = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _waveformBody.AddThemeConstantOverride("separation", 4);
        root.AddChild(_waveformBody);

        var chipScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0, 26),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _waveformBody.AddChild(chipScroll);

        _waveformChannelBar = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _waveformChannelBar.AddThemeConstantOverride("separation", 4);
        chipScroll.AddChild(_waveformChannelBar);

        _waveformPlot = new SyncedWaveformPlot
        {
            CustomMinimumSize = new Vector2(200, 102),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop,
        };
        _waveformPlot.SeekFractionRequested += OnWaveformSeekFraction;
        _waveformBody.AddChild(_waveformPlot);

        SyncWaveformScaleButton();
        ApplyWaveformCollapseState();
    }

    private static VBoxContainer Page(TabContainer tabs, string title)
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        tabs.AddChild(scroll);
        tabs.SetTabTitle(tabs.GetTabCount() - 1, title);
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(box);
        return box;
    }

    private static VBoxContainer SectionCard(Container parent, string title, Color accent)
    {
        var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel",
            UiTheme.MakeBox(UiTheme.SurfaceRaised, UiTheme.BorderSubtle, UiTheme.RadiusCard, 10, 8));
        parent.AddChild(card);

        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 6);
        card.AddChild(box);
        UiTheme.CreateLabel(box, title, 11, accent, UiTheme.SansSemiBold, clipText: false);
        return box;
    }

    private static HBoxContainer Row(Container parent, int separation = 6)
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", separation);
        parent.AddChild(row);
        return row;
    }

    private static Button ActionButton(
        Container parent,
        string text,
        UiButtonVariant variant,
        Color accent,
        Action action,
        Vector2 minimumSize,
        bool expand = false,
        bool active = false)
    {
        var b = new Button
        {
            Text = text,
            CustomMinimumSize = minimumSize,
            SizeFlagsHorizontal = expand ? SizeFlags.ExpandFill : SizeFlags.ShrinkBegin,
            FocusMode = FocusModeEnum.None,
        };
        UiTheme.StyleButton(b, variant, accent, active, padX: 8, padY: 4);
        b.Pressed += action;
        parent.AddChild(b);
        return b;
    }

    private static TextEdit TextWell(Container parent, float height)
    {
        var t = new TextEdit
        {
            Editable = false,
            CustomMinimumSize = new Vector2(220, height),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            WrapMode = TextEdit.LineWrappingMode.Boundary,
        };
        t.AddThemeFontOverride("font", UiTheme.MonoRegular);
        t.AddThemeFontSizeOverride("font_size", 11);
        t.AddThemeColorOverride("font_readonly_color", new Color(0.85f, 0.90f, 0.96f));
        parent.AddChild(t);
        return t;
    }

    private static LineEdit Field(Container parent, string label, string value)
    {
        UiTheme.CreateLabel(parent, label, 11, UiTheme.TextSecondary, UiTheme.SansRegular, expandX: false, clipText: false);
        var field = new LineEdit
        {
            Text = value,
            CustomMinimumSize = new Vector2(64, 30),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        parent.AddChild(field);
        return field;
    }

    private void Pick(string title, bool save, string[] filters, Action<string> action)
    {
        _selected = action;
        _picker.FileMode = save ? FileDialog.FileModeEnum.SaveFile : FileDialog.FileModeEnum.OpenFile;
        _picker.Title = title;
        _picker.Filters = filters;
        _picker.PopupCentered(new Vector2I(800, 550));
    }

    private void SetStatus(string text, Color color)
    {
        _status.Text = text;
        _status.AddThemeColorOverride("font_color", color);
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            SetStatus("操作失败：" + error.Message, UiTheme.AccentRed);
            GD.PrintErr("[real-review] " + error);
        }
    }

    private void LoadRecording(string path) => Run(() =>
    {
        var recording = RealMatchReviewData.LoadRecording(path);
        var poses = RealMatchReviewData.ExtractPoses(recording);
        var keyEvents = RealMatchTrajectoryProjection.ExtractKeyEvents(recording);
        var waveform = RealMatchWaveformModel.Build(recording, keyEvents);
        _recording = recording;
        _poses = poses;
        _keyEvents = keyEvents;
        _waveformDataset = waveform;
        _steps.Clear();

        var decisionIndices = new List<int>();
        for (var i = 0; i < recording.Events.Count; i++)
        {
            if (recording.Events[i].Type == "decision") decisionIndices.Add(i);
        }
        if (recording.Format == RealMatchReviewData.FormatRealMatchV1 && decisionIndices.Count >= 2)
        {
            _steps.AddRange(decisionIndices);
        }
        else
        {
            _steps.AddRange(waveform.NavigableEventIndices);
        }

        _timeline.MaxValue = Math.Max(1, recording.Events.Count - 1);
        SetPlaying(false);
        _trajectoryDirty = true;
        RebuildWaveformControls();
        UpdateJumpButtons();
        SetStep(_steps[0]);
        SyncRect();

        var isDirectTextLog = recording.Format is RealMatchReviewData.FormatRobotLog or RealMatchReviewData.FormatRobotJsonl;
        if (isDirectTextLog)
        {
            _log.Text = File.ReadAllText(path);
        }
        else
        {
            _log.Text = "无已打开的独立日志。";
            var logPath = Path.ChangeExtension(path, ".log");
            if (File.Exists(logPath)) _log.Text = File.ReadAllText(logPath);
        }

        var usPoses = poses.Count(p => p.Role == RoleNames.Us);
        var themPoses = poses.Count(p => p.Role == RoleNames.Them);
        var posePart = poses.Count > 0
            ? $"位姿 {poses.Count} 点（我方 {usPoses} / 对手 {themPoses}）"
            : "无位姿记录";
        SetStatus($"已载入 {Path.GetFileName(path)} · {recording.Format} · {_steps.Count} 步 · {posePart}", UiTheme.AccentGreen);
    });

    private void ToggleTrailOption(ref bool field)
    {
        field = !field;
        SyncTrailToggleStyles();
        _trajectoryDirty = true;
        UpdatePoses();
    }

    private void SyncTrailToggleStyles()
    {
        if (_showTrailBtn is null) return;
        UiTheme.StyleButton(_showTrailBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: _showTrajectory, padX: 8, padY: 4);
        UiTheme.StyleButton(_showFutureBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: _showTrajectory && _showFuturePreview, padX: 8, padY: 4);
        UiTheme.StyleButton(_showMarkersBtn, UiButtonVariant.ToggleChip, UiTheme.AccentAmber, active: _showTrajectory && _showEventMarkers, padX: 8, padY: 4);
        _showFutureBtn.Disabled = !_showTrajectory;
        _showMarkersBtn.Disabled = !_showTrajectory;
    }

    private void UpdateJumpButtons()
    {
        if (_prevStateBtn is null) return;
        var hasState = _keyEvents.StateChangeIndices.Count > 0;
        var hasAlert = _keyEvents.AlertIndices.Count > 0;
        _prevStateBtn.Disabled = !hasState;
        _nextStateBtn.Disabled = !hasState;
        _prevAlertBtn.Disabled = !hasAlert;
        _nextAlertBtn.Disabled = !hasAlert;
        _prevStateBtn.TooltipText = hasState ? $"跳到上一处状态切换（共 {_keyEvents.StateChangeIndices.Count} 处）" : "当前记录无状态切换事件";
        _nextStateBtn.TooltipText = hasState ? $"跳到下一处状态切换（共 {_keyEvents.StateChangeIndices.Count} 处）" : "当前记录无状态切换事件";
        _prevAlertBtn.TooltipText = hasAlert ? $"跳到上一处警戒事件（共 {_keyEvents.AlertIndices.Count} 处）" : "当前记录无警戒事件";
        _nextAlertBtn.TooltipText = hasAlert ? $"跳到下一处警戒事件（共 {_keyEvents.AlertIndices.Count} 处）" : "当前记录无警戒事件";
    }

    private void JumpInList(IReadOnlyList<int> indices, int direction, string emptyNotice)
    {
        if (_recording is null || indices.Count == 0)
        {
            SetStatus(emptyNotice, UiTheme.AccentAmber);
            return;
        }
        int? target = direction < 0
            ? indices.Where(i => i < _index).Select(i => (int?)i).LastOrDefault()
            : indices.Where(i => i > _index).Select(i => (int?)i).FirstOrDefault();
        if (target is null)
        {
            SetStatus(emptyNotice, UiTheme.AccentAmber);
            return;
        }
        SetStep(target.Value);
    }

    private void LoadLog(string path) => Run(() =>
    {
        _log.Text = File.ReadAllText(path);
        SetStatus("已打开独立日志：" + Path.GetFileName(path), UiTheme.AccentGreen);
    });

    private void SetPlaying(bool value)
    {
        _playing = value && _recording is not null && _index < _recording.Events.Count - 1;
        _elapsed = 0;
        if (_play is not null) _play.Text = _playing ? "❚❚ 暂停" : "▶ 播放";
    }

    private void StepDecision(int direction)
    {
        if (_recording is null) return;
        var target = direction < 0
            ? _steps.LastOrDefault(i => i < _index, 0)
            : _steps.FirstOrDefault(i => i > _index, _recording.Events.Count - 1);
        SetStep(target);
    }

    private void SetStep(int index)
    {
        if (_recording is null || _steps.Count == 0) return;
        _index = Math.Clamp(index, 0, _recording.Events.Count - 1);
        _sync = true;
        _timeline.Value = _index;
        _sync = false;
        var start = _steps.LastOrDefault(i => i <= _index, 0);
        var end = _steps.FirstOrDefault(i => i > _index, _recording.Events.Count);
        _step.Text = $"事件 {_index + 1} / {_recording.Events.Count}  ·  {_recording.Events[_index].Time:0.###} s";
        var b = new StringBuilder();
        if (_recording.Format == RealMatchReviewData.FormatPatrolCsv) b.AppendLine("FSM：未记录   视觉：未记录   左右电机：未记录");
        // 先展示当前选中事件（置顶可见），再附上同时间戳伴随位姿与后续同组记录。
        void AppendEvent(int idx, string prefix)
        {
            var ev = _recording.Events[idx];
            b.AppendLine($"{prefix}[{idx}] {ev.Time:0.###} s · {ev.Type}");
            foreach (var item in ev.Values) b.AppendLine($"  {item.Key}: {item.Value ?? "未记录"}");
        }
        AppendEvent(_index, "▶ ");
        var companionStart = start;
        while (companionStart > 0
            && _recording.Events[companionStart - 1].Type == "pose"
            && Math.Abs(_recording.Events[companionStart - 1].Time - _recording.Events[_index].Time) <= 1e-12)
        {
            companionStart--;
        }
        for (var i = companionStart; i < _index; i++)
        {
            var prefix = _recording.Events[i].Type == "pose"
                && Math.Abs(_recording.Events[i].Time - _recording.Events[_index].Time) <= 1e-12
                ? "  [同刻位姿] "
                : "  ";
            AppendEvent(i, prefix);
        }
        for (var i = _index + 1; i < end; i++)
        {
            AppendEvent(i, "  [后续] ");
        }
        b.AppendLine("未提供的字段保持未记录，不从模拟器补值。");
        _details.Text = b.ToString();
        _trajectoryDirty = true;
        UpdatePoses();
        RefreshWaveformCursor();
    }

    private void ToggleWaveformScaleMode()
    {
        _waveformScaleMode = _waveformScaleMode == WaveformScaleMode.NormalizedPerChannel
            ? WaveformScaleMode.SharedRaw
            : WaveformScaleMode.NormalizedPerChannel;
        SyncWaveformScaleButton();
        RefreshWaveformVisuals();
    }

    private void SyncWaveformScaleButton()
    {
        if (_waveformScaleBtn is null) return;
        var isNorm = _waveformScaleMode == WaveformScaleMode.NormalizedPerChannel;
        _waveformScaleBtn.Text = isNorm ? "纵轴: 独立归一化" : "纵轴: 共享原值";
        UiTheme.StyleButton(_waveformScaleBtn, UiButtonVariant.ToggleChip,
            isNorm ? UiTheme.AccentBlue : UiTheme.AccentAmber, active: true, padX: 8, padY: 3);
    }

    private void ApplyWaveformCollapseState()
    {
        if (_waveformBody is null || _waveformCollapseBtn is null) return;
        _waveformBody.Visible = !_waveformCollapsed;
        _waveformCollapseBtn.Text = _waveformCollapsed ? "展开 ▴" : "收起 ▾";
        if (_waveformCollapsed) _waveformPlot?.CancelScrub();
        SyncRect();
    }

    private void RebuildWaveformControls()
    {
        foreach (var child in _waveformGroupBar.GetChildren()) child.QueueFree();
        foreach (var child in _waveformChannelBar.GetChildren()) child.QueueFree();
        _waveformChannelButtons.Clear();
        _waveformChannelColors.Clear();
        _activeWaveformChannels.Clear();

        if (_waveformDataset is null || !_waveformDataset.HasChannels)
        {
            _waveformPlot.Configure(null, [], _waveformScaleMode);
            RefreshWaveformCursor();
            return;
        }

        foreach (var name in _waveformDataset.DefaultChannelNames) _activeWaveformChannels.Add(name);

        // 动态分组快选按钮（只显示当前记录确实包含通道的分组）
        var recommendBtn = MakeCompactDockButton("推荐", UiButtonVariant.Ghost, UiTheme.AccentBlue, () =>
        {
            _activeWaveformChannels.Clear();
            foreach (var name in _waveformDataset.DefaultChannelNames) _activeWaveformChannels.Add(name);
            RefreshWaveformVisuals();
        });
        recommendBtn.TooltipText = "恢复默认精选核心通道（最多 4 条）";
        _waveformGroupBar.AddChild(recommendBtn);

        foreach (var group in new[] { WaveformChannelGroup.Gray, WaveformChannelGroup.Motor, WaveformChannelGroup.Vision, WaveformChannelGroup.Shovel, WaveformChannelGroup.Pose, WaveformChannelGroup.Other })
        {
            var members = _waveformDataset.Channels.Where(c => c.Group == group).ToList();
            if (members.Count == 0) continue;
            var g = group;
            var btn = MakeCompactDockButton(RealMatchWaveformModel.GroupDisplayName(g), UiButtonVariant.Ghost, UiTheme.TextSecondary, () =>
            {
                _activeWaveformChannels.Clear();
                foreach (var c in members.Take(6)) _activeWaveformChannels.Add(c.Name);
                RefreshWaveformVisuals();
            });
            btn.TooltipText = $"快速切换至 {RealMatchWaveformModel.GroupDisplayName(g)} 分组（共 {members.Count} 通道，最多同时选中 6 条）";
            _waveformGroupBar.AddChild(btn);
        }

        var clearBtn = MakeCompactDockButton("清空", UiButtonVariant.Ghost, UiTheme.TextMuted, () =>
        {
            _activeWaveformChannels.Clear();
            RefreshWaveformVisuals();
        });
        clearBtn.TooltipText = "取消勾选所有通道";
        _waveformGroupBar.AddChild(clearBtn);

        // 每通道芯片 + 调色板绑定
        for (int i = 0; i < _waveformDataset.Channels.Count; i++)
        {
            var ch = _waveformDataset.Channels[i];
            var col = SyncedWaveformPlot.PaletteColor(i);
            _waveformChannelColors[ch.Name] = col;
            var chName = ch.Name;
            var chip = MakeCompactDockButton(chName, UiButtonVariant.ToggleChip, col, () =>
            {
                if (!_activeWaveformChannels.Remove(chName)) _activeWaveformChannels.Add(chName);
                RefreshWaveformVisuals();
            });
            chip.TooltipText = $"{ch.Name}（{RealMatchWaveformModel.GroupDisplayName(ch.Group)}）· 有效 {ch.ValidCount} 点 · 范围 [{RealMatchWaveformModel.FormatCompactValue(ch.Min)}, {RealMatchWaveformModel.FormatCompactValue(ch.Max)}]";
            _waveformChannelBar.AddChild(chip);
            _waveformChannelButtons[ch.Name] = chip;
        }

        RefreshWaveformVisuals();
    }

    private static Button MakeCompactDockButton(string text, UiButtonVariant variant, Color accent, Action action)
    {
        var btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, 22),
            FocusMode = FocusModeEnum.None,
        };
        btn.AddThemeFontSizeOverride("font_size", 11);
        UiTheme.StyleButton(btn, variant, accent, active: false, padX: 7, padY: 2);
        btn.Pressed += action;
        return btn;
    }

    private void RefreshWaveformVisuals()
    {
        if (_waveformDataset is null) return;
        var activeOrdered = _waveformDataset.Channels
            .Where(c => _activeWaveformChannels.Contains(c.Name))
            .Select(c => c.Name)
            .ToList();
        // 把已激活通道芯片排到横向栏最左侧，确保当前激活曲线的实时原值读数始终一眼可见（无需横向翻找）。
        var childIndex = 0;
        foreach (var ch in _waveformDataset.Channels)
        {
            if (_activeWaveformChannels.Contains(ch.Name) && _waveformChannelButtons.TryGetValue(ch.Name, out var activeBtn))
            {
                _waveformChannelBar.MoveChild(activeBtn, childIndex++);
            }
        }
        foreach (var ch in _waveformDataset.Channels)
        {
            if (!_activeWaveformChannels.Contains(ch.Name) && _waveformChannelButtons.TryGetValue(ch.Name, out var inactiveBtn))
            {
                _waveformChannelBar.MoveChild(inactiveBtn, childIndex++);
            }
        }
        _waveformPlot.Configure(_waveformDataset, activeOrdered, _waveformScaleMode);
        RefreshWaveformCursor();
    }

    private void RefreshWaveformCursor()
    {
        if (_waveformTimeLabel is null) return;
        if (_recording is null || _recording.Events.Count == 0)
        {
            _waveformTimeLabel.Text = "未载入记录";
            return;
        }

        var currentTime = _recording.Events[_index].Time;
        var totalCh = _waveformDataset?.Channels.Count ?? 0;
        var activeCh = _activeWaveformChannels.Count;
        _waveformTimeLabel.Text = totalCh > 0
            ? $"t = {currentTime:0.###} s · {activeCh}/{totalCh} 通道"
            : $"t = {currentTime:0.###} s · 无数值通道";

        if (_waveformDataset is not null && _waveformDataset.HasChannels)
        {
            foreach (var ch in _waveformDataset.Channels)
            {
                if (!_waveformChannelButtons.TryGetValue(ch.Name, out var btn)) continue;
                var active = _activeWaveformChannels.Contains(ch.Name);
                var col = _waveformChannelColors.GetValueOrDefault(ch.Name, UiTheme.AccentBlue);
                if (active)
                {
                    var readout = RealMatchWaveformModel.ValueAtOrBefore(ch, _index);
                    var valText = readout is null
                        ? "—"
                        : readout.IsExact
                            ? RealMatchWaveformModel.FormatCompactValue(readout.Value)
                            : $"{RealMatchWaveformModel.FormatCompactValue(readout.Value)}@{readout.Time:0.##}s";
                    btn.Text = $"● {ch.Name}={valText}";
                }
                else
                {
                    btn.Text = ch.Name;
                }
                UiTheme.StyleButton(btn, UiButtonVariant.ToggleChip, col, active: active, padX: 7, padY: 2);
            }
        }
        _waveformPlot.SetCursor(_index, currentTime);
    }

    private void OnWaveformSeekFraction(double xFraction)
    {
        if (_recording is null || _waveformDataset is null) return;
        SetPlaying(false);
        var target = RealMatchWaveformModel.FindNearestEventIndex(_waveformDataset, _recording, xFraction);
        if (target != _index) SetStep(target);
    }

    private void UpdatePoses()
    {
        if (_arena is null || _scenario is null) return;
        var us = RealMatchReviewData.PoseAtOrBefore(_poses, "us", _recording is null ? -1 : _index);
        var them = RealMatchReviewData.PoseAtOrBefore(_poses, "them", _recording is null ? -1 : _index);
        ShowPose("us", us);
        ShowPose("them", them);

        RealMatchTrajectoryFrame? trailFrame = null;
        if (_recording is not null && _poses.Count > 0)
        {
            var opts = new RealMatchTrajectoryOptions(_showTrajectory, _showFuturePreview, _showEventMarkers);
            trailFrame = RealMatchTrajectoryProjection.Build(_recording, _poses, _index, _scenario.Field, opts);
        }
        if (_trajectoryDirty)
        {
            _arena.ShowRealMatchTrajectory(trailFrame);
            _trajectoryDirty = false;
        }

        static string Describe(string role, ReviewPose? pose, RealMatchRoleTrajectory? trail)
        {
            if (pose is null && trail is null) return role + "：未记录位姿";
            if (pose is null && trail is not null)
                return $"{role}：当前时刻前未记录位姿（全段共 {trail.TotalPoseCount} 点 · {trail.TotalDistanceMeters:0.00} m）";
            var dist = trail is not null
                ? $" · 轨迹 {trail.PastDistanceMeters:0.00}/{trail.TotalDistanceMeters:0.00} m（{trail.VisitedPoseCount}/{trail.TotalPoseCount} 点）"
                : "";
            return $"{role}：{pose!.Time:0.###} s · {pose.Source}{dist}";
        }
        var footer = _poses.Count > 0
            ? "仅按记录位姿绘制轨迹（不插值/不外推）；高度为场地投影示意。"
            : "当前记录未包含显式位姿或里程计字段，不绘制虚构车体与轨迹。";
        _poseStatus.Text = Describe("我方", us, trailFrame?.Us)
            + "\n" + Describe("对手", them, trailFrame?.Them)
            + "\n" + footer;
    }

    public void PresentPoses() { if (Visible) UpdatePoses(); }

    public Vector3? RecordedFocus
    {
        get
        {
            var us = _arena.RobotRoot("us")!;
            var them = _arena.RobotRoot("them")!;
            if (us.Visible && them.Visible) return (us.Position + them.Position) / 2;
            if (us.Visible) return us.Position;
            if (them.Visible) return them.Position;
            return null;
        }
    }

    private void ShowPose(string role, ReviewPose? pose)
    {
        var root = _arena.RobotRoot(role)!;
        root.Visible = pose is not null;
        if (root.GetNodeOrNull<Node3D>("Ring") is { } ring) ring.Visible = false;
        if (pose is null) return;
        var field = _scenario.Field;
        var transform = new FieldTransform(field.Pose?.X ?? 0, field.Pose?.Y ?? 0, field.Pose?.Th ?? 0);
        var (x, y) = transform.LocalToWorldPoint(pose.X, pose.Y);
        var p = field.Platform;
        var height = pose.X >= p.MinX && pose.X <= p.MaxX && pose.Y >= p.MinY && pose.Y <= p.MaxY ? field.PlatformHeight + .001 : 0;
        root.Position = new Vector3((float)x, (float)height, (float)y);
        root.Rotation = new Vector3(0, (float)(Math.PI / 2 - transform.LocalToWorldHeading(pose.Heading)), 0);
    }

    private void LoadSeries(string path) => Run(() =>
    {
        _series = RealMatchReviewData.LoadSeries(path);
        _chart.Series = _series;
        _chart.QueueRedraw();
        _start.Text = "0";
        _end.Text = (_series.Rows.Count - 1).ToString(CultureInfo.InvariantCulture);
        _stationary.ButtonPressed = false;
        var lines = new List<string> { $"行索引：0–{_series.Rows.Count - 1}（从 0 开始）", "数值列  count / min / max / mean" };
        var times = _series.Rows.Select(r => r.Time).ToArray();
        lines.Add($"t: {times.Length} / {times.Min():0.###} / {times.Max():0.###} / {times.Average():0.###}");
        foreach (var channel in _series.Channels)
        {
            var values = _series.Rows.Select(r => r.Values.TryGetValue(channel, out var v) ? v : null).Where(v => v.HasValue).Select(v => v!.Value).ToArray();
            lines.Add(values.Length == 0 ? $"{channel}: 0 / 未记录" : $"{channel}: {values.Length} / {values.Min():0.###} / {values.Max():0.###} / {values.Average():0.###}");
        }
        _stats.Text = string.Join("\n", lines);
        SetStatus("已载入采样：" + Path.GetFileName(path), UiTheme.AccentGreen);
    });

    private void AddReference() => Run(() =>
    {
        if (_series is null) throw new InvalidOperationException("请先导入采样文件。");
        if (!_stationary.ButtonPressed) throw new InvalidOperationException("请先确认所选区间静止。");
        var culture = CultureInfo.InvariantCulture;
        var x = double.Parse(_x.Text, culture);
        var y = double.Parse(_y.Text, culture);
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x > _map.FieldSize || y > _map.FieldSize)
            throw new ArgumentOutOfRangeException(nameof(x), $"参考点须在场地范围 0–{_map.FieldSize:0.###} m 内。");
        var reference = RealMatchReviewData.MakeReference(_series, _name.Text, int.Parse(_start.Text, culture), int.Parse(_end.Text, culture), x, y, double.Parse(_heading.Text, culture));
        _references.Add(reference);
        _map.References = _references;
        _map.SelectedReference = reference;
        _map.QueueRedraw();
        _stationary.ButtonPressed = false;
        ShowReference(reference);
        SetStatus("参考点已建立；请另存为独立 JSON 文件。", UiTheme.AccentGreen);
    });

    private void SaveReferences(string path) => Run(() =>
    {
        RealMatchReviewData.SaveReferences(path, _references);
        SetStatus("参考点已保存：" + Path.GetFileName(path), UiTheme.AccentGreen);
    });

    private void LoadReferences(string path) => Run(() =>
    {
        var loaded = RealMatchReviewData.LoadReferences(path);
        _references.Clear();
        _references.AddRange(loaded);
        _map.References = _references;
        _map.SelectedReference = null;
        _map.QueueRedraw();
        _referenceDetail.Text = "点击地图上的参考点查看详情";
        var outside = _references.Count(r => r.X < 0 || r.Y < 0 || r.X > _map.FieldSize || r.Y > _map.FieldSize);
        SetStatus("已打开参考点：" + Path.GetFileName(path) + (outside > 0 ? $"；{outside} 个点超出当前场地范围，未绘制" : ""),
            outside > 0 ? UiTheme.AccentAmber : UiTheme.AccentGreen);
    });

    private void ShowReference(ReviewReference r)
    {
        _map.SelectedReference = r;
        _map.QueueRedraw();
        _referenceDetail.Text = $"{r.Name} · {r.Source} · 行 {r.StartIndex}–{r.EndIndex} · X={r.X:0.###} Y={r.Y:0.###} m · 航向={r.Heading:0.###} rad\n"
            + string.Join("\n", r.Stats.Select(s => s.Value.Count == 0
                ? $"{s.Key}: 未记录"
                : $"{s.Key}: {s.Value.Count} / {s.Value.Min:0.###} / {s.Value.Max:0.###} / {s.Value.Mean:0.###}"));
    }
}

public partial class ReviewChart : Control
{
    public ReviewSeries? Series { get; set; }
    private static readonly Color[] ChannelColors =
    [
        UiTheme.AccentBlue,
        UiTheme.AccentAmber,
        UiTheme.AccentGreen,
        UiTheme.AccentRed,
        new(0.76f, 0.56f, 0.98f),
    ];

    public override void _Draw()
    {
        var full = new Rect2(Vector2.Zero, Size);
        DrawRect(full, UiTheme.SurfaceInset);
        DrawRect(full, UiTheme.BorderSubtle, false, 1f);

        var font = UiTheme.MonoRegular;
        if (Series is null || Series.Rows.Count == 0)
        {
            DrawString(UiTheme.SansRegular, new Vector2(12, Size.Y * 0.5f + 4), "导入采样 CSV 后显示各通道时间曲线",
                HorizontalAlignment.Left, Size.X - 24, 11, UiTheme.TextMuted);
            return;
        }
        var all = Series.Rows.SelectMany(r => r.Values.Values).Where(v => v.HasValue).Select(v => v!.Value).ToArray();
        if (all.Length == 0)
        {
            DrawString(UiTheme.SansRegular, new Vector2(12, Size.Y * 0.5f + 4), "采样中无可绘制的有限数值",
                HorizontalAlignment.Left, Size.X - 24, 11, UiTheme.TextMuted);
            return;
        }

        // 自适应流式图例 (避免窄面板下通道名重叠)
        float lx = 10f, ly = 16f;
        for (var c = 0; c < Series.Channels.Count; c++)
        {
            var name = Series.Channels[c];
            var col = ChannelColors[c % ChannelColors.Length];
            var textW = font.GetStringSize(name, HorizontalAlignment.Left, -1, 11).X;
            if (lx + textW + 22f > Size.X - 8f && lx > 10f)
            {
                lx = 10f;
                ly += 16f;
            }
            DrawRect(new Rect2(lx, ly - 7f, 8f, 3f), col);
            DrawString(font, new Vector2(lx + 11f, ly), name, HorizontalAlignment.Left, -1, 11, col);
            lx += textW + 22f;
        }

        var plotLeft = 48f;
        var plotRight = Math.Max(plotLeft + 20f, Size.X - 10f);
        var plotTop = Math.Min(ly + 10f, Size.Y - 40f);
        var plotBottom = Math.Max(plotTop + 20f, Size.Y - 20f);
        var plotW = plotRight - plotLeft;
        var plotH = plotBottom - plotTop;

        // 淡色网格线
        var gridColor = new Color(UiTheme.BorderSubtle, 0.28f);
        for (var i = 0; i <= 3; i++)
        {
            var y = plotTop + plotH * (i / 3f);
            DrawLine(new Vector2(plotLeft, y), new Vector2(plotRight, y), gridColor, 1f);
        }
        for (var i = 0; i <= 4; i++)
        {
            var x = plotLeft + plotW * (i / 4f);
            DrawLine(new Vector2(x, plotTop), new Vector2(x, plotBottom), gridColor, 1f);
        }

        var min = all.Min();
        var max = all.Max();
        var span = Math.Max(1e-12, max - min);
        var startTime = Series.Rows[0].Time;
        var endTime = Series.Rows[^1].Time;
        var duration = endTime - startTime;

        // 纵轴极值与横轴时间刻度
        DrawString(font, new Vector2(4, plotTop + 8), $"{max:0.##}", HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
        DrawString(font, new Vector2(4, plotBottom), $"{min:0.##}", HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
        DrawString(font, new Vector2(plotLeft, Size.Y - 5), $"{startTime:0.##}s", HorizontalAlignment.Left, -1, 10, UiTheme.TextMuted);
        var endLabel = $"{endTime:0.##}s";
        var endW = font.GetStringSize(endLabel, HorizontalAlignment.Left, -1, 10).X;
        DrawString(font, new Vector2(plotRight - endW, Size.Y - 5), endLabel, HorizontalAlignment.Left, -1, 10, UiTheme.TextMuted);

        // 保持契约: 横轴按相对记录时间定位，降采样不跨缺失连线
        var stride = Math.Max(1, (int)Math.Ceiling(Series.Rows.Count / Math.Max(1.0, plotW)));
        for (var c = 0; c < Series.Channels.Count; c++)
        {
            var channel = Series.Channels[c];
            var color = ChannelColors[c % ChannelColors.Length];
            Vector2? previous = null;
            for (var i = 0; i < Series.Rows.Count; i++)
            {
                if (!Series.Rows[i].Values.TryGetValue(channel, out var value) || value is null)
                {
                    previous = null;
                    continue;
                }
                if (i % stride != 0 && i != Series.Rows.Count - 1) continue;
                var timeFraction = duration > 0 ? (Series.Rows[i].Time - startTime) / duration : 0.5;
                var px = plotLeft + (float)timeFraction * plotW;
                var py = plotBottom - (float)((value.Value - min) / span) * plotH;
                var point = new Vector2(px, py);
                if (previous is { } p) DrawLine(p, point, color, 1.6f, antialiased: true);
                previous = point;
            }
        }
    }
}

public partial class ReviewMap : Control
{
    public double FieldSize { get; set; } = 3.8;
    public double PlatformMinX { get; set; }
    public double PlatformMinY { get; set; }
    public double PlatformMaxX { get; set; }
    public double PlatformMaxY { get; set; }
    public IReadOnlyList<ReviewReference> References { get; set; } = [];
    public ReviewReference? SelectedReference { get; set; }
    public event Action<ReviewReference>? Selected;

    private Rect2 FieldRect
    {
        get
        {
            var side = Math.Max(40f, Math.Min(Size.X, Size.Y) - 24f);
            return new Rect2((Size.X - side) * 0.5f, (Size.Y - side) * 0.5f, side, side);
        }
    }

    private Vector2 PositionOf(double x, double y)
    {
        var rect = FieldRect;
        return new Vector2(
            rect.Position.X + (float)(x / FieldSize) * rect.Size.X,
            rect.End.Y - (float)(y / FieldSize) * rect.Size.Y);
    }

    private Vector2 PositionOf(ReviewReference r) => PositionOf(r.X, r.Y);

    public override void _Draw()
    {
        DrawRect(new Rect2(Vector2.Zero, Size), UiTheme.SurfaceInset);
        DrawRect(new Rect2(Vector2.Zero, Size), UiTheme.BorderSubtle, false, 1f);

        var rect = FieldRect;
        DrawRect(rect, new Color(0.085f, 0.115f, 0.165f));

        // 场局部 0.5m 参考网格
        var gridColor = new Color(UiTheme.BorderSubtle, 0.24f);
        for (var m = 0.5; m < FieldSize; m += 0.5)
        {
            var pV = PositionOf(m, 0);
            DrawLine(new Vector2(pV.X, rect.Position.Y), new Vector2(pV.X, rect.End.Y), gridColor, 1f);
            var pH = PositionOf(0, m);
            DrawLine(new Vector2(rect.Position.X, pH.Y), new Vector2(rect.End.X, pH.Y), gridColor, 1f);
        }

        // 台面轮廓
        var platformTopLeft = PositionOf(PlatformMinX, PlatformMaxY);
        var platformBottomRight = PositionOf(PlatformMaxX, PlatformMinY);
        var platform = new Rect2(platformTopLeft, platformBottomRight - platformTopLeft);
        DrawRect(platform, new Color(0.15f, 0.20f, 0.27f));
        DrawRect(platform, new Color(0.68f, 0.80f, 0.94f, 0.85f), false, 1.8f);
        DrawRect(rect, UiTheme.BorderStrong, false, 1.5f);

        DrawString(UiTheme.MonoRegular, rect.Position + new Vector2(6, 15), "+Y ↑  +X → (场局部 m)",
            HorizontalAlignment.Left, -1, 10, UiTheme.TextSecondary);

        foreach (var r in References.Where(IsInsideField))
        {
            var p = PositionOf(r);
            var isSelected = ReferenceEquals(r, SelectedReference);
            if (isSelected)
            {
                DrawArc(p, 9.5f, 0, Mathf.Tau, 24, UiTheme.AccentBlue, 2f, antialiased: true);
                DrawCircle(p, 5.5f, UiTheme.AccentBlue);
            }
            else
            {
                DrawCircle(p, 5f, UiTheme.AccentAmber);
            }
            DrawString(UiTheme.SansSemiBold, p + new Vector2(8, -4), r.Name,
                HorizontalAlignment.Left, -1, 11, isSelected ? UiTheme.TextPrimary : UiTheme.TextSecondary);
        }
    }

    public override void _GuiInput(InputEvent e)
    {
        if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } mouse) return;
        var nearest = References
            .Where(IsInsideField)
            .Select(r => (Reference: r, Distance: PositionOf(r).DistanceTo(mouse.Position)))
            .OrderBy(r => r.Distance)
            .FirstOrDefault();
        if (nearest.Reference is not null && nearest.Distance <= 14)
        {
            SelectedReference = nearest.Reference;
            QueueRedraw();
            Selected?.Invoke(nearest.Reference);
            AcceptEvent();
        }
    }

    private bool IsInsideField(ReviewReference r) => r.X >= 0 && r.Y >= 0 && r.X <= FieldSize && r.Y <= FieldSize;
}

/// <summary>
/// 左侧底部宽幅多通道同步示波器画布：
/// 支持多通道保极值折线、状态切换/警戒竖标、当前时刻游标与交点圆点，以及左键点击/拖拽双向定位时间轴。
/// </summary>
public partial class SyncedWaveformPlot : Control
{
    private static readonly Color[] Palette =
    [
        UiTheme.AccentBlue,
        UiTheme.AccentAmber,
        UiTheme.AccentGreen,
        UiTheme.AccentRed,
        new(0.76f, 0.56f, 0.98f),
        new(0.20f, 0.88f, 0.88f),
        new(0.98f, 0.56f, 0.24f),
        new(0.94f, 0.46f, 0.74f),
    ];

    public static Color PaletteColor(int index) => Palette[Math.Abs(index) % Palette.Length];

    private sealed record CachedChannelCurve(
        WaveformChannel Channel,
        Color Color,
        IReadOnlyList<IReadOnlyList<WaveformPlotPoint>> Segments);

    private RealMatchWaveformDataset? _dataset;
    private IReadOnlyList<string> _activeNames = [];
    private WaveformScaleMode _scaleMode = WaveformScaleMode.NormalizedPerChannel;
    private int _cursorEventIndex;
    private double _cursorTime;
    private bool _scrubbing;

    private List<CachedChannelCurve> _cachedCurves = [];
    private double _cachedSharedMin;
    private double _cachedSharedMax = 1.0;
    private int _cachedBuckets = -1;
    private bool _curvesDirty = true;

    public event Action<double>? SeekFractionRequested;

    public void Configure(
        RealMatchWaveformDataset? dataset,
        IReadOnlyList<string> activeChannelNames,
        WaveformScaleMode scaleMode)
    {
        _dataset = dataset;
        _activeNames = activeChannelNames;
        _scaleMode = scaleMode;
        _curvesDirty = true;
        QueueRedraw();
    }

    public void SetCursor(int eventIndex, double time)
    {
        _cursorEventIndex = eventIndex;
        _cursorTime = time;
        QueueRedraw();
    }

    public void CancelScrub() => _scrubbing = false;

    private (float Left, float Right, float Top, float Bottom) PlotBounds()
    {
        var left = 48f;
        var right = Math.Max(left + 24f, Size.X - 12f);
        var top = 14f;
        var bottom = Math.Max(top + 24f, Size.Y - 18f);
        return (left, right, top, bottom);
    }

    private void EnsureCurvesBuilt(int buckets)
    {
        if (!_curvesDirty && _cachedBuckets == buckets) return;
        _cachedCurves = [];
        _cachedBuckets = buckets;
        _curvesDirty = false;
        if (_dataset is null || !_dataset.HasChannels || _activeNames.Count == 0) return;

        var activeSet = new HashSet<string>(_activeNames, StringComparer.Ordinal);
        var activeChannels = new List<(WaveformChannel Channel, Color Color)>();
        for (int i = 0; i < _dataset.Channels.Count; i++)
        {
            var ch = _dataset.Channels[i];
            if (activeSet.Contains(ch.Name))
            {
                activeChannels.Add((ch, PaletteColor(i)));
            }
        }
        if (activeChannels.Count == 0) return;

        (_cachedSharedMin, _cachedSharedMax) = RealMatchWaveformModel.ComputeSharedRange(
            activeChannels.Select(x => x.Channel).ToList());
        foreach (var (ch, col) in activeChannels)
        {
            var segs = RealMatchWaveformModel.BuildPlotSegments(
                ch, _dataset.StartTime, _dataset.EndTime, _scaleMode, _cachedSharedMin, _cachedSharedMax, buckets);
            _cachedCurves.Add(new CachedChannelCurve(ch, col, segs));
        }
    }

    public override void _Draw()
    {
        var full = new Rect2(Vector2.Zero, Size);
        DrawRect(full, UiTheme.SurfaceInset);
        DrawRect(full, UiTheme.BorderSubtle, false, 1f);

        var font = UiTheme.MonoRegular;
        if (_dataset is null || !_dataset.HasChannels)
        {
            DrawString(UiTheme.SansRegular, new Vector2(14, Size.Y * 0.5f + 4),
                "当前记录无可用数值通道（仅含文本或非数值字段）",
                HorizontalAlignment.Left, Size.X - 28, 11, UiTheme.TextMuted);
            return;
        }

        var (plotLeft, plotRight, plotTop, plotBottom) = PlotBounds();
        var plotW = plotRight - plotLeft;
        var plotH = plotBottom - plotTop;
        var buckets = Math.Max(32, (int)MathF.Ceiling(plotW));
        EnsureCurvesBuilt(buckets);

        // 1) 背景网格
        var gridColor = new Color(UiTheme.BorderSubtle, 0.24f);
        for (var i = 0; i <= 2; i++)
        {
            var y = plotTop + plotH * (i / 2f);
            DrawLine(new Vector2(plotLeft, y), new Vector2(plotRight, y), gridColor, 1f);
        }
        for (var i = 0; i <= 4; i++)
        {
            var x = plotLeft + plotW * (i / 4f);
            DrawLine(new Vector2(x, plotTop), new Vector2(x, plotBottom), gridColor, 1f);
        }

        // 2) 纵轴与横轴刻度
        if (_scaleMode == WaveformScaleMode.NormalizedPerChannel)
        {
            DrawString(font, new Vector2(4, plotTop + 8), "100%", HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
            DrawString(font, new Vector2(4, plotTop + plotH * 0.5f + 3), "50%", HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
            DrawString(font, new Vector2(4, plotBottom), "0%", HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
        }
        else if (_cachedCurves.Count > 0)
        {
            var midVal = (_cachedSharedMin + _cachedSharedMax) * 0.5;
            DrawString(font, new Vector2(4, plotTop + 8), RealMatchWaveformModel.FormatCompactValue(_cachedSharedMax), HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
            DrawString(font, new Vector2(4, plotTop + plotH * 0.5f + 3), RealMatchWaveformModel.FormatCompactValue(midVal), HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
            DrawString(font, new Vector2(4, plotBottom), RealMatchWaveformModel.FormatCompactValue(_cachedSharedMin), HorizontalAlignment.Left, plotLeft - 6, 10, UiTheme.TextMuted);
        }

        var startLabel = $"{_dataset.StartTime:0.##}s";
        var midLabel = $"{(_dataset.StartTime + _dataset.EndTime) * 0.5:0.##}s";
        var endLabel = $"{_dataset.EndTime:0.##}s";
        DrawString(font, new Vector2(plotLeft, Size.Y - 4), startLabel, HorizontalAlignment.Left, -1, 10, UiTheme.TextMuted);
        var midW = font.GetStringSize(midLabel, HorizontalAlignment.Left, -1, 10).X;
        DrawString(font, new Vector2(plotLeft + (plotW - midW) * 0.5f, Size.Y - 4), midLabel, HorizontalAlignment.Left, -1, 10, UiTheme.TextMuted);
        var endW = font.GetStringSize(endLabel, HorizontalAlignment.Left, -1, 10).X;
        DrawString(font, new Vector2(plotRight - endW, Size.Y - 4), endLabel, HorizontalAlignment.Left, -1, 10, UiTheme.TextMuted);

        // 3) 状态切换（黄虚线）与警戒（红竖线 + 顶三角）事件竖标
        var duration = _dataset.Duration;
        foreach (var marker in _dataset.Markers)
        {
            var frac = duration > 1e-12 ? Math.Clamp((marker.Time - _dataset.StartTime) / duration, 0.0, 1.0) : 0.5;
            var mx = plotLeft + (float)frac * plotW;
            if (marker.IsAlert)
            {
                var alertColor = new Color(UiTheme.AccentRed, 0.82f);
                DrawLine(new Vector2(mx, plotTop), new Vector2(mx, plotBottom), alertColor, 1.4f);
                DrawColoredPolygon(
                    [new Vector2(mx - 4f, plotTop - 6f), new Vector2(mx + 4f, plotTop - 6f), new Vector2(mx, plotTop + 1f)],
                    alertColor);
            }
            else
            {
                var stateColor = new Color(UiTheme.AccentAmber, 0.52f);
                for (var y = plotTop; y < plotBottom; y += 7f)
                {
                    DrawLine(new Vector2(mx, y), new Vector2(mx, MathF.Min(plotBottom, y + 3.5f)), stateColor, 1.1f);
                }
            }
        }

        // 4) 多通道曲线（缺测断线、保极值降采样）
        if (_cachedCurves.Count == 0)
        {
            DrawString(UiTheme.SansRegular, new Vector2(plotLeft + 10, plotTop + plotH * 0.5f + 4),
                "点击上方通道芯片或分组按钮以显示曲线",
                HorizontalAlignment.Left, plotW - 20, 11, UiTheme.TextMuted);
        }
        else
        {
            foreach (var curve in _cachedCurves)
            {
                foreach (var seg in curve.Segments)
                {
                    if (seg.Count == 1)
                    {
                        var pt = new Vector2(plotLeft + seg[0].XNorm * plotW, plotBottom - seg[0].YNorm * plotH);
                        DrawCircle(pt, 2.4f, curve.Color);
                        continue;
                    }
                    for (int i = 1; i < seg.Count; i++)
                    {
                        var p0 = new Vector2(plotLeft + seg[i - 1].XNorm * plotW, plotBottom - seg[i - 1].YNorm * plotH);
                        var p1 = new Vector2(plotLeft + seg[i].XNorm * plotW, plotBottom - seg[i].YNorm * plotH);
                        DrawLine(p0, p1, curve.Color, 1.75f, antialiased: true);
                    }
                }
            }
        }

        // 5) 当前时刻亮色竖直游标 + 各激活通道当前值圆点 + 时刻胶囊
        var cursorFrac = duration > 1e-12 ? Math.Clamp((_cursorTime - _dataset.StartTime) / duration, 0.0, 1.0) : 0.5;
        var cx = plotLeft + (float)cursorFrac * plotW;
        DrawLine(new Vector2(cx, plotTop - 2f), new Vector2(cx, plotBottom + 2f), new Color(0.94f, 0.98f, 1.00f, 0.92f), 1.6f);

        foreach (var curve in _cachedCurves)
        {
            var readout = RealMatchWaveformModel.ValueAtOrBefore(curve.Channel, _cursorEventIndex);
            // 仅在当前事件有真实采样时画交点实心圆，避免未采样时刻的历史保持值圆点悬空脱离折线。
            if (readout is null || !readout.IsExact) continue;
            var yMin = _scaleMode == WaveformScaleMode.SharedRaw ? _cachedSharedMin : curve.Channel.Min;
            var yMax = _scaleMode == WaveformScaleMode.SharedRaw ? _cachedSharedMax : curve.Channel.Max;
            var ySpan = yMax - yMin;
            var yNorm = ySpan > 1e-12 ? (float)Math.Clamp((readout.Value - yMin) / ySpan, 0.0, 1.0) : 0.5f;
            var cy = plotBottom - yNorm * plotH;
            var dot = new Vector2(cx, cy);
            DrawCircle(dot, 4.4f, new Color(0.08f, 0.11f, 0.16f, 0.95f));
            DrawCircle(dot, 3.2f, curve.Color);
        }

        var pillText = $"{_cursorTime:0.##}s";
        var pillTextSize = font.GetStringSize(pillText, HorizontalAlignment.Left, -1, 10);
        var pillW = pillTextSize.X + 8f;
        var pillX = Math.Clamp(cx - pillW * 0.5f, plotLeft, Math.Max(plotLeft, plotRight - pillW));
        DrawRect(new Rect2(pillX, 1f, pillW, 12f), new Color(0.14f, 0.24f, 0.38f, 0.94f));
        DrawString(font, new Vector2(pillX + 4f, 10.5f), pillText, HorizontalAlignment.Left, -1, 10, UiTheme.TextPrimary);
    }

    public override void _GuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {
                AcceptEvent();
                return;
            }
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    _scrubbing = true;
                    EmitSeekAt(mb.Position.X);
                }
                else
                {
                    _scrubbing = false;
                }
                AcceptEvent();
            }
            return;
        }
        if (e is InputEventMouseMotion mm && _scrubbing)
        {
            EmitSeekAt(mm.Position.X);
            AcceptEvent();
        }
    }

    private void EmitSeekAt(float localX)
    {
        if (_dataset is null) return;
        var (plotLeft, plotRight, _, _) = PlotBounds();
        var span = Math.Max(1f, plotRight - plotLeft);
        var frac = Math.Clamp((localX - plotLeft) / span, 0.0, 1.0);
        SeekFractionRequested?.Invoke(frac);
    }
}
