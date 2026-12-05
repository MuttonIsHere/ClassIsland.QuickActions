// ─── 防呆锁屏遮罩（v0.2.1 重做）──────────────────────────────────────────
//
// 事故复盘（v0.2.0 死锁的根因）：
//   解锁判定用 GetAsyncKeyState(VK_CONTROL) 读 Ctrl 是否按住，但钩子把 Ctrl/Alt 的 keydown
//   吞掉了，系统的异步键状态没被更新 → 读回 0 → 组合键永不匹配 → 所有键又被吞掉，
//   结果键盘彻底没反应，只能强制重启。
//   修复：钩子内部自己记修饰键状态（ModifierTracker），判定完全不再依赖 GetAsyncKeyState。
//
// 解锁路径（四条独立 + 一条无条件兜底，缺一不可）：
//   ① 快捷键（默认 Ctrl+Shift+Alt+U，可自定义）—— 键盘
//   ② 口令（可选）                              —— 键盘（钩子对字符键放行）
//   ③ 滑动解锁                                  —— 鼠标/触摸，不经过键盘钩子
//   ④ 右下角连点 5 下                            —— 鼠标/触摸，不经过键盘钩子
//   ⑤ 强制倒计时（默认 120 秒）                  —— 双定时器：UI 倒计时 + 后台看门狗
//
// 安全约定：
//   · 钩子装不上 → 直接放弃锁屏，不显示遮罩；
//   · 判定函数内部异常计数超过 5 次 → 立即解锁（异常意味着判定不可信，不能再拦）；
//   · 任何退出路径都卸载钩子 + 停掉两个定时器。

