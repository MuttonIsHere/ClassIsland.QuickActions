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
        PalettePopup.PlacementTarget = ChipCustom;

        // 关键：强制接管（含已被标记 Handled 的事件），一体机触摸屏上必须这么写。
        AddHandler(PointerPressedEvent, OnSurfacePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnSurfacePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnSurfacePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnSurfaceCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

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
            _ => null,
        };

        if (control is null || control.Bounds.Width <= 0)
        {
            return null;
        }

        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), this);
    }

    /// <summary>自检用：把画笔模式下的窗口样式读出来（确认穿透标志已恢复）。</summary>
    public bool IsClickThroughNow()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null)
        {
            return false;
        }

        var style = NativeMethods.GetExtendedStyle(handle.Handle);
        return (style & NativeMethods.WS_EX_TRANSPARENT) != 0;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SetDrawingMode(false);
    }

    protected override void OnClosed(EventArgs e)
    {
        _keyHook.Uninstall();
        base.OnClosed(e);
    }

    /// <summary>切换「画布是否接管输入」。</summary>
    public void SetDrawingMode(bool drawing)
    {
        _drawingMode = drawing;

        // 只在画笔模式挂键盘观察钩子：只吞 Esc / Ctrl+Z / Ctrl+Y，其余全部放行。
        if (drawing)
        {
            if (!_keyHook.IsInstalled)
            {
                _keyHook.Install();
            }
        }
        else
        {
            _keyHook.Uninstall();
            _strokeActive = false;
            Surface.SetTool(InkTool.Pen);
        }

        ApplyWindowStyle(clickThrough: !drawing);
        ApplyVisualState();

        PluginLog.Info($"白板：{(drawing ? "接管输入（画笔模式）" : "穿透输入（批注只读）")}");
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

    private void ApplyWindowStyle(bool clickThrough)
    {
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle is null)
            {
                PluginLog.Warn("白板：拿不到 HWND，穿透切换失败");
                return;
            }

            var hwnd = handle.Handle;
            var style = NativeMethods.GetExtendedStyle(hwnd);
            style |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;

            if (clickThrough)
            {
                style |= NativeMethods.WS_EX_TRANSPARENT;
            }
            else
            {
                style &= ~NativeMethods.WS_EX_TRANSPARENT;
            }

            NativeMethods.SetExtendedStyle(hwnd, style);
        }
        catch (Exception ex)
        {
            PluginLog.Error("白板：切换穿透样式失败", ex);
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
                InkTool.Eraser => "橡皮 · 单击点擦，双击滑动清除",
                InkTool.SlideEraser => "滑动清除 · 划过的笔迹会被删除",
                InkTool.Line => "直线 · 按住 Shift 吸附 45°",
                InkTool.Rectangle => "矩形 · 按住 Shift 变正方形",
                InkTool.Ellipse => "椭圆 · 按住 Shift 变正圆",
                _ => "画笔 · 连按两次 Esc 退出",
            },
        };

        var selected = new SolidColorBrush(Color.Parse("#2A5D9BD6"));
        var normal = new SolidColorBrush(Color.Parse("#12FFFFFF"));

        WidthThin.Background = _widthLevel == 0 ? selected : normal;
        WidthMedium.Background = _widthLevel == 1 ? selected : normal;
        WidthThick.Background = _widthLevel == 2 ? selected : normal;

        var styleSelected = new SolidColorBrush(Color.Parse("#2AB79CFF"));
        StyleNormal.Background = _style == InkStyle.Normal ? styleSelected : normal;
        StyleHighlighter.Background = _style == InkStyle.Highlighter ? styleSelected : normal;
        StyleChalk.Background = _style == InkStyle.Chalk ? styleSelected : normal;

        var toolSelected = new SolidColorBrush(Color.Parse("#2AF0A83C"));
        EraserButton.Background = Surface.Tool is InkTool.Eraser or InkTool.SlideEraser ? toolSelected : normal;

        ShapeLine.Background = Surface.Tool == InkTool.Line ? selected : normal;
        ShapeRectangle.Background = Surface.Tool == InkTool.Rectangle ? selected : normal;
        ShapeEllipse.Background = Surface.Tool == InkTool.Ellipse ? selected : normal;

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
                              && Math.Abs(point.X - _lastTapPoint.X) < 14
                              && Math.Abs(point.Y - _lastTapPoint.Y) < 14;

            if (isDoubleTap)
            {
                Surface.SetTool(tool == InkTool.SlideEraser ? InkTool.Eraser : InkTool.SlideEraser);
                _lastTapMs = 0;
                ApplyVisualState();
                e.Handled = true;
                return;
            }

            _lastTapMs = now;
            _lastTapPoint = point;

            if (tool == InkTool.SlideEraser)
            {
                _lastPoint = point;
                _strokeActive = true;
                e.Pointer.Capture(Surface);
                _pointerCaptured = true;
                Surface.EraseAt(point);
            }
            else
            {
                Surface.EraseAt(point);
            }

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

        if (tool == InkTool.SlideEraser)
        {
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

        if (Surface.Tool == InkTool.SlideEraser)
        {
            // 滑动擦除没有"落笔"要提交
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
        else if (Surface.Tool != InkTool.SlideEraser)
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
            if (ReferenceEquals(node, Toolbar) || ReferenceEquals(node, ToolbarMini) || ReferenceEquals(node, CornerExit))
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
        PalettePopup.IsOpen = true;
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
            PalettePopup.IsOpen = false;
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

                PalettePopup.IsOpen = false;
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

        // 再点一次同一个图形按钮 → 回到画笔（避免卡在图形模式）
        SetTool(Surface.Tool == tool ? InkTool.Pen : tool);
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
        Surface.SetTool(Surface.Tool is InkTool.Eraser or InkTool.SlideEraser ? InkTool.Pen : InkTool.Eraser);
        ApplyVisualState();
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
