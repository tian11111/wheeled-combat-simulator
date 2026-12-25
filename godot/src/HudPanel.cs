// HUD 面板: 深色精密赛控台 (Tactical Telemetry Glass)。
// 所有比赛/编辑/回放状态均来自 Main 传入的权威快照投影；本文件仅负责控件层级、
// 统一视觉主题、动态文本与按钮事件转发，不计算任何比赛规则或物理逻辑。

using Godot;
using Sim.Core;
using Sim.Protocol;

namespace Sim.GodotShell;

public partial class HudPanel : Control
{
    // ---------- 顶部居中赛况条 ----------
    private PanelContainer? _scoreboard;
    private Label? _modeTag;
    private PanelContainer? _phasePill;
    private Label? _phaseLabel;
    private Label? _scoreUsLabel;
    private Label? _scoreThemLabel;
    private Label? _timerLabel;
    private HSeparator? _noticeDivider;
    private Label? _noticeLine;

    // ---------- 左上双车遥测与明细卡 ----------
    private PanelContainer? _telemetry;
    private Label? _usStateBadgeText;
    private PanelContainer? _usStateBadgePill;
    private Label? _usActionLabel;
    private Label? _themStateBadgeText;
    private PanelContainer? _themStateBadgePill;
    private Label? _themActionLabel;
    private Label? _penaltyLabel;
    private Label? _breakdownLabel;

    // ---------- 右上可视化操作台 ----------
    private PanelContainer? _operator;
    private Button? _cameraChipButton;
    private Button? _primaryActionButton;
    private Button? _resetButton;
    private Button? _restartUsButton;
    private Button? _restartThemButton;
    private Button? _editorButton;
    private Button? _rigButton;
    private Button? _openReplayButton;
    private Button? _fastReplayButton;
    private Button? _debugOverlayButton;
    private bool _debugOverlayEnabled;

    // ---------- 右下可折叠传感器通道数值表（仅开启 F3 调试叠加层时可见） ----------
    private PanelContainer? _sensorDebugCard;
    private Button? _sensorDebugToggleButton;
    private PanelContainer? _sensorDebugWell;
    private RichTextLabel? _sensorDebugBody;
    private bool _sensorDebugCollapsed;
    private string _lastDebugOverlayText = "";
    private Label? _controllerSource;
    private bool _controllerSourceWarning;
    private PanelContainer? _controllerStatusBox;
    private Label? _controllerStatus;
    private bool _controllerNoticeActive;
    private Button? _settingsButton;
    private Button? _reviewButton;

    // ---------- 左下可折叠实时事件流 ----------
    private PanelContainer? _events;
    private Label? _eventsCountLabel;
    private Button? _eventsToggleButton;
    private PanelContainer? _eventsWell;
    private RichTextLabel? _eventsBody;
    private bool _eventsCollapsed;

    // ---------- 底部回放条 ----------
    private PanelContainer? _replayBar;
    private Label? _replayTick;
    private HSlider? _timeline;
    private Button? _playButton;
    private Button? _saveReplayButton;

    // ---------- 布局编辑器顶栏 + 底部上下文工具胶囊 ----------
    private PanelContainer? _editorBar;
    private Label? _editorSelectedLabel;
    private Label? _editorPoseLabel;
    private Label? _editorStatusLabel;
    private Button? _editorApplyBtn;
    private Button? _editorUndoBtn;
    private Button? _editorRedoBtn;
    private Button? _editorRestoreBtn;
    private Button? _editorOpenBtn;
    private Button? _editorSaveBtn;
    private Button? _editorCloseBtn;
    private PanelContainer? _editorContextBar;
    private HBoxContainer? _editorContextRow;
    private Button? _editorAddBlockBtn;
    private Button? _editorToggleKindBtn;
    private Button? _editorRemoveBlockBtn;
    private Button? _editorSnapBtn;
    private Button? _editorRotateCcwBtn;
    private Button? _editorRotateCwBtn;
    private bool _editorActive;

    // ---------- 实车复盘模式顶条 ----------
    private PanelContainer? _reviewBanner;
    private Button? _reviewCameraBtn;
    private Button? _reviewCloseBtn;
    private bool _realReviewActive;
    private bool _rigWorkbenchActive;
    private float _reviewDrawerWidth = 430f;

    // ---------- 小视口紧凑滚动容器 ----------
    private ScrollContainer? _compactScroll;
    private Control? _compactContent;
    private bool _compactLayout;

    // 瞬时提示 (被拒绝的快捷键等): 只影响赛况条底行显示，不参与任何规则计算。
    private string? _notice;
    private ulong _noticeUntilMs;
    private int _noticeSeq;
    private int _lastNoticeSeq;

    // 主按钮样式缓存，避免每帧重复重建 StyleBox。
    private string _primaryButtonStyleKey = "";

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Theme = UiTheme.GetSharedTheme();
        Resized += UpdatePivot;

        BuildScoreboard();
        BuildTelemetryCard();
        BuildOperatorCard();
        BuildEventCard();
        BuildSensorDebugCard();
        BuildReplayBar();
        BuildEditorBars();
        BuildReviewBanner();

