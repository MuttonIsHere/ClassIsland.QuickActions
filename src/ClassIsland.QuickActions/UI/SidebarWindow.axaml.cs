// ─── SidebarWindow —— 桌面边缘侧边栏 ──────────────────────────────────────
//
// 【几何模型】一句话：窗口只有一个"可见区块"，靠窗口宽度切换 + 内容平移来伪造抽屉。
//
//   收起： 窗口宽 = 把手宽(10)，贴在屏幕边缘，垂直居中 → 屏幕上只剩一条 10×112 的把手。
//   展开： 窗口宽 = 面板宽(264) + 投影余量(26)，面板 TranslateTransform.X 从 ∓284 滑到 0。
//
//   为什么不用"窗口宽度动画"或"窗口位置动画"：
//   · 宽度动画：Win32 分层窗口每帧 Resize 会撕裂、闪白，帧率越高越明显；
//   · 位置动画：窗口要移出屏幕，任务栏/DWM 会跟着抖动，多屏下还会被系统拉回；
//   · 本方案：宽度只在动画首尾各改一次（此刻内容在窗外，肉眼无感），
//     滑动全程只改 TranslateTransform.X —— 纯 GPU 合成，60fps 不重新布局。
//
// 【不抢焦点】三道保险：
//   ① XAML：ShowActivated=False、ShowInTaskbar=False、Topmost=True
//   ② 原生：WS_EX_NOACTIVATE —— 点面板里的按钮也不会激活窗口，PPT/浏览器前台不变
//   ③ 原生：WS_EX_TOOLWINDOW —— 不进 Alt+Tab 列表
//
// 【点外部收回】窗口不激活，就收不到"别处被点"的消息，只能挂 WH_MOUSE_LL 只读钩子，
//   看到坐标落在窗口外就收回，并把消息原样放行（不影响被点的那个程序）。

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;
using ClassIsland.QuickActions.Services;
using ClassIsland.QuickActions.Settings;

namespace ClassIsland.QuickActions.UI;

public partial class SidebarWindow : Window
{
    /// <summary>面板内侧给投影留的余量（DIP）。收起时不影响可见宽度。</summary>
    private const double ShadowPad = SidebarGeometry.ShadowPad;

    /// <summary>面板上下留白（DIP），让面板看起来是"浮"在屏幕上，而不是顶满整条边。</summary>
    private const double VerticalPad = SidebarGeometry.VerticalPad;

    /// <summary>把手高度（DIP）。</summary>
    private const double HandleHeight = SidebarGeometry.HandleHeight;

    /// <summary>收起态歌名条宽度（DIP），正在播放时在把手旁多占这么多。</summary>
    private const double MarqueeWidth = 22;

    /// <summary>歌名条最多竖排显示几个字符（超出补省略号）。</summary>
    private const int MarqueeMaxChars = 7;

    /// <summary>展开后多久内的外部点击不算"点外面"（防止触发把手的那一下把自己关掉）。</summary>
    private const double ExpandGuardMs = 260;

    private readonly QuickActionsSettings _settings;
    private readonly Action? _persist;
    private readonly TranslateTransform _panelShift = new();
    private readonly DispatcherTimer _animationTimer;
    private readonly Stopwatch _animationClock = new();
    private readonly GlobalMouseHook _outsideClickHook = new();
    private readonly SystemControlService? _system;
    private readonly WhiteboardService? _whiteboard;
    private readonly MediaSessionService? _media;
    private readonly Slides.SlideMonitor? _slides;
    private readonly SpotlightService? _spotlight;
    private readonly TimerService? _timer;
    private readonly ScreenshotService? _screenshot;
    private readonly LessonHookService? _lessonHook;
    private readonly EcosystemService? _ecosystem;
    private readonly LyricsService? _lyrics;
    private readonly AiService? _ai;

    private double _ktvTextWidth;
    private string _fontFamilyName = "Microsoft YaHei UI";
    private string _lastLyricCurrent = string.Empty;

    // v2.1.0：上课检测到课件进度 → 自动滑出，N 秒无操作自动收起。
    // 只用一个 DispatcherTimer，启动前必 Stop，杜绝多定时器叠在一起把面板抽来抽去。
    private readonly DispatcherTimer _autoPromptTimer;
    private int _autoPromptRemain;
    private bool _autoPromptActive;
    private bool _autoPromptInteracted;
    private DateTime _lastManualCollapseUtc = DateTime.MinValue;
    private string _autoPromptedFile = string.Empty;   // 同一份课件只主动提示一次
    private bool _autoPromptExpandedByMe;               // 面板是不是这次自动拉出来的
    private int _lyricVisualLines = 1;
    private double _ktvRatioApplied = -1;
    private DateTime _ktvLastTick = DateTime.UtcNow;
    private readonly DispatcherTimer? _systemStateTimer;
    private readonly DispatcherTimer? _mediaTimelineTimer;
    private readonly DispatcherTimer _marqueeTimer;
    private readonly TranslateTransform _titleShift = new();
    private readonly RotateTransform _coverSpin = new();   // Melos 风：播放时黑胶封面缓慢旋转
    private static readonly Regex LyricTokenRegex = new(
        @"[A-Za-z0-9'’]+|\s+|[\u2E80-\u9FFF\u3000-\u303F\uFF00-\uFFEF]",
        RegexOptions.Compiled);
    private readonly TranslateTransform _artistShift = new();
    private Color _lastAccent = Color.Parse("#5A6B7B");
    private Color? _previewAccent;
    private bool _themeApplied;

    private bool _progressDragging;
    private bool _progressReleasing;   // 正在主动 Capture(null)，此时 PointerCaptureLost 不算意外丢失
    private double _titleOffset;
    private double _artistOffset;

    // v2.2.1 进度条拖拽：提交后先按「目标 + 已过时间」投影显示，等播放器/SMTC 真追上再交还，
    // 避免 QQ 音乐（SMTC 时间轴滞后好几秒）拖完立刻弹回旧位置。
    private bool _seekPending;
    private TimeSpan _seekTarget;
    private DateTime _seekAt = DateTime.MinValue;
    private bool _seekTargetPlaying;

    private static readonly Geometry ChevronDownGeometry = StreamGeometry.Parse("M2,4 L6,8 L10,4");
    private static readonly Geometry ChevronRightGeometry = StreamGeometry.Parse("M4,2 L8,6 L4,10");

    private bool _mediaCollapsed;
    private bool _teachingCollapsed;
    private bool _inkCollapsed;
    private bool _systemCollapsed;
    private Slides.SlideRecord? _pendingLessonRecord;

    private double _animationFrom;
    private double _animationTo;
    private double _animationDurationMs;
    private Action? _animationCompleted;
    private bool _expanded;
    private long _expandedAtTimestamp;
    private bool _marqueeVisible;

    public SidebarWindow() : this(new QuickActionsSettings(), null, null)
    {
    }

    public SidebarWindow(
        QuickActionsSettings settings,
        Action? persist,
        SystemControlService? system = null,
        WhiteboardService? whiteboard = null,
        MediaSessionService? media = null,
        Slides.SlideMonitor? slides = null,
        SpotlightService? spotlight = null,
        TimerService? timer = null,
        ScreenshotService? screenshot = null,
        LessonHookService? lessonHook = null,
        EcosystemService? ecosystem = null,
        LyricsService? lyrics = null,
        AiService? ai = null)
    {
        _settings = settings;
        _persist = persist;
        _system = system;
        _whiteboard = whiteboard;
        _media = media;
        _slides = slides;
        _spotlight = spotlight;
        _timer = timer;
        _screenshot = screenshot;
        _lessonHook = lessonHook;
        _ecosystem = ecosystem;
        _lyrics = lyrics;
        _ai = ai;
        _settings.Normalize();

        // 订阅一律用**具名方法**：窗口关闭时要能反订阅，
        // 否则窗口重建后旧实例仍挂在长生命周期服务上（重复刷新 + 已关闭窗口收到回调）。
        if (_slides is not null)
        {
            _slides.Changed += OnSlidesChanged;
        }

        if (_media is not null)
        {
            _media.StateChanged += OnMediaStateChanged;
        }

        if (_whiteboard is not null)
        {
            _whiteboard.PenModeChanged += OnWhiteboardPenModeChanged;
        }

        if (_lessonHook is not null)
        {
            _lessonHook.ClassStarted += OnClassStartedEvent;
        }

        if (_lyrics is not null)
        {
            _lyrics.Changed += OnLyricsChanged;
        }

        if (_ai is not null)
        {
            _ai.QuoteChanged += OnAiQuoteChanged;
        }

        if (_ecosystem is not null)
        {
            _ecosystem.Changed += OnEcosystemChanged;
        }

        InitializeComponent();

        BuildActions();
        DataContext = this;

        _panelShift.X = CollapsedOffset;
        PanelRoot.RenderTransform = _panelShift;
        PanelRoot.RenderTransformOrigin = RelativePoint.TopLeft;

        _animationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animationTimer.Tick += OnAnimationTick;

        _outsideClickHook.ButtonDown += OnGlobalButtonDown;

        // 静音状态可能被外部改（键盘静音键、插拔设备），展开期间低频轮询一次；
        // 收起就停 —— 面板不显示时没有任何理由继续问 COM（性能红线：禁止后台空转）。
        if (_system is not null)
        {
            _systemStateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _systemStateTimer.Tick += (_, _) => RefreshSystemState();
        }

        _marqueeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _marqueeTimer.Tick += (_, _) => OnMarqueeTick();

        _autoPromptTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoPromptTimer.Tick += OnAutoPromptTick;

        // 跑马灯的平移变换在代码里挂：XAML 里给 Transform 命名不会生成字段。
        CoverImage.RenderTransform = _coverSpin;
        CoverImage.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        MediaTitleText.RenderTransform = _titleShift;
        MediaTitleText.RenderTransformOrigin = RelativePoint.TopLeft;
        MediaArtistText.RenderTransform = _artistShift;
        MediaArtistText.RenderTransformOrigin = RelativePoint.TopLeft;

        if (_media is not null)
        {
            _mediaTimelineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _mediaTimelineTimer.Tick += (_, _) => OnTimelineTick();
        }

        ApplyEdge();
        ApplyGeometry(expanded: false);
        ApplyFont();
        ApplyGlass();
        ApplyModuleOrder();
        ApplyTheme(ResolveThemeColor());

        Screens.Changed += OnScreensChanged;
    }

    /// <summary>全部按钮（状态查找用）。四个分区集合是它的视图，UI 只绑定后者。</summary>
    public ObservableCollection<SidebarAction> Actions { get; } = new();

    /// <summary>四个分区各自的按钮集合（按分组绑定到四个折叠卡片）。</summary>
    public ObservableCollection<SidebarAction> MediaActions { get; } = new();

    public ObservableCollection<SidebarAction> TeachingActions { get; } = new();

    public ObservableCollection<SidebarAction> InkActions { get; } = new();

    public ObservableCollection<SidebarAction> SystemActions { get; } = new();

    public bool IsExpanded => _expanded;

    /// <summary>几何自检串（写日志用）：DPI 缩放、客户区、窗口位置、面板实际尺寸、当前平移量。</summary>
    public string GeometryDiagnostics =>
        $"scale={RenderScaling:F2} client={ClientSize.Width:F0}x{ClientSize.Height:F0} " +
        $"pos=({Position.X},{Position.Y}) panel={PanelRoot.Bounds.Width:F0}x{PanelRoot.Bounds.Height:F0} " +
        $"shift={_panelShift.X:F1} expanded={_expanded} edge={_settings.Edge}";

    /// <summary>收起时面板相对窗口的横向偏移（左停靠为负，右停靠为正）。</summary>
    private double CollapsedOffset => SidebarGeometry.CollapsedOffset(_settings.PanelWidth, _settings.Edge);

    // ══ 生命周期 ═══════════════════════════════════════════════════════════

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        ApplyNoActivateWindowStyle();

        _panelShift.X = _expanded ? 0 : CollapsedOffset;
        ApplyGeometry(_expanded);

        LogFocusState("窗口打开");

