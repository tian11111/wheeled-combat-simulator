// 桌面端统一视觉语言 (深色精密赛控台 / Tactical Telemetry Glass)。
// 集中管理色彩令牌、三阶表面明度、系统字体分级(含等宽数字)、共享 Godot Theme 与组件样式工厂；
// 供 HudPanel / SettingsPanel / RealMatchReviewPanel 共同消费，消除各面板硬编码样式断层。
// 纯表现层工具，不参与任何仿真规则、协议或快照计算。

using Godot;

namespace Sim.GodotShell;

public enum UiButtonVariant
{
    Primary,
    Secondary,
    Ghost,
    Danger,
    NavItem,
    ToggleChip,
}

public static class UiTheme
{
    // ---------- 色彩与三阶表面令牌 ----------

    /// <summary>模态弹窗背景暗化遮罩。</summary>
    public static readonly Color SurfaceBackdrop = new(0.020f, 0.030f, 0.052f, 0.74f);

    /// <summary>一阶表面: HUD 卡片、浮动工具条、右侧复盘抽屉主底面。</summary>
    public static readonly Color SurfaceBase = new(0.052f, 0.073f, 0.108f, 0.86f);

    /// <summary>模态主体表面: 设置页高对比阅读底面。</summary>
    public static readonly Color SurfaceModal = new(0.058f, 0.080f, 0.118f, 0.95f);

    /// <summary>二阶抬升表面: 子卡片、表单分区、输入框与次级按钮常态底。</summary>
    public static readonly Color SurfaceRaised = new(0.092f, 0.125f, 0.178f, 0.92f);

    /// <summary>三阶浮层/悬停表面: 按钮、导航项与下拉菜单悬停底。</summary>
    public static readonly Color SurfaceHover = new(0.135f, 0.180f, 0.252f, 0.96f);

    /// <summary>按下态表面。</summary>
    public static readonly Color SurfacePressed = new(0.168f, 0.224f, 0.312f, 0.98f);

    /// <summary>禁用/只读态表面。</summary>
    public static readonly Color SurfaceDisabled = new(0.046f, 0.064f, 0.094f, 0.76f);

    /// <summary>内凹槽表面: 事件流、复盘日志框、导航侧栏、滑块槽底。</summary>
    public static readonly Color SurfaceInset = new(0.036f, 0.052f, 0.080f, 0.92f);

    /// <summary>微边框: 常规 1px 轮廓与分隔线。</summary>
    public static readonly Color BorderSubtle = new(0.30f, 0.42f, 0.58f, 0.36f);

    /// <summary>默认控件边框。</summary>
    public static readonly Color BorderDefault = new(0.34f, 0.48f, 0.66f, 0.54f);

    /// <summary>高亮/聚焦/模态外框边框。</summary>
    public static readonly Color BorderStrong = new(0.42f, 0.64f, 0.88f, 0.84f);

    /// <summary>主文字色。</summary>
    public static readonly Color TextPrimary = new(0.93f, 0.95f, 0.98f, 1.0f);

    /// <summary>次文字色 (字段标签、说明文案)。</summary>
    public static readonly Color TextSecondary = new(0.69f, 0.76f, 0.85f, 1.0f);

    /// <summary>弱化文字色 (禁用项、非当前来源说明、占位提示)。</summary>
    public static readonly Color TextMuted = new(0.50f, 0.58f, 0.68f, 1.0f);

    /// <summary>蓝方 / 我方阵营与主交互强调色。</summary>
    public static readonly Color AccentBlue = new(0.35f, 0.68f, 0.99f, 1.0f);

    /// <summary>红方 / 对手阵营与故障告警色。</summary>
    public static readonly Color AccentRed = new(0.95f, 0.44f, 0.45f, 1.0f);

    /// <summary>在线 / 运行中 / 主确认强调色。</summary>
    public static readonly Color AccentGreen = new(0.28f, 0.82f, 0.63f, 1.0f);

    /// <summary>暂停 / 读秒 / 编辑 / 复盘模式 / 实验性提示色。</summary>
    public static readonly Color AccentAmber = new(0.95f, 0.74f, 0.31f, 1.0f);

    // ---------- 几何与圆角常量 ----------

