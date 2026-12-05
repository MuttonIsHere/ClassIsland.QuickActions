// ─── 聚光灯窗口（模块「教学神器」之一）──────────────────────────────────────
//
// 全屏半透明遮罩 + 鼠标周围一个羽化圆形透明区，讲题时聚焦重点。
// 交互：
//   · 移动鼠标 / 手指 → 高亮圆跟随；
//   · 双 Esc 退出（全局键盘观察钩子，不依赖窗口焦点；吞掉 Esc 避免同时把 PPT 放映退掉）。
// 不抢焦点：窗口不激活（ShowActivated=False + 全屏置顶），但聚光灯期间会接管鼠标（跟随高亮圆）。

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class SpotlightWindow : Window
{
    private const int VkEscape = 0x1B;
    private const double DoubleEscWindowMs = 700;
    private const double HighlightRadius = 180;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly KeyboardBlockerHook _keyHook = new();
    private double _lastEscMs;

    public SpotlightWindow()
    {
        InitializeComponent();
        _keyHook.ShouldSwallow = OnKeyStroke;
    }

    /// <summary>请求退出聚光灯（双 Esc 走这里）。</summary>
    public event Action? ExitRequested;

    /// <summary>高亮圆当前中心（DIP，自检/诊断用）。</summary>
    public Avalonia.Point HighlightCenter => Overlay.Center;

    /// <summary>挂键盘钩子并接管指针。Show 之后调用。</summary>
    public void ActivateSpotlight()
    {
        if (!_keyHook.IsInstalled)
        {
            _keyHook.Install();
        }

        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        PluginLog.Info("聚光灯：已激活（移动鼠标跟随高亮，双 Esc 退出）");
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 初始高亮圆放屏幕中心（DIP），移动鼠标后再跟随。
        Overlay.SetHighlight(new Avalonia.Point(ClientSize.Width / 2, ClientSize.Height / 2), HighlightRadius);
    }

    protected override void OnClosed(EventArgs e)
    {
        _keyHook.Uninstall();
        base.OnClosed(e);
    }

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

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(Overlay);
        Overlay.SetHighlight(p, HighlightRadius);
    }
}
