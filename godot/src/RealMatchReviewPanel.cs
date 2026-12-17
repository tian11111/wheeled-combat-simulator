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
    private Label _status = null!, _step = null!, _stats = null!, _referenceDetail = null!;
    private TextEdit _details = null!, _log = null!;
    private HSlider _timeline = null!;
    private Button _play = null!;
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
    private IReadOnlyList<ReviewPose> _poses = [];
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
    }

    /// <summary>QA/capture helper: advances to a specific event index (clamped).</summary>
    public void JumpToEventForQa(int index)
    {
        SetPlaying(false);
        SetStep(index);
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
    private void Close() { SetPlaying(false); Visible = false; Closed?.Invoke(); }

    private void SyncRect()
    {
        var size = GetViewport().GetVisibleRect().Size;
        AnchorLeft = AnchorTop = AnchorRight = AnchorBottom = 0;
        Position = Vector2.Zero;
        Size = size;
        PivotOffset = Vector2.Zero;
        const float margin = 12f;
        var w = Math.Min(430f, size.X * 0.42f / Scale.X);
        var h = Math.Max(220f, size.Y / Scale.Y - margin * 2);
        _dialog.Position = new Vector2(size.X / Scale.X - w - margin, margin);
        _dialog.Size = new Vector2(w, h);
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
            () => Pick("导入实车记录", false, ["*.csv,*.json ; 实车记录"], LoadRecording), new Vector2(0, 30), expand: true);
        ActionButton(row, "打开独立日志…", UiButtonVariant.Ghost, UiTheme.AccentBlue,
            () => Pick("打开无时间戳日志", false, ["*.log ; 日志"], LoadLog), new Vector2(0, 30), expand: true);

        var playbackCard = SectionCard(record, "时间轴与单步", UiTheme.AccentBlue);
        row = Row(playbackCard, 6);
        ActionButton(row, "‹ 上一条", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => { SetPlaying(false); StepDecision(-1); }, new Vector2(0, 30), expand: true);
        _play = ActionButton(row, "▶ 播放", UiButtonVariant.Primary, UiTheme.AccentBlue,
            () => SetPlaying(!_playing), new Vector2(0, 30), expand: true);
        ActionButton(row, "下一条 ›", UiButtonVariant.Secondary, UiTheme.AccentBlue,
            () => { SetPlaying(false); StepDecision(1); }, new Vector2(0, 30), expand: true);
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
        poseBox.AddThemeConstantOverride("separation", 4);
        poseCard.AddChild(poseBox);
        UiTheme.CreateLabel(poseBox, "3D 场地投影位姿", 11, UiTheme.AccentAmber, UiTheme.SansSemiBold, clipText: false);
        _poseStatus = UiTheme.CreateNoteLabel(poseBox, "未记录位姿", 11, UiTheme.TextSecondary);

        var detailCard = SectionCard(record, "事件详情（▶ 当前 · [后续] 后续记录）", UiTheme.TextSecondary);
        _details = TextWell(detailCard, 172);

        var logCard = SectionCard(record, "独立日志（无可靠时间戳，不与记录同步）", UiTheme.TextSecondary);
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
        SelectSubTab(0);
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
        _recording = recording;
        _poses = poses;
        _steps.Clear();
        for (var i = 0; i < recording.Events.Count; i++) if (recording.Events[i].Type == "decision") _steps.Add(i);
        if (_steps.Count == 0) for (var i = 0; i < recording.Events.Count; i++) _steps.Add(i);
        _timeline.MaxValue = Math.Max(1, recording.Events.Count - 1);
        SetPlaying(false);
        SetStep(0);
        _log.Text = "无已打开的日志。";
        var logPath = Path.ChangeExtension(path, ".log");
        if (File.Exists(logPath)) _log.Text = File.ReadAllText(logPath);
        SetStatus($"已载入 {Path.GetFileName(path)} · {recording.Format} · {_steps.Count} 步（同名日志独立显示）", UiTheme.AccentGreen);
    });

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
        if (_recording.Format == "patrol-csv") b.AppendLine("FSM：未记录   视觉：未记录   左右电机：未记录");
        for (var i = start; i < end; i++)
        {
            var ev = _recording.Events[i];
            var marker = i == _index ? "▶ " : i > _index ? "  [后续] " : "  ";
            b.AppendLine($"{marker}[{i}] {ev.Time:0.###} s · {ev.Type}");
            foreach (var item in ev.Values) b.AppendLine($"  {item.Key}: {item.Value ?? "未记录"}");
        }
        b.AppendLine("FSM / 视觉 / 左右电机：未提供的字段为未记录。");
        _details.Text = b.ToString();
        UpdatePoses();
    }

    private void UpdatePoses()
    {
        var us = RealMatchReviewData.PoseAtOrBefore(_poses, "us", _recording is null ? -1 : _index);
        var them = RealMatchReviewData.PoseAtOrBefore(_poses, "them", _recording is null ? -1 : _index);
        ShowPose("us", us);
        ShowPose("them", them);
        static string Describe(string role, ReviewPose? pose) => pose is null
            ? role + "：未记录位姿"
            : $"{role}：记录于 {pose.Time:0.###} s · source: {pose.Source}";
        _poseStatus.Text = Describe("我方", us) + "\n" + Describe("对手", them)
            + "\n擂台为当前场景示意；最近记录无插值或外推。\n高度为显示投影，不是实测。";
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
