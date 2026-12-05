// ─── 全屏画布窗口 ─────────────────────────────────────────────────────────
// 输入穿透的开关就是这里的一行 ex-style 翻转：
//   非画笔模式 → WS_EX_TRANSPARENT（点击穿到下层 PPT / ClassIsland）
//   画笔模式   → 去掉 WS_EX_TRANSPARENT（自己接管）
// 窗口始终带 WS_EX_NOACTIVATE，所以画的时候也不会把课件窗口踢到后台。
//
// 橡皮交互（按需求）：
//   单击 = 点擦（命中即整条删除）
//   双击 = 进入「滑动清除」，之后划过的笔迹成片删除；再点一下退出滑动模式。

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class WhiteboardWindow : Window
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private bool _drawingMode;
    private bool _strokeActive;
    private bool _pointerCaptured;
    private Point _lastPoint;
    private double _lastTapTimeMs;
    private Point _lastTapPoint;

    public WhiteboardWindow()
    {
        InitializeComponent();
    }

    /// <summary>工具/颜色/粗细变化时由外部刷新提示条。</summary>
    public event Action? StateChanged;

    public InkCanvas Canvas => Surface;

    public bool IsDrawingMode => _drawingMode;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyWindowStyle(clickThrough: true);
        UpdateBanner();
    }

    /// <summary>切换「画布是否接管输入」。</summary>
    public void SetDrawingMode(bool drawing)
    {
        _drawingMode = drawing;
        ApplyWindowStyle(clickThrough: !drawing);
        UpdateBanner();

        if (!drawing)
        {
            _strokeActive = false;
            Surface.SetTool(InkTool.Pen);
        }

        PluginLog.Info($"白板：{(drawing ? "接管输入（画笔模式）" : "穿透输入（批注只读）")}");
    }

    public void UpdateBanner()
    {
        var tool = Surface.Tool switch
        {
            InkTool.Eraser => "橡皮（单击点擦，双击滑动清除）",
            InkTool.SlideEraser => "滑动清除：划过的笔迹会被删除",
            _ => "画笔",
        };

        ModeBanner.IsVisible = _drawingMode;
        ModeBannerText.Text = $"{tool} · 粗细 {DescribeLevel(Surface.WidthLevel)}";
        StateChanged?.Invoke();
    }

    private static string DescribeLevel(int level) => level switch
    {
        0 => "细",
        1 => "中",
        _ => "粗",
    };

    /// <summary>
    /// 翻转 WS_EX_TRANSPARENT。注意每次都要先读一遍当前 ex-style 再写，
    /// 否则会把 NOACTIVATE / TOOLWINDOW 一起抹掉。
    /// </summary>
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
            PluginLog.Info($"白板窗口样式已更新：clickThrough={clickThrough}（hwnd=0x{hwnd.ToInt64():X}）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("白板：切换穿透样式失败", ex);
        }
    }

    // ── 指针 ──────────────────────────────────────────────────────────────

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_drawingMode)
        {
            return;
        }

        var point = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed)
        {
            // 右键：快速回到画笔，避免卡在橡皮里出不来。
            Surface.SetTool(InkTool.Pen);
            UpdateBanner();
            e.Handled = true;
            return;
        }

        var now = _clock.Elapsed.TotalMilliseconds;
        var tool = Surface.Tool;

        if (tool is InkTool.Eraser or InkTool.SlideEraser)
        {
            var isDoubleTap = now - _lastTapTimeMs < 450
                              && Math.Abs(point.X - _lastTapPoint.X) < 12
                              && Math.Abs(point.Y - _lastTapPoint.Y) < 12;

            if (isDoubleTap)
            {
                Surface.SetTool(tool == InkTool.SlideEraser ? InkTool.Eraser : InkTool.SlideEraser);
                _lastTapTimeMs = 0;
                UpdateBanner();
                e.Handled = true;
                return;
            }

            _lastTapTimeMs = now;
            _lastTapPoint = point;

            if (tool == InkTool.SlideEraser)
            {
                _lastPoint = point;
                _strokeActive = true;
                e.Pointer.Capture(this);
                _pointerCaptured = true;
                Surface.EraseAt(point);
            }
            else
            {
                Surface.EraseAt(point);
            }

            e.Handled = true;
            return;
        }

        // 画笔
        _strokeActive = true;
        _lastPoint = point;
        e.Pointer.Capture(this);
        _pointerCaptured = true;

        var pressure = props.Pressure > 0 ? props.Pressure : 0.5;
        Surface.BeginStroke(point, pressure, now);
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_drawingMode)
        {
            return;
        }

        var point = e.GetPosition(this);
        var now = _clock.Elapsed.TotalMilliseconds;

        if (!_strokeActive)
        {
            Surface.UpdateCursor(point, visible: true);
            return;
        }

        if (Surface.Tool == InkTool.SlideEraser)
        {
            var moved = Math.Abs(point.X - _lastPoint.X) + Math.Abs(point.Y - _lastPoint.Y);
            if (moved > 0.01)
            {
                Surface.EraseAlong(_lastPoint, point);
                _lastPoint = point;
            }

            e.Handled = true;
            return;
        }

        var pressure = e.GetCurrentPoint(this).Properties.Pressure;
        Surface.ExtendStroke(point, pressure > 0 ? pressure : 0.5, now);
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_strokeActive)
        {
            return;
        }

        _strokeActive = false;

        if (Surface.Tool != InkTool.SlideEraser)
        {
            Surface.EndStroke();
        }

        if (_pointerCaptured)
        {
            e.Pointer.Capture(null);
            _pointerCaptured = false;
        }

        e.Handled = true;
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pointerCaptured = false;
        if (_strokeActive)
        {
            _strokeActive = false;
            Surface.EndStroke();
        }
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        Surface.UpdateCursor(default, visible: false);
    }
}
