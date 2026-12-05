// ─── 系统控制服务（模块一的门面）──────────────────────────────────────────
// 把「静音 / 锁屏 / 清内存」三件事收在一个单例里，侧边栏窗口只跟它打交道：
//   · 静音要能被外部改变（老师按了键盘静音键、插拔耳机），所以提供 RefreshMuteState() 供轮询；
//   · 锁屏要保证同一时刻只有一个遮罩；
//   · 清内存的结果要能原样报给用户（不吹牛说"变快了"）。
//
// 线程约定：Lock() 必须在 UI 线程调用（要建窗口）；其余方法随便哪个线程。

using System;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class SystemControlService
{
    private readonly QuickActionsSettings _settings;
    private readonly AudioMuteService _audio = new();

    private LockOverlayWindow? _lockWindow;

    public SystemControlService(QuickActionsSettings settings)
    {
        _settings = settings;

        // 启动即同步真实状态：以前这里是空的，UI 靠默认值猜成"未静音"，
        // 系统本来静音时就会显示错，进而误导后续操作。现在先读一次。
        RefreshMuteState();
    }

    /// <summary>最近一次读到的静音状态；null = 读不到（无输出设备 / COM 不可用）。</summary>
    public bool? IsMuted { get; private set; }

    /// <summary>true 表示静音状态是「虚拟按键 + 本地记账」推测出来的，不是设备读回来的。</summary>
    public bool MuteIsSynthetic { get; private set; }

    /// <summary>最近一次读到的主音量（0–1），仅用于显示与恢复校验。</summary>
    public double? VolumeScalar { get; private set; }

    /// <summary>最近一次设备解析诊断（HRESULT 链），排查「找不到设备」时看这里。</summary>
    public string MuteDiagnostics { get; private set; } = string.Empty;

    public bool IsLocked => _lockWindow is not null;

    /// <summary>重新读一次静音状态。返回 true 表示状态相比上次有变化（UI 需要刷新）。</summary>
    public bool RefreshMuteState()
    {
        var previous = IsMuted;
        var info = _audio.Read();
        IsMuted = info.Muted;
        VolumeScalar = info.VolumeScalar;
        MuteIsSynthetic = info.Synthetic;
        if (!string.IsNullOrEmpty(info.Diagnostics))
        {
            MuteDiagnostics = info.Diagnostics;
        }

        return previous != IsMuted;
    }

    /// <summary>翻转静音。返回翻转结果（含给用户看的说明）。</summary>
    public MuteToggleResult ToggleMute()
    {
        var result = _audio.Toggle();
        if (result.Muted is not null)
        {
            IsMuted = result.Muted;
        }

        MuteIsSynthetic = result.Synthetic;
        RefreshMuteState();   // 回读一次，UI 只信读回来的值
        return result;
    }

    /// <summary>清理内存，返回给用户看的一句话。</summary>
    public string CleanMemory()
    {
        try
        {
            return MemoryCleaner.Clean().Describe();
        }
        catch (Exception ex)
        {
            PluginLog.Error("清理内存失败", ex);
            return "清理失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 拉起全屏锁屏遮罩。返回 false 表示没锁成（此时不会留下任何遮罩）。
    /// 必须在 UI 线程调用。
    /// </summary>
    public bool Lock()
    {
        if (Dispatcher.UIThread.CheckAccess() is false)
        {
            var locked = false;
            Dispatcher.UIThread.Invoke(() => locked = Lock());
            return locked;
        }

        if (_lockWindow is not null)
        {
            _lockWindow.Activate();
            return true;
        }

        try
        {
            var window = new LockOverlayWindow(
                _settings.LockPasswordHash,
                _settings.LockAutoUnlockSeconds,
                _settings.LockHotkey);
            window.Closed += (_, _) =>
            {
                _lockWindow = null;
                PluginLog.Info("锁屏遮罩已关闭");
            };
            window.Unlocked += reason => PluginLog.Info($"锁屏已解锁（{reason}）");

            _lockWindow = window;
            window.Show();
            return true;
        }
        catch (Exception ex)
        {
            _lockWindow = null;
            PluginLog.Error("显示锁屏遮罩失败（未锁定）", ex);
            return false;
        }
    }

    /// <summary>程序退出/插件卸载时调用。</summary>
    public void Shutdown()
    {
        try
        {
            _lockWindow?.Close();
            _lockWindow = null;
        }
        catch (Exception ex)
        {
            PluginLog.Error("关闭锁屏遮罩失败（已忽略）", ex);
        }
    }
}