        if (_settings.ExpandOnStartup && !_expanded)
        {
            Expand(animate: false);
        }
    }

    private void OnSlidesChanged() => Dispatcher.UIThread.Post(() =>
    {
        UpdateSlideCard();
        TryAutoPrompt();
    });

    private void OnMediaStateChanged() => Dispatcher.UIThread.Post(UpdateMediaCard);

    private void OnWhiteboardPenModeChanged() => Dispatcher.UIThread.Post(() =>
    {
        UpdateWhiteboardAction();
        if (_whiteboard?.IsPenMode == true)
        {
            // 进画笔模式 → 取消倒计时，别在老师写字时把面板抽走
            CancelAutoPrompt();
            HideSlideAutoPrompt();
        }
    });

    private void OnClassStartedEvent() => Dispatcher.UIThread.Post(OnClassStarted);

    private void OnLyricsChanged() => Dispatcher.UIThread.Post(UpdateLyricsPanel);

    private void OnAiQuoteChanged() => Dispatcher.UIThread.Post(UpdateAiQuote);

    private void OnEcosystemChanged() => Dispatcher.UIThread.Post(UpdateEcosystemUi);

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            Screens.Changed -= OnScreensChanged;
            _outsideClickHook.Dispose();
            _animationTimer.Stop();
            _mediaTimelineTimer?.Stop();
            _marqueeTimer.Stop();
            _autoPromptTimer.Stop();
            _systemStateTimer?.Stop();
            CancelAutoPrompt();

            // 反订阅：窗口可能被销毁后重建（改设置、插件重载），
            // 不摘钩子会让旧窗口继续收事件 —— 重复刷新、甚至访问已销毁控件。
            if (_slides is not null) _slides.Changed -= OnSlidesChanged;
            if (_media is not null) _media.StateChanged -= OnMediaStateChanged;
            if (_whiteboard is not null) _whiteboard.PenModeChanged -= OnWhiteboardPenModeChanged;
            if (_lessonHook is not null) _lessonHook.ClassStarted -= OnClassStartedEvent;
            if (_lyrics is not null) _lyrics.Changed -= OnLyricsChanged;
            if (_ai is not null) _ai.QuoteChanged -= OnAiQuoteChanged;
            if (_ecosystem is not null) _ecosystem.Changed -= OnEcosystemChanged;
        }
        catch (Exception ex)
        {
            PluginLog.Error("关闭侧边栏时清理资源失败（已忽略）", ex);
        }

        base.OnClosed(e);
    }

    // ══ 展开 / 收起 ════════════════════════════════════════════════════════

    public void Toggle()
    {
        if (_expanded)
        {
            Collapse();
        }
        else
        {
            Expand();
        }
    }

    /// <summary>展开面板。先把窗口撑到全宽（此时面板还在窗外，肉眼看不到变化），再滑动内容。</summary>
    public void Expand(bool animate = true)
    {
        if (_expanded)
        {
            return;
        }

        _expanded = true;
        MediaMarquee.IsVisible = false;   // 展开态隐藏歌名条（面板里有完整的媒体卡）
        ApplyGeometry(expanded: true);
        InstallOutsideClickHook();

        _expandedAtTimestamp = Stopwatch.GetTimestamp();

        if (animate)
        {
            AnimateTo(0, _settings.ExpandDurationMs, null);
        }
        else
        {
            _panelShift.X = 0;
        }

        RefreshSystemState();
        _systemStateTimer?.Start();

        // 每次展开主动拉一次 SMTC 会话（事件可能早已过期，主动请求最可靠）。
        _ = _media?.RefreshAsync();

        // 联动数据：展开时刷新（读兄弟插件 JSON，读不到自动隐藏）。
        _ecosystem?.Refresh();
        UpdateEcosystemUi();

        _mediaTimelineTimer?.Start();
        _marqueeTimer.Start();
        _ktvLastTick = DateTime.UtcNow;

        // AI 每日寄语：展开时顺手确保今天有一句（内部一天只请求一次，落盘缓存）。
        UpdateAiQuote();
        if (_ai is not null && _settings.EnableAiDailyQuote)
        {
            _ = _ai.EnsureDailyQuoteAsync();
        }

        UpdateChrome();
        PluginLog.Info("面板展开");
    }

    /// <summary>收起面板。滑动结束后才把窗口缩回把手宽度，避免滑动过程中被裁掉。</summary>
    public void Collapse(bool animate = true)
    {
        if (!_expanded)
        {
            return;
        }

        // 手动/超时收起都取消倒计时，并记录时间（8 秒内不再自动弹）
        _lastManualCollapseUtc = DateTime.UtcNow;
        CancelAutoPrompt();
        HideSlideAutoPrompt();

        _expanded = false;
        UninstallOutsideClickHook();

        if (animate)
        {
            AnimateTo(CollapsedOffset, _settings.CollapseDurationMs, () =>
            {
                MediaMarquee.IsVisible = _marqueeVisible;
                ApplyGeometry(expanded: false);
            });
        }
        else
        {
            _panelShift.X = CollapsedOffset;
            MediaMarquee.IsVisible = _marqueeVisible;
            ApplyGeometry(expanded: false);
        }

        _systemStateTimer?.Stop();
        _mediaTimelineTimer?.Stop();
        _marqueeTimer.Stop();

        UpdateChrome();
        PluginLog.Info("面板收起");
    }

    /// <summary>设置页改动后热应用（尺寸/停靠边/动画时长）。</summary>
    public void ApplySettings()
    {
        try
        {
            _settings.Normalize();
            ApplyEdge();
            ApplyGeometry(_expanded);
            _panelShift.X = _expanded ? 0 : CollapsedOffset;
            ApplyFont();
            ApplyGlass();
            ApplyModuleOrder();
            ApplyTheme(ResolveThemeColor());
            UpdateLyricsPanel();
            UpdateAiQuote();
            UpdateChrome();
            PluginLog.Info($"热应用配置：edge={_settings.Edge} 宽={_settings.PanelWidth} 高={_settings.PanelHeight}");
        }
        catch (Exception ex)
        {
            PluginLog.Error("热应用配置失败（窗口保持原样）", ex);
        }
    }

    // ══ 动画 ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// 从当前位置滑到 targetX。刻意从"当前值"起算，所以动画中途反向不会跳变。
    /// 曲线见 DampedEasing：欠阻尼弹簧，会轻微超调再收住。
    /// </summary>
    private void AnimateTo(double targetX, int durationMs, Action? completed)
    {
        _animationFrom = _panelShift.X;
        _animationTo = targetX;
        _animationDurationMs = Math.Max(1, durationMs);
        _animationCompleted = completed;

        _animationClock.Restart();
        if (!_animationTimer.IsEnabled)
        {
            _animationTimer.Start();
        }
    }

    /// <summary>三次缓入缓出（0→1），比弹簧更线性可控。</summary>
    private static double EaseInOutCubic(double p)
    {
        return p < 0.5
            ? 4 * p * p * p
            : 1 - Math.Pow(-2 * p + 2, 3) / 2;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        // 三次缓入缓出：比弹簧更好预测，收尾不弹，收放衔接顺。
        var progress = Math.Clamp(_animationClock.Elapsed.TotalMilliseconds / _animationDurationMs, 0, 1);
        var eased = EaseInOutCubic(progress);

        _panelShift.X = _animationFrom + (_animationTo - _animationFrom) * eased;

        // 内容跟着做一次轻微淡入淡出，避免"面板滑到、内容却硬跳"的割裂感。
        PanelContent.Opacity = 0.35 + 0.65 * eased;

        if (progress < 1)
        {
            return;
        }

        _animationTimer.Stop();
        _panelShift.X = _animationTo;

        var completed = _animationCompleted;
        _animationCompleted = null;
        completed?.Invoke();
    }

    // ══ 几何 ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// 按当前展开状态摆窗口：只改宽度、位置，不改高度（高度恒定，垂直居中）。
    /// 单位换算：工作区/位置是物理像素，Width/ClientSize 是 DIP —— 必须乘 RenderScaling，
    /// 否则 125% 缩放下高 DPI 屏会飞出屏幕（这条在 v2.2.1 胶囊上已经踩过一次）。
    /// </summary>
    private void ApplyGeometry(bool expanded)
    {
        try
        {
            var screen = ResolveScreen();
            var workArea = screen.WorkingArea;

            // 换算逻辑全在 SidebarGeometry 里（纯函数，有断言覆盖），这里只负责把结果套到窗口上。
            // 收起态若正在播放且要显示歌名条，就在把手旁多占 MarqueeWidth。
            var extra = (!expanded && _marqueeVisible) ? MarqueeWidth : 0;
            var layout = SidebarGeometry.Compute(
                workArea.X, workArea.Y, workArea.Width, workArea.Height,
                screen.Scaling,
                _settings.PanelWidth, _settings.PanelHeight, _settings.HandleWidth,
                _settings.Edge, expanded, extra);

            // 必须同时改 Width/Height：Window 是 Layoutable，XAML 里写死的 Width/Height
            // 会在下一次布局时把 ClientSize 顶回去（踩过：期望 444 实测 492）。
            Width = layout.WidthDip;
            Height = layout.HeightDip;
            ClientSize = new Size(layout.WidthDip, layout.HeightDip);
            Position = new PixelPoint(layout.X, layout.Y);
        }
        catch (Exception ex)
        {
            PluginLog.Error("计算侧边栏位置失败（保持当前位置）", ex);
        }
    }

    private Screen ResolveScreen()
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is not null)
            {
                return screen;
            }

            return Screens.All.Count > 0 ? Screens.All[0] : throw new InvalidOperationException("没有可用显示器");
        }
        catch
        {
            return Screens.Primary ?? Screens.All[0];
        }
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        // 分辨率/缩放/任务栏位置变化后重新贴合边缘。
        Dispatcher.UIThread.Post(() => ApplyGeometry(_expanded));
    }

    // ══ 外观（左/右镜像）═══════════════════════════════════════════════════

    private void ApplyEdge()
    {
        var left = _settings.Edge == SidebarEdge.Left;

        // 注意：Window 自己也有 HorizontalAlignment 属性，直接写 HorizontalAlignment.Left
        // 会被编译器当成"用实例访问静态枚举"，必须写全限定名。
        Handle.HorizontalAlignment = left ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        Handle.CornerRadius = left ? new CornerRadius(0, 9, 9, 0) : new CornerRadius(9, 0, 0, 9);
        Handle.Width = _settings.HandleWidth;
        Handle.Height = HandleHeight;
        Handle.BoxShadow = MakeShadow(left ? 3 : -3, 0, 10, 0x40);

        // 歌名条贴在把手内侧（左停靠在把手右，右停靠在把手左），圆角朝内。
        MediaMarquee.HorizontalAlignment = left ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        MediaMarquee.Margin = left
            ? new Thickness(_settings.HandleWidth, 0, 0, 0)
            : new Thickness(0, 0, _settings.HandleWidth, 0);
        MediaMarquee.CornerRadius = left ? new CornerRadius(0, 9, 9, 0) : new CornerRadius(9, 0, 0, 9);

        PanelRoot.HorizontalAlignment = left ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        PanelRoot.Width = _settings.PanelWidth;
        PanelRoot.Height = _settings.PanelHeight;
        PanelRoot.BoxShadow = MakeShadow(left ? 2 : -2, 8, 30, 0x59);

        // 箭头朝向跟着停靠边翻：左手边的把手朝右（›），右手边的朝左（‹）。
        HandleChevron.Data = Geometry.Parse(left ? "M0,0 L4.2,4.6 L0,9.2" : "M4.2,0 L0,4.6 L4.2,9.2");
        CollapseChevron.Data = Geometry.Parse(left ? "M7,2 L3,6.5 L7,11" : "M0,2 L4,6.5 L0,11");

        DockChip.IsVisible = _settings.ShowDockChip;
        DockChipLabel.Text = left ? "停靠 左侧" : "停靠 右侧";
    }

    private static BoxShadows MakeShadow(double offsetX, double offsetY, double blur, byte alpha)
        => new(new BoxShadow
        {
            OffsetX = offsetX,
            OffsetY = offsetY,
            Blur = blur,
            Spread = 0,
            Color = Color.FromArgb(alpha, 0, 0, 0),
        });

    private void UpdateChrome()
    {
        if (!_settings.ShowDockChip)
        {
            DockChip.IsVisible = false;
        }
    }

    // ══ 不抢焦点 ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 关键一步：给窗口加 WS_EX_NOACTIVATE。Avalonia 没有公开这个扩展样式，
    /// 只能拿到 HWND 后直接改 ex-style；改了立即生效，不需要重建窗口。
    /// </summary>
    private void ApplyNoActivateWindowStyle()
    {
        try
        {
            var platformHandle = TryGetPlatformHandle();
            if (platformHandle is null)
            {
                PluginLog.Warn("拿不到窗口 HWND，WS_EX_NOACTIVATE 未应用（点击按钮时可能抢焦点）");
                return;
            }

            var hwnd = platformHandle.Handle;
            var style = NativeMethods.GetExtendedStyle(hwnd);
            NativeMethods.SetExtendedStyle(hwnd, style | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
            PluginLog.Info($"已应用 WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW（hwnd=0x{hwnd.ToInt64():X}）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("应用 WS_EX_NOACTIVATE 失败（已忽略，窗口仍可用）", ex);
        }
    }

    /// <summary>把"前台窗口是不是我"写进日志，作为不抢焦点这条红线的证据。</summary>
    public void LogFocusState(string tag)
    {
        try
        {
            var foreground = NativeMethods.GetForegroundWindow();
            var mine = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var stole = foreground != IntPtr.Zero && foreground == mine;
            PluginLog.Info(
                $"{tag}：前台=0x{foreground.ToInt64():X}「{NativeMethods.GetWindowTitle(foreground)}」 " +
                $"本窗口=0x{mine.ToInt64():X} 抢焦点={(stole ? "是" : "否")}");
        }
        catch (Exception ex)
        {
            PluginLog.Error("读取前台窗口失败（已忽略）", ex);
        }
    }

    // ══ 点外部收回 ═════════════════════════════════════════════════════════

    private void InstallOutsideClickHook()
    {
        if (!_settings.CollapseOnOutsideClick || _outsideClickHook.IsInstalled)
        {
            return;
        }

        _outsideClickHook.Install();
    }

    private void UninstallOutsideClickHook()
    {
        if (_outsideClickHook.IsInstalled)
        {
            _outsideClickHook.Uninstall();
        }
    }

    private void OnGlobalButtonDown(int screenX, int screenY)
    {
        // 钩子回调在原生消息链上，必须甩回 UI 线程再动窗口。
        Dispatcher.UIThread.Post(() => HandleOutsideClick(screenX, screenY));
    }

    private void HandleOutsideClick(int screenX, int screenY)
    {
        try
        {
            if (!_expanded || !_settings.CollapseOnOutsideClick)
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(_expandedAtTimestamp).TotalMilliseconds < ExpandGuardMs)
            {
                return;
            }

            if (GetScreenBounds().Contains(new Point(screenX, screenY)))
            {
                return;
            }

            PluginLog.Info($"面板外点击 ({screenX},{screenY}) → 自动收起");
            Collapse();
        }
        catch (Exception ex)
        {
            PluginLog.Error("处理外部点击失败（已忽略）", ex);
        }
    }

    /// <summary>窗口当前占用的屏幕矩形（物理像素）。用 Position + ClientSize 直接算，
    /// 不依赖 PointToScreen —— 窗口无边框无装饰，客户区左上角就是窗口左上角。</summary>
    private Rect GetScreenBounds()
    {
        var scale = RenderScaling > 0 ? RenderScaling : 1.0;
        return new Rect(Position.X, Position.Y, ClientSize.Width * scale, ClientSize.Height * scale);
    }

    // ══ 交互 ═══════════════════════════════════════════════════════════════

    private void OnHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        Expand();
    }

    private void OnCollapsePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        Collapse();
    }

    /// <summary>点窗口内、面板外的透明区域（投影留白）也收回。</summary>
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 老师在面板里动手了 → 倒计时作废，面板保持展开
        if (_autoPromptActive)
        {
            CancelAutoPrompt();
            SlideAutoPromptHint.Text = "已保留（你正在操作）";
        }
    }

    private void OnRootPointerPressedUnused(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetPosition(PanelRoot);
        var inside = point.X >= 0 && point.Y >= 0
                     && point.X <= PanelRoot.Bounds.Width
                     && point.Y <= PanelRoot.Bounds.Height;

        if (inside || !_settings.CollapseOnOutsideClick)
        {
            return;
        }

        e.Handled = true;
        Collapse();
    }

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;

        if (sender is not Border { Tag: SidebarAction action } border)
        {
            return;
        }

        // 触摸屏没有 hover，按下必须给即时反馈，否则老师会以为没点上。
        border.Opacity = 0.68;
        DispatcherTimer.RunOnce(() => border.Opacity = 1.0, TimeSpan.FromMilliseconds(140));

        ExecuteAction(action);
    }

    /// <summary>按 Id 分派到真实动作。模块二的画笔、模块三的媒体、模块四的续页后续加在这里。</summary>
    private void ExecuteAction(SidebarAction action)
    {
        try
        {
            switch (action.Id)
            {
                case "mute":
                    OnMutePressed();
                    break;

                case "lock":
                    OnLockPressed();
                    break;

                case "cleanup":
                    OnCleanupPressed();
                    break;

                case "whiteboard":
                    OnWhiteboardPressed();
                    break;

                case "spotlight":
                    OnSpotlightPressed();
                    break;

                case "timer":
                    OnTimerPressed();
                    break;

                case "screenshot":
                    OnScreenshotPressed();
                    break;

                default:
                    StatusText.Text = $"「{action.Title}」尚未实现";
                    PluginLog.Warn($"点击了未实现的按钮：{action.Id}");
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "操作没成功：" + ex.Message;
            PluginLog.Error($"按钮 {action.Id} 执行异常", ex);
        }
    }

    private void OnMutePressed()
    {
        if (_system is null)
        {
            StatusText.Text = "系统控制暂不可用";
            return;
        }

        var result = _system.ToggleMute();
        if (result.Muted is null)
        {
            StatusText.Text = "静音未执行：" + result.Note;
            return;
        }

        UpdateMuteAction();
        StatusText.Text = result.Note;
        PluginLog.Info($"一键静音 → {(result.Muted.Value ? "静音" : "取消静音")}；{result.Note}");
    }

    private void OnLockPressed()
    {
        if (_system is null)
        {
            StatusText.Text = "系统控制暂不可用";
            return;
        }

        // 先收起自己，避免遮罩盖上来时侧边栏还亮着。
        Collapse(animate: false);
        var ok = _system.Lock();
        PluginLog.Info($"防呆锁屏 → {(ok ? "已锁定" : "锁定失败")}");
        if (!ok)
        {
            StatusText.Text = "锁屏没启动：键盘拦截没装上，为避免锁死已放弃";
        }
    }

    private void OnCleanupPressed()
    {
        if (_system is null)
        {
            StatusText.Text = "系统控制暂不可用";
            return;
        }

        StatusText.Text = "正在清理…";
        var description = _system.CleanMemory();
        StatusText.Text = description;
    }

    private void OnWhiteboardPressed()
    {
        if (_whiteboard is null)
        {
            StatusText.Text = "白板暂不可用";
            return;
        }

        // 侧边栏先收起，别和自己弹出的工具栏打架。
        Collapse(animate: false);
        _whiteboard.Toggle();
        UpdateWhiteboardAction();

        StatusText.Text = _whiteboard.IsPenMode
            ? $"白板已开启：画布已接管输入（{_whiteboard.ItemCount} 条笔迹）"
            : "已退出画笔模式：画布已隐藏并清空";
    }

    private void UpdateWhiteboardAction()
    {
        var action = Actions.FirstOrDefault(a => a.Id == "whiteboard");
        if (action is null || _whiteboard is null)
        {
            return;
        }

        var active = _whiteboard.IsPenMode;
        action.Title = active ? "退出白板" : "白板批注";
        action.Subtitle = active ? $"{_whiteboard.ItemCount} 条笔迹 · 点击结束" : "画笔 / 橡皮 / 三档粗细";
        action.IsActive = active;
        action.Accent = Brush.Parse(active ? "#FFC46B" : "#B79CFF");
    }

    private void OnSpotlightPressed()
    {
        if (_spotlight is null)
        {
            StatusText.Text = "聚光灯暂不可用";
            return;
        }

        // 先收起自己，别和全屏遮罩打架。
        Collapse(animate: false);
        _spotlight.Toggle();
        StatusText.Text = _spotlight.IsActive
            ? "聚光灯已开启：移动鼠标聚焦，双 Esc 退出"
            : "聚光灯已关闭";
        PluginLog.Info($"聚光灯 → {(_spotlight.IsActive ? "开启" : "关闭")}");
    }

    private void OnTimerPressed()
    {
        if (_timer is null)
        {
            StatusText.Text = "倒计时暂不可用";
            return;
        }

        _timer.Show();
        StatusText.Text = "倒计时已弹出（不抢焦点，选 5/10/15 分钟）";
    }

    private void OnScreenshotPressed()
    {
        if (_screenshot is null)
        {
            StatusText.Text = "截屏暂不可用";
            return;
        }

        StatusText.Text = "正在截屏…";
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string message;
            try
            {
                message = _screenshot.Capture();
            }
            catch (Exception ex)
            {
                message = "截屏失败：" + ex.Message;
                PluginLog.Error("截屏失败", ex);
            }

            Dispatcher.UIThread.Post(() => StatusText.Text = message);
        });
    }

    /// <summary>把服务里的静音状态刷到按钮上（图标、文案、配色一起变）。</summary>
    private void RefreshSystemState()
    {
        if (_system is null)
        {
            return;
        }

        _system.RefreshMuteState();
        UpdateMuteAction();
    }

    private void UpdateMuteAction()
    {
        var action = Actions.FirstOrDefault(a => a.Id == "mute");
        if (action is null)
        {
            return;
        }

        var muted = _system?.IsMuted;
        switch (muted)
        {
            case true:
                action.Title = "取消静音";
                action.Subtitle = "当前已静音 · 点击恢复";
                action.IconPath = MuteIconOn;
                action.Accent = Brush.Parse("#FF9B9B");
                action.IconBackground = Brush.Parse("#1FF06A6A");
                action.IsActive = true;
                break;

            case false:
                action.Title = "一键静音";
                action.Subtitle = "关闭所有声音输出";
                action.IconPath = MuteIconOff;
                action.Accent = Brush.Parse("#6FB3FF");
                action.IconBackground = Brush.Parse("#1F4C8FE0");
                action.IsActive = false;
                break;

            default:
                action.Title = "一键静音";
                action.Subtitle = "静音状态不可用";
                action.IconPath = MuteIconOff;
                action.Accent = Brush.Parse("#8FA6BC");
                action.IconBackground = Brush.Parse("#14FFFFFF");
                action.IsActive = false;
                break;
        }
    }

    private void OnDockChipPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;

        _settings.Edge = _settings.Edge == SidebarEdge.Left ? SidebarEdge.Right : SidebarEdge.Left;
        ApplyEdge();
        ApplyGeometry(_expanded);
        _panelShift.X = _expanded ? 0 : CollapsedOffset;
        _persist?.Invoke();

        StatusText.Text = _settings.Edge == SidebarEdge.Left
            ? "已切换到左侧停靠（已记住，下次启动保持）"
            : "已切换到右侧停靠（已记住，下次启动保持）";
        PluginLog.Info($"手动切换停靠边 → {_settings.Edge}");
    }

    // ══ 分区折叠 ═══════════════════════════════════════════════════════════

    private void OnGroupMediaToggle(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _mediaCollapsed = !_mediaCollapsed;
        ApplyGroupVisibility();
    }

    private void OnGroupTeachingToggle(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _teachingCollapsed = !_teachingCollapsed;
        ApplyGroupVisibility();
    }

    private void OnGroupInkToggle(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _inkCollapsed = !_inkCollapsed;
        ApplyGroupVisibility();
    }

    private void OnGroupSystemToggle(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _systemCollapsed = !_systemCollapsed;
        ApplyGroupVisibility();
    }

    private void ApplyGroupVisibility()
    {
        GroupMediaBody.IsVisible = !_mediaCollapsed;
        GroupMediaChevron.Data = _mediaCollapsed ? ChevronRightGeometry : ChevronDownGeometry;

        GroupTeachingBody.IsVisible = !_teachingCollapsed;
        GroupTeachingChevron.Data = _teachingCollapsed ? ChevronRightGeometry : ChevronDownGeometry;

        GroupInkBody.IsVisible = !_inkCollapsed;
        GroupInkChevron.Data = _inkCollapsed ? ChevronRightGeometry : ChevronDownGeometry;

        GroupSystemBody.IsVisible = !_systemCollapsed;
        GroupSystemChevron.Data = _systemCollapsed ? ChevronRightGeometry : ChevronDownGeometry;

        // 没有任何内容的空分区整块隐藏，避免占地方。
        GroupMediaCard.IsVisible = MediaActions.Count > 0 || MediaCard.IsVisible;
        GroupTeachingCard.IsVisible = TeachingActions.Count > 0 || SlideCard.IsVisible
                                     || LessonPromptCard.IsVisible || PatchNoticeCard.IsVisible;
        GroupInkCard.IsVisible = InkActions.Count > 0;
        GroupSystemCard.IsVisible = SystemActions.Count > 0;
    }

    // ══ 液态玻璃质感 ═══════════════════════════════════════════════════════

    /// <summary>
    /// 玻璃开：半透明深蓝 + 1px 上亮下暗渐变高光（视觉上的「液态玻璃」）。
    /// 玻璃关：退回不透明纯色，老机器/核显/远程桌面更轻。
    /// </summary>
    /// <summary>
    /// 界面字体族：默认 Melos 同款 —— Inter（拉丁/数字）+ Noto Sans SC（中文），均随程序集嵌入；
    /// 两个子目录各是一个 avares URI，Avalonia 按字形回退把拉丁交给 Inter、中文交给 Noto。
    /// 自定义字体名不存在时 Avalonia 会静默回退，不会崩。
    /// </summary>
    private static string ResolveFontFamily(QuickActionsSettings settings) => settings.FontChoice switch
    {
        "yahei" => "Microsoft YaHei UI, Microsoft YaHei",
        "segoe" => "Segoe UI, Microsoft YaHei UI",
        "custom" => string.IsNullOrWhiteSpace(settings.CustomFontFamily)
            ? "Microsoft YaHei UI"
            : settings.CustomFontFamily,
        _ => "avares://ClassIsland.QuickActions/Assets/Fonts/Inter#Inter, " +
             "avares://ClassIsland.QuickActions/Assets/Fonts/Noto#Noto Sans SC, " +
             "Microsoft YaHei UI, Segoe UI",
    };

    // ══ v2.1.0：上课自动提示 + 倒计时收回 ═══════════════════════════════════

    /// <summary>
    /// 触发条件（全部满足）：上课中 + 课件在屏 + 有「上次停在第 X 页」+ 不在画笔模式。
    /// 面板收起时自动滑出；已经展开则只显示卡片、不启动倒计时（老师正在看）。
    /// </summary>
    private void TryAutoPrompt()
    {
        if (!_settings.EnableSlideAutoPrompt || _autoPromptActive)
        {
            return;
        }

        // 上课提示卡已经挂着，就不要再叠一张（两张卡说的其实是同一件事）
        if (LessonPromptCard.IsVisible)
        {
            return;
        }

        if (_whiteboard?.IsPenMode == true)
        {
            return;
        }

        // 没有 lessonHook（例如自检实例）时不卡上课状态，方便预览。
        if (_lessonHook is not null && !_lessonHook.IsOnClass)
        {
            return;
        }

        var snapshot = _slides?.Snapshot;
        var record = _slides?.Record;
        if (snapshot is null || record is null || record.LastPage <= 0)
        {
            return;
        }

        // 刚被用户手动收起就别立刻抢回来（8 秒冷却）
        if ((DateTime.UtcNow - _lastManualCollapseUtc).TotalSeconds < 8)
        {
            return;
        }

        // 同一份课件只提示一次：翻页也会触发 Changed，否则每页都弹一次
        if (!string.IsNullOrEmpty(record.Path)
            && string.Equals(record.Path, _autoPromptedFile, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _autoPromptedFile = record.Path;
        ShowSlideAutoPrompt(record);

        _autoPromptExpandedByMe = !_expanded;
        if (_autoPromptExpandedByMe)
        {
            Expand(animate: true);
        }

        StartAutoPromptCountdown();
    }

    private void ShowSlideAutoPrompt(Slides.SlideRecord record)
    {
        SlideAutoPromptTitle.Text = $"检测到上次进度：第 {record.LastPage} 页";
        var total = record.TotalPages > 0 ? $" / 共 {record.TotalPages} 页" : string.Empty;
        SlideAutoPromptName.Text = string.IsNullOrWhiteSpace(record.Name)
            ? "上课中，要接着上次讲吗？"
            : $"《{record.Name}》{total}";
        SlideAutoPromptCard.IsVisible = true;
    }

    private void HideSlideAutoPrompt() => SlideAutoPromptCard.IsVisible = false;

    private void StartAutoPromptCountdown()
    {
        _autoPromptActive = true;
        _autoPromptInteracted = false;
        _autoPromptRemain = Math.Clamp(_settings.SlidePromptSeconds, 5, 30);

        UpdateAutoPromptHint();

        // 单实例：先 Stop 再 Start，避免多次触发叠出多个倒计时。
        _autoPromptTimer.Stop();
        _autoPromptTimer.Start();
    }

    private void UpdateAutoPromptHint()
    {
        SlideAutoPromptHint.Text = _autoPromptRemain > 0
            ? $"{_autoPromptRemain} 秒后自动收起（点任意处即保留）"
            : "已超时，自动收起";
    }

    private void OnAutoPromptTick(object? sender, EventArgs e)
    {
        if (!_autoPromptActive)
        {
            _autoPromptTimer.Stop();
            return;
        }

        _autoPromptRemain--;
        if (_autoPromptRemain > 0)
        {
            UpdateAutoPromptHint();
            return;
        }

        _autoPromptTimer.Stop();
        _autoPromptActive = false;
        HideSlideAutoPrompt();
        LessonPromptCard.IsVisible = false;

        // 老师动过面板 → 不收回（交互即视为「我要用」）；
        // 面板本来就是展开的 → 只收提示卡，不动老师正在看的面板。
        if (!_autoPromptInteracted && _autoPromptExpandedByMe && _expanded)
        {
            PluginLog.Info("自动提示：停留超时，侧边栏自动收回");
            Collapse(animate: true);
        }

        _autoPromptExpandedByMe = false;
    }

    private void CancelAutoPrompt()
    {
        _autoPromptTimer.Stop();
        _autoPromptActive = false;
        _autoPromptInteracted = true;
    }

    private void OnSlideAutoResumePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        CancelAutoPrompt();
        HideSlideAutoPrompt();
        _autoPromptExpandedByMe = false;

        var message = _slides?.Resume() ?? "当前没有可续播的课件";
        StatusText.Text = message;
    }

    private void OnSlideAutoDismissPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        CancelAutoPrompt();
        HideSlideAutoPrompt();
        StatusText.Text = "已忽略本次续播提示";
    }

    /// <summary>
    /// 歌词换行动画：整组歌词先淡到 45% 并下沉 10px，下一帧再回到目标值，
    /// 由 XAML 里的 Opacity / Margin 过渡（240ms CubicEaseOut）完成滑动淡入。
    /// 同一帧连续改两次值不会触发过渡，所以必须用 Post 推到下一帧。
    /// </summary>
    private void PlayLyricsTransition()
    {
        try
        {
            LyricsStack.Opacity = 0.45;
            LyricsStack.Margin = new Thickness(0, 10, 0, 0);

            Dispatcher.UIThread.Post(() =>
            {
                LyricsStack.Opacity = 1;
                LyricsStack.Margin = new Thickness(0);
            });
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词过渡动画失败（忽略）：" + ex.Message);
        }
    }

    /// <summary>歌词区折叠 / 展开。</summary>
    private void OnLyricsCollapsePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        _settings.LyricsCollapsed = !_settings.LyricsCollapsed;
        _persist?.Invoke();
        UpdateLyricsPanel();
    }

    /// <summary>
    /// 估算一段文字在给定宽度下会折成几行（中文按字断行，西文按词断行）。
    /// 用于判断「能不能做逐字高亮」——多行时横向渐变会把两行一起点亮。
    /// </summary>
    private int CountVisualLines(string text, double fontSize, double maxWidth)
    {
        if (string.IsNullOrWhiteSpace(text) || maxWidth <= 4)
        {
            return 1;
        }

        var lines = 1;
        var current = string.Empty;

        foreach (Match m in LyricTokenRegex.Matches(text))
        {
            var token = m.Value;
            var candidate = current + token;

            if (MeasureLyricWidth(candidate, fontSize) <= maxWidth)
            {
                current = candidate;
                continue;
            }

            if (current.Trim().Length == 0)
            {
                // 单个 token 就超宽：只能让它自己占一行。
                current = token;
                continue;
            }

            lines++;
            current = token.TrimStart();
        }

        return lines;
    }

    /// <summary>按设置应用歌词 / 歌名字重。</summary>
    private void ApplyLyricFontWeight()
    {
        var weight = _settings.FontWeightChoice switch
        {
            "light" => FontWeight.Light,
            "medium" => FontWeight.Medium,
            "semibold" => FontWeight.SemiBold,
            _ => FontWeight.Normal,
        };

        LyricsCurrentText.FontWeight = weight;
        MediaTitleText.FontWeight = weight;
    }

    private void ApplyFont()
    {
        try
        {
            _fontFamilyName = ResolveFontFamily(_settings);
            FontFamily = FontFamily.Parse(_fontFamilyName);
            ApplyLyricFontWeight();
        }
        catch (Exception ex)
        {
            // 字体解析失败就保留 XAML 里的默认字体，绝不影响功能。
            PluginLog.Warn("界面字体应用失败，沿用默认字体：" + ex.Message);
            _fontFamilyName = "Microsoft YaHei UI";
        }
    }

    private void ApplyGlass()
    {
        if (_settings.EnableGlassEffect)
        {
            PanelBackdrop.Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xD2, 0x23, 0x35, 0x48), 0),
                    new GradientStop(Color.FromArgb(0xC4, 0x1C, 0x2B, 0x3B), 0.5),
                    new GradientStop(Color.FromArgb(0xD8, 0x16, 0x23, 0x31), 1),
                },
            };

            PanelEdge.BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x9C, 0xFF, 0xFF, 0xFF), 0),
                    new GradientStop(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF), 0.45),
                    new GradientStop(Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF), 1),
                },
            };
        }
        else
        {
            PanelBackdrop.Background = new SolidColorBrush(Color.Parse("#F21C2B39"));
            PanelEdge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        }
    }

    // ══ 模块排序 ═══════════════════════════════════════════════════════════

    private void ApplyModuleOrder()
    {
        try
        {
            var map = new Dictionary<string, Control>
            {
                ["media"] = GroupMediaCard,
                ["teaching"] = GroupTeachingCard,
                ["ink"] = GroupInkCard,
                ["system"] = GroupSystemCard,
            };

            var ordered = ParseModuleOrder(_settings.ModuleOrder)
                .Select(k => map[k])
                .ToList();

            GroupStack.Children.Clear();
            foreach (var control in ordered)
            {
                GroupStack.Children.Add(control);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error("应用模块排序失败（保持原顺序）", ex);
        }
    }

    /// <summary>解析排序串，去重并补齐缺失项。</summary>
    private static List<string> ParseModuleOrder(string raw)
    {
        var all = new[] { "media", "teaching", "ink", "system" };
        var result = new List<string>();

        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var part in raw.Split(',', ';', ' ', '|'))
            {
                var key = part.Trim().ToLowerInvariant();
                if (all.Contains(key) && !result.Contains(key))
                {
                    result.Add(key);
                }
            }
        }

        foreach (var key in all)
        {
            if (!result.Contains(key))
            {
                result.Add(key);
            }
        }

        return result;
    }

    // ══ 歌词 / 全生态联动 ═══════════════════════════════════════════════════

    private void UpdateLyricsPanel()
    {
        if (_lyrics is null)
        {
            LyricsPanel.IsVisible = false;
            return;
        }

        // 字号跟随设置（设置页「歌词字号」热应用）
        var size = _settings.LyricsFontSize;
        LyricsCurrentText.FontSize = size;
        LyricsPrevText.FontSize = size * 0.84;
        LyricsNextText.FontSize = size * 0.84;
        LyricsTransText.FontSize = size * 0.84;

        if (_lyrics.HasLyrics)
        {
            var collapsed = _settings.LyricsCollapsed;
            var currentChanged = _lyrics.Current != _lastLyricCurrent;
            _lastLyricCurrent = _lyrics.Current;

            LyricsPrevText.Text = _lyrics.Previous;
            LyricsCurrentText.Text = _lyrics.Current;
            LyricsNextText.Text = _lyrics.Next;

            LyricsPrevText.IsVisible = !collapsed;
            LyricsNextText.IsVisible = !collapsed;
            LyricsCurrentText.Opacity = 1.0;

            ApplyDuetLayout();
            ApplyKtvBrush(force: true);

            var translation = _lyrics.CurrentTranslation;
            LyricsTransText.Text = translation;
            LyricsTransText.IsVisible = !collapsed && !string.IsNullOrWhiteSpace(translation);

            LyricsCollapseChevron.Data = collapsed
                ? Geometry.Parse("M3,1 L9,5.5 L3,10 Z")
                : Geometry.Parse("M2,6 L10,6 L6,10.5 Z");

            LyricsPanel.IsVisible = true;

            // 行切换：整组歌词「淡入 + 上移」过渡，避免硬切（Apple Music 的衔接感）
            if (currentChanged && !string.IsNullOrWhiteSpace(_lyrics.Current))
            {
                PlayLyricsTransition();
            }

            return;
        }

        // 没有歌词时不用硬邦邦的「暂无歌词」破坏气氛：
        // 没有任何播放会话 → 整块隐藏；在放（可能是纯音乐）→ 只给一句极淡的提示。
        if (_media?.HasSession != true)
        {
            LyricsPanel.IsVisible = false;
            return;
        }

        LyricsPrevText.Text = string.Empty;
        LyricsNextText.Text = string.Empty;
        LyricsPrevText.IsVisible = false;
        LyricsNextText.IsVisible = false;
        LyricsTransText.Text = string.Empty;
        LyricsTransText.IsVisible = false;

        LyricsCurrentText.Text = "纯音乐，请欣赏";
        _lyricVisualLines = 1;   // 空状态没有逐字，状态要复位，否则下一首歌会误判多行
        LyricsCurrentText.Width = double.NaN;
        LyricsCurrentText.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        LyricsCurrentText.TextAlignment = TextAlignment.Left;
        LyricsCurrentText.Opacity = 0.38;
        LyricsCurrentText.FontWeight = FontWeight.Light;
        LyricsCurrentText.Foreground = Brush.Parse("#DCE9F7");
        LyricsPanel.IsVisible = true;
    }

    /// <summary>对唱分列：男声左、女声右；顺带按这行文本实测宽度给 KTV 渐变用。</summary>
    private void ApplyDuetLayout()
    {
        var speaker = _settings.EnableDuetLayout ? _lyrics?.CurrentSpeaker ?? string.Empty : string.Empty;
        var right = speaker == "女";
        var align = speaker == "女" ? TextAlignment.Right : TextAlignment.Left;

        LyricsCurrentText.TextAlignment = align;
        LyricsPrevText.TextAlignment = align;
        LyricsNextText.TextAlignment = align;

        // KTV 渐变是按「文本bounds」走的，所以必须把 TextBlock 宽度收紧到文字实际宽度，
        // 否则短句会被整块点亮（进度和字不对位）。
        _ktvTextWidth = MeasureLyricWidth(_lyrics?.Current ?? string.Empty, _settings.LyricsFontSize);
        var available = Math.Max(40, PanelRoot.Bounds.Width - 68);

        // 只有「开了 KTV 且这行单行放得下」才收紧宽度做渐变切分；
        // 否则宽度放开，让歌词自然换行把胶囊撑开（不再截断成省略号）。
        if (_settings.EnableKtvHighlight && _ktvTextWidth <= available)
        {
            LyricsCurrentText.Width = Math.Max(24, _ktvTextWidth);
        }
        else
        {
            LyricsCurrentText.Width = double.NaN;
        }

        // 视觉行数：用来判断能不能做逐字高亮（见 ApplyKtvBrush）。
        _lyricVisualLines = _settings.EnableKtvHighlight
            ? CountVisualLines(_lyrics?.Current ?? string.Empty, _settings.LyricsFontSize, available)
            : 1;

        // MaxWidth 必须给：ScrollViewer 测量内容时宽度可能是无限的，
        // 不加约束的话 TextBlock 会按整句宽度撑开，把整个卡片顶出面板（右边被裁掉）。
        LyricsCurrentText.MaxWidth = available;
        LyricsPrevText.MaxWidth = available;
        LyricsNextText.MaxWidth = available;
        LyricsTransText.MaxWidth = available;
        LyricsCurrentText.HorizontalAlignment = right
            ? Avalonia.Layout.HorizontalAlignment.Right
            : Avalonia.Layout.HorizontalAlignment.Left;
    }

    private double MeasureLyricWidth(string text, double fontSize)
    {
        try
        {
            var formatted = new FormattedText(
                string.IsNullOrEmpty(text) ? "M" : text,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Parse(_fontFamilyName)),
                fontSize,
                Brushes.White);
            return Math.Ceiling(formatted.Width) + 2;
        }
        catch
        {
            return Math.Max(24, text.Length * fontSize * 0.95);
        }
    }

    /// <summary>KTV 逐字高亮：主色已唱段 + 淡色未唱段，硬切换点跟着播放进度走。</summary>
    private void ApplyKtvBrush(bool force = false)
    {
        if (_lyrics is null || !_lyrics.HasLyrics)
        {
            return;
        }

        // 渐变切分只对「单行」歌词成立：一块 TextBlock 里画刷是横跨整个控件的，
        // 文字一旦换行成两行，两行会同时被逐字点亮（那是 bug，不是效果）。
        // 所以多行时直接整句统一色，不做逐字。
        if (_lyricVisualLines > 1)
        {
            LyricsCurrentText.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF4, 0xF9, 0xFF));
            return;
        }

        var ratio = _settings.EnableKtvHighlight ? Math.Clamp(_lyrics.KtvRatio, 0, 1) : 1.0;
        if (!force && Math.Abs(ratio - _ktvRatioApplied) < 0.02)
        {
            return;
        }

        _ktvRatioApplied = ratio;

        var sung = Lighten(_lastAccent, 0.55);
        var unsung = Color.FromArgb(0xCC, 0xE6, 0xEF, 0xFB);   // 已唱/未唱对比拉开但不发虚

        var cut = Math.Clamp(ratio, 0, 1);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(sung, 0),
                new GradientStop(sung, cut),
                new GradientStop(unsung, Math.Min(1, cut + 0.0005)),
                new GradientStop(unsung, 1),
            },
        };

        LyricsCurrentText.Foreground = brush;
    }

    private void UpdateEcosystemUi()
    {
        if (_ecosystem is null)
        {
            BirthdayBar.IsVisible = false;
            PatchNoticeCard.IsVisible = false;
            return;
        }

        var birthday = _ecosystem.NextBirthday;
        if (birthday is not null)
        {
            BirthdayText.Text = birthday.DaysLeft == 0
                ? $"🎂 今天是 {birthday.Name} 的生日！"
                : $"🎂 距 {birthday.Name} 生日还有 {birthday.DaysLeft} 天";
            BirthdayBar.IsVisible = true;
        }
        else
        {
            BirthdayBar.IsVisible = false;
        }

        var patch = _ecosystem.LatestPatch;
        if (patch is not null)
        {
            PatchNoticeText.Text = $"今日调课：第 {patch.Lesson} 节 {patch.From} → {patch.To}";
            PatchNoticeCard.IsVisible = true;
        }
        else
        {
            PatchNoticeCard.IsVisible = false;
        }

        ApplyGroupVisibility();
    }

    // ══ 上课联动：自动续播提示 ═════════════════════════════════════════════

    private void OnClassStarted()
    {
        try
        {
            if (_slides is null || !_settings.EnableSlideResume)
            {
                return;
            }

            // 已经挂着提示就不重复弹（OnClass 与 CurrentTimeStateChanged 可能同时触发）。
            if (LessonPromptCard.IsVisible)
            {
                return;
            }

            var subject = _lessonHook?.CurrentSubjectName ?? string.Empty;
            var record = PickUnfinishedRecord(subject);
            if (record is null)
            {
                PluginLog.Info("上课联动：没有未讲完的课件，不提示");
                return;
            }

            _pendingLessonRecord = record;
            LessonPromptText.Text = $"检测到上次停在第 {record.LastPage} 页，是否继续？";
            LessonPromptName.Text = string.IsNullOrWhiteSpace(record.Name)
                ? (string.IsNullOrWhiteSpace(record.Suite) ? "未命名课件" : record.Suite)
                : record.Name;
            LessonPromptCard.IsVisible = true;
            ApplyGroupVisibility();

            var wasExpanded = _expanded;
            Expand(animate: true);

            // v2.1.2：上课提示同样纳入「N 秒无操作自动收回」，
            // 否则老师讲课时这张卡会一直挂在那儿。
            _autoPromptExpandedByMe = !wasExpanded;
            StartAutoPromptCountdown();

            StatusText.Text = "上课了：检测到未讲完的课件";
            PluginLog.Info($"上课联动：提示续播 {record.Name} 第 {record.LastPage}/{record.TotalPages} 页");
        }
        catch (Exception ex)
        {
            PluginLog.Error("上课联动：处理上课事件失败", ex);
        }
    }

    /// <summary>挑一条「没讲完」的记录：优先文件名含当前科目名，否则取最近更新的。</summary>
    private Slides.SlideRecord? PickUnfinishedRecord(string subject)
    {
        if (_slides is null)
        {
            return null;
        }

        var unfinished = _slides.Records
            .Where(r => r.TotalPages > 0 && r.LastPage > 0 && r.LastPage < r.TotalPages)
            .ToList();

        if (unfinished.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(subject))
        {
            var matched = unfinished.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.Name)
                && r.Name.Contains(subject, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }
        }

        return unfinished.OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
    }

    private void OnLessonContinuePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        var record = _pendingLessonRecord;
        LessonPromptCard.IsVisible = false;
        _pendingLessonRecord = null;
        ApplyGroupVisibility();

        if (record is null || _slides is null)
        {
            return;
        }

        StatusText.Text = "正在唤起课件…";
        _ = Task.Run(() =>
        {
            var message = _slides.ResumeRecord(record);
            Dispatcher.UIThread.Post(() =>
            {
                StatusText.Text = message;
                UpdateSlideCard();
            });
        });
    }

    private void OnLessonDismissPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        _pendingLessonRecord = null;
        LessonPromptCard.IsVisible = false;
        ApplyGroupVisibility();
        StatusText.Text = "已忽略本次续播提示";
    }

    /// <summary>鼠标左键、触摸、笔笔尖都算"主键按下"（一体机上 PointerType 是 Touch）。</summary>
    private static bool IsPrimaryPress(PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse)
        {
            return true;
        }

        return e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
    }

    // ══ 占位按钮 ═══════════════════════════════════════════════════════════

    private const string MuteIconOff = "M11,5 L6.5,9 H3.5 V15 H6.5 L11,19 Z M14.6,8.4 A5.2,5.2 0 0 1 14.6,15.6";
    private const string MuteIconOn = "M11,5 L6.5,9 H3.5 V15 H6.5 L11,19 Z M15.6,9.4 L20.4,14.6 M20.4,9.4 L15.6,14.6";

    private void BuildActions()
    {
        Actions.Clear();

        // 模块一：系统控制（设置里可以整体关掉，只留别的模块）
        if (_settings.EnableSystemControl)
        {
        // 静音默认不显示：部分驱动解除静音会把音量拉满，炸耳朵。仅在设置里手动开启实验性开关后才出现。
        if (_settings.EnableMuteButton)
        {
        Actions.Add(new SidebarAction
        {
            Id = "mute",
            Title = "一键静音",
            Subtitle = "关闭所有声音输出",
            IconPath = MuteIconOff,
            Accent = Brush.Parse("#6FB3FF"),
            IconBackground = Brush.Parse("#1F4C8FE0"),
        });
        }
        Actions.Add(new SidebarAction
        {
            Id = "lock",
            Title = "防呆锁屏",
            Subtitle = "遮罩挡鼠标键盘，防误碰",
            IconPath = "M6.5,10.5 H17.5 A1.5,1.5 0 0 1 19,12 V19 A1.5,1.5 0 0 1 17.5,20.5 H6.5 A1.5,1.5 0 0 1 5,19 V12 A1.5,1.5 0 0 1 6.5,10.5 Z M8.5,10.5 V7.5 A3.5,3.5 0 0 1 15.5,7.5 V10.5",
            Accent = Brush.Parse("#FFC46B"),
            IconBackground = Brush.Parse("#1FF0A83C"),
        });
        Actions.Add(new SidebarAction
        {
            Id = "cleanup",
            Title = "清理内存",
            Subtitle = "回收托管堆 + 释放闲置工作集",
            IconPath = "M7,7 H17 V17 H7 Z M9.5,4 V7 M14.5,4 V7 M9.5,17 V20 M14.5,17 V20 M4,9.5 H7 M4,14.5 H7 M17,9.5 H20 M17,14.5 H20",
            Accent = Brush.Parse("#5FE0C0"),
            IconBackground = Brush.Parse("#1F2FBF9F"),
        });
        }

        // 模块二：白板批注
        if (_settings.EnableWhiteboard)
        {
            Actions.Add(new SidebarAction
            {
                Id = "whiteboard",
                Title = "白板批注",
                Subtitle = "画笔 / 橡皮 / 三档粗细",
                IconPath = "M4,20 L5.6,15.4 L16,5 L19,8 L8.6,18.4 Z M14,7 L17,10",
                Accent = Brush.Parse("#B79CFF"),
                IconBackground = Brush.Parse("#1F8E6AF0"),
            });
        }

        // 教学神器：聚光灯
        if (_settings.EnableSpotlight)
        {
            Actions.Add(new SidebarAction
            {
                Id = "spotlight",
                Title = "聚光灯",
                Subtitle = "聚焦重点 · 羽化高亮",
                IconPath = "M12.5,2.5 L5.5,12.5 H10.5 L9,21 L17.5,10 H12.2 Z",
                Accent = Brush.Parse("#FFD66B"),
                IconBackground = Brush.Parse("#1FF0B83C"),
            });
        }

        // 教学神器：快捷倒计时
        if (_settings.EnableTimer)
        {
            Actions.Add(new SidebarAction
            {
                Id = "timer",
                Title = "倒计时",
                Subtitle = "5 / 10 / 15 分钟",
                IconPath = "M12,3 A9,9 0 1 0 12,21 A9,9 0 0 0 12,3 Z M12,7 V12 L15.5,14",
                Accent = Brush.Parse("#6FD6A0"),
                IconBackground = Brush.Parse("#1F2FBF9F"),
            });
        }

        // 教学神器：一键截屏
        if (_settings.EnableScreenshot)
        {
            Actions.Add(new SidebarAction
            {
                Id = "screenshot",
                Title = "一键截屏",
                Subtitle = "保存 + 复制到剪贴板",
                IconPath = "M4,7 H8 L10,5 H14 L16,7 H20 A2,2 0 0 1 22,9 V19 A2,2 0 0 1 20,21 H4 A2,2 0 0 1 2,19 V9 A2,2 0 0 1 4,7 Z M12,18 A4.5,4.5 0 1 0 12,9 A4.5,4.5 0 0 0 12,18 Z M12,16 A2.5,2.5 0 1 1 12,11 A2.5,2.5 0 0 1 12,16 Z",
                Accent = Brush.Parse("#8FB8E8"),
                IconBackground = Brush.Parse("#1F4C8FE0"),
            });
        }

        // 按 Id 把按钮分派到四个折叠分区（UI 绑定这四个集合）。
        MediaActions.Clear();
        TeachingActions.Clear();
        InkActions.Clear();
        SystemActions.Clear();
        foreach (var action in Actions)
        {
            switch (GroupOf(action.Id))
            {
                case ActionGroup.Media:
                    MediaActions.Add(action);
                    break;
                case ActionGroup.Teaching:
                    TeachingActions.Add(action);
                    break;
                case ActionGroup.Ink:
                    InkActions.Add(action);
                    break;
                default:
                    SystemActions.Add(action);
                    break;
            }
        }

        // 按钮建好后立刻把真实状态刷上去（静音图标/文案不靠默认值）
        RefreshSystemState();
        UpdateMediaCard();
        UpdateSlideCard();
        ApplyGroupVisibility();
    }

    /// <summary>按按钮 Id 判定它属于哪个折叠分区。</summary>
    private static ActionGroup GroupOf(string id) => id switch
    {
        "timer" => ActionGroup.Media,
        "spotlight" or "screenshot" => ActionGroup.Teaching,
        "whiteboard" => ActionGroup.Ink,
        _ => ActionGroup.System,
    };

    // ── 模块四：课件续页 ──────────────────────────────────────────────────

    private void UpdateSlideCard()
    {
        if (_slides is null || !_settings.EnableSlideResume)
        {
            SlideCard.IsVisible = false;
            return;
        }

        SlideCard.IsVisible = true;
        SlideStatusText.Text = _slides.StatusText;

        var name = _slides.Snapshot?.FileName;
        SlideNameText.Text = string.IsNullOrWhiteSpace(name) ? "等待课件打开" : name;
        SlideResumeButton.Opacity = _slides.CanResume ? 1.0 : 0.35;
    }

    private void OnSlideResumePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;

        if (_slides is null)
        {
            StatusText.Text = "课件续页暂不可用";
            return;
        }

        if (!_slides.CanResume)
        {
            StatusText.Text = _slides.StatusText;
            return;
        }

        StatusText.Text = "正在唤起课件…";

        // COM 调用可能阻塞上百毫秒，放到线程池，别卡住面板。
        _ = Task.Run(() =>
        {
            var message = _slides.Resume();
            Dispatcher.UIThread.Post(() =>
            {
                StatusText.Text = message;
                UpdateSlideCard();
            });
        });
    }

    // ── 模块三：媒体卡片 ──────────────────────────────────────────────────

    /// <summary>自检/截图用：把封面显示出来。</summary>
    public void PreviewCover(Avalonia.Media.Imaging.Bitmap? cover)
    {
        if (cover is null)
        {
            return;
        }

        CoverImage.Source = cover;
        CoverImage.IsVisible = true;
        CoverPlaceholder.IsVisible = false;
    }

    /// <summary>
    /// 自检/截图用：把窗口自身渲染成 PNG（RenderTargetBitmap），完全不依赖屏幕 z-order。
    /// 多 Topmost 窗口（PPT 放映 / WorkBuddy / 浏览器）抢前台时，外部抓屏会拍到别人，这个不会。
    /// </summary>
    public void SaveShot(string path, double scale = 1)
    {
        try
        {
            // 默认 1:1（96 DPI）：高缩放下按 RenderScaling 放大再显示会被二次缩放，
            // 中文字重看起来「发胖变形」。scale=2 时按 192 DPI 超采样，用于看细节。
            var s = scale > 0 ? scale : 1;
            var pixelSize = new PixelSize(
                Math.Max(1, (int)Math.Round(ClientSize.Width * s)),
                Math.Max(1, (int)Math.Round(ClientSize.Height * s)));

            using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                pixelSize, new Avalonia.Vector(96 * s, 96 * s));

            // 必须渲染整个窗口（this）：只渲染 PanelRoot 会在高 DPI 下被水平拉伸，字体变胖。
            rtb.Render(this);
            rtb.Save(path);
            PluginLog.Info($"侧边栏自渲染截图已保存：{path}（{pixelSize.Width}x{pixelSize.Height}）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("侧边栏自渲染截图失败", ex);
        }
    }

    /// <summary>自检/截图用：把分区滚动区滚回顶部。</summary>
    public void PreviewScrollToTop()
    {
        try
        {
            GroupScroll.Offset = new Vector(0, 0);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>自检/截图用：把分区滚动区滚到底，方便拍联动条与系统区。</summary>
    public void PreviewScrollToBottom()
    {
        try
        {
            GroupScroll.Offset = new Vector(0, Math.Max(0, GroupScroll.Extent.Height));
        }
        catch
        {
            // 布局未完成时忽略。
        }
    }

    /// <summary>自检/截图用：直接填入三行歌词。</summary>
    /// <summary>自检/截图用：直接填入三行歌词（可带对唱角色、AI 译文、KTV 进度）。</summary>
    public void PreviewLyrics(string previous, string current, string next,
        string speaker = "", string translation = "", double ktvRatio = 1.0)
    {
        LyricsPrevText.Text = previous;
        LyricsCurrentText.Text = current;
        LyricsNextText.Text = next;

        LyricsPrevText.IsVisible = true;
        LyricsNextText.IsVisible = true;
        LyricsCurrentText.Opacity = 1.0;
        LyricsCurrentText.FontWeight = FontWeight.Normal;

        // 与真实逻辑同一套：对唱对齐 + 收窄宽度 + KTV 渐变
        var right = speaker == "女";
        var align = speaker == "女" ? TextAlignment.Right : TextAlignment.Left;
        LyricsCurrentText.TextAlignment = align;
        LyricsPrevText.TextAlignment = align;
        LyricsNextText.TextAlignment = align;

        var width = MeasureLyricWidth(current, _settings.LyricsFontSize);
        var available = Math.Max(40, PanelRoot.Bounds.Width - 68);
        if (_settings.EnableKtvHighlight && width <= available)
        {
            LyricsCurrentText.Width = Math.Max(24, width);
        }
        else
        {
            LyricsCurrentText.Width = double.NaN;   // 放开宽度 → 自然换行撑开胶囊
        }

        LyricsCurrentText.MaxWidth = available;
        LyricsPrevText.MaxWidth = available;
        LyricsNextText.MaxWidth = available;
        LyricsTransText.MaxWidth = available;
        LyricsCurrentText.HorizontalAlignment = right
            ? Avalonia.Layout.HorizontalAlignment.Right
            : Avalonia.Layout.HorizontalAlignment.Left;

        var cut = Math.Clamp(ktvRatio, 0, 1);
        var visualLines = CountVisualLines(current, _settings.LyricsFontSize, available);
        _lyricVisualLines = visualLines;

        if (visualLines > 1)
        {
            // 多行歌词：整句统一色，不做逐字（横向渐变会把两行同时点亮）
            LyricsCurrentText.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF4, 0xF9, 0xFF));
        }
        else
        {
            var sung = Lighten(_lastAccent, 0.55);
            var unsung = Color.FromArgb(0xCC, 0xE6, 0xEF, 0xFB);   // 已唱/未唱对比拉开但不发虚
            LyricsCurrentText.Foreground = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(sung, 0),
                    new GradientStop(sung, cut),
                    new GradientStop(unsung, Math.Min(1, cut + 0.0005)),
                    new GradientStop(unsung, 1),
                },
            };
        }

        LyricsTransText.Text = translation;
        LyricsTransText.IsVisible = !string.IsNullOrWhiteSpace(translation);
        LyricsPanel.IsVisible = true;

        // 预览同样走真实过渡，方便自检时连拍验证衔接效果
        if (current != _lastLyricCurrent)
        {
            _lastLyricCurrent = current;
            PlayLyricsTransition();
        }
    }

    /// <summary>
    /// 自检/截图用：直接触发一次「上课自动提示」并启动倒计时。
    /// 与真实链路共用同一套 ShowSlideAutoPrompt + StartAutoPromptCountdown。
    /// </summary>
    public void PreviewAutoPrompt(string name, int page, int total, int seconds)
    {
        _settings.SlidePromptSeconds = Math.Clamp(seconds, 5, 30);
        ShowSlideAutoPrompt(new Slides.SlideRecord
        {
            Name = name,
            LastPage = page,
            TotalPages = total,
            UpdatedAt = DateTime.Now,
        });

        // 与真实链路一致：只有「这次是提示把面板拉出来的」才在超时后自动收回
        _autoPromptExpandedByMe = !_expanded;
        if (!_expanded)
        {
            Expand(animate: false);
        }

        StartAutoPromptCountdown();
    }

    /// <summary>自检/截图用：填入 AI 每日寄语。</summary>
    public void PreviewAiQuote(string quote)
    {
        AiQuoteText.Text = quote;
        AiQuoteCard.IsVisible = !string.IsNullOrWhiteSpace(quote);
    }

    /// <summary>自检/截图用：把歌词面板切到「无歌词」空状态（与真实逻辑同一套视觉）。</summary>
    public void PreviewNoLyrics()
    {
        LyricsPrevText.Text = string.Empty;
        LyricsNextText.Text = string.Empty;
        LyricsPrevText.IsVisible = false;
        LyricsNextText.IsVisible = false;

        LyricsCurrentText.Text = "纯音乐，请欣赏";
        LyricsCurrentText.Opacity = 0.38;
        LyricsCurrentText.FontWeight = FontWeight.Light;
        LyricsCurrentText.Foreground = Brush.Parse("#DCE9F7");
        LyricsPanel.IsVisible = true;
    }

    /// <summary>自检/截图用：填入生日与调课联动文案。</summary>
    public void PreviewEcosystem(string? birthday, string? patch)
    {
        if (!string.IsNullOrWhiteSpace(birthday))
        {
            BirthdayText.Text = birthday;
            BirthdayBar.IsVisible = true;
        }

        if (!string.IsNullOrWhiteSpace(patch))
        {
            PatchNoticeText.Text = patch;
            PatchNoticeCard.IsVisible = true;
        }

        ApplyGroupVisibility();
    }

    /// <summary>自检/截图用：设定进度条比例与时间文本。</summary>
    public void PreviewProgress(double ratio, string position, string duration)
    {
        UpdateProgressVisual(ratio);
        MediaPositionText.Text = position;
        MediaDurationText.Text = duration;
    }

    /// <summary>
    /// 自检/截图用：在没有真实播放会话时，把媒体卡片按给定内容渲染出来。
    /// 只影响显示，不参与任何业务判断。
    /// </summary>
    public void PreviewMediaCard(string title, string artist, bool playing)
    {
        MediaCard.IsVisible = true;
        MediaTitleText.Text = title;
        MediaArtistText.Text = string.IsNullOrWhiteSpace(artist) ? "正在播放" : $"{artist} · 正在播放";
        MediaPlayIcon.IsVisible = !playing;
        MediaPauseIcon.IsVisible = playing;
        MediaPrevButton.Opacity = 1.0;
        MediaNextButton.Opacity = 1.0;
        MediaPlayButton.Opacity = 1.0;
        MediaModeButton.IsVisible = true;
        MediaModeText.Text = "顺序";
    }

    /// <summary>自检/截图用：把播放模式按钮设成指定短标签（顺序/列表/单曲/随机）。</summary>
    public void PreviewPlayMode(string shortLabel)
    {
        MediaModeButton.IsVisible = true;
        MediaModeText.Text = shortLabel;
        var sequential = shortLabel == "顺序";
        MediaModeButton.Background = sequential
            ? new SolidColorBrush(Color.Parse("#14FFFFFF"))
            : new SolidColorBrush(Alpha(_lastAccent, 0x3D));
        MediaModeText.Foreground = sequential
            ? new SolidColorBrush(Color.Parse("#CFE3F5"))
            : new SolidColorBrush(Color.Parse("#F4FAFF"));
        ToolTip.SetTip(MediaModeButton, $"播放模式：{shortLabel}（点击切换）");
    }

    /// <summary>自检/截图用：模拟「正在播放」时的收起态歌名条，不依赖真实媒体会话。</summary>
    public void PreviewMarquee(string title)
    {
        _marqueeVisible = true;
        BuildMarqueeText(title);
        MediaMarquee.IsVisible = true;
        if (!_expanded)
        {
            ApplyGeometry(expanded: false);
        }
    }

    /// <summary>
    /// 收起时把手上的状态点：静音=红，播放中=蓝，有会话但暂停=灰，没有会话=不显示。
    /// 媒体状态是事件驱动的，收起时也会持续刷新，所以这个小点不会过期。
    /// </summary>
    private void UpdateHandleIndicator()
    {
        if (HandleDot is null)
        {
            return;
        }

        var muted = _settings.EnableMuteButton && _system?.IsMuted == true;
        var mediaOn = _settings.EnableMedia && _media is not null;

        if (muted)
        {
            HandleDot.Fill = Brush.Parse("#FF7B7B");
            HandleDot.IsVisible = true;
            return;
        }

        if (mediaOn && _media!.IsPlaying)
        {
            HandleDot.Fill = Brush.Parse("#7FC4FF");
            HandleDot.IsVisible = true;
            return;
        }

        if (mediaOn && _media!.HasSession)
        {
            HandleDot.Fill = Brush.Parse("#5F7488");
            HandleDot.IsVisible = true;
            return;
        }

        HandleDot.IsVisible = false;
    }

    /// <summary>
    /// 收起态歌名条：正在播放且有歌名时，在把手旁竖排显示歌名（最多 7 字 + …）。
    /// 媒体是事件驱动的，收起后歌名条也跟着实时更新。
    /// </summary>
    private void UpdateMarquee()
    {
        var playing = _settings.EnableMedia && _media?.IsPlaying == true;
        var title = _media?.Title;

        _marqueeVisible = playing && !string.IsNullOrWhiteSpace(title);

        if (_marqueeVisible)
        {
            BuildMarqueeText(title!);
        }

        // 歌名条只在收起态显示；展开态被面板盖住，直接隐藏更干净。
        MediaMarquee.IsVisible = _marqueeVisible && !_expanded;

        // 收起态窗口宽度随歌名条有无而变化，需要重算一次几何。
        if (!_expanded)
        {
            ApplyGeometry(expanded: false);
        }
    }

    /// <summary>把歌名拆成单字符竖排（正确处理 emoji 代理对），超长补省略号。</summary>
    private void BuildMarqueeText(string title)
    {
        MediaMarqueePanel.Children.Clear();

        var runes = title.EnumerateRunes().ToArray();
        var shown = 0;
        foreach (var rune in runes)
        {
            if (shown >= MarqueeMaxChars)
            {
                break;
            }

            MediaMarqueePanel.Children.Add(new TextBlock
            {
                Text = rune.ToString(),
                FontSize = 11,
                Foreground = Brush.Parse("#D6E8FF"),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            });
            shown++;
        }

        if (runes.Length > MarqueeMaxChars)
        {
            MediaMarqueePanel.Children.Add(new TextBlock
            {
                Text = "…",
                FontSize = 11,
                Foreground = Brush.Parse("#7E96AE"),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            });
        }
    }

    private void UpdateMediaCard()
    {
        // 先刷把手上的状态点与歌名条：收起时这是唯一能看到媒体/静音状态的地方。
        UpdateHandleIndicator();
        UpdateMarquee();

        if (_media is null || !_settings.EnableMedia)
        {
            MediaCard.IsVisible = false;
            return;
        }

        MediaCard.IsVisible = true;

        var hasSession = _media.HasSession;
        var hasTitle = !string.IsNullOrWhiteSpace(_media.Title);

        MediaTitleText.Text = hasTitle ? _media.Title : (hasSession ? "未知曲目" : "暂无播放");
        MediaArtistText.Text = hasSession
            ? (string.IsNullOrWhiteSpace(_media.Artist) ? _media.StatusText : _media.Artist)
            : "点下方按钮启动音乐软件";

        // 换歌就拉一次歌词（服务内部按「歌名|歌手」去重，不会重复请求）。
        if (hasSession && hasTitle)
        {
            _ = _lyrics?.EnsureAsync(_media.Title, _media.Artist, _media.Duration);
        }

        // 封面：有就显示，没有用占位图
        var cover = _media.Thumbnail;
        if (cover is not null)
        {
            CoverImage.Source = cover;
            CoverImage.IsVisible = true;
            CoverPlaceholder.IsVisible = false;
        }
        else
        {
            CoverImage.Source = null;
            CoverImage.IsVisible = false;
            CoverPlaceholder.IsVisible = true;
        }

        // 主题色联动（莫奈取色）：封面主色 → 闪电/进度条/播放键/顶部光晕
        ApplyTheme(ResolveThemeColor());

        // 播放/暂停图标
        var playing = _media.IsPlaying;
        MediaPlayIcon.IsVisible = !playing;
        MediaPauseIcon.IsVisible = playing;

        // 播放模式按钮（QQ 音乐走原生 UIA 读取，其它走 SMTC）
        ApplyPlayModeVisual();

        // 进度（拖拽中不用后台值覆盖用户的手；刚 seek 完显示投影值防止回弹）
        if (!_progressDragging)
        {
            var timeline = GetDisplayTimeline();
            UpdateProgressVisual(timeline.Ratio);
            MediaPositionText.Text = FormatTime(timeline.Position);
            MediaDurationText.Text = FormatTime(timeline.Duration);
        }

        // 无会话：显示「启动音乐软件」
        MediaLaunchPanel.IsVisible = !hasSession;

        var dim = hasSession ? 1.0 : 0.4;
        MediaPrevButton.Opacity = dim;
        MediaNextButton.Opacity = dim;
        MediaPlayButton.Opacity = dim;

        ApplyGroupVisibility();
    }

    private void OnTimelineTick()
    {
        if (_media is null || !_media.HasSession)
        {
            return;
        }

        _media.RefreshTimeline();
        _lyrics?.Update(_media.Position);
        if (_progressDragging)
        {
            return;
        }

        var timeline = GetDisplayTimeline();
        UpdateProgressVisual(timeline.Ratio);
        MediaPositionText.Text = FormatTime(timeline.Position);
        MediaDurationText.Text = FormatTime(timeline.Duration);
    }

    /// <summary>
    /// 当前该给用户看到的进度（内含「跳转后投影」）：SMTC 时间轴没追上目标前，
    /// 用「目标位置 + 期间走过的时间」顶上，追上（或超过 8 秒）后交还真实时间轴。
    /// </summary>
    private (TimeSpan Position, TimeSpan Duration, double Ratio) GetDisplayTimeline()
    {
        var duration = _media?.Duration ?? TimeSpan.Zero;
        var position = _media?.Position ?? TimeSpan.Zero;

        if (_seekPending)
        {
            var elapsed = DateTime.UtcNow - _seekAt;
            var projected = _seekTarget;
            if (_seekTargetPlaying && _media?.IsPlaying == true && elapsed > TimeSpan.Zero)
            {
                projected += elapsed;
            }

            if (duration > TimeSpan.Zero && projected > duration)
            {
                projected = duration;
            }

            // 播放器追上（±1.5 秒内）或等太久（8 秒）就交还真实值
            if (elapsed.TotalSeconds > 8.0
                || Math.Abs((position - projected).TotalSeconds) <= 1.5)
            {
                _seekPending = false;
            }
            else
            {
                position = projected;
            }
        }

        var ratio = duration.TotalSeconds > 0
            ? Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1)
            : 0;
        return (position, duration, ratio);
    }

    /// <summary>刷新播放模式按钮（文案 + 高亮色 + 提示）。</summary>
    private void ApplyPlayModeVisual()
    {
        if (_media is null || !_media.HasSession)
        {
            MediaModeButton.IsVisible = false;
            return;
        }

        MediaModeButton.IsVisible = true;
        var mode = _media.PlayMode;
        MediaModeText.Text = _media.PlayModeLabel;

        var sequential = mode == MediaPlayMode.Sequential;
        MediaModeButton.Background = sequential
            ? new SolidColorBrush(Color.Parse("#14FFFFFF"))
            : new SolidColorBrush(Alpha(_lastAccent, 0x3D));
        MediaModeText.Foreground = sequential
            ? new SolidColorBrush(Color.Parse("#CFE3F5"))
            : new SolidColorBrush(Color.Parse("#F4FAFF"));
        ToolTip.SetTip(MediaModeButton, $"播放模式：{_media.PlayModeFullName}（点击切换）");
    }

    private void UpdateProgressVisual(double ratio)
    {
        var width = MediaProgressCanvas.Bounds.Width;
        if (width <= 1)
        {
            return;
        }

        var fill = Math.Clamp(ratio, 0, 1) * width;
        MediaProgressFill.Width = fill;

        if (fill > 0.5)
        {
            MediaProgressThumb.IsVisible = true;
            var thumbW = MediaProgressThumb.Width;
            Canvas.SetLeft(MediaProgressThumb, Math.Clamp(fill - thumbW / 2, 0, Math.Max(0, width - thumbW)));
            Canvas.SetTop(MediaProgressThumb, (MediaProgressCanvas.Bounds.Height - MediaProgressThumb.Height) / 2);
        }
        else
        {
            MediaProgressThumb.IsVisible = false;
        }
    }

    private static string FormatTime(TimeSpan t)
    {
        if (t <= TimeSpan.Zero)
        {
            return "0:00";
        }

        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes}:{t.Seconds:D2}";
    }

    // ── 跑马灯 ──────────────────────────────────────────────────────────────

    private void OnMarqueeTick()
    {
        ScrollText(MediaTitleText, MediaTitleCanvas, _titleShift, ref _titleOffset);
        ScrollText(MediaArtistText, MediaArtistCanvas, _artistShift, ref _artistOffset);

        // KTV 逐字高亮：50ms 一帧按「已过时间」本地补间，避免等 500ms 的 SMTC 轮询。
        // 只在面板展开且确实在放歌时才走，收起后定时器本来就停了。
        var now = DateTime.UtcNow;
        var elapsed = (now - _ktvLastTick).TotalSeconds;
        _ktvLastTick = now;

        if (_lyrics is not null && _settings.EnableKtvHighlight && _media?.IsPlaying == true)
        {
            _lyrics.AdvanceKtv(Math.Clamp(elapsed, 0, 0.25));
            ApplyKtvBrush();
        }

        // 黑胶旋转：只在播放且有封面时转（1.15°/帧 @ 50ms ≈ 23°/秒，慢而稳）
        if (_media?.IsPlaying == true && CoverImage.IsVisible)
        {
            _coverSpin.Angle = (_coverSpin.Angle + 1.15) % 360;
        }
    }

    private void UpdateAiQuote()
    {
        if (_ai is null || !_settings.EnableAiDailyQuote)
        {
            AiQuoteCard.IsVisible = false;
            return;
        }

        var quote = _ai.DailyQuote;
        if (string.IsNullOrWhiteSpace(quote))
        {
            AiQuoteCard.IsVisible = false;
            return;
        }

        AiQuoteText.Text = quote;
        AiQuoteCard.IsVisible = true;
    }

    // ══ 莫奈取色：主题色联动 ═══════════════════════════════════════════════

    private Color ResolveThemeColor()
    {
        if (_previewAccent is { } preview)
        {
            return preview;
        }

        switch ((_settings.ThemeMode ?? "cover").Trim().ToLowerInvariant())
        {
            case "blue":
                return Color.Parse("#3D9BEA");

            case "custom":
                return Color.TryParse(_settings.CustomThemeColor, out var custom) ? custom : Color.Parse("#3D9BEA");

            default:
                // 无播放/无封面时 AccentColor 为深空灰。
                return _media?.AccentColor ?? Color.Parse("#5A6B7B");
        }
    }

    /// <summary>把主题色铺到：把手、闪电徽标、播放键、续播键、进度条、顶部光晕。</summary>
    private void ApplyTheme(Color primary)
    {
        var safe = EnsureContrast(primary);
        if (_themeApplied && safe == _lastAccent)
        {
            return;
        }

        _lastAccent = safe;
        _themeApplied = true;
        var second = SecondaryOf(safe);

        Handle.Background = Gradient(safe, second, horizontal: true);
        TitleAccent.Background = Gradient(Lighten(safe, 0.45), safe, horizontal: false);
        // Melos 风：主播放键用实色强调圆形，图标颜色按底色明暗自动取深色或白色
        MediaPlayButton.Background = Gradient(safe, second, horizontal: true);
        var glyph = Luminance(safe) > 0.56
            ? new SolidColorBrush(Color.Parse("#0B101B"))
            : new SolidColorBrush(Color.Parse("#F4F9FF"));
        MediaPlayIcon.Fill = glyph;
        MediaPauseIcon.Stroke = glyph;
        SlideResumeButton.Background = new SolidColorBrush(Alpha(safe, 0x2A));

        MediaProgressFill.Background = Gradient(safe, second, horizontal: true);

        AmbientGlow.Background = BuildAmbientBrush(safe);
        ApplyPlayModeVisual();
    }

    /// <summary>自检/截图用：强制主题色（不依赖真实封面）。</summary>
    public void PreviewAccent(Color color)
    {
        _previewAccent = color;
        ApplyTheme(color);
    }

    private static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static Color Scale(Color c, double factor) => Color.FromRgb(
        (byte)Math.Clamp(c.R * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.B * factor, 0, 255));

    /// <summary>对比度护栏：太亮的封面主色压暗、太暗的提亮，避免字看不清。</summary>
    private static Color EnsureContrast(Color c)
    {
        var lum = Luminance(c);
        if (lum > 0.70)
        {
            return Scale(c, 0.66 / lum);
        }

        if (lum < 0.20)
        {
            return Scale(c, 0.34 / lum);
        }

        return c;
    }

    /// <summary>辅色：往更亮更冷偏一点，形成流动渐变。</summary>
    private static Color SecondaryOf(Color c) => Color.FromRgb(
        (byte)Math.Clamp(c.R * 0.62 + 55, 0, 255),
        (byte)Math.Clamp(c.G * 0.72 + 78, 0, 255),
        (byte)Math.Clamp(c.B * 0.82 + 96, 0, 255));

    /// <summary>把颜色按 t 比例混向白色（0 = 原色，1 = 纯白）。</summary>
    private static Color Lighten(Color color, double t)
    {
        var k = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            color.A,
            (byte)Math.Round(color.R + (255 - color.R) * k),
            (byte)Math.Round(color.G + (255 - color.G) * k),
            (byte)Math.Round(color.B + (255 - color.B) * k));
    }

    private static LinearGradientBrush Gradient(Color a, Color b, bool horizontal)
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(horizontal ? 1 : 0, horizontal ? 0 : 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(a, 0),
                new GradientStop(b, 1),
            },
        };
    }

    /// <summary>按封面主色调重建顶部氛围光画刷。</summary>
    private static RadialGradientBrush BuildAmbientBrush(Color accent)
    {
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.12, 0.04, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.12, 0.04, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.85, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.6, RelativeUnit.Relative),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x4A, accent.R, accent.G, accent.B), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, accent.R, accent.G, accent.B), 1));
        return brush;
    }

    /// <summary>文字比可视区宽时向左滚动，滚完回到起点（留一小段间隔）。</summary>
    private static void ScrollText(TextBlock text, Canvas canvas, TranslateTransform shift, ref double offset)
    {
        var textWidth = text.Bounds.Width;
        var viewWidth = canvas.Bounds.Width;

        if (textWidth <= viewWidth + 1 || viewWidth <= 0)
        {
            offset = 0;
            shift.X = 0;
            return;
        }

        offset -= 0.7;
        if (offset < -(textWidth + 16))
        {
            offset = viewWidth * 0.1;
        }

        shift.X = offset;
    }

    private void OnMediaPreviousPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        _media?.Previous();
    }

    private void OnMediaPlayPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        _media?.TogglePlayPause();
    }

    private void OnMediaNextPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        _media?.Next();
    }

    // ── 播放模式 ─────────────────────────────────────────────────────────

    private async void OnMediaModePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e) || _media is null)
        {
            return;
        }

        e.Handled = true;
        if (!_media.HasSession)
        {
            StatusText.Text = "暂未检测到媒体会话";
            return;
        }

        StatusText.Text = "正在切换播放模式…";
        try
        {
            var message = await _media.CyclePlayModeAsync();
            StatusText.Text = message;
        }
        catch (Exception ex)
        {
            // async void 里的异常绝不能漏出去
            PluginLog.Warn("媒体：切换播放模式异常：" + ex.Message);
            StatusText.Text = "播放模式切换失败";
        }

        ApplyPlayModeVisual();
    }

    // ── 进度条拖拽 ─────────────────────────────────────────────────────────

    private void OnProgressPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e))
        {
            return;
        }

        e.Handled = true;
        _progressDragging = true;
        _seekPending = false;
        SetProgressDraggingVisual(true);
        e.Pointer.Capture(MediaProgressCanvas);
        PreviewProgress(e.GetPosition(MediaProgressCanvas).X);
    }

    private void OnProgressMoved(object? sender, PointerEventArgs e)
    {
        if (!_progressDragging)
        {
            return;
        }

        // 手指/鼠标拖出进度条也按夹紧后的比例继续预览
        PreviewProgress(e.GetPosition(MediaProgressCanvas).X);
        e.Handled = true;
    }

    private void OnProgressReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_progressDragging)
        {
            return;
        }

        // 主动释放捕获会同步触发 PointerCaptureLost：先打标记，别让那个回调把预览冲回旧进度
        _progressReleasing = true;
        try
        {
            e.Pointer.Capture(null);
        }
        finally
        {
            _progressReleasing = false;
        }

        e.Handled = true;

        var width = Math.Max(1, MediaProgressCanvas.Bounds.Width);
        var ratio = Math.Clamp(e.GetPosition(MediaProgressCanvas).X / width, 0, 1);
        UpdateProgressVisual(ratio);

        if (_media is null || _media.Duration <= TimeSpan.Zero)
        {
            _progressDragging = false;
            SetProgressDraggingVisual(false);
            StatusText.Text = "暂无进度可跳转";
            return;
        }

        var target = TimeSpan.FromTicks((long)(_media.Duration.Ticks * ratio));
        MediaPositionText.Text = FormatTime(target);

        _seekTarget = target;
        _seekAt = DateTime.UtcNow;
        _seekTargetPlaying = _media.IsPlaying;
        _ = CommitSeekAsync(target, ratio);
    }

    /// <summary>指针捕获丢失（弹窗抢走、窗口失活等）：放弃本次拖拽，恢复真实进度。</summary>
    private void OnProgressCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_progressDragging || _progressReleasing)
        {
            return;
        }

        _progressDragging = false;
        SetProgressDraggingVisual(false);
        var timeline = GetDisplayTimeline();
        UpdateProgressVisual(timeline.Ratio);
        MediaPositionText.Text = FormatTime(timeline.Position);
    }

    private async System.Threading.Tasks.Task CommitSeekAsync(TimeSpan target, double ratio)
    {
        var ok = false;
        try
        {
            if (_media is not null)
            {
                ok = await _media.SeekAsync(target);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体：拖拽跳转异常：" + ex.Message);
        }
        finally
        {
            _progressDragging = false;
            SetProgressDraggingVisual(false);

            if (ok)
            {
                // 关键（不回弹）：SMTC 时间轴要过一阵才追上（QQ 音乐好几秒），
                // 期间用 GetDisplayTimeline 的投影值顶着，别让进度条弹回原位。
                _seekPending = true;
                _seekTarget = target;
                _seekAt = DateTime.UtcNow;
                _seekTargetPlaying = _media?.IsPlaying == true;
                StatusText.Text = $"已跳到 {FormatTime(target)}";
            }
            else
            {
                _seekPending = false;
                StatusText.Text = "该播放器不支持拖拽跳转";
            }

            var timeline = GetDisplayTimeline();
            UpdateProgressVisual(timeline.Ratio);
            MediaPositionText.Text = FormatTime(timeline.Position);
            MediaDurationText.Text = FormatTime(timeline.Duration);
        }
    }

    /// <summary>拖拽中的视觉反馈：轨道描边加亮 + 滑块放大 2px。</summary>
    private void SetProgressDraggingVisual(bool dragging)
    {
        ProgressTrack.BorderBrush = dragging
            ? new SolidColorBrush(Alpha(_lastAccent, 0xD0))
            : Brushes.Transparent;
        var size = dragging ? 16 : 14;
        MediaProgressThumb.Width = size;
        MediaProgressThumb.Height = size;
    }

    private void PreviewProgress(double x)
    {
        var width = Math.Max(1, MediaProgressCanvas.Bounds.Width);
        var ratio = Math.Clamp(x / width, 0, 1);
        UpdateProgressVisual(ratio);

        if (_media is not null && _media.Duration > TimeSpan.Zero)
        {
            MediaPositionText.Text = FormatTime(TimeSpan.FromTicks((long)(_media.Duration.Ticks * ratio)));
        }
    }

    // ── 循环 / 歌词 / 启动音乐 ───────────────────────────────────────────────

    // 音量 +/- 按钮已在 v1.2.1 按反馈移除（交回系统键盘），服务层 VolumeUp/Down 保留但不接 UI。

    // 循环切换按钮已在 v1.2.2 按反馈移除（单曲循环用不到，省空间）；服务层 CycleRepeat 保留但不接 UI。

    private void OnMediaLyricsPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        StatusText.Text = MediaSessionService.TryActivateLyrics();
    }

    private void OnLaunchNeteasePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        StatusText.Text = MediaSessionService.LaunchMusicApp("netease");
    }

    private void OnLaunchQQPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsPrimaryPress(e)) return;
        e.Handled = true;
        StatusText.Text = MediaSessionService.LaunchMusicApp("qqmusic");
    }
}
