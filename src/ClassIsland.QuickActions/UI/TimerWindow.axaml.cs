// ─── 快捷倒计时窗口（教学神器之二）──────────────────────────────────────
// 大字号、极简。点 5/10/15 分钟即开始，到点播放系统提示音（MessageBeep）。
// 不抢焦点：ShowActivated=False + WS_EX_NOACTIVATE，点了按钮也不会把课件踢到后台。

using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class TimerWindow : Window
{
    private readonly DispatcherTimer _ticker = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _remainingSeconds;
    private bool _ringing;

    public TimerWindow()
    {
        InitializeComponent();
        _ticker.Tick += (_, _) => Tick();
        UpdateTimeText();

        // WS_EX_NOACTIVATE 的窗口拿不到键盘焦点，输入框打不进字；
        // 点输入框时临时去掉该标志并激活，输完/开始后再恢复。
        CustomBox.AddHandler(PointerPressedEvent, OnCustomBoxPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyNoActivateWindowStyle();
    }

    protected override void OnClosed(EventArgs e)
    {
        _ticker.Stop();
        base.OnClosed(e);
    }

    /// <summary>自检/诊断用：当前剩余秒数。</summary>
    public int RemainingSeconds => _remainingSeconds;

    private void Start(int minutes)
    {
        _remainingSeconds = Math.Max(1, minutes) * 60;
        _ringing = false;
        StatusText.Text = $"倒计时 {minutes} 分钟";
        TimeText.Foreground = Brush.Parse("#7FC4FF");
        UpdateTimeText();
        _ticker.Start();
        PluginLog.Info($"倒计时：开始 {minutes} 分钟");
    }

    private void Tick()
    {
        if (_remainingSeconds > 0)
        {
            _remainingSeconds--;
            UpdateTimeText();
            return;
        }

        // 到点：停表、响铃、提示。
        _ticker.Stop();
        if (!_ringing)
        {
            _ringing = true;
            TimeText.Foreground = Brush.Parse("#FF8A8A");
            StatusText.Text = "时间到！";
            try
            {
                NativeMethods.MessageBeep(0xFFFFFFFF);
            }
            catch (Exception ex)
            {
                PluginLog.Error("播放提示音失败（已忽略）", ex);
            }

            PluginLog.Info("倒计时：时间到");
        }
    }

    private void UpdateTimeText()
    {
        var total = _remainingSeconds;
        var mm = total / 60;
        var ss = total % 60;
        TimeText.Text = mm >= 60
            ? $"{mm / 60:D2}:{mm % 60:D2}:{ss:D2}"
            : $"{mm:D2}:{ss:D2}";
    }

    private void OnQuick5(object? sender, PointerPressedEventArgs e) => Start(5);
    private void OnQuick10(object? sender, PointerPressedEventArgs e) => Start(10);
    private void OnQuick15(object? sender, PointerPressedEventArgs e) => Start(15);

    /// <summary>点输入框：临时允许本窗口激活（否则 WS_EX_NOACTIVATE 下打不进字）。</summary>
    private void OnCustomBoxPressed(object? sender, PointerPressedEventArgs e)
    {
        AllowKeyboardActivation();
    }

    private void AllowKeyboardActivation()
    {
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle is null)
            {
                return;
            }

            var style = NativeMethods.GetExtendedStyle(handle.Handle);
            NativeMethods.SetExtendedStyle(handle.Handle, style & ~NativeMethods.WS_EX_NOACTIVATE);
            Activate();
        }
        catch (Exception ex)
        {
            PluginLog.Warn("倒计时：临时允许激活失败（可能无法输入自定义分钟）：" + ex.Message);
        }
    }

    private void OnStartCustom(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var text = (CustomBox.Text ?? string.Empty).Trim();
        if (int.TryParse(text, out var minutes) && minutes is >= 1 and <= 180)
        {
            Start(minutes);
            ApplyNoActivateWindowStyle(); // 输完恢复「不抢焦点」
            return;
        }

        StatusText.Text = "请输入 1–180 之间的分钟数";
    }

    private void OnClosePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    /// <summary>加 WS_EX_NOACTIVATE：点按钮也不抢焦点。</summary>
    private void ApplyNoActivateWindowStyle()
    {
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle is null)
            {
                return;
            }

            var style = NativeMethods.GetExtendedStyle(handle.Handle);
            NativeMethods.SetExtendedStyle(handle.Handle, style | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
        }
        catch (Exception ex)
        {
            PluginLog.Error("倒计时：应用窗口样式失败（已忽略）", ex);
        }
    }
}