        _compactScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            Visible = false,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _compactContent = new Control
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_compactScroll);
        _compactScroll.AddChild(_compactContent);
        UpdatePivot();
    }

    /// <summary>Applies the user UI scale around the viewport center.</summary>
    public void SetUiScale(double scale)
    {
        var clamped = Mathf.Clamp((float)scale, 0.8f, 1.4f);
        Scale = new Vector2(clamped, clamped);
        UpdatePivot();
    }

    /// <summary>折叠或展开左下实时事件流 (纯表现状态，不影响事件缓冲)。</summary>
    public void SetEventsCollapsed(bool collapsed)
    {
        _eventsCollapsed = collapsed;
        if (_eventsWell is not null)
        {
            _eventsWell.Visible = !collapsed;
        }
        if (_eventsToggleButton is not null)
        {
            _eventsToggleButton.Text = collapsed ? "▸ 展开" : "▾ 收起";
            _eventsToggleButton.TooltipText = collapsed ? "展开实时事件流" : "收起实时事件流";
        }
    }

    /// <summary>
    /// 切换实车复盘模式下的 HUD 状态: 隐藏冻结的原比赛卡片与事件流，
    /// 仅在左侧 3D 区域顶部居中显示醒目的复盘模式徽标条。
    /// </summary>
    public void SetRealReviewMode(bool active, float rightDrawerWidth = 430f)
    {
        _realReviewActive = active;
        _reviewDrawerWidth = Math.Max(0f, rightDrawerWidth);
        SyncModeVisibility();
    }

    /// <summary>切换 3D 传感器装配工作台时隐藏全部主比赛浮层卡片。</summary>
    public void SetRigWorkbenchMode(bool active)
    {
        _rigWorkbenchActive = active;
        SyncModeVisibility();
    }

    private void UpdatePivot()
    {
        PivotOffset = Size / 2.0f;
    }

    public override void _Process(double delta)
    {
        _ = delta;
        LayoutCards();
    }

    private void SyncModeVisibility()
    {
        if (_scoreboard is null || _telemetry is null || _operator is null || _events is null
            || _sensorDebugCard is null || _replayBar is null || _editorBar is null || _editorContextBar is null
            || _reviewBanner is null || _compactScroll is null)
        {
            return;
        }

        if (_rigWorkbenchActive)
        {
            _scoreboard.Visible = false;
            _telemetry.Visible = false;
            _operator.Visible = false;
            _events.Visible = false;
            _sensorDebugCard.Visible = false;
            _replayBar.Visible = false;
            _editorBar.Visible = false;
            _editorContextBar.Visible = false;
            _compactScroll.Visible = false;
            _reviewBanner.Visible = false;
            return;
        }

        if (_realReviewActive)
        {
            _scoreboard.Visible = false;
            _telemetry.Visible = false;
            _operator.Visible = false;
            _events.Visible = false;
            _sensorDebugCard.Visible = false;
            _replayBar.Visible = false;
            _editorBar.Visible = false;
            _editorContextBar.Visible = false;
            _compactScroll.Visible = false;
            _reviewBanner.Visible = true;
            return;
        }

        _reviewBanner.Visible = false;
        _editorBar.Visible = _editorActive;
        _editorContextBar.Visible = _editorActive;

        var showMatchHud = !_editorActive;
        _scoreboard.Visible = showMatchHud;
        _telemetry.Visible = showMatchHud;
        _operator.Visible = showMatchHud;
        _events.Visible = showMatchHud;
        _sensorDebugCard.Visible = showMatchHud && _debugOverlayEnabled;
        if (_editorActive)
        {
            _replayBar.Visible = false;
            _compactScroll.Visible = false;
        }
        else
        {
            _replayBar.Visible = _lastMode == SessionMode.Replay;
            _compactScroll.Visible = _compactLayout;
        }
    }

    // 将可见视口四角反变换到中心缩放后的局部坐标系，再按当前模式定位各浮层卡片。
    private void LayoutCards()
    {
        if (_scoreboard is null || _telemetry is null || _operator is null || _events is null
            || _sensorDebugCard is null || _replayBar is null || _editorBar is null || _editorContextBar is null
            || _reviewBanner is null || _compactScroll is null || _compactContent is null)
        {
            return;
        }

        var viewport = GetViewport().GetVisibleRect();
        var inverse = GetGlobalTransformWithCanvas().AffineInverse();
        var topLeft = inverse * viewport.Position;
        var bottomRight = inverse * viewport.End;
        const float margin = 12f;
        const float gap = 10f;
        var width = Math.Max(0f, bottomRight.X - topLeft.X - margin * 2);
        var height = Math.Max(0f, bottomRight.Y - topLeft.Y - margin * 2);
        var left = topLeft.X + margin;
        var top = topLeft.Y + margin;
        var bottom = bottomRight.Y - margin;

        if (_rigWorkbenchActive)
        {
            _scoreboard.Visible = false;
            _telemetry.Visible = false;
            _operator.Visible = false;
            _events.Visible = false;
            _sensorDebugCard.Visible = false;
            _replayBar.Visible = false;
            _editorBar.Visible = false;
            _editorContextBar.Visible = false;
            _compactScroll.Visible = false;
            _reviewBanner.Visible = false;
            return;
        }

        if (_realReviewActive)
        {
            var leftAreaWidth = Math.Max(220f, width - _reviewDrawerWidth - gap);
            var bannerWidth = Math.Min(leftAreaWidth, Math.Max(476f, _reviewBanner.GetCombinedMinimumSize().X));
            var bannerHeight = Math.Max(42f, _reviewBanner.GetCombinedMinimumSize().Y);
            PlaceCard(_reviewBanner, left + Math.Max(0f, (leftAreaWidth - bannerWidth) * 0.5f), top, bannerWidth, bannerHeight);
            return;
        }

        if (_editorActive)
        {
            if (_compactLayout)
            {
                ExitCompactLayout();
            }
            var editorHeight = Math.Max(54f, _editorBar.GetCombinedMinimumSize().Y);
            PlaceCard(_editorBar, left, top, width, editorHeight);

            var contextContentW = _editorContextRow is not null
                ? _editorContextRow.GetCombinedMinimumSize().X + 24f
                : 540f;
            var contextWidth = Math.Min(width, Math.Max(420f, contextContentW));
            var contextHeight = Math.Max(46f, _editorContextBar.GetCombinedMinimumSize().Y);
            PlaceCard(_editorContextBar, left + (width - contextWidth) * 0.5f, bottom - contextHeight,
                contextWidth, contextHeight);
            return;
        }

        // 常规与紧凑模式保持相同卡片宽度，防止换行文本高度在临界点逐帧抖动 (quality-guidelines.md)。
        var telemetryWidth = Math.Clamp(width * 0.24f, 224f, 260f);
        var operatorWidth = Math.Clamp(width * 0.25f, 236f, 276f);
        var centerAvailable = width - telemetryWidth - operatorWidth - gap * 2;
        var scoreboardMinW = Math.Max(320f, _scoreboard.GetCombinedMinimumSize().X);
        var scoreboardWidth = Math.Min(432f, Math.Max(320f, centerAvailable));

        var telemetryHeight = Math.Max(158f, _telemetry.GetCombinedMinimumSize().Y);
        var operatorHeight = Math.Max(212f, _operator.GetCombinedMinimumSize().Y);
        var scoreboardHeight = Math.Max(54f, _scoreboard.GetCombinedMinimumSize().Y);
        var replayHeight = Math.Max(52f, _replayBar.GetCombinedMinimumSize().Y);

        var eventBottom = bottom - (_replayBar.Visible ? replayHeight + gap : 0f);
        var availableEventHeight = eventBottom - (top + telemetryHeight + gap);
        var minEventHeight = _eventsCollapsed ? 38f : 96f;

        var compact = centerAvailable < scoreboardMinW
            || availableEventHeight < minEventHeight
            || top + operatorHeight > eventBottom
            || height < 320f;

        if (compact != _compactLayout)
        {
            _compactLayout = compact;
            foreach (var card in new Control[] { _scoreboard, _telemetry, _operator, _events, _sensorDebugCard, _replayBar })
            {
                card.Reparent(compact ? _compactContent : this, false);
            }
            _compactScroll.Visible = compact;
        }

        if (compact)
        {
            var stackMax = Math.Max(220f, width - 18f);
            var compactScoreW = Math.Min(stackMax, Math.Max(scoreboardWidth, operatorWidth));
            var compactTelW = Math.Min(stackMax, telemetryWidth);
            var compactOpW = Math.Min(stackMax, operatorWidth);
            var compactEvtW = Math.Min(stackMax, Math.Max(compactTelW, 276f));
            var compactWidth = Math.Max(Math.Max(compactScoreW, compactTelW), Math.Max(compactOpW, compactEvtW));

            var y = 0f;
            PlaceCard(_scoreboard, 0, y, compactScoreW, scoreboardHeight);
            y += scoreboardHeight + gap;
            PlaceCard(_telemetry, 0, y, compactTelW, telemetryHeight);
            y += telemetryHeight + gap;
            PlaceCard(_operator, 0, y, compactOpW, operatorHeight);
            y += operatorHeight + gap;
            var evtH = _eventsCollapsed ? Math.Max(38f, _events.GetCombinedMinimumSize().Y) : 132f;
            PlaceCard(_events, 0, y, compactEvtW, evtH);
            y += evtH;
            if (_sensorDebugCard.Visible)
            {
                y += gap;
                var dbgH = _sensorDebugCollapsed ? Math.Max(38f, _sensorDebugCard.GetCombinedMinimumSize().Y) : 160f;
                PlaceCard(_sensorDebugCard, 0, y, compactEvtW, dbgH);
                y += dbgH;
            }
            if (_replayBar.Visible)
            {
                y += gap;
                PlaceCard(_replayBar, 0, y, compactWidth, replayHeight);
                y += replayHeight;
            }
            _compactContent.CustomMinimumSize = new Vector2(compactWidth, y);
            PlaceCard(_compactScroll, left, top, Math.Min(width, compactWidth + 18f), Math.Max(0f, bottom - top));
            return;
        }

        // 常规布局: 顶部居中赛况条 + 左上双车卡 + 右上操作台 + 左下可折叠事件流 + 右下调试通道表 + 底部回放条
        var scoreX = left + (width - scoreboardWidth) * 0.5f;
        scoreX = Math.Clamp(scoreX, left + telemetryWidth + gap, left + width - operatorWidth - gap - scoreboardWidth);
        PlaceCard(_scoreboard, scoreX, top, scoreboardWidth, scoreboardHeight);
        PlaceCard(_telemetry, left, top, telemetryWidth, telemetryHeight);
        PlaceCard(_operator, left + width - operatorWidth, top, operatorWidth, operatorHeight);

        PlaceCard(_replayBar, left, bottom - replayHeight, width, replayHeight);
        var eventWidth = Math.Min(316f, Math.Max(telemetryWidth, width * 0.28f));
        var eventHeight = _eventsCollapsed
            ? Math.Max(38f, _events.GetCombinedMinimumSize().Y)
            : Math.Min(154f, availableEventHeight);
        PlaceCard(_events, left, eventBottom - eventHeight, eventWidth, eventHeight);

        if (_sensorDebugCard.Visible)
        {
            var debugTopFloor = top + operatorHeight + gap;
            var availDebugH = Math.Max(38f, eventBottom - debugTopFloor);
            var debugWidth = Math.Min(320f, Math.Max(operatorWidth, width * 0.27f));
            var debugHeight = _sensorDebugCollapsed
                ? Math.Max(38f, _sensorDebugCard.GetCombinedMinimumSize().Y)
                : Math.Min(288f, availDebugH);
            PlaceCard(_sensorDebugCard, left + width - debugWidth, eventBottom - debugHeight, debugWidth, debugHeight);
        }
    }

    private void ExitCompactLayout()
    {
        _compactLayout = false;
        if (_scoreboard is null || _telemetry is null || _operator is null || _events is null
            || _sensorDebugCard is null || _replayBar is null || _compactScroll is null)
        {
            return;
        }
        foreach (var card in new Control[] { _scoreboard, _telemetry, _operator, _events, _sensorDebugCard, _replayBar })
        {
            card.Reparent(this, false);
        }
        _compactScroll.Visible = false;
    }

    private static void PlaceCard(Control card, float x, float y, float width, float height)
    {
        SetAnchoredRect(card, 0, 0, 0, 0, x, y, x + width, y + height);
    }

    // ---------- 顶部居中赛况条 ----------

    private void BuildScoreboard()
    {
        _scoreboard = MakeFloatingCard(new Vector2(320, 54), accentTop: null, padX: 14, padY: 8);
        AddChild(_scoreboard);

        var root = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        root.AddThemeConstantOverride("separation", 6);
        _scoreboard.AddChild(root);

        var mainRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        mainRow.AddThemeConstantOverride("separation", 10);
        root.AddChild(mainRow);

        // 左段: 模式微标 + 阶段胶囊
        var leftMeta = new VBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        leftMeta.AddThemeConstantOverride("separation", 2);
        mainRow.AddChild(leftMeta);

        _modeTag = UiTheme.CreateLabel(leftMeta, $"LIVE · {MatchEngine.CoreVersion}", 10, UiTheme.TextMuted,
            UiTheme.MonoRegular, expandX: false, clipText: false);
        (_phasePill, _phaseLabel) = UiTheme.CreateBadge(leftMeta, "发令准备", UiTheme.AccentGreen, 11);

        var leftSpacer = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        mainRow.AddChild(leftSpacer);

        // 中段: 蓝方比分 : 红方比分
        var scoreBox = new HBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        scoreBox.AddThemeConstantOverride("separation", 8);
        mainRow.AddChild(scoreBox);

        UiTheme.CreateLabel(scoreBox, "蓝方", 11, UiTheme.AccentBlue, UiTheme.SansSemiBold, expandX: false, clipText: false);
        _scoreUsLabel = UiTheme.CreateLabel(scoreBox, "0", 24, UiTheme.TextPrimary, UiTheme.MonoBold, expandX: false, clipText: false);
        UiTheme.CreateLabel(scoreBox, ":", 18, UiTheme.TextMuted, UiTheme.MonoBold, expandX: false, clipText: false);
        _scoreThemLabel = UiTheme.CreateLabel(scoreBox, "0", 24, UiTheme.TextPrimary, UiTheme.MonoBold, expandX: false, clipText: false);
        UiTheme.CreateLabel(scoreBox, "红方", 11, UiTheme.AccentRed, UiTheme.SansSemiBold, expandX: false, clipText: false);

        var rightSpacer = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        mainRow.AddChild(rightSpacer);

        var divider = new VSeparator { MouseFilter = MouseFilterEnum.Ignore };
        mainRow.AddChild(divider);

        // 右段: 等宽倒计时
        var clockBox = new VBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        clockBox.AddThemeConstantOverride("separation", 0);
        mainRow.AddChild(clockBox);
        var clockCaption = UiTheme.CreateLabel(clockBox, "剩余时间", 10, UiTheme.TextMuted, UiTheme.SansRegular, expandX: false, clipText: false);
        clockCaption.HorizontalAlignment = HorizontalAlignment.Right;
        _timerLabel = UiTheme.CreateLabel(clockBox, "120.0 s", 17, UiTheme.AccentAmber, UiTheme.MonoBold,
            new Vector2(76, 0), expandX: false, clipText: false);
        _timerLabel.HorizontalAlignment = HorizontalAlignment.Right;

        // 底部条件通知细条 (读秒 / 终局 / 瞬时提示，无内容时隐藏省高度)
        _noticeDivider = new HSeparator { Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        root.AddChild(_noticeDivider);
        _noticeLine = UiTheme.CreateNoteLabel(root, "", 11, UiTheme.AccentAmber, font: UiTheme.SansSemiBold);
        _noticeLine.HorizontalAlignment = HorizontalAlignment.Center;
        _noticeLine.Visible = false;
    }

    // ---------- 左上双车遥测与明细卡 ----------

    private void BuildTelemetryCard()
    {
        _telemetry = MakeFloatingCard(new Vector2(224, 158), accentTop: UiTheme.AccentBlue, padX: 11, padY: 9);
        AddChild(_telemetry);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 6);
        _telemetry.AddChild(vbox);

        var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(header);
        UiTheme.CreateLabel(header, "双车状态与明细", 11, UiTheme.TextSecondary, UiTheme.SansSemiBold, expandX: true, clipText: false);

        (_usStateBadgePill, _usStateBadgeText, _usActionLabel) = AddRobotSubCard(vbox, "我方 · BLUE", UiTheme.AccentBlue);
        (_themStateBadgePill, _themStateBadgeText, _themActionLabel) = AddRobotSubCard(vbox, "对手 · RED", UiTheme.AccentRed);

        var sep = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddChild(sep);

        _penaltyLabel = UiTheme.CreateNoteLabel(vbox, "重启判罚  蓝 0 · 红 0", 11, UiTheme.TextSecondary);
        _breakdownLabel = UiTheme.CreateNoteLabel(vbox, "得分明细  蓝 — · 红 —", 11, UiTheme.TextSecondary);
    }

    private static (PanelContainer Pill, Label BadgeText, Label ActionLabel) AddRobotSubCard(
        VBoxContainer parent, string title, Color accent)
    {
        var panel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        panel.AddThemeStyleboxOverride("panel", UiTheme.MakeSideAccentCardStyle(accent, UiTheme.SurfaceRaised, UiTheme.RadiusControl, 8, 5));
        parent.AddChild(panel);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 3);
        panel.AddChild(vbox);

        var top = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        top.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(top);
        UiTheme.CreateLabel(top, title, 10, accent, UiTheme.SansSemiBold, expandX: true, clipText: false);
        var (pill, badgeText) = UiTheme.CreateBadge(top, "WAIT", accent, 10, UiTheme.MonoBold);

        var action = UiTheme.CreateNoteLabel(vbox, "等待发令", 12, UiTheme.TextPrimary);
        return (pill, badgeText, action);
    }

    // ---------- 右上可视化操作台 ----------

    private void BuildOperatorCard()
    {
        _operator = MakeFloatingCard(new Vector2(236, 212), accentTop: null, padX: 11, padY: 9);
        AddChild(_operator);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 6);
        _operator.AddChild(vbox);

        // 标题 + 可点击镜头切换胶囊
        var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(header);
        UiTheme.CreateLabel(header, "赛事控制台", 11, UiTheme.TextSecondary, UiTheme.SansSemiBold, expandX: true, clipText: false);

        _cameraChipButton = MakeActionButton("镜头: 概览  C", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(0, 24), padX: 8, padY: 2);
        _cameraChipButton.AddThemeFontSizeOverride("font_size", 11);
        _cameraChipButton.TooltipText = "循环切换镜头：概览 → 跟随 → 俯视 (快捷键 C)";
        header.AddChild(_cameraChipButton);

        // 主控按钮: 发令 / 暂停 / 继续
        _primaryActionButton = MakeActionButton("▶  发令开赛   Enter", UiButtonVariant.Primary, UiTheme.AccentGreen, new Vector2(0, 34), padX: 10, padY: 6);
        _primaryActionButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _primaryActionButton.AddThemeFontSizeOverride("font_size", 13);
        _primaryActionButton.TooltipText = "发令开始比赛 (Enter) / 暂停与继续 (P)";
        vbox.AddChild(_primaryActionButton);
        _primaryButtonStyleKey = "prep";

        // 裁判次级行: 重置 / 蓝重启 / 红重启
        var refereeRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        refereeRow.AddThemeConstantOverride("separation", 5);
        vbox.AddChild(refereeRow);

        _resetButton = MakeActionButton("重置 F5", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6, padY: 4);
        _resetButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _resetButton.AddThemeFontSizeOverride("font_size", 11);
        _resetButton.TooltipText = "按当前设置重置为同 seed 新比赛；回放模式回到实况 (F5)";
        refereeRow.AddChild(_resetButton);

        _restartUsButton = MakeActionButton("蓝重启 R", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 28), padX: 6, padY: 4);
        _restartUsButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _restartUsButton.AddThemeFontSizeOverride("font_size", 11);
        _restartUsButton.TooltipText = "真实重启我方机器人回出发区，对手 +3 分 (R，仅实况进行/暂停)";
        refereeRow.AddChild(_restartUsButton);

        _restartThemButton = MakeActionButton("红重启 T", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 28), padX: 6, padY: 4);
        _restartThemButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _restartThemButton.AddThemeFontSizeOverride("font_size", 11);
        _restartThemButton.TooltipText = "真实重启对手机器人回出发区，我方 +3 分 (T，仅实况进行/暂停)";
        refereeRow.AddChild(_restartThemButton);

        // 模式工具行: 布局编辑 / 调试叠加
        var modeRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        modeRow.AddThemeConstantOverride("separation", 5);
        vbox.AddChild(modeRow);

        _editorButton = MakeActionButton("布局 E", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 28), padX: 6, padY: 4);
        _editorButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _editorButton.AddThemeFontSizeOverride("font_size", 11);
        _editorButton.TooltipText = "进入场地与能量块布局编辑模式 (E，仅实况发令前)";
        modeRow.AddChild(_editorButton);

        _rigButton = MakeActionButton("装配", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6, padY: 4);
        _rigButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _rigButton.AddThemeFontSizeOverride("font_size", 11);
        _rigButton.TooltipText = "打开独立 3D 传感器与相机装配工作台 (vehicle-rig-v1)";
        modeRow.AddChild(_rigButton);

        _debugOverlayButton = MakeActionButton("调试 F3", UiButtonVariant.Secondary, UiTheme.AccentGreen, new Vector2(0, 28), padX: 6, padY: 4);
        _debugOverlayButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _debugOverlayButton.AddThemeFontSizeOverride("font_size", 11);
        _debugOverlayButton.TooltipText = "切换 3D 传感器/速度矢量调试叠加层与通道数值表 (F3，实况与回放通用)";
        modeRow.AddChild(_debugOverlayButton);

        // 回放工具行: 打开回放 / 一键确定性推演进回放
        var replayRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        replayRow.AddThemeConstantOverride("separation", 5);
        vbox.AddChild(replayRow);

        _openReplayButton = MakeActionButton("回放 L", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6, padY: 4);
        _openReplayButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _openReplayButton.AddThemeFontSizeOverride("font_size", 11);
        _openReplayButton.TooltipText = "加载 CLI 录制的回放 JSON 文件 (L)";
        replayRow.AddChild(_openReplayButton);

        _fastReplayButton = MakeActionButton("推演回放", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 28), padX: 6, padY: 4);
        _fastReplayButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _fastReplayButton.AddThemeFontSizeOverride("font_size", 11);
        _fastReplayButton.TooltipText = "后台按当前设置确定性推演完整对局并直接切入时间轴回放（不阻塞 UI，内置档与外部全赛程可用）";
        replayRow.AddChild(_fastReplayButton);

        var sep = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddChild(sep);

        // 控制器来源与状态告警
        _controllerSource = UiTheme.CreateNoteLabel(vbox, "控制器  我方 内置 FSM · 对手 内置 FSM", 11, UiTheme.AccentGreen);

        _controllerStatusBox = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _controllerStatusBox.AddThemeStyleboxOverride("panel",
            UiTheme.MakeSideAccentCardStyle(UiTheme.AccentGreen, UiTheme.SurfaceInset, UiTheme.RadiusControl, 8, 5));
        vbox.AddChild(_controllerStatusBox);
        _controllerStatus = UiTheme.CreateNoteLabel(_controllerStatusBox, "", 11, UiTheme.AccentGreen);

        // 系统入口行: 设置 / 实车复盘
        var sysRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        sysRow.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(sysRow);

        _settingsButton = MakeActionButton("⚙ 设置  F10", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 30), padX: 8, padY: 4);
        _settingsButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _settingsButton.AddThemeFontSizeOverride("font_size", 12);
        _settingsButton.TooltipText = "打开桌面控制台设置 (F10)";
        sysRow.AddChild(_settingsButton);

        _reviewButton = MakeActionButton("实车复盘", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 30), padX: 8, padY: 4);
        _reviewButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _reviewButton.AddThemeFontSizeOverride("font_size", 12);
        _reviewButton.TooltipText = "打开独立实车记录复盘与采样参考点面板";
        sysRow.AddChild(_reviewButton);
    }

    // ---------- 左下可折叠实时事件流 ----------

    private void BuildEventCard()
    {
        _events = MakeFloatingCard(new Vector2(224, 38), accentTop: UiTheme.AccentAmber, padX: 10, padY: 8);
        AddChild(_events);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 6);
        _events.AddChild(vbox);

        var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(header);

        UiTheme.CreateLabel(header, "实时事件", 11, UiTheme.AccentAmber, UiTheme.SansSemiBold, expandX: false, clipText: false);
        _eventsCountLabel = UiTheme.CreateLabel(header, "0 条", 10, UiTheme.TextMuted, UiTheme.MonoRegular, expandX: true, clipText: false);

        _eventsToggleButton = MakeActionButton("▾ 收起", UiButtonVariant.Ghost, UiTheme.AccentAmber, new Vector2(0, 22), padX: 6, padY: 1);
        _eventsToggleButton.AddThemeFontSizeOverride("font_size", 10);
        _eventsToggleButton.TooltipText = "收起实时事件流";
        _eventsToggleButton.Pressed += () => SetEventsCollapsed(!_eventsCollapsed);
        header.AddChild(_eventsToggleButton);

        _eventsWell = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _eventsWell.AddThemeStyleboxOverride("panel", UiTheme.MakeBox(UiTheme.SurfaceInset, UiTheme.BorderSubtle, UiTheme.RadiusControl, 8, 6));
        vbox.AddChild(_eventsWell);

        // 事件按类别配色 (裁判琥珀 / FSM 灰蓝 / 得分青绿); 保持 Pass + MouseForcePassScrollEvents=false
        // 以确保滚轮只滚事件不缩镜头、左右拖拽可透传相机 (quality-guidelines.md)。
        _eventsBody = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            ScrollFollowing = true,
            MouseFilter = MouseFilterEnum.Pass,
            MouseForcePassScrollEvents = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _eventsBody.AddThemeFontOverride("normal_font", UiTheme.MonoRegular);
        _eventsBody.AddThemeFontSizeOverride("normal_font_size", 11);
        _eventsBody.AddThemeColorOverride("default_color", UiTheme.TextPrimary);
        _eventsWell.AddChild(_eventsBody);
    }

    // ---------- 右下可折叠传感器通道数值表（F3 调试叠加层） ----------

    private void BuildSensorDebugCard()
    {
        _sensorDebugCard = MakeFloatingCard(new Vector2(248, 38), accentTop: UiTheme.AccentGreen, padX: 10, padY: 8);
        _sensorDebugCard.Visible = false;
        AddChild(_sensorDebugCard);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 6);
        _sensorDebugCard.AddChild(vbox);

        var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(header);

        UiTheme.CreateLabel(header, "传感器通道 · F3", 11, UiTheme.AccentGreen, UiTheme.SansSemiBold, expandX: true, clipText: false);
        _sensorDebugToggleButton = MakeActionButton("▾ 收起", UiButtonVariant.Ghost, UiTheme.AccentGreen, new Vector2(0, 22), padX: 6, padY: 1);
        _sensorDebugToggleButton.AddThemeFontSizeOverride("font_size", 10);
        _sensorDebugToggleButton.TooltipText = "收起或展开传感器原始通道数值表（3D 叠加层保持显示）";
        _sensorDebugToggleButton.Pressed += () => SetSensorDebugCollapsed(!_sensorDebugCollapsed);
        header.AddChild(_sensorDebugToggleButton);

        _sensorDebugWell = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _sensorDebugWell.AddThemeStyleboxOverride("panel",
            UiTheme.MakeBox(UiTheme.SurfaceInset, UiTheme.BorderSubtle, UiTheme.RadiusControl, 8, 6));
        vbox.AddChild(_sensorDebugWell);

        _sensorDebugBody = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            MouseFilter = MouseFilterEnum.Pass,
            MouseForcePassScrollEvents = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _sensorDebugBody.AddThemeFontOverride("normal_font", UiTheme.MonoRegular);
        _sensorDebugBody.AddThemeFontSizeOverride("normal_font_size", 11);
        _sensorDebugBody.AddThemeColorOverride("default_color", UiTheme.TextPrimary);
        _sensorDebugWell.AddChild(_sensorDebugBody);
    }

    public void SetSensorDebugCollapsed(bool collapsed)
    {
        _sensorDebugCollapsed = collapsed;
        if (_sensorDebugWell is not null)
        {
            _sensorDebugWell.Visible = !collapsed;
        }
        if (_sensorDebugToggleButton is not null)
        {
            _sensorDebugToggleButton.Text = collapsed ? "▸ 展开" : "▾ 收起";
            _sensorDebugToggleButton.TooltipText = collapsed ? "展开传感器通道数值表" : "收起传感器通道数值表";
        }
    }

    public void ConfigureDebugOverlay(Action onToggle)
    {
        if (_debugOverlayButton is not null)
        {
            _debugOverlayButton.Pressed += onToggle;
        }
    }

    public void ConfigureRigWorkbench(Action onOpen)
    {
        if (_rigButton is not null)
        {
            _rigButton.Pressed += onOpen;
        }
    }

    public void ConfigureFastReplay(Action onRunFastReplay, Action onSaveReplay)
    {
        if (_fastReplayButton is not null)
        {
            _fastReplayButton.Pressed += onRunFastReplay;
        }
        if (_saveReplayButton is not null)
        {
            _saveReplayButton.Pressed += onSaveReplay;
        }
    }

    public void SetFastReplayBusy(bool busy)
    {
        if (_fastReplayButton is not null)
        {
            _fastReplayButton.Disabled = busy;
            _fastReplayButton.Text = busy ? "推演中…" : "推演回放";
        }
    }

    public void UpdateDebugOverlay(bool enabled, DebugOverlayFrame? frame)
    {
        if (_debugOverlayEnabled != enabled)
        {
            _debugOverlayEnabled = enabled;
            if (_debugOverlayButton is not null)
            {
                _debugOverlayButton.Text = enabled ? "调试 ● F3" : "调试 F3";
                UiTheme.StyleButton(_debugOverlayButton,
                    enabled ? UiButtonVariant.Primary : UiButtonVariant.Secondary,
                    UiTheme.AccentGreen, active: enabled, padX: 6, padY: 4);
            }
            SyncModeVisibility();
        }
        if (!enabled || frame is null || _sensorDebugBody is null)
        {
            return;
        }
        var text = DebugOverlayProjection.FormatChannelTableBbcode(frame);
        if (text != _lastDebugOverlayText)
        {
            _lastDebugOverlayText = text;
            _sensorDebugBody.Text = text;
        }
    }

    // ---------- 底部回放条 ----------

    private void BuildReplayBar()
    {
        _replayBar = MakeFloatingCard(new Vector2(280, 52), accentTop: UiTheme.AccentBlue, padX: 12, padY: 8);
        AddChild(_replayBar);

        var replayScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _replayBar.AddChild(replayScroll);

        var hbox = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        hbox.AddThemeConstantOverride("separation", 6);
        replayScroll.AddChild(hbox);

        UiTheme.CreateBadge(hbox, "REPLAY", UiTheme.AccentBlue, 10, UiTheme.MonoBold);
        _replayTick = UiTheme.CreateLabel(hbox, "tick -- / --", 12, UiTheme.TextPrimary, UiTheme.MonoBold,
            new Vector2(118, 0), expandX: false, clipText: false);

        // 使用纯单色几何符号与文字，避免 Windows 系统把 ⏸/⏮/⏪/⏩/⏭ 渲染为彩色 emoji 方块。
        AddReplayButton(hbox, "|◀", "replay_seek_start", "首帧 (Home)", UiButtonVariant.Secondary, 38);
        AddReplayButton(hbox, "‹", "replay_step_back", "上一步 (←)", UiButtonVariant.Secondary, 34);
        _playButton = AddReplayButton(hbox, "▶ 播放", "replay_toggle", "播放 / 暂停 (Space)", UiButtonVariant.Primary, 76);
        AddReplayButton(hbox, "›", "replay_step_fwd", "下一步 (→)", UiButtonVariant.Secondary, 34);
        AddReplayButton(hbox, "▶|", "replay_seek_end", "末帧 (End)", UiButtonVariant.Secondary, 38);

        _timeline = new HSlider
        {
            CustomMinimumSize = new Vector2(180, 24),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            TooltipText = "拖动时间轴跳转到任意 tick",
            FocusMode = FocusModeEnum.None,
        };
        hbox.AddChild(_timeline);

        _saveReplayButton = MakeActionButton("保存", UiButtonVariant.Secondary, UiTheme.AccentGreen, new Vector2(60, 28), padX: 8, padY: 2);
        _saveReplayButton.AddThemeFontSizeOverride("font_size", 11);
        _saveReplayButton.TooltipText = "将当前时间轴回放另存为标准 sim-replay-v1 JSON 文件";
        hbox.AddChild(_saveReplayButton);

        _replayBar.Visible = false;
    }

    private Button AddReplayButton(HBoxContainer parent, string text, string action, string tooltip,
        UiButtonVariant variant, float minWidth)
    {
        var button = MakeActionButton(text, variant, UiTheme.AccentBlue, new Vector2(minWidth, 32), padX: 8, padY: 4);
        button.AddThemeFontSizeOverride("font_size", 12);
        button.TooltipText = tooltip;
        button.Pressed += () => Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = true });
        parent.AddChild(button);
        return button;
    }

    // ---------- 布局编辑器: 顶部单行栏 + 底部浮动上下文工具胶囊 ----------

    private void BuildEditorBars()
    {
        _editorBar = MakeFloatingCard(new Vector2(320, 54), accentTop: UiTheme.AccentAmber, padX: 12, padY: 8);
        AddChild(_editorBar);

        var topScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _editorBar.AddChild(topScroll);

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.AddThemeConstantOverride("separation", 8);
        topScroll.AddChild(row);

        UiTheme.CreateBadge(row, "布局编辑", UiTheme.AccentAmber, 11);

        var infoCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(200, 0),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        infoCol.AddThemeConstantOverride("separation", 1);
        row.AddChild(infoCol);

        var infoTop = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        infoTop.AddThemeConstantOverride("separation", 8);
        infoCol.AddChild(infoTop);
        _editorSelectedLabel = UiTheme.CreateLabel(infoTop, "选中: 场地整体", 12, UiTheme.TextPrimary, UiTheme.SansSemiBold, expandX: false, clipText: false);
        _editorPoseLabel = UiTheme.CreateLabel(infoTop, "x=0.00m y=0.00m θ=0.0°", 11, UiTheme.TextSecondary, UiTheme.MonoRegular, expandX: true, clipText: true);

        _editorStatusLabel = UiTheme.CreateLabel(infoCol, "拖动移动所选对象 · 方向键微调 0.05m", 11, UiTheme.AccentGreen, UiTheme.SansRegular, expandX: true, clipText: true);

        _editorUndoBtn = MakeActionButton("撤销", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(48, 30), padX: 7, padY: 4);
        _editorUndoBtn.TooltipText = "撤销上一步编辑 (Ctrl+Z)";
        row.AddChild(_editorUndoBtn);

        _editorRedoBtn = MakeActionButton("重做", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(48, 30), padX: 7, padY: 4);
        _editorRedoBtn.TooltipText = "重做编辑 (Ctrl+Y)";
        row.AddChild(_editorRedoBtn);

        row.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _editorOpenBtn = MakeActionButton("打开", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(48, 30), padX: 7, padY: 4);
        _editorOpenBtn.TooltipText = "打开场景 JSON 文件";
        row.AddChild(_editorOpenBtn);

        _editorSaveBtn = MakeActionButton("另存为", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(56, 30), padX: 7, padY: 4);
        _editorSaveBtn.TooltipText = "将当前草稿保存为 arena-layout-v1 JSON";
        row.AddChild(_editorSaveBtn);

        _editorRestoreBtn = MakeActionButton("恢复官方", UiButtonVariant.Ghost, UiTheme.AccentAmber, new Vector2(66, 30), padX: 7, padY: 4);
        _editorRestoreBtn.TooltipText = "恢复 2026 官方默认场地与能量块布局";
        row.AddChild(_editorRestoreBtn);

        row.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _editorCloseBtn = MakeActionButton("退出 E", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(60, 30), padX: 8, padY: 4);
        _editorCloseBtn.TooltipText = "放弃未应用草稿并退出编辑模式 (E)";
        row.AddChild(_editorCloseBtn);

        _editorApplyBtn = MakeActionButton("应用 Enter", UiButtonVariant.Primary, UiTheme.AccentGreen, new Vector2(92, 30), padX: 10, padY: 4);
        _editorApplyBtn.TooltipText = "应用当前布局并重建仿真会话 (Enter)";
        row.AddChild(_editorApplyBtn);

        _editorBar.Visible = false;

        // 底部居中上下文浮动操作胶囊: 补全纯快捷键的块/吸附/旋转按钮
        _editorContextBar = MakeFloatingCard(new Vector2(360, 44), accentTop: null, padX: 10, padY: 6);
        AddChild(_editorContextBar);

        var ctxScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _editorContextBar.AddChild(ctxScroll);

        var ctxRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        ctxRow.AddThemeConstantOverride("separation", 6);
        ctxScroll.AddChild(ctxRow);
        _editorContextRow = ctxRow;

        _editorAddBlockBtn = MakeActionButton("+ 添加块  B", UiButtonVariant.Secondary, UiTheme.AccentGreen, new Vector2(0, 30), padX: 10, padY: 4);
        _editorAddBlockBtn.TooltipText = "在首个空位添加一枚增益能量块 (B)";
        ctxRow.AddChild(_editorAddBlockBtn);

        _editorToggleKindBtn = MakeActionButton("切类型  K", UiButtonVariant.Secondary, UiTheme.AccentAmber, new Vector2(0, 30), padX: 10, padY: 4);
        _editorToggleKindBtn.TooltipText = "切换选中能量块的增益/减益类型 (K)";
        ctxRow.AddChild(_editorToggleKindBtn);

        _editorRemoveBlockBtn = MakeActionButton("删除块  Del", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 30), padX: 10, padY: 4);
        _editorRemoveBlockBtn.TooltipText = "删除当前选中的能量块 (Delete)";
        ctxRow.AddChild(_editorRemoveBlockBtn);

        ctxRow.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _editorSnapBtn = MakeActionButton("吸附: 开  S", UiButtonVariant.ToggleChip, UiTheme.AccentBlue, new Vector2(0, 30), padX: 10, padY: 4, active: true);
        _editorSnapBtn.TooltipText = "开关网格与角度吸附 0.01m / 5° (S)";
        ctxRow.AddChild(_editorSnapBtn);

        ctxRow.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _editorRotateCcwBtn = MakeActionButton("↺ -5°  [", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 30), padX: 8, padY: 4);
        _editorRotateCcwBtn.TooltipText = "逆时针旋转场地 5° ([)";
        ctxRow.AddChild(_editorRotateCcwBtn);

        _editorRotateCwBtn = MakeActionButton("↻ +5°  ]", UiButtonVariant.Secondary, UiTheme.AccentBlue, new Vector2(0, 30), padX: 8, padY: 4);
        _editorRotateCwBtn.TooltipText = "顺时针旋转场地 5° (])";
        ctxRow.AddChild(_editorRotateCwBtn);

        _editorContextBar.Visible = false;
    }

    // ---------- 实车复盘模式顶部状态条 ----------

    private void BuildReviewBanner()
    {
        _reviewBanner = MakeFloatingCard(new Vector2(320, 42), accentTop: UiTheme.AccentAmber, padX: 12, padY: 7);
        AddChild(_reviewBanner);

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 10);
        _reviewBanner.AddChild(row);

        UiTheme.CreateBadge(row, "实车复盘模式", UiTheme.AccentAmber, 11);
        var info = UiTheme.CreateLabel(row, "比赛已挂起 · 仅展示记录投影", 12, UiTheme.TextPrimary, UiTheme.SansRegular, expandX: true, clipText: true);
        info.TooltipText = "实车复盘独立于模拟器内核，高度为显示投影而非实测；关闭后自动恢复原比赛与相机状态";

        _reviewCameraBtn = MakeActionButton("镜头  C", UiButtonVariant.Ghost, UiTheme.AccentBlue, new Vector2(0, 26), padX: 8, padY: 2);
        _reviewCameraBtn.AddThemeFontSizeOverride("font_size", 11);
        _reviewCameraBtn.TooltipText = "切换复盘观察视角 (C)";
        row.AddChild(_reviewCameraBtn);

        _reviewCloseBtn = MakeActionButton("退出复盘  Esc", UiButtonVariant.Danger, UiTheme.AccentRed, new Vector2(0, 26), padX: 10, padY: 2);
        _reviewCloseBtn.AddThemeFontSizeOverride("font_size", 11);
        _reviewCloseBtn.TooltipText = "关闭实车复盘并恢复比赛界面 (Esc)";
        row.AddChild(_reviewCloseBtn);

        _reviewBanner.Visible = false;
    }

    // ---------- 外部回调接线 ----------

    /// <summary>Wires the glass-console settings button to the desktop shell.</summary>
    public void ConfigureSettings(Action onOpen)
    {
        if (_settingsButton is not null)
        {
            _settingsButton.Pressed += onOpen;
        }
    }

    public void ConfigureRealReview(Action onOpen)
    {
        if (_reviewButton is not null)
        {
            _reviewButton.Pressed += onOpen;
        }
    }

    public void ConfigureReviewBanner(Action onCycleCamera, Action onCloseReview)
    {
        if (_reviewCameraBtn is not null)
        {
            _reviewCameraBtn.Pressed += onCycleCamera;
        }
        if (_reviewCloseBtn is not null)
        {
            _reviewCloseBtn.Pressed += onCloseReview;
        }
    }

    /// <summary>Wires the operator panel's direct match/view action buttons to Main handlers.</summary>
    public void ConfigureMatchActions(
        Action onPrimaryToggle,
        Action onReset,
        Action onRestartUs,
        Action onRestartThem,
        Action onCycleCamera,
        Action onToggleEditor,
        Action onOpenReplay)
    {
        if (_primaryActionButton is not null) _primaryActionButton.Pressed += onPrimaryToggle;
        if (_resetButton is not null) _resetButton.Pressed += onReset;
        if (_restartUsButton is not null) _restartUsButton.Pressed += onRestartUs;
        if (_restartThemButton is not null) _restartThemButton.Pressed += onRestartThem;
        if (_cameraChipButton is not null) _cameraChipButton.Pressed += onCycleCamera;
        if (_editorButton is not null) _editorButton.Pressed += onToggleEditor;
        if (_openReplayButton is not null) _openReplayButton.Pressed += onOpenReplay;
    }

    /// <summary>Wires editor-bar buttons to shell callbacks (called once by Main after Bind).</summary>
    public void ConfigureEditor(Action onApply, Action onUndo, Action onRedo, Action onRestore,
        Action onOpen, Action onSave, Action onClose)
    {
        if (_editorApplyBtn is not null) _editorApplyBtn.Pressed += onApply;
        if (_editorUndoBtn is not null) _editorUndoBtn.Pressed += onUndo;
        if (_editorRedoBtn is not null) _editorRedoBtn.Pressed += onRedo;
        if (_editorRestoreBtn is not null) _editorRestoreBtn.Pressed += onRestore;
        if (_editorOpenBtn is not null) _editorOpenBtn.Pressed += onOpen;
        if (_editorSaveBtn is not null) _editorSaveBtn.Pressed += onSave;
        if (_editorCloseBtn is not null) _editorCloseBtn.Pressed += onClose;
    }

    /// <summary>Wires editor bottom context-pill buttons (blocks/snap/rotation) to LayoutEditor actions.</summary>
    public void ConfigureEditorContext(
        Action onAddBlock,
        Action onToggleBlockKind,
        Action onRemoveBlock,
        Action onToggleSnap,
        Action onRotateCcw,
        Action onRotateCw)
    {
        if (_editorAddBlockBtn is not null) _editorAddBlockBtn.Pressed += onAddBlock;
        if (_editorToggleKindBtn is not null) _editorToggleKindBtn.Pressed += onToggleBlockKind;
        if (_editorRemoveBlockBtn is not null) _editorRemoveBlockBtn.Pressed += onRemoveBlock;
        if (_editorSnapBtn is not null) _editorSnapBtn.Pressed += onToggleSnap;
        if (_editorRotateCcwBtn is not null) _editorRotateCcwBtn.Pressed += onRotateCcw;
        if (_editorRotateCwBtn is not null) _editorRotateCwBtn.Pressed += onRotateCw;
    }

    /// <summary>Connects the timeline slider to a seek callback (main thread hook).</summary>
    public void ConfigureTimeline(Action<long> seek)
    {
        if (_timeline is null)
        {
            return;
        }
        _timeline.ValueChanged += value =>
        {
            if (_syncingSlider)
            {
                return;
            }
            seek((long)value + 1);
        };
    }

    // ---------- 通知与状态刷新 ----------

    /// <summary>
    /// Surfaces a settings-panel preflight outcome on the existing controller
    /// status line. Presentation only; the next driver status update naturally
    /// replaces it once a match starts.
    /// </summary>
    public void ShowPreflightNotice(string role, bool ok, string message)
    {
        var roleLabel = role == RoleNames.Us ? "我方" : "对手";
        ShowNotice($"预检 {roleLabel} {(ok ? "通过" : "失败")} · {message}", ok);
    }

    /// <summary>
    /// 壳层级提示 (设置保存/视觉源装配/驱动): 与预检共用同一条状态框，下一场开赛后
    /// 由 driver 状态自然覆盖。只做呈现，不参与任何仿真状态。
    /// </summary>
    public void ShowNotice(string message, bool ok)
    {
        if (_controllerStatus is null || _controllerStatusBox is null)
        {
            return;
        }
        _controllerNoticeActive = true;
        _controllerStatusBox.Visible = true;
        _controllerStatus.Text = message;
        var accent = ok ? UiTheme.AccentGreen : UiTheme.AccentRed;
        _controllerStatus.AddThemeColorOverride("font_color", accent);
        _controllerStatusBox.AddThemeStyleboxOverride("panel",
            UiTheme.MakeSideAccentCardStyle(accent, UiTheme.SurfaceInset, UiTheme.RadiusControl, 8, 5));
    }

    /// <summary>
    /// Shows a transient message on the top scoreboard notice strip (e.g. rejected shortcut),
    /// so the reason is visible in windowed runs without altering simulation state.
    /// </summary>
    public void ShowNotice(string text, double seconds = 5.0)
    {
        _notice = text;
        _noticeUntilMs = Time.GetTicksMsec() + (ulong)(Math.Max(0.1, seconds) * 1000.0);
        _noticeSeq++;
    }

    /// <summary>当前装配的控制器来源；装配变化时由 Main 刷新，warning=true 标红告警。</summary>
    public void UpdateControllerSources(string usSource, string themSource, bool warning)
    {
        if (_controllerSource is null)
        {
            return;
        }
        var text = $"控制器  我方 {usSource}  ·  对手 {themSource}";
        if (_controllerSource.Text == text && _controllerSourceWarning == warning)
        {
            return;
        }
        _controllerSourceWarning = warning;
        _controllerSource.Text = text;
        _controllerSource.AddThemeColorOverride("font_color", warning ? UiTheme.AccentRed : UiTheme.AccentGreen);
    }

    /// <summary>Shows external-controller lifecycle/fault status without touching match rules.</summary>
    public void UpdateControllerStatus(DesktopLiveStatus? status)
    {
        if (_controllerStatus is null || _controllerStatusBox is null)
        {
            return;
        }
        if (status is null || (!status.UsController.Configured && !status.ThemController.Configured))
        {
            _controllerStatusBox.Visible = _controllerNoticeActive;
            return;
        }
        _controllerNoticeActive = false;
        _controllerStatusBox.Visible = true;
        var handoff = status.HandoffReason is not null
            ? " · 展演未交接（回退内置 FSM）"
            : status.Handoff is not null ? $" · {status.Handoff}" : "";
        _controllerStatus.Text = $"策略  我方 {ControllerStatusLine(status.UsController)}"
            + $" · 对手 {ControllerStatusLine(status.ThemController)}{handoff}";
        var usUnavailable = status.UsController.Configured && !status.UsController.Running;
        var hasFault = status.DriverFault is not null || status.HandoffReason is not null
            || status.UsController.Faults > 0 || status.ThemController.Faults > 0 || usUnavailable;
        var accent = hasFault ? UiTheme.AccentRed : UiTheme.AccentGreen;
        _controllerStatus.AddThemeColorOverride("font_color", accent);
        _controllerStatusBox.AddThemeStyleboxOverride("panel",
            UiTheme.MakeSideAccentCardStyle(accent, UiTheme.SurfaceInset, UiTheme.RadiusControl, 8, 5));
    }

    /// <summary>Refreshes editor-bar and context-pill content; hidden when not editing.</summary>
    public void UpdateEditor(bool active, string selected, string inspector, string status, bool canApply,
        bool hasSelectedBlock = false, bool snapEnabled = true)
    {
        _editorActive = active;
        SyncModeVisibility();
        if (!active)
        {
            return;
        }

        if (_editorSelectedLabel is not null)
        {
            _editorSelectedLabel.Text = $"选中: {selected}";
        }
        if (_editorPoseLabel is not null)
        {
            // 底部浮动工具胶囊已常驻显示"吸附: 开/关 S"，顶栏只展示紧凑坐标避免 1.4× 贴边
            // (不改动 LayoutEditor.InspectorLine 本体，确保 --edit-smoke 断言不变)。
            var compactPose = inspector
                .Replace("位姿 ", "", StringComparison.Ordinal)
                .Replace(" 吸附=开", "", StringComparison.Ordinal)
                .Replace(" 吸附=关", "", StringComparison.Ordinal);
            _editorPoseLabel.Text = compactPose;
        }
        if (_editorStatusLabel is not null)
        {
            _editorStatusLabel.Text = string.IsNullOrEmpty(status)
                ? "拖动移动所选对象 · 方向键微调 0.05m"
                : status;
            _editorStatusLabel.AddThemeColorOverride("font_color", canApply ? UiTheme.AccentGreen : UiTheme.AccentAmber);
        }
        if (_editorApplyBtn is not null)
        {
            _editorApplyBtn.Disabled = !canApply;
            _editorApplyBtn.Text = canApply ? "应用 Enter" : "不可应用";
        }
        if (_editorToggleKindBtn is not null)
        {
            _editorToggleKindBtn.Disabled = !hasSelectedBlock;
        }
        if (_editorRemoveBlockBtn is not null)
        {
            _editorRemoveBlockBtn.Disabled = !hasSelectedBlock;
        }
        if (_editorSnapBtn is not null)
        {
            var snapText = snapEnabled ? "吸附: 开  S" : "吸附: 关  S";
            if (_editorSnapBtn.Text != snapText)
            {
                _editorSnapBtn.Text = snapText;
                UiTheme.StyleButton(_editorSnapBtn, UiButtonVariant.ToggleChip, UiTheme.AccentBlue, active: snapEnabled, padX: 10, padY: 4);
            }
        }
    }

    /// <summary>Refreshes all HUD content from the latest render frame + shell state.</summary>
    public void UpdateFrame(RenderFrame frame, SessionMode mode, long replayTick, long replayTotal,
        bool replayPlaying, CameraMode camera, float cameraYawDeg = 0f)
    {
        var hud = frame.Hud;
        var yawKey = (int)MathF.Round(cameraYawDeg);
        if (_notice is not null && Time.GetTicksMsec() >= _noticeUntilMs)
        {
            _notice = null;
            _noticeSeq++;
        }
        if (hud.Tick == _lastTick && mode == _lastMode && replayTick == _lastReplayTick
            && replayPlaying == _lastPlaying && camera == _lastCamera && yawKey == _lastYaw
            && _noticeSeq == _lastNoticeSeq)
        {
            return;
        }
        (_lastTick, _lastMode, _lastReplayTick, _lastPlaying, _lastCamera, _lastYaw, _lastNoticeSeq) =
            (hud.Tick, mode, replayTick, replayPlaying, camera, yawKey, _noticeSeq);

        // 1. 顶部赛况条
        var phaseName = hud.Done ? "已结束"
            : hud.Paused ? "暂停中"
            : hud.Phase == MatchPhase.Prep ? "发令准备"
            : hud.Phase == MatchPhase.Run ? "进行中" : "其他";
        var phaseColor = hud.Done ? UiTheme.AccentRed
            : hud.Paused ? UiTheme.AccentAmber
            : hud.Phase == MatchPhase.Prep ? UiTheme.AccentBlue : UiTheme.AccentGreen;

        _modeTag!.Text = $"{(mode == SessionMode.Replay ? "REPLAY" : "LIVE")} · {MatchEngine.CoreVersion}";
        UiTheme.UpdateBadge(_phasePill!, _phaseLabel!, phaseName, phaseColor);

        _scoreUsLabel!.Text = $"{hud.ScoreUs:0.#}";
        _scoreThemLabel!.Text = $"{hud.ScoreThem:0.#}";
        _timerLabel!.Text = $"{hud.Timer:0.0} s";
        _timerLabel.AddThemeColorOverride("font_color",
            hud.Timer <= 10.0 && !hud.Done && hud.Phase == MatchPhase.Run ? UiTheme.AccentRed : UiTheme.AccentAmber);

        var noticeText = _notice
            ?? (hud.Done
                ? $"终局 · {WinnerText(hud)} · {hud.DoneReason}"
                : hud.ScoreClockPhase is not null
                    ? ScoreClockText(hud)
                    : hud.Paused ? "比赛已暂停 · 点击继续或按 P 恢复" : null);
        var hasNotice = !string.IsNullOrEmpty(noticeText);
        _noticeDivider!.Visible = hasNotice;
        _noticeLine!.Visible = hasNotice;
        if (hasNotice)
        {
            _noticeLine.Text = noticeText!;
            _noticeLine.AddThemeColorOverride("font_color", _notice is not null
                ? UiTheme.AccentAmber
                : hud.Done ? UiTheme.AccentRed : UiTheme.AccentAmber);
        }

        // 2. 左上双车遥测与计分明细
        var us = frame.Us;
        var them = frame.Them;
        UiTheme.UpdateBadge(_usStateBadgePill!, _usStateBadgeText!, ShortState(us.State), UiTheme.AccentBlue);
        _usActionLabel!.Text = us.Action ?? "待命";
        UiTheme.UpdateBadge(_themStateBadgePill!, _themStateBadgeText!, ShortState(them.State), UiTheme.AccentRed);
        _themActionLabel!.Text = them.Action ?? "待命";
        _penaltyLabel!.Text = $"重启判罚  蓝 {hud.RestartPenaltyUs:0.#} · 红 {hud.RestartPenaltyThem:0.#}";
        _breakdownLabel!.Text = $"得分明细  蓝 {BreakdownLine(hud.BreakdownUs)} · 红 {BreakdownLine(hud.BreakdownThem)}";

        // 3. 右上操作台按钮状态联动
        var azimuth = MathF.Abs(cameraYawDeg) >= 1f ? $" {NormalizedAzimuth(cameraYawDeg):0}°" : "";
        _cameraChipButton!.Text = $"镜头: {CameraName(camera)}{azimuth}  C";

        var isLive = mode == SessionMode.Live;
        var isLiveActive = isLive && hud.Phase == MatchPhase.Run && !hud.Done;
        var isLivePrep = isLive && hud.Phase == MatchPhase.Prep && !hud.Done;

        UpdatePrimaryActionButton(isLive, isLivePrep, isLiveActive, hud.Paused, hud.Done);
        _restartUsButton!.Disabled = !isLiveActive;
        _restartThemButton!.Disabled = !isLiveActive;
        _editorButton!.Disabled = !isLivePrep;
        _openReplayButton!.Disabled = _editorActive;

        // 4. 左下事件流 (保留智能底部跟随)
        _eventsCountLabel!.Text = $"{hud.RecentEvents.Count} 条";
        var eventsText = hud.RecentEvents.Count > 0
            ? string.Join("\n", hud.RecentEvents.Select(EventLine))
            : "(暂无事件)";
        if (_eventsBody!.Text != eventsText)
        {
            var scroll = _eventsBody.GetVScrollBar();
            var atBottom = _eventsBody.Text.Length == 0 || scroll.MaxValue <= scroll.Page
                || scroll.Value >= scroll.MaxValue - scroll.Page - 1;
            _eventsBody.ScrollFollowing = atBottom;
            _eventsBody.Text = eventsText;
        }

        // 5. 底部回放条
        SyncModeVisibility();
        if (_playButton is not null)
        {
            _playButton.Text = replayPlaying ? "❚❚ 暂停" : "▶ 播放";
        }
        if (_replayTick is not null)
        {
            _replayTick.Text = replayTotal > 0 ? $"tick {replayTick}/{replayTotal}" : "tick -- / --";
        }
        if (_timeline is not null && replayTotal > 1)
        {
            _timeline.MaxValue = replayTotal - 1;
            SyncSlider(replayTick - 1);
        }
    }

    private void UpdatePrimaryActionButton(bool isLive, bool isLivePrep, bool isLiveActive, bool paused, bool done)
    {
        if (_primaryActionButton is null)
        {
            return;
        }
        string key;
        string text;
        bool disabled;
        Color accent;
        if (!isLive)
        {
            key = "replay";
            text = "回放模式 · 使用底部控制条";
            disabled = true;
            accent = UiTheme.AccentBlue;
        }
        else if (done)
        {
            key = "done";
            text = "比赛已结束 · 按 F5 重置";
            disabled = true;
            accent = UiTheme.AccentRed;
        }
        else if (isLivePrep)
        {
            key = "prep";
            text = "▶  发令开赛   Enter";
            disabled = false;
            accent = UiTheme.AccentGreen;
        }
        else if (paused)
        {
            key = "paused";
            text = "▶  继续比赛   P";
            disabled = false;
            accent = UiTheme.AccentGreen;
        }
        else if (isLiveActive)
        {
            key = "running";
            text = "❚❚  暂停比赛   P";
            disabled = false;
            accent = UiTheme.AccentAmber;
        }
        else
        {
            key = "other";
            text = "等待状态同步";
            disabled = true;
            accent = UiTheme.AccentBlue;
        }

        _primaryActionButton.Text = text;
        _primaryActionButton.Disabled = disabled;
        if (_primaryButtonStyleKey != key)
        {
            _primaryButtonStyleKey = key;
            UiTheme.StyleButton(_primaryActionButton,
                disabled ? UiButtonVariant.Secondary : UiButtonVariant.Primary,
                accent, padX: 10, padY: 6);
        }
    }

    // ---------- 通用构建与格式化 ----------

    private static PanelContainer MakeFloatingCard(Vector2 minimumSize, Color? accentTop, int padX, int padY)
    {
        var panel = new PanelContainer
        {
            CustomMinimumSize = minimumSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        panel.AddThemeStyleboxOverride("panel", UiTheme.MakeCardStyle(UiTheme.SurfaceBase, accentTop, UiTheme.RadiusCard, padX, padY));
        return panel;
    }

    private static Button MakeActionButton(
        string text,
        UiButtonVariant variant,
        Color accent,
        Vector2 minimumSize,
        int padX = 10,
        int padY = 5,
        bool active = false)
    {
        var button = new Button
        {
            Text = text,
            CustomMinimumSize = minimumSize,
            FocusMode = FocusModeEnum.None,
        };
        UiTheme.StyleButton(button, variant, accent, active, padX, padY);
        return button;
    }

    private static void SetAnchoredRect(Control control, float anchorLeft, float anchorTop,
        float anchorRight, float anchorBottom, float offsetLeft, float offsetTop,
        float offsetRight, float offsetBottom)
    {
        control.AnchorLeft = anchorLeft;
        control.AnchorTop = anchorTop;
        control.AnchorRight = anchorRight;
        control.AnchorBottom = anchorBottom;
        control.OffsetLeft = offsetLeft;
        control.OffsetTop = offsetTop;
        control.OffsetRight = offsetRight;
        control.OffsetBottom = offsetBottom;
    }

    private bool _syncingSlider;
    private long _sliderTick = -1;

    private long _lastTick = -1;
    private SessionMode _lastMode;
    private long _lastReplayTick = -1;
    private bool _lastPlaying;
    private CameraMode _lastCamera;
    private int _lastYaw;

    private void SyncSlider(long index)
    {
        if (_timeline is null || index == _sliderTick)
        {
            return;
        }
        _sliderTick = index;
        _syncingSlider = true;
        _timeline.Value = index;
        _syncingSlider = false;
    }

    private static string ControllerStatusLine(DesktopControllerStatus controller)
    {
        if (controller.Mode == ControllerModes.BuiltIn)
        {
            return "内置 FSM";
        }
        if (controller.Mode == ControllerModes.Mbri)
        {
            return "内置 MBri";
        }
        if (controller.Faults > 0)
        {
            return $"外部·故障 {controller.Faults}（{controller.LastFault}）";
        }
        if (!controller.Running)
        {
            return controller.LastFault.Length > 0 ? $"外部·{controller.LastFault}" : "外部·已退出 → 停车";
        }
        return "外部·在线";
    }

    private static string CameraName(CameraMode mode) => mode switch
    {
        CameraMode.Overview => "概览",
        CameraMode.Follow => "跟随",
        _ => "俯视",
    };

    private static string ShortState(string? state)
        => string.IsNullOrWhiteSpace(state) ? "UNKNOWN" : state;

    private static readonly (string Key, string Name)[] BreakdownOrder =
    [
        ("drop", "掉台"), ("clock", "读秒"), ("block_buff", "推增益"),
        ("block_debuff", "对方减益"), ("restart", "重启"), ("penalty", "判罚"), ("inactivity", "消极"),
    ];

    /// <summary>Per-source score subtotals in 评分表 order, zero entries omitted.</summary>
    private static string BreakdownLine(IReadOnlyDictionary<string, double>? breakdown)
    {
        if (breakdown is null || breakdown.Count == 0)
        {
            return "—";
        }
        var parts = BreakdownOrder
            .Select(b => (b.Name, Value: breakdown.GetValueOrDefault(b.Key)))
            .Where(p => p.Value != 0)
            .Select(p => $"{p.Name}{p.Value:0.#}")
            .ToList();
        var extra = breakdown.Keys.Count(k => !BreakdownOrder.Any(b => b.Key == k) && Math.Abs(breakdown.GetValueOrDefault(k)) > 0.001);
        if (parts.Count == 0)
        {
            return "—";
        }
        return string.Join("·", parts) + (extra > 0 ? " 等" : "");
    }

    private static string WinnerText(HudState hud)
        => hud.ScoreUs > hud.ScoreThem ? "蓝方胜"
        : hud.ScoreThem > hud.ScoreUs ? "红方胜" : "平局";

    /// <summary>Score-clock hint: the side ON stage gains +1 every 10s while the other is off.</summary>
    private static string ScoreClockText(HudState hud)
    {
        var onStage = hud.ScoreClockPhase == "us_only" ? "蓝方" : "红方";
        var offStage = hud.ScoreClockPhase == "us_only" ? "红方" : "蓝方";
        var remaining = Math.Max(0, 10 - hud.ScoreClockSeconds);
        return $"读秒中 · {offStage}台下，{onStage}每 10s +1（剩 {remaining:0.0}s）";
    }

    /// <summary>Yaw normalized to [0, 180) for display (camera heading is half-turn symmetric).</summary>
    private static float NormalizedAzimuth(float yawDeg)
    {
        var y = yawDeg % 180f;
        if (y < 0)
        {
            y += 180f;
        }
        return y;
    }

    /// <summary>One feed line as BBCode, colored by category (referee/score/FSM).</summary>
    private static string EventLine(string msg)
    {
        var color = msg.StartsWith("[referee]", StringComparison.Ordinal) ? "f2bd4f"
            : msg.StartsWith("[fsm]", StringComparison.Ordinal) ? "8ea0b8"
            : "4cd4a3";
        return $"[color=#{color}]{msg.Replace("[", "[lb]", StringComparison.Ordinal)}[/color]";
    }
}