using System;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class LockOverlayWindow : Window
{
    private const int VkBack = 0x08;
    private const int VkReturn = 0x0D;
    private const int VkSpace = 0x20;
    private const int MaxDecideFailures = 5;

    private readonly KeyboardBlockerHook _hook = new();
    private readonly TranslateTransform _knobShift = new();
    private readonly string _passwordHash;
    private readonly int _emergencySeconds;
    private readonly int _hotkeyVirtualKey;
    private readonly ChordModifiers _hotkeyModifiers;

    private DispatcherTimer? _countdownTimer;
    private System.Threading.Timer? _watchdog;
    private DateTime _deadlineUtc;

    private bool _finishing;
    private int _decideFailures;

    // 滑动解锁
    private bool _dragging;
    private double _dragOriginX;
    private double _knobX;

    // 连点解锁
    private int _tapCount;
    private DateTime _tapWindowStartUtc;

    public LockOverlayWindow() : this(string.Empty, 120, HotkeyChord.DefaultText)
    {
    }

    /// <param name="passwordHash">SHA-256 十六进制；空串表示不用口令。</param>
    /// <param name="emergencySeconds">强制自动解锁秒数（安全网）。</param>
    /// <param name="hotkeyText">解锁快捷键文本，例如 "Ctrl+Shift+Alt+U"。</param>
    public LockOverlayWindow(string passwordHash, int emergencySeconds, string hotkeyText)
    {
        _passwordHash = passwordHash ?? string.Empty;
        _emergencySeconds = Math.Clamp(emergencySeconds, 10, 3600);

        var (vk, mods) = HotkeyChord.ParseOrDefault(hotkeyText);
        _hotkeyVirtualKey = vk;
        _hotkeyModifiers = mods;

        InitializeComponent();

        _knobShift.X = 0;
        SlideKnob.RenderTransform = _knobShift;

        PasswordPanel.IsVisible = _passwordHash.Length > 0;
        var hotkeyLabel = HotkeyChord.Format(_hotkeyVirtualKey, _hotkeyModifiers);
        HintText.Text = _passwordHash.Length > 0
            ? $"按 {hotkeyLabel} 解锁，或在下方输入口令"
            : $"按 {hotkeyLabel} 解锁";

        PasswordBox.KeyDown += OnPasswordKeyDown;
    }

    /// <summary>解锁成功后触发。参数是解锁原因。</summary>
    public event Action<string>? Unlocked;

    /// <summary>最近一次解锁原因（窗口已关闭后仍可读）。</summary>
    public string LastUnlockReason { get; private set; } = "(未解锁)";

    public static string HashPassword(string password)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password ?? string.Empty)));

    private double SlideMax
    {
        get
        {
            var track = SlideTrack.Bounds.Width;
            var knob = SlideKnob.Bounds.Width > 0 ? SlideKnob.Bounds.Width : 52;
            return Math.Max(1, track - knob - 8);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 安全网 1：钩子装不上就别锁。
        if (!_hook.Install())
        {
            PluginLog.Error("键盘钩子安装失败，放弃本次锁屏（宁可没锁，也不能锁死）");
            Dispatcher.UIThread.Post(() =>
            {
                _finishing = true;
                Close();
            });
            return;
        }

        _hook.ShouldSwallow = Decide;
        Activate();

        if (_passwordHash.Length > 0)
        {
            PasswordBox.Focus();
        }

        StartCountdown();
        StartWatchdog();

        PluginLog.Info(
            $"锁屏遮罩已显示：快捷键={HotkeyChord.Format(_hotkeyVirtualKey, _hotkeyModifiers)} " +
            $"强制解锁={_emergencySeconds}s 口令={(_passwordHash.Length > 0 ? "已设置" : "未设置")}");
    }

    protected override void OnClosed(EventArgs e)
    {
        // 安全网 3：任何路径退出都必须卸钩子。
        _countdownTimer?.Stop();
        _countdownTimer = null;

        _watchdog?.Dispose();
        _watchdog = null;

        _hook.Uninstall();
        base.OnClosed(e);
    }

    private void StartCountdown()
    {
        _deadlineUtc = DateTime.UtcNow.AddSeconds(_emergencySeconds);
        UpdateCountdownText();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _countdownTimer.Tick += (_, _) =>
        {
            var left = _deadlineUtc - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                UpdateCountdownText(TimeSpan.Zero);
                Unlock("强制倒计时结束");
                return;
            }

            UpdateCountdownText(left);
        };
        _countdownTimer.Start();
    }

    /// <summary>
    /// 安全网 5：后台看门狗。不依赖 UI 线程 —— 即使界面卡住，
    /// 到点也会先把键盘钩子卸掉（恢复键盘），再尝试关窗口。
    /// </summary>
    private void StartWatchdog()
    {
        var due = TimeSpan.FromSeconds(_emergencySeconds + 1);
        _watchdog = new System.Threading.Timer(_ => OnWatchdogFired(), null, due, Timeout.InfiniteTimeSpan);
    }

    private void OnWatchdogFired()
    {
        if (_finishing)
        {
            return;
        }

        try
        {
            PluginLog.Warn($"锁屏看门狗触发（超过 {_emergencySeconds}s）：强制卸载键盘钩子");
            _hook.Uninstall();

            Dispatcher.UIThread.Post(() =>
            {
                if (_finishing)
                {
                    return;
                }

                _finishing = true;
                _countdownTimer?.Stop();
                PluginLog.Warn("锁屏看门狗：关闭遮罩");
                try
                {
                    Close();
                }
                catch (Exception ex)
                {
                    PluginLog.Error("看门狗关闭遮罩失败（键盘已恢复）", ex);
                }
            });
        }
        catch (Exception ex)
        {
            PluginLog.Error("看门狗执行异常（键盘钩子已尝试卸载）", ex);
        }
    }

    private void UpdateCountdownText()
        => UpdateCountdownText(_deadlineUtc - DateTime.UtcNow);

    private void UpdateCountdownText(TimeSpan left)
    {
        var total = Math.Max(0, (int)left.TotalSeconds);
        CountdownText.Text = $"自动解锁倒计时 {total / 60:D2}:{total % 60:D2}";
    }

    /// <summary>返回 true = 吞掉这个键。</summary>
    private bool Decide(KeyStroke stroke)
    {
        try
        {
            // ① 快捷键：修饰键状态来自钩子自己的记账，不依赖 GetAsyncKeyState。
            if (stroke.IsDown
                && HotkeyChord.Matches(_hotkeyVirtualKey, _hotkeyModifiers, stroke.Modifiers, stroke.VirtualKey))
            {
                var label = HotkeyChord.Format(_hotkeyVirtualKey, _hotkeyModifiers);
                Dispatcher.UIThread.Post(() => Unlock($"快捷键 {label}"));
                return true;
            }

            // ② 口令输入：只放行「无 Ctrl/Alt/Win 的字符键」，它们只会进到我们自己的输入框。
            if (_passwordHash.Length > 0
                && (stroke.Modifiers & (ChordModifiers.Control | ChordModifiers.Alt | ChordModifiers.Win)) == 0
                && IsTypingKey(stroke.VirtualKey))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            // 判定不可信时不能继续拦：计满 5 次直接解锁，宁可没锁也不能锁死。
            _decideFailures++;
            PluginLog.Error($"锁屏按键判定异常（第 {_decideFailures} 次）", ex);

            if (_decideFailures >= MaxDecideFailures)
            {
                Dispatcher.UIThread.Post(() => Unlock("按键判定连续异常，自动解除"));
            }

            return true;
        }
    }

    private static bool IsTypingKey(int vk)
        => (vk is >= 0x41 and <= 0x5A)
           || (vk is >= 0x30 and <= 0x39)
           || vk is VkBack or VkReturn or VkSpace;

    // ── ② 口令 ────────────────────────────────────────────────────────────

    private void OnPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        var typed = HashPassword(PasswordBox.Text ?? string.Empty);
        if (string.Equals(typed, _passwordHash, StringComparison.OrdinalIgnoreCase))
        {
            Unlock("口令");
            return;
        }

        PasswordBox.Text = string.Empty;
        HintText.Text = "口令不对，再试一次";
        HintText.Foreground = Brush.Parse("#FF9B9B");
        PluginLog.Warn("锁屏口令输入错误");
    }

    // ── ③ 滑动解锁 ────────────────────────────────────────────────────────

    private void OnSlidePressed(object? sender, PointerPressedEventArgs e)
    {
        _dragging = true;
        _dragOriginX = e.GetPosition(SlideTrack).X - _knobX;
        e.Pointer.Capture(SlideTrack);
        e.Handled = true;
    }

    private void OnSlideMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var x = e.GetPosition(SlideTrack).X - _dragOriginX;
        _knobX = Math.Clamp(x, 0, SlideMax);
        _knobShift.X = _knobX;
        SlideKnob.Background = _knobX >= SlideMax * 0.85
            ? Brush.Parse("#4ADE80")
            : Brush.Parse("#3D9BEA");
        e.Handled = true;
    }

    private void OnSlideReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);

        if (_knobX >= SlideMax * 0.85)
        {
            Unlock("滑动解锁");
            return;
        }

        _knobX = 0;
        _knobShift.X = 0;
        SlideKnob.Background = Brush.Parse("#3D9BEA");
    }

    private void OnSlideCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        _knobX = 0;
        _knobShift.X = 0;
        SlideKnob.Background = Brush.Parse("#3D9BEA");
    }

    // ── ④ 右下角连点 5 下 ─────────────────────────────────────────────────

    private void OnHotspotPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        var now = DateTime.UtcNow;
        if (_tapCount == 0 || (now - _tapWindowStartUtc).TotalSeconds > 3)
        {
            _tapCount = 0;
            _tapWindowStartUtc = now;
        }

        _tapCount++;
        UpdateTapDots(_tapCount);
        PluginLog.Info($"紧急解锁连点：{_tapCount}/5");

        if (_tapCount >= 5)
        {
            Unlock("右下角连点 5 下");
        }
    }

    private void UpdateTapDots(int lit)
    {
        var brush = Brush.Parse("#7FC4FF");
        var dots = new[] { Dot1, Dot2, Dot3, Dot4, Dot5 };
        for (var i = 0; i < dots.Length; i++)
        {
            dots[i].Fill = i < lit ? brush : Brush.Parse("#33FFFFFF");
        }
    }

    // ── 统一解锁出口 ──────────────────────────────────────────────────────

    private void Unlock(string reason)
    {
        if (_finishing)
        {
            return;
        }

        _finishing = true;

        _hook.Uninstall();
        _countdownTimer?.Stop();
        _countdownTimer = null;
        _watchdog?.Dispose();
        _watchdog = null;

        // 先记原因再关窗：Close() 会同步触发 Closed，外部在 Closed 里要能读到原因。
        LastUnlockReason = reason;
        PluginLog.Info($"锁屏解除（{reason}）");
        Unlocked?.Invoke(reason);

        try
        {
            Close();
        }
        catch (Exception ex)
        {
            PluginLog.Error("关闭锁屏遮罩异常（键盘钩子已卸载）", ex);
        }
    }
}
