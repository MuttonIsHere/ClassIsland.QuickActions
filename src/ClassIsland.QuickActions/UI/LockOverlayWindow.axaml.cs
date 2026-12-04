// ─── 防呆锁屏遮罩 ─────────────────────────────────────────────────────────
// 交互设计（写给以后维护的自己）：
//   · 全屏、置顶、无边框、隐藏鼠标指针，键盘钩子吞掉除「放行键」以外的一切输入；
//   · 解锁只有两条路：Ctrl+Alt+L（任何时候都有效），或设置了口令时在输入框里敲对后回车；
//   · 口令输入之所以能打字，是因为钩子里对「字母/数字/退格/回车/空格」且没按修饰键的情况
//     放行 —— 这些键只会进到我们自己的输入框，到不了下层 PPT。
//
// 三条安全网（缺一不可，否则教室里的电脑有被锁死的风险）：
//   1. 键盘钩子装不上 → 立刻放弃锁屏，不显示遮罩；
//   2. 自动解锁超时（默认 30 分钟，可配 1–240）—— 防 Ctrl+Alt+Del 之后各种意外；
//   3. 遮罩被关闭时无条件卸载钩子（OnClosed 里兜底，防止异常路径漏卸载）。
//
// 明确拦不住的：Ctrl+Alt+Del（SAS，用户态拦不了，Windows 安全设计），
// 按下后任务管理器可能盖住遮罩；这种情况下靠第 2 条安全网收场。

using System;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.UI;

public partial class LockOverlayWindow : Window
{
    private const int VkL = 0x4C;
    private const int VkBack = 0x08;
    private const int VkReturn = 0x0D;
    private const int VkSpace = 0x20;

    private readonly KeyboardBlockerHook _hook = new();
    private readonly string _passwordHash;
    private readonly int _autoUnlockMinutes;

    private DispatcherTimer? _autoUnlockTimer;
    private bool _finishing;

    public LockOverlayWindow() : this(string.Empty, 30)
    {
    }

    /// <param name="passwordHash">SHA-256 十六进制；空串表示只允许快捷键解锁。</param>
    /// <param name="autoUnlockMinutes">自动解锁分钟数（安全网）。</param>
    public LockOverlayWindow(string passwordHash, int autoUnlockMinutes)
    {
        _passwordHash = passwordHash ?? string.Empty;
        _autoUnlockMinutes = Math.Clamp(autoUnlockMinutes, 1, 240);

        InitializeComponent();

        PasswordPanel.IsVisible = _passwordHash.Length > 0;
        HintText.Text = _passwordHash.Length > 0
            ? "按 Ctrl + Alt + L 解锁，或在下方输入口令"
            : "按 Ctrl + Alt + L 解锁";
        FooterText.Text = $"为防止意外锁死，{_autoUnlockMinutes} 分钟后将自动解除锁定";

        PasswordBox.KeyDown += OnPasswordKeyDown;
    }

    /// <summary>解锁成功后触发（供服务刷新状态）。</summary>
    public event Action? Unlocked;

    public static string HashPassword(string password)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password ?? string.Empty)));

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 安全网 1：钩子装不上就别锁，否则会变成「锁得开不了」。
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

        StartAutoUnlockTimer();
        PluginLog.Info("锁屏遮罩已显示");
    }

    protected override void OnClosed(EventArgs e)
    {
        // 安全网 3：任何路径退出都必须卸钩子。
        _autoUnlockTimer?.Stop();
        _autoUnlockTimer = null;
        _hook.Uninstall();
        base.OnClosed(e);
    }

    private void StartAutoUnlockTimer()
    {
        _autoUnlockTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(_autoUnlockMinutes) };
        _autoUnlockTimer.Tick += (_, _) =>
        {
            PluginLog.Warn($"锁屏超过 {_autoUnlockMinutes} 分钟，触发自动解锁");
            Unlock("自动解锁");
        };
        _autoUnlockTimer.Start();
    }

    /// <summary>返回 true = 吞掉该键。</summary>
    private bool Decide(int vk)
    {
        try
        {
            var ctrl = NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL);
            var alt = NativeMethods.IsKeyDown(NativeMethods.VK_MENU);
            var win = NativeMethods.IsKeyDown(NativeMethods.VK_LWIN) || NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);

            // Ctrl + Alt + L：主解锁通道，任何时候都认。
            if (vk == VkL && ctrl && alt)
            {
                Dispatcher.UIThread.Post(() => Unlock("快捷键 Ctrl+Alt+L"));
                return true;
            }

            // 口令输入：只放行「无修饰键的字符键」，它们只会进到我们的输入框。
            if (_passwordHash.Length > 0 && !ctrl && !alt && !win && IsTypingKey(vk))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            // 钩子回调里绝不能让异常冒出去：出问题时按「吞掉」处理，宁可多拦不可漏放。
            PluginLog.Error("锁屏按键判定异常（本次按键按拦截处理）", ex);
            return true;
        }
    }

    private static bool IsTypingKey(int vk)
        => (vk is >= 0x41 and <= 0x5A)          // A–Z
           || (vk is >= 0x30 and <= 0x39)       // 0–9
           || vk is VkBack or VkReturn or VkSpace;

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
        }
        else
        {
            PasswordBox.Text = string.Empty;
            FooterText.Text = "口令不对，再试一次";
            FooterText.Foreground = Avalonia.Media.Brush.Parse("#FF9B9B");
            PluginLog.Warn("锁屏口令输入错误");
        }
    }

    private void Unlock(string reason)
    {
        if (_finishing)
        {
            return;
        }

        _finishing = true;
        _hook.Uninstall();
        _autoUnlockTimer?.Stop();

        PluginLog.Info($"锁屏解除（{reason}）");
        Close();
        Unlocked?.Invoke();
    }
}