    public const int RadiusModal = 12;
    public const int RadiusCard = 8;
    public const int RadiusControl = 6;
    public const int RadiusPill = 10;

    // ---------- 系统字体分级 (零外部字体二进制依赖) ----------

    private static Font? _sansRegular;
    private static Font? _sansSemiBold;
    private static Font? _sansBold;
    private static Font? _monoRegular;
    private static Font? _monoBold;
    private static Theme? _sharedTheme;

    private static readonly string[] SansNames =
    [
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Noto Sans CJK SC",
        "Segoe UI",
    ];

    private static readonly string[] MonoNames =
    [
        "Cascadia Mono",
        "JetBrains Mono",
        "Consolas",
        "DejaVu Sans Mono",
        "Microsoft YaHei UI",
    ];

    public static Font SansRegular => _sansRegular ??= CreateSystemFont(SansNames, 400);
    public static Font SansSemiBold => _sansSemiBold ??= CreateSystemFont(SansNames, 600);
    public static Font SansBold => _sansBold ??= CreateSystemFont(SansNames, 700);
    public static Font MonoRegular => _monoRegular ??= CreateSystemFont(MonoNames, 400);
    public static Font MonoBold => _monoBold ??= CreateSystemFont(MonoNames, 700);

    /// <summary>初始化全局系统字体与分级字重；失败时静默回退内置字体，不阻断启动。</summary>
    public static void InitializeFonts()
    {
        try
        {
            ThemeDB.FallbackFont = SansRegular;
            _ = SansSemiBold;
            _ = SansBold;
            _ = MonoRegular;
            _ = MonoBold;
        }
        catch (Exception e)
        {
            GD.Print($"[ui] 默认字体初始化回退内置: {e.Message}");
        }
    }

    private static Font CreateSystemFont(string[] names, int weight)
    {
        try
        {
            return new SystemFont
            {
                FontNames = names,
                FontWeight = weight,
                SubpixelPositioning = TextServer.SubpixelPositioning.Auto,
            };
        }
        catch
        {
            return ThemeDB.FallbackFont;
        }
    }

    // ---------- 共享 Godot Theme ----------

    /// <summary>返回桌面端所有界面共用的基础 Theme，统一滚动条、滑块、输入与弹出菜单。</summary>
    public static Theme GetSharedTheme()
    {
        if (_sharedTheme is not null)
        {
            return _sharedTheme;
        }

        var theme = new Theme
        {
            DefaultFont = SansRegular,
            DefaultFontSize = 12,
        };

        // Label 默认主色
        theme.SetColor("font_color", "Label", TextPrimary);

        // Button 默认次级态
        theme.SetColor("font_color", "Button", TextPrimary);
        theme.SetColor("font_hover_color", "Button", TextPrimary);
        theme.SetColor("font_pressed_color", "Button", TextPrimary);
        theme.SetColor("font_disabled_color", "Button", TextMuted);
        theme.SetStylebox("normal", "Button", MakeBox(SurfaceRaised, BorderDefault, RadiusControl, 10, 6));
        theme.SetStylebox("hover", "Button", MakeBox(SurfaceHover, BorderStrong, RadiusControl, 10, 6));
        theme.SetStylebox("pressed", "Button", MakeBox(SurfacePressed, AccentBlue, RadiusControl, 10, 6));
        theme.SetStylebox("disabled", "Button", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, 10, 6));
        theme.SetStylebox("focus", "Button", MakeFocusBox(AccentBlue, RadiusControl));

