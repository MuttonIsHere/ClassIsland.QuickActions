// ─── 全屏画布窗口（v0.3.1 重构）───────────────────────────────────────────
//
// 事故复盘（v0.3.0「画笔模式把鼠标卡死」）：
//   画布是一个全屏置顶窗口，工具栏是**另一个**窗口。两个窗口都是 Topmost，谁在上层
//   只取决于显示顺序与 SetWindowPos 时机。一旦工具栏被画布压住（或 SizeToContent 算成 0 尺寸），
//   屏幕上就没有任何可点的退出通道，键盘也没有后门（当时根本没做 Esc），只能强杀进程。
//
// 现在的结构：
//   · 工具栏与画布在**同一个窗口**里，工具栏是 Grid 里画布之上的兄弟控件 → 不存在跨窗口 z-order；
//   · 画布铺满整窗（工具栏下面也是画布），工具栏可折叠成 46×46 小图标；
//   · 双 Esc（全局观察钩子，不需要窗口焦点）+ 右下角红叉，两条独立后门，任何状态都能退。
//
// 事件路由：
//   · 画布用 AddHandler(..., handledEventsToo: true) 强制接管指针事件 —— 触摸屏上某些
//     中间层会把事件标记 Handled，用普通订阅会漏事件；
//   · 工具栏不是画布的父子链上节点，所以工具栏上的点击**不可能**被画布吞掉。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class WhiteboardWindow : Window
{
    private const int VkEscape = 0x1B;
    private const int VkZ = 0x5A;
    private const int VkY = 0x59;
    private const double DoubleEscWindowMs = 700;

    private static readonly string[] ExtraColors =
    {
        "#BF5AF2", "#FF9F0A", "#64D2FF", "#FF375F", "#A2845E", "#5E5CE6",
        "#00C7BE", "#FF6482", "#8E8E93", "#D4A017", "#2E7D32", "#002147",
    };

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly KeyboardBlockerHook _keyHook = new();
    private readonly Dictionary<string, Border> _chips = new();

    private bool _drawingMode;
    private bool _strokeActive;
    private bool _pointerCaptured;
    private Point _lastPoint;
    private double _lastTapMs;
    private Point _lastTapPoint;
    private double _lastEscMs;
    private bool _toolbarCollapsed;

    private Color _color = Color.Parse("#FF3B30");
    private int _widthLevel = 1;
    private InkStyle _style = InkStyle.Normal;

    public WhiteboardWindow()
    {
        InitializeComponent();

        _chips["#FF3B30"] = ChipRed;
        _chips["#0A84FF"] = ChipBlue;
        _chips["#1C1C1E"] = ChipBlack;
        _chips["#30D158"] = ChipGreen;
        _chips["#FFD60A"] = ChipYellow;

        BuildPalette();

        // 关键修复：把指针接管从「整个窗口」收窄到「画布控件自身」。
        // 之前挂在 Window 上，Tunnel 阶段会先于工具栏按钮处理事件，一旦
        // IsInsideToolbar 误判，就会把调色板点击当成落笔吞掉（颜色调不了）。
        // 现在挂在 Surface 上，工具栏/调色板是它的兄弟节点，点击根本不会
        // 进入画布的事件链，从根上杜绝事件吞噬。handledEventsToo 保留给触摸屏。
        Surface.AddHandler(PointerPressedEvent, OnSurfacePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Surface.AddHandler(PointerMovedEvent, OnSurfacePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        Surface.AddHandler(PointerReleasedEvent, OnSurfacePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        Surface.AddHandler(PointerCaptureLostEvent, OnSurfaceCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

        _keyHook.ShouldSwallow = OnKeyStroke;

        ApplyVisualState();
        SelectColor(_color, silent: true);
    }

    /// <summary>请求退出画笔模式（双 Esc / 红叉 / 退出按钮都走这里）。</summary>
    public event Action? ExitRequested;

    public InkCanvas Canvas => Surface;

    public bool IsDrawingMode => _drawingMode;

    public bool IsToolbarCollapsed => _toolbarCollapsed;

    public InkStyle CurrentStyle => _style;

    /// <summary>自检用：取工具栏某个控件的中心点（窗口内 DIP 坐标）。</summary>
    public Point? GetToolbarAnchorPoint(string id)
    {
        Control? control = id switch
        {
            "undo" => UndoButton,
            "redo" => RedoButton,
            "eraser" => EraserButton,
            "clear" => ClearButton,
            "exit" => ExitButton,
            "collapse" => CollapseButton,
            "chalk" => StyleChalk,
            "highlighter" => StyleHighlighter,
            "color-red" => ChipRed,
            "color-blue" => ChipBlue,
            "color-green" => ChipGreen,
            "color-yellow" => ChipYellow,
            "color-black" => ChipBlack,
            "color-custom" => ChipCustom,
            _ => null,
        };

        if (control is null || control.Bounds.Width <= 0)
        {
            return null;
        }

        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), this);
    }

    /// <summary>自检用：画布窗口当前是否隐藏（非画笔模式下必须为 True，杜绝幽灵画布）。</summary>
    public bool IsCanvasHidden() => !IsVisible;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyNoActivateStyle();
        // 关键：这里绝不动 _drawingMode。SetDrawingMode(true) 先设 _drawingMode=true 再 Show()，
        // 而 Show() 会同步触发 OnOpened —— 若在这里重置 _drawingMode=false，就会把 true 覆盖掉，
        // 导致工具栏不显示、指针/键盘事件全被 `!_drawingMode` 挡掉（自检全红的根因）。
        // _drawingMode 的唯一主人是 SetDrawingMode；隐藏交给 SetDrawingMode(false) 的 finally + 秒级守卫。
    }

    protected override void OnClosed(EventArgs e)
    {
        _keyHook.Uninstall();
        base.OnClosed(e);
    }

    /// <summary>切换「画笔模式」。</summary>
    public void SetDrawingMode(bool drawing)
    {
        _drawingMode = drawing;

        if (drawing)
        {
            // 画笔模式：先显示窗口，再挂键盘观察钩子（只吞 Esc / Ctrl+Z / Ctrl+Y，其余放行）。
            Show();
            if (!_keyHook.IsInstalled)
            {
                _keyHook.Install();
            }
        }
        else
        {
            // 退出画笔：try-finally 保证无论中间是否抛异常，最终都强制隐藏画布并清空笔画，
            // 彻底消除「幽灵画布」。绝不依赖 WS_EX_TRANSPARENT —— 它只影响绘制顺序，拦不住鼠标。
            try
            {
                _keyHook.Uninstall();
                _strokeActive = false;
                _pointerCaptured = false;
                _style = InkStyle.Normal;      // 同步笔型，避免粉笔/荧光笔状态残留
                Surface.SetTool(InkTool.Pen);
                Surface.Reset();
            }
            finally
            {
                Hide();
            }
        }

        ApplyVisualState();

        PluginLog.Info($"白板：{(drawing ? "接管输入（画笔模式）" : "隐藏画布（画笔已退出，笔画已清空）")}");
    }

    public void SetTool(InkTool tool)
    {
        Surface.SetTool(tool);
        ApplyVisualState();
    }

    public void SetStyle(InkStyle style)
    {
        _style = style;
        Surface.SetStyle(style);
        ApplyVisualState();
    }

    public void SetWidthLevel(int level)
    {
        _widthLevel = Math.Clamp(level, 0, 2);
        Surface.SetWidthLevel(_widthLevel);
        ApplyVisualState();
    }

    public void SetColor(Color color)
    {
        _color = color;
        Surface.SetColor(color);
        SelectColor(color, silent: true);
        ApplyVisualState();
    }

    // ── 窗口样式 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 只做「永不激活 + 不进 Alt+Tab」。不做穿透 —— 穿透的可靠手段是 Hide()，
    /// 因为 WS_EX_TRANSPARENT 只影响绘制顺序、拦不住鼠标，是「幽灵画布」的元凶。
    /// </summary>
    private void ApplyNoActivateStyle()
    {
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle is null)
            {
                PluginLog.Warn("白板：拿不到 HWND，NOACTIVATE 未应用");
                return;
            }

            var hwnd = handle.Handle;
            var style = NativeMethods.GetExtendedStyle(hwnd);
            style |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetExtendedStyle(hwnd, style);
        }
        catch (Exception ex)
        {
            PluginLog.Error("白板：应用 NOACTIVATE 失败", ex);
        }
    }

    private void ApplyVisualState()
    {
        var inPen = _drawingMode;

        Toolbar.IsVisible = inPen && !_toolbarCollapsed;
        ToolbarMini.IsVisible = inPen && _toolbarCollapsed;
        CornerExit.IsVisible = inPen;
        ModeBanner.IsVisible = inPen;

        ModeBannerText.Text = _style switch
        {
            InkStyle.Highlighter => "荧光笔 · 半透明加粗",
            InkStyle.Chalk => "粉笔 · 纯白",
            _ => Surface.Tool switch
            {
                InkTool.Eraser => "橡皮 · 按住拖动擦除（20px 圆），双击切换滑动清除",
                InkTool.SlideEraser => "滑动清除 · 按住拖动，划过的笔迹删除",
                InkTool.Line => "直线 · 按住 Shift 吸附 45°",
                InkTool.Rectangle => "矩形 · 按住 Shift 变正方形",
                InkTool.Ellipse => "椭圆 · 按住 Shift 变正圆",
                _ => "画笔 · 连按两次 Esc 退出",
            },
        };

        // v2.2.0 工具栏选中反馈（老板反馈「选了粗笔没有任何视觉响应」）：
        // 旧版只换了一个 alpha=0x2A 的极淡底色，几乎看不出来。
        // 现在：选中 = 明显高亮底色 + 2px 强调描边 + 外圈光晕；未选中恢复默认细边。
        var normal = new SolidColorBrush(Color.Parse("#12FFFFFF"));
        var ghostBorder = new SolidColorBrush(Color.Parse("#1FFFFFFF"));

        void Mark(Border button, bool on, Color fill, Color border)
        {
            button.Background = on ? new SolidColorBrush(fill) : normal;
            button.BorderBrush = on ? new SolidColorBrush(border) : ghostBorder;
            button.BorderThickness = on ? new Thickness(2) : new Thickness(1);
            button.BoxShadow = on ? BoxShadows.Parse($"0 0 10 0 #{Color.FromArgb(120, border.R, border.G, border.B).ToString()[3..]}") : default;
        }

        // 粗细：青色高亮
        Mark(WidthThin, _widthLevel == 0, Color.Parse("#4D6EDCFF"), Color.Parse("#FF9BE7FF"));
        Mark(WidthMedium, _widthLevel == 1, Color.Parse("#4D6EDCFF"), Color.Parse("#FF9BE7FF"));
        Mark(WidthThick, _widthLevel == 2, Color.Parse("#4D6EDCFF"), Color.Parse("#FF9BE7FF"));

        // 笔型：紫色高亮
        Mark(StyleNormal, _style == InkStyle.Normal, Color.Parse("#4DB79CFF"), Color.Parse("#FFD3BCFF"));
        Mark(StyleHighlighter, _style == InkStyle.Highlighter, Color.Parse("#4DB79CFF"), Color.Parse("#FFD3BCFF"));
        Mark(StyleChalk, _style == InkStyle.Chalk, Color.Parse("#4DB79CFF"), Color.Parse("#FFD3BCFF"));

        // 橡皮：琥珀色高亮；几何图形：天蓝高亮
        Mark(EraserButton, Surface.Tool is InkTool.Eraser or InkTool.SlideEraser,
            Color.Parse("#4DF0A83C"), Color.Parse("#FFFFC46B"));
        Mark(ShapeLine, Surface.Tool == InkTool.Line, Color.Parse("#4D3D9BEA"), Color.Parse("#FF8FD0FF"));
        Mark(ShapeRectangle, Surface.Tool == InkTool.Rectangle, Color.Parse("#4D3D9BEA"), Color.Parse("#FF8FD0FF"));
        Mark(ShapeEllipse, Surface.Tool == InkTool.Ellipse, Color.Parse("#4D3D9BEA"), Color.Parse("#FF8FD0FF"));

        UndoButton.Opacity = Surface.CanUndo ? 1.0 : 0.4;
        RedoButton.Opacity = Surface.CanRedo ? 1.0 : 0.4;
    }

    // ── 键盘（观察钩子）────────────────────────────────────────────────────

    private bool OnKeyStroke(KeyStroke stroke)
    {
        if (!_drawingMode || !stroke.IsDown)
        {
            return false;
        }

        // 双 Esc 退出。吞掉 Esc，避免同时把 PPT 的放映也退掉。
        if (stroke.VirtualKey == VkEscape)
        {
            var now = _clock.Elapsed.TotalMilliseconds;
            if (now - _lastEscMs <= DoubleEscWindowMs)
            {
                _lastEscMs = 0;
                PluginLog.Info("白板：检测到双 Esc，退出画笔模式");
                ExitRequested?.Invoke();
            }
            else
            {
                _lastEscMs = now;
                ModeBannerText.Text = "再按一次 Esc 退出画笔";
            }

            return true;
        }

        // Ctrl+Z / Ctrl+Y：吞掉，避免同时撤销到 PPT 里去。
        if (stroke.Modifiers == ChordModifiers.Control)
        {
            if (stroke.VirtualKey == VkZ)
            {
                if (Surface.Undo())
                {
                    ApplyVisualState();
                }

                return true;
            }

            if (stroke.VirtualKey == VkY)
            {
                if (Surface.Redo())
                {
                    ApplyVisualState();
                }

                return true;
            }
        }

        return false;
    }

    // ── 指针 ──────────────────────────────────────────────────────────────

    private void OnSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_drawingMode)
        {
            return;
        }

        // 双保险：工具栏虽然不在画布的父子链上，这里仍再挡一次。
        if (e.Source is Control source && IsInsideToolbar(source))
        {
            return;
        }

        var point = e.GetPosition(Surface);
        var props = e.GetCurrentPoint(Surface).Properties;

        if (props.IsRightButtonPressed)
        {
            SetTool(InkTool.Pen);
            SetStyle(InkStyle.Normal);
            e.Handled = true;
            return;
        }

        var now = _clock.Elapsed.TotalMilliseconds;
        var tool = Surface.Tool;

        if (tool is InkTool.Eraser or InkTool.SlideEraser)
        {
            var isDoubleTap = now - _lastTapMs < 450
                              && Math.Abs(point.X - _lastTapPoint.X) < 18
                              && Math.Abs(point.Y - _lastTapPoint.Y) < 18;

            if (isDoubleTap)
            {
                // 双击切换「普通橡皮 ↔ 滑动清除」。
                var next = tool == InkTool.SlideEraser ? InkTool.Eraser : InkTool.SlideEraser;
                Surface.SetTool(next);
                _lastTapMs = 0;
                ApplyVisualState();

                // 关键修复：切换后立刻进入拖动擦除状态（设 _strokeActive + 捕获指针）。
                // 旧代码这里直接 return，_strokeActive 仍是 false —— 第二下按住一划，
                // PointerMoved 里 `if (!_strokeActive) return` 把滑动整个挡掉，
                // 这就是「双击进滑动模式后怎么划都擦不掉」的根因。
                _lastPoint = point;
                _strokeActive = true;
                e.Pointer.Capture(Surface);
                _pointerCaptured = true;

                e.Handled = true;
                return;
            }

            _lastTapMs = now;
            _lastTapPoint = point;

            // 按下即擦除当前点（24px 圆），并进入拖动连续擦除。
            _lastPoint = point;
            _strokeActive = true;
            e.Pointer.Capture(Surface);
            _pointerCaptured = true;
            Surface.EraseAt(point);

            ApplyVisualState();
            e.Handled = true;
            return;
        }

        _strokeActive = true;
        _lastPoint = point;
        e.Pointer.Capture(Surface);
        _pointerCaptured = true;

        if (tool is InkTool.Line or InkTool.Rectangle or InkTool.Ellipse)
        {
            Surface.BeginShape(point);
            e.Handled = true;
            return;
        }

        var pressure = props.Pressure > 0 ? props.Pressure : 0.5;
        Surface.BeginStroke(point, pressure, now);
        e.Handled = true;
    }

    private void OnSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_drawingMode)
        {
            return;
        }

        var point = e.GetPosition(Surface);
        var now = _clock.Elapsed.TotalMilliseconds;

        if (!_strokeActive)
        {
            Surface.UpdateCursor(point, visible: true);
            return;
        }

        var tool = Surface.Tool;

        if (tool is InkTool.Eraser or InkTool.SlideEraser)
        {
            Surface.UpdateCursor(point, visible: true);

            if (Math.Abs(point.X - _lastPoint.X) + Math.Abs(point.Y - _lastPoint.Y) > 0.01)
            {
                Surface.EraseAlong(_lastPoint, point);
                _lastPoint = point;
                ApplyVisualState();
            }

            e.Handled = true;
            return;
        }

        if (tool is InkTool.Line or InkTool.Rectangle or InkTool.Ellipse)
        {
            // Shift 用钩子维护的修饰键状态判断（不依赖 GetAsyncKeyState）。
            var shift = _keyHook.CurrentModifiers.HasFlag(ChordModifiers.Shift);
            Surface.UpdateShape(point, shift);
            e.Handled = true;
            return;
        }

        var pressure = e.GetCurrentPoint(Surface).Properties.Pressure;
        Surface.ExtendStroke(point, pressure > 0 ? pressure : 0.5, now);
        e.Handled = true;
    }

    private void OnSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_strokeActive)
        {
            return;
        }

        _strokeActive = false;

        if (Surface.Tool is InkTool.Eraser or InkTool.SlideEraser)
        {
            // 橡皮擦没有「落笔」要提交，拖动擦除已在 PointerMoved 里实时完成。
        }
        else if (Surface.Tool is InkTool.Line or InkTool.Rectangle or InkTool.Ellipse)
        {
            Surface.CommitShape();
        }
        else
        {
            Surface.EndStroke();
        }

        if (_pointerCaptured)
        {
            e.Pointer.Capture(null);
            _pointerCaptured = false;
        }

        ApplyVisualState();
        e.Handled = true;
    }

    private void OnSurfaceCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pointerCaptured = false;
        if (!_strokeActive)
        {
            return;
        }

        _strokeActive = false;

        if (Surface.Tool is InkTool.Line or InkTool.Rectangle or InkTool.Ellipse)
        {
            Surface.CommitShape();
        }
        else if (Surface.Tool is not InkTool.Eraser and not InkTool.SlideEraser)
        {
            Surface.EndStroke();
        }

        ApplyVisualState();
    }

    /// <summary>事件源是否在工具栏内（双保险：正常点击根本不会走到画布处理器）。</summary>
    private bool IsInsideToolbar(Control source)
    {
        Control? node = source;
        while (node is not null)
        {
            if (ReferenceEquals(node, Toolbar) || ReferenceEquals(node, ToolbarMini)
                || ReferenceEquals(node, CornerExit) || ReferenceEquals(node, PalettePanel))
            {
                return true;
            }

            node = node.Parent as Control;
        }

        return false;
    }

    // ── 工具栏事件 ────────────────────────────────────────────────────────

    private void OnColorPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border { Tag: string hex } || !Color.TryParse(hex, out var color))
        {
            return;
        }

        SetColor(color);
        PluginLog.Info($"白板颜色 → {hex}");
    }

    private void SelectColor(Color color, bool silent = false)
    {
        foreach (var (hex, chip) in _chips)
        {
            var isSelected = Color.TryParse(hex, out var chipColor) && chipColor == color;
            chip.BorderBrush = isSelected
                ? new SolidColorBrush(Color.Parse("#F2F7FD"))
                : Brushes.Transparent;
        }

        if (!silent)
        {
            ApplyVisualState();
        }
    }

    private void OnCustomColorPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        PalettePanel.IsVisible = !PalettePanel.IsVisible;
    }

    private void OnApplyHexPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var text = (HexBox.Text ?? string.Empty).Trim();
        if (!text.StartsWith('#'))
        {
            text = "#" + text;
        }

        if (Color.TryParse(text, out var color))
        {
            SetColor(color);
            PalettePanel.IsVisible = false;
            return;
        }

        HexBox.Watermark = "格式不对，例：#E91E63";
    }

    private void BuildPalette()
    {
        foreach (var hex in ExtraColors)
        {
            var swatch = new Border
            {
                Width = 36,
                Height = 24,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.Parse(hex)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#33FFFFFF")),
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = hex,
            };

            swatch.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                if (Color.TryParse(hex, out var color))
                {
                    SetColor(color);
                }

                PalettePanel.IsVisible = false;
            };

            PaletteHost.Children.Add(swatch);
        }
    }

    private void OnStylePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border { Tag: string tag })
        {
            return;
        }

        // 互斥状态机：点笔型 = 强制切回「画笔」+ 对应笔型。
        // 之前只改 _style、不动 Tool，若当前卡在橡皮/图形上就会「点了荧光笔还是橡皮」。
        SetTool(InkTool.Pen);
        SetStyle(tag switch
        {
            "highlighter" => InkStyle.Highlighter,
            "chalk" => InkStyle.Chalk,
            _ => InkStyle.Normal,
        });
        PluginLog.Info($"白板笔型 → {tag}");
    }

    private void OnWidthPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is Border { Tag: string tag } && int.TryParse(tag, out var level))
        {
            SetWidthLevel(level);
        }
    }

    private void OnShapePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border { Tag: string tag })
        {
            return;
        }

        var tool = tag switch
        {
            "rect" => InkTool.Rectangle,
            "ellipse" => InkTool.Ellipse,
            _ => InkTool.Line,
        };

        // 互斥状态机：点哪个图形就切哪个（不再 toggle）。切图形时把笔型拉回普通，
        // 免得「粉笔 + 矩形」这种组合让描边颜色看着奇怪；想回画笔点普通笔/荧光笔/粉笔即可。
        SetTool(tool);
        SetStyle(InkStyle.Normal);
    }

    private void OnUndoPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Surface.Undo();
        ApplyVisualState();
    }

    private void OnRedoPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Surface.Redo();
        ApplyVisualState();
    }

    private void OnEraserPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        // 互斥状态机：点橡皮就是橡皮（画布内双击仍可切「滑动清除」），不再 toggle 回画笔。
        SetTool(InkTool.Eraser);
        SetStyle(InkStyle.Normal);
    }

    private void OnClearPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Surface.Clear();
        ApplyVisualState();
    }

    private void OnCollapsePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _toolbarCollapsed = true;
        ApplyVisualState();
        PluginLog.Info("白板：工具栏已折叠");
    }

    private void OnExpandPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _toolbarCollapsed = false;
        ApplyVisualState();
    }

    private void OnExitPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        PluginLog.Info("白板：点击退出按钮");
        ExitRequested?.Invoke();
    }
}
