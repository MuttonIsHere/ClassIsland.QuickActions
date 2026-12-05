// ─── 聚光灯窗口（模块「教学神器」之一）──────────────────────────────────────
//
// v1.2.0 重构：从「窗口接管全部鼠标」改成「真穿透 + 可点退出」。
//   · WM_NCHITTEST：整窗返回 HTTRANSPARENT（鼠标直接落到下层 PPT），
//     只有右下角退出按钮区域返回 HTCLIENT（可点）—— 单窗口解决，
//     彻底避开「两个 Topmost 窗口抢 z-order」的老坑；
//   · 穿透后窗口收不到 PointerMoved，改用 50ms 轮询 GetCursorPos 驱动高亮圆；
//   · 双 Esc 仍是键盘后门（全局观察钩子），右下角退出按钮是一体机没键盘时的物理后门。

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class SpotlightWindow : Window
{
    private const int VkEscape = 0x1B;
    private const double DoubleEscWindowMs = 700;
    private const double DefaultHighlightRadius = 180;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr HTCLIENT = new(1);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly KeyboardBlockerHook _keyHook = new();
    private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Win32Properties.CustomWndProcHookCallback _wndProcHook;

    private double _lastEscMs;
    private readonly double _radius = DefaultHighlightRadius;
    private bool _hookAttached;

    public SpotlightWindow()
    {
        InitializeComponent();
        _keyHook.ShouldSwallow = OnKeyStroke;
        _wndProcHook = OnWndProc;
        _cursorTimer.Tick += (_, _) => FollowCursor();
    }

    /// <summary>请求退出聚光灯（退出按钮 / 双 Esc 都走这里）。</summary>
    public event Action? ExitRequested;

    /// <summary>高亮圆当前中心（DIP，自检/诊断用）。</summary>
    public Point HighlightCenter => Overlay.Center;

    /// <summary>挂键盘钩子。Show 之后调用。</summary>
    public void ActivateSpotlight()
    {
        if (!_keyHook.IsInstalled)
        {
            _keyHook.Install();
        }

        PluginLog.Info("聚光灯：已激活（遮罩穿透 + 右下角退出按钮 + 双 Esc）");
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 初始高亮圆放屏幕中心（DIP），随后由游标轮询跟随。
        Overlay.SetHighlight(new Point(ClientSize.Width / 2, ClientSize.Height / 2), _radius);

        try
        {
            Win32Properties.AddWndProcHookCallback(this, _wndProcHook);
            _hookAttached = true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("聚光灯：挂 WndProc 钩子失败（穿透可能失效）", ex);
        }

        _cursorTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _cursorTimer.Stop();
            if (_hookAttached)
            {
                Win32Properties.RemoveWndProcHookCallback(this, _wndProcHook);
                _hookAttached = false;
            }
        }
        catch
        {
            // 关闭期清理失败可忽略。
        }

        _keyHook.Uninstall();
        base.OnClosed(e);
    }

    // ── WM_NCHITTEST：整窗穿透，只有退出按钮可点 ─────────────────────────────

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_NCHITTEST)
        {
            return IntPtr.Zero;
        }

        try
        {
            var lp = lParam.ToInt64();
            var screenX = (short)(lp & 0xFFFF);
            var screenY = (short)((lp >> 16) & 0xFFFF);

            var scaling = RenderScaling <= 0 ? 1.0 : RenderScaling;
            var dip = new Point((screenX - Position.X) / scaling, (screenY - Position.Y) / scaling);

            handled = true;
            return GetExitButtonRectDip().Contains(dip) ? HTCLIENT : HTTRANSPARENT;
        }
        catch
        {
            handled = true;
            return HTTRANSPARENT;
        }
    }

    private Rect GetExitButtonRectDip()
    {
        var topLeft = ExitButton.TranslatePoint(new Point(0, 0), this);
        if (topLeft is null || ExitButton.Bounds.Width <= 0)
        {
            return new Rect();
        }

        return new Rect(topLeft.Value, ExitButton.Bounds.Size);
    }

    // ── 高亮圆跟随（穿透后收不到 PointerMoved，靠轮询）─────────────────────

    private void FollowCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var pt))
            {
                return;
            }

            var scaling = RenderScaling <= 0 ? 1.0 : RenderScaling;
            var dip = new Point((pt.X - Position.X) / scaling, (pt.Y - Position.Y) / scaling);
            Overlay.SetHighlight(dip, _radius);
        }
        catch
        {
            // 轮询失败忽略。
        }
    }

    private void OnExitPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        PluginLog.Info("聚光灯：点击退出按钮");
        ExitRequested?.Invoke();
    }

    // ── 键盘：双 Esc 退出（全局观察钩子，不依赖窗口焦点）────────────────────

    private bool OnKeyStroke(KeyStroke stroke)
    {
        if (stroke.VirtualKey != VkEscape || !stroke.IsDown)
        {
            return false;
        }

        // 吞掉 Esc，避免同时把 PPT 的放映退掉；双 Esc 退出聚光灯。
        var now = _clock.Elapsed.TotalMilliseconds;
        if (now - _lastEscMs <= DoubleEscWindowMs)
        {
            _lastEscMs = 0;
            PluginLog.Info("聚光灯：检测到双 Esc，退出");
            Dispatcher.UIThread.Post(() => ExitRequested?.Invoke());
        }
        else
        {
            _lastEscMs = now;
            Dispatcher.UIThread.Post(() => HintText.Text = "再按一次 Esc 退出");
        }

        return true;
    }
}