        // LineEdit
        theme.SetColor("font_color", "LineEdit", TextPrimary);
        theme.SetColor("font_placeholder_color", "LineEdit", TextMuted);
        theme.SetColor("font_uneditable_color", "LineEdit", TextSecondary);
        theme.SetColor("selection_color", "LineEdit", new Color(AccentBlue, 0.35f));
        theme.SetColor("caret_color", "LineEdit", AccentBlue);
        theme.SetStylebox("normal", "LineEdit", MakeBox(SurfaceInset, BorderDefault, RadiusControl, 8, 5));
        theme.SetStylebox("focus", "LineEdit", MakeBox(SurfaceRaised, AccentBlue, RadiusControl, 8, 5));
        theme.SetStylebox("read_only", "LineEdit", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, 8, 5));

        // TextEdit (复盘详情/只读日志框)
        theme.SetColor("font_color", "TextEdit", TextPrimary);
        theme.SetColor("font_readonly_color", "TextEdit", new Color(0.84f, 0.90f, 0.96f));
        theme.SetColor("selection_color", "TextEdit", new Color(AccentBlue, 0.35f));
        theme.SetStylebox("normal", "TextEdit", MakeBox(SurfaceInset, BorderSubtle, RadiusControl, 10, 8));
        theme.SetStylebox("read_only", "TextEdit", MakeBox(SurfaceInset, BorderSubtle, RadiusControl, 10, 8));
        theme.SetStylebox("focus", "TextEdit", MakeBox(SurfaceInset, BorderStrong, RadiusControl, 10, 8));

        // OptionButton + PopupMenu (消除系统默认灰弹出菜单)
        theme.SetColor("font_color", "OptionButton", TextPrimary);
        theme.SetColor("font_hover_color", "OptionButton", TextPrimary);
        theme.SetColor("font_disabled_color", "OptionButton", TextMuted);
        theme.SetStylebox("normal", "OptionButton", MakeBox(SurfaceRaised, BorderDefault, RadiusControl, 10, 6));
        theme.SetStylebox("hover", "OptionButton", MakeBox(SurfaceHover, BorderStrong, RadiusControl, 10, 6));
        theme.SetStylebox("pressed", "OptionButton", MakeBox(SurfacePressed, AccentBlue, RadiusControl, 10, 6));
        theme.SetStylebox("disabled", "OptionButton", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, 10, 6));

        var popupPanel = MakeBox(SurfaceModal, BorderStrong, RadiusCard, 6, 6);
        popupPanel.ShadowColor = new Color(0, 0, 0, 0.45f);
        popupPanel.ShadowSize = 12;
        popupPanel.ShadowOffset = new Vector2(0, 4);
        theme.SetStylebox("panel", "PopupMenu", popupPanel);
        theme.SetStylebox("hover", "PopupMenu", MakeBox(SurfaceHover, new Color(AccentBlue, 0.45f), 5, 8, 4));
        theme.SetStylebox("separator", "PopupMenu", MakeSeparatorStyle());
        theme.SetColor("font_color", "PopupMenu", TextPrimary);
        theme.SetColor("font_hover_color", "PopupMenu", TextPrimary);
        theme.SetColor("font_disabled_color", "PopupMenu", TextMuted);

        // CheckButton / CheckBox
        foreach (var type in new[] { "CheckButton", "CheckBox" })
        {
            theme.SetColor("font_color", type, TextPrimary);
            theme.SetColor("font_hover_color", type, TextPrimary);
            theme.SetColor("font_pressed_color", type, AccentGreen);
            theme.SetColor("font_hover_pressed_color", type, AccentGreen);
            theme.SetColor("font_disabled_color", type, TextMuted);
            theme.SetStylebox("normal", type, MakeEmptyBox(4, 2));
            theme.SetStylebox("hover", type, MakeBox(new Color(SurfaceHover, 0.45f), Colors.Transparent, RadiusControl, 4, 2, borderWidth: 0));
            theme.SetStylebox("pressed", type, MakeEmptyBox(4, 2));
            theme.SetStylebox("hover_pressed", type, MakeBox(new Color(SurfaceHover, 0.45f), Colors.Transparent, RadiusControl, 4, 2, borderWidth: 0));
            theme.SetStylebox("focus", type, MakeFocusBox(AccentBlue, RadiusControl));
        }

        // HSlider (回放时间轴 + 实车复盘时间轴)
        var track = new StyleBoxFlat
        {
            BgColor = SurfaceInset,
            BorderColor = BorderSubtle,
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3,
            CornerRadiusBottomRight = 3,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
        };
        track.SetBorderWidthAll(1);
        var fill = new StyleBoxFlat
        {
            BgColor = new Color(AccentBlue, 0.72f),
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3,
            CornerRadiusBottomRight = 3,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
        };
        var fillHighlight = new StyleBoxFlat
        {
            BgColor = AccentBlue,
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3,
            CornerRadiusBottomRight = 3,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
        };
        theme.SetStylebox("slider", "HSlider", track);
        theme.SetStylebox("grabber_area", "HSlider", fill);
        theme.SetStylebox("grabber_area_highlight", "HSlider", fillHighlight);
        theme.SetIcon("grabber", "HSlider", CreateSliderGrabberTexture(AccentBlue, new Color(0.92f, 0.96f, 1.0f)));
        theme.SetIcon("grabber_highlight", "HSlider", CreateSliderGrabberTexture(new Color(0.55f, 0.80f, 1.0f), Colors.White));
        theme.SetIcon("grabber_disabled", "HSlider", CreateSliderGrabberTexture(TextMuted, SurfaceRaised));

        // ScrollBar (纤细现代深色滚动条)
        var scrollTrack = new StyleBoxFlat
        {
            BgColor = new Color(SurfaceInset, 0.55f),
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            ContentMarginLeft = 2,
            ContentMarginRight = 2,
            ContentMarginTop = 2,
            ContentMarginBottom = 2,
        };
        var grabber = MakeBox(new Color(0.32f, 0.44f, 0.60f, 0.62f), Colors.Transparent, 4, 2, 2, borderWidth: 0);
        var grabberHover = MakeBox(new Color(0.42f, 0.58f, 0.78f, 0.85f), Colors.Transparent, 4, 2, 2, borderWidth: 0);
        var grabberPressed = MakeBox(new Color(AccentBlue, 0.90f), Colors.Transparent, 4, 2, 2, borderWidth: 0);
        foreach (var bar in new[] { "VScrollBar", "HScrollBar" })
        {
            theme.SetStylebox("scroll", bar, scrollTrack);
            theme.SetStylebox("grabber", bar, grabber);
            theme.SetStylebox("grabber_highlight", bar, grabberHover);
            theme.SetStylebox("grabber_pressed", bar, grabberPressed);
        }

        // TabContainer (隐藏页头时作为干净容器，保留页头时同样契合深色赛控台)
        theme.SetStylebox("panel", "TabContainer", MakeEmptyBox(0, 0));
        theme.SetStylebox("tabbar_background", "TabContainer", MakeEmptyBox(0, 0));
        theme.SetStylebox("tab_unselected", "TabContainer", MakeBox(SurfaceInset, BorderSubtle, RadiusControl, 12, 6));
        theme.SetStylebox("tab_hovered", "TabContainer", MakeBox(SurfaceHover, BorderDefault, RadiusControl, 12, 6));
        var tabSelected = MakeBox(SurfaceRaised, BorderStrong, RadiusControl, 12, 6);
        tabSelected.BorderWidthTop = 2;
        tabSelected.BorderColor = AccentBlue;
        theme.SetStylebox("tab_selected", "TabContainer", tabSelected);
        theme.SetColor("font_unselected_color", "TabContainer", TextSecondary);
        theme.SetColor("font_hovered_color", "TabContainer", TextPrimary);
        theme.SetColor("font_selected_color", "TabContainer", TextPrimary);

        // HSeparator / VSeparator
        theme.SetStylebox("separator", "HSeparator", MakeSeparatorStyle());
        theme.SetStylebox("separator", "VSeparator", MakeVerticalSeparatorStyle());

        // TooltipPanel
        var tooltip = MakeBox(SurfaceModal, BorderStrong, RadiusControl, 10, 6);
        tooltip.ShadowColor = new Color(0, 0, 0, 0.45f);
        tooltip.ShadowSize = 8;
        tooltip.ShadowOffset = new Vector2(0, 3);
        theme.SetStylebox("panel", "TooltipPanel", tooltip);
        theme.SetColor("font_color", "TooltipLabel", TextPrimary);
        theme.SetFontSize("font_size", "TooltipLabel", 12);

        _sharedTheme = theme;
        return theme;
    }

    // ---------- StyleBox 工厂 ----------

    /// <summary>HUD 浮动主卡片 / 顶栏 / 抽屉样式 (克制 1px 微边框 + 可选顶部细强调线)。</summary>
    public static StyleBoxFlat MakeCardStyle(
        Color? surface = null,
        Color? accentTop = null,
        int radius = RadiusCard,
        int padX = 12,
        int padY = 10,
        int shadowSize = 8)
    {
        var border = accentTop is { } accent
            ? new Color(accent, 0.48f)
            : BorderDefault;
        var style = new StyleBoxFlat
        {
            BgColor = surface ?? SurfaceBase,
            BorderColor = border,
            ShadowColor = new Color(0, 0, 0, 0.30f),
            ShadowSize = shadowSize,
            ShadowOffset = new Vector2(0, 3),
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        style.SetBorderWidthAll(1);
        if (accentTop is not null)
        {
            style.BorderWidthTop = 2;
        }
        return style;
    }

    /// <summary>左侧阵营/语义竖条子卡片 (用于双车遥测、告警卡、分区卡)。</summary>
    public static StyleBoxFlat MakeSideAccentCardStyle(
        Color accent,
        Color? surface = null,
        int radius = RadiusControl,
        int padX = 10,
        int padY = 7)
    {
        var style = new StyleBoxFlat
        {
            BgColor = surface ?? SurfaceRaised,
            BorderColor = new Color(accent, 0.62f),
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        style.SetBorderWidthAll(1);
        style.BorderWidthLeft = 3;
        return style;
    }

    /// <summary>徽章 / 胶囊标签背景 (阶段徽章、模式微标、实验性标签)。</summary>
    public static StyleBoxFlat MakeBadgeStyle(Color accent, float bgAlpha = 0.18f, float borderAlpha = 0.55f)
    {
        var style = new StyleBoxFlat
        {
            BgColor = new Color(accent, bgAlpha),
            BorderColor = new Color(accent, borderAlpha),
            CornerRadiusTopLeft = RadiusPill,
            CornerRadiusTopRight = RadiusPill,
            CornerRadiusBottomLeft = RadiusPill,
            CornerRadiusBottomRight = RadiusPill,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 2,
            ContentMarginBottom = 2,
        };
        style.SetBorderWidthAll(1);
        return style;
    }

    public static StyleBoxFlat MakeBox(
        Color bg,
        Color border,
        int radius,
        int padX,
        int padY,
        int borderWidth = 1)
    {
        var style = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        style.SetBorderWidthAll(borderWidth);
        return style;
    }

    public static StyleBoxFlat MakeEmptyBox(int padX, int padY)
        => MakeBox(Colors.Transparent, Colors.Transparent, 0, padX, padY, borderWidth: 0);

    public static StyleBoxFlat MakeFocusBox(Color accent, int radius)
    {
        var style = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = new Color(accent, 0.90f),
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
        };
        style.SetBorderWidthAll(2);
        return style;
    }

    public static StyleBoxLine MakeSeparatorStyle() => new()
    {
        Color = BorderSubtle,
        Thickness = 1,
        GrowBegin = 0,
        GrowEnd = 0,
    };

    public static StyleBoxLine MakeVerticalSeparatorStyle() => new()
    {
        Color = BorderSubtle,
        Thickness = 1,
        Vertical = true,
        GrowBegin = 2,
        GrowEnd = 2,
    };

    // ---------- 组件样式助手 ----------

    /// <summary>按主次语义为按钮应用统一变体样式。</summary>
    public static void StyleButton(
        Button button,
        UiButtonVariant variant,
        Color? accentOverride = null,
        bool active = false,
        int padX = 10,
        int padY = 5)
    {
        var accent = accentOverride ?? variant switch
        {
            UiButtonVariant.Primary => AccentGreen,
            UiButtonVariant.Danger => AccentRed,
            _ => AccentBlue,
        };

        button.AddThemeFontOverride("font", variant == UiButtonVariant.Primary ? SansSemiBold : SansRegular);
        button.AddThemeColorOverride("font_disabled_color", TextMuted);

        switch (variant)
        {
            case UiButtonVariant.Primary:
            {
                var fill = SolidPrimaryFill(accent);
                var hover = SolidPrimaryHover(accent);
                var pressed = SolidPrimaryPressed(accent);
                var border = new Color(accent, 0.78f);
                button.AddThemeColorOverride("font_color", Colors.White);
                button.AddThemeColorOverride("font_hover_color", Colors.White);
                button.AddThemeColorOverride("font_pressed_color", Colors.White);
                button.AddThemeStyleboxOverride("normal", MakeBox(fill, border, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("hover", MakeBox(hover, new Color(accent, 0.95f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("pressed", MakeBox(pressed, accent, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("disabled", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
            case UiButtonVariant.Secondary:
            {
                button.AddThemeColorOverride("font_color", TextPrimary);
                button.AddThemeColorOverride("font_hover_color", TextPrimary);
                button.AddThemeColorOverride("font_pressed_color", accent);
                button.AddThemeStyleboxOverride("normal", MakeBox(SurfaceRaised, BorderDefault, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("hover", MakeBox(SurfaceHover, new Color(accent, 0.78f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("pressed", MakeBox(SurfacePressed, accent, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("disabled", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
            case UiButtonVariant.Ghost:
            {
                button.AddThemeColorOverride("font_color", TextSecondary);
                button.AddThemeColorOverride("font_hover_color", TextPrimary);
                button.AddThemeColorOverride("font_pressed_color", accent);
                button.AddThemeStyleboxOverride("normal", MakeBox(new Color(SurfaceRaised, 0.22f), BorderSubtle, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("hover", MakeBox(SurfaceHover, BorderDefault, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("pressed", MakeBox(SurfacePressed, new Color(accent, 0.75f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("disabled", MakeBox(new Color(SurfaceDisabled, 0.45f), new Color(BorderSubtle, 0.5f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
            case UiButtonVariant.Danger:
            {
                var tint = new Color(accent, 0.14f);
                var hover = new Color(accent, 0.28f);
                var pressed = new Color(accent, 0.40f);
                button.AddThemeColorOverride("font_color", new Color(1.0f, 0.76f, 0.76f));
                button.AddThemeColorOverride("font_hover_color", Colors.White);
                button.AddThemeColorOverride("font_pressed_color", Colors.White);
                button.AddThemeStyleboxOverride("normal", MakeBox(tint, new Color(accent, 0.55f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("hover", MakeBox(hover, new Color(accent, 0.88f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("pressed", MakeBox(pressed, accent, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("disabled", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
            case UiButtonVariant.NavItem:
            {
                var normalStyle = active
                    ? MakeNavActiveStyle(accent, padX, padY)
                    : MakeBox(Colors.Transparent, Colors.Transparent, RadiusControl, padX, padY, borderWidth: 0);
                var hoverStyle = active
                    ? MakeNavActiveStyle(accent, padX, padY)
                    : MakeBox(new Color(SurfaceHover, 0.65f), Colors.Transparent, RadiusControl, padX, padY, borderWidth: 0);
                button.AddThemeFontOverride("font", active ? SansSemiBold : SansRegular);
                button.AddThemeColorOverride("font_color", active ? TextPrimary : TextSecondary);
                button.AddThemeColorOverride("font_hover_color", TextPrimary);
                button.AddThemeColorOverride("font_pressed_color", TextPrimary);
                button.AddThemeStyleboxOverride("normal", normalStyle);
                button.AddThemeStyleboxOverride("hover", hoverStyle);
                button.AddThemeStyleboxOverride("pressed", MakeNavActiveStyle(accent, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
            case UiButtonVariant.ToggleChip:
            {
                var bg = active ? new Color(accent, 0.22f) : SurfaceRaised;
                var border = active ? new Color(accent, 0.82f) : BorderDefault;
                var textColor = active ? TextPrimary : TextSecondary;
                button.AddThemeFontOverride("font", active ? SansSemiBold : SansRegular);
                button.AddThemeColorOverride("font_color", textColor);
                button.AddThemeColorOverride("font_hover_color", TextPrimary);
                button.AddThemeColorOverride("font_pressed_color", TextPrimary);
                button.AddThemeStyleboxOverride("normal", MakeBox(bg, border, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("hover", MakeBox(active ? new Color(accent, 0.30f) : SurfaceHover, new Color(accent, 0.90f), RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("pressed", MakeBox(new Color(accent, 0.36f), accent, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("disabled", MakeBox(SurfaceDisabled, BorderSubtle, RadiusControl, padX, padY));
                button.AddThemeStyleboxOverride("focus", MakeFocusBox(accent, RadiusControl));
                break;
            }
        }
    }

    private static StyleBoxFlat MakeNavActiveStyle(Color accent, int padX, int padY)
    {
        var style = MakeBox(new Color(accent, 0.16f), new Color(accent, 0.45f), RadiusControl, padX, padY);
        style.BorderWidthLeft = 3;
        style.BorderWidthTop = 0;
        style.BorderWidthRight = 0;
        style.BorderWidthBottom = 0;
        style.BorderColor = accent;
        return style;
    }

    private static Color SolidPrimaryFill(Color accent)
        => new(accent.R * 0.50f + 0.03f, accent.G * 0.50f + 0.05f, accent.B * 0.50f + 0.07f, 0.96f);

    private static Color SolidPrimaryHover(Color accent)
        => new(MathF.Min(1f, accent.R * 0.62f + 0.05f), MathF.Min(1f, accent.G * 0.62f + 0.07f), MathF.Min(1f, accent.B * 0.62f + 0.09f), 0.98f);

    private static Color SolidPrimaryPressed(Color accent)
        => new(accent.R * 0.42f + 0.02f, accent.G * 0.42f + 0.04f, accent.B * 0.42f + 0.06f, 0.98f);

    /// <summary>创建单行标签 (定宽裁剪场景使用，不开启 Autowrap)。</summary>
    public static Label CreateLabel(
        Container parent,
        string text,
        int fontSize,
        Color color,
        Font? font = null,
        Vector2? minimumSize = null,
        bool expandX = true,
        bool clipText = true)
    {
        var label = new Label
        {
            Text = text,
            CustomMinimumSize = minimumSize ?? Vector2.Zero,
            SizeFlagsHorizontal = expandX ? Control.SizeFlags.ExpandFill : Control.SizeFlags.ShrinkBegin,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ClipText = clipText,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        if (font is not null)
        {
            label.AddThemeFontOverride("font", font);
        }
        parent.AddChild(label);
        return label;
    }

    /// <summary>
    /// 创建多行自动换行说明标签。
    /// 强制 ClipText=false，避免 Godot 4.7 中 Autowrap + ClipText=true 导致最小尺寸退化为 (1,1) 而不可见。
    /// </summary>
    public static Label CreateNoteLabel(
        Container parent,
        string text,
        int fontSize,
        Color color,
        Vector2? minimumSize = null,
        Font? font = null)
    {
        var label = CreateLabel(parent, text, fontSize, color, font, minimumSize, expandX: true, clipText: false);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        return label;
    }

    /// <summary>创建胶囊徽章 (返回容器与内部文字引用，便于动态变色/改字)。</summary>
    public static (PanelContainer Pill, Label Text) CreateBadge(
        Container parent,
        string text,
        Color accent,
        int fontSize = 11,
        Font? font = null)
    {
        var pill = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        pill.AddThemeStyleboxOverride("panel", MakeBadgeStyle(accent));
        parent.AddChild(pill);

        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", accent);
        label.AddThemeFontOverride("font", font ?? SansSemiBold);
        pill.AddChild(label);
        return (pill, label);
    }

    public static void UpdateBadge(PanelContainer pill, Label label, string text, Color accent)
    {
        label.Text = text;
        label.AddThemeColorOverride("font_color", accent);
        pill.AddThemeStyleboxOverride("panel", MakeBadgeStyle(accent));
    }

    /// <summary>程序化生成抗锯齿圆点滑块抓手纹理，避免引入位图文件并替代 Godot 默认抓手。</summary>
    private static ImageTexture CreateSliderGrabberTexture(Color fill, Color rim)
    {
        const int size = 14;
        var img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        const float center = (size - 1) * 0.5f;
        const float outerR = 6.2f;
        const float innerR = 4.5f;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var d = MathF.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                if (d > outerR + 0.8f)
                {
                    img.SetPixel(x, y, Colors.Transparent);
                }
                else if (d <= innerR)
                {
                    img.SetPixel(x, y, fill);
                }
                else
                {
                    var alpha = Mathf.Clamp((outerR + 0.6f - d) / 1.2f, 0f, 1f);
                    var mix = Mathf.Clamp((d - innerR) / 1.2f, 0f, 1f);
                    var col = fill.Lerp(rim, mix);
                    img.SetPixel(x, y, new Color(col.R, col.G, col.B, alpha));
                }
            }
        }
        return ImageTexture.CreateFromImage(img);
    }
}
