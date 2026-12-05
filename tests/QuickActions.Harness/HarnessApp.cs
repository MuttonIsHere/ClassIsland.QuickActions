using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace QuickActions.Harness;

internal sealed class HarnessApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    /// <summary>
    /// 锁屏端到端自检：真的显示遮罩，2 秒后注入配置的解锁组合键，
    /// 看遮罩是否被关闭。若注入无效，则等强制倒计时兜底 —— 两条路径都会被写进日志。
    /// 强制解锁秒数由命令行给（默认 10 秒起步），最坏情况也只锁这么久。
    /// </summary>
    private static void RunLockSelfTest(HarnessOptions options)
    {
        var seconds = Math.Clamp(options.SelfTestLockSeconds, 10, 600);
        var start = DateTime.UtcNow;
        var reason = "(未解锁)";

        HarnessLog.Write("== 锁屏自检开始 ==");
        HarnessLog.Write($"强制解锁={seconds}s 注入快捷键={options.InjectHotkey} 快捷键={ClassIsland.QuickActions.Platform.HotkeyChord.DefaultText}");

        var overlay = new ClassIsland.QuickActions.UI.LockOverlayWindow(
            string.Empty,
            seconds,
            ClassIsland.QuickActions.Platform.HotkeyChord.DefaultText);

        overlay.Unlocked += r =>
        {
            reason = r;
            HarnessLog.Write($"unlocked: {r}（用时 {(DateTime.UtcNow - start).TotalSeconds:F1}s）");
        };

        overlay.Closed += (_, _) =>
        {
            var elapsed = (DateTime.UtcNow - start).TotalSeconds;
            reason = overlay.LastUnlockReason;
            HarnessLog.Write($"overlay closed，总用时 {elapsed:F1}s，reason={reason}");
            HarnessLog.Write(reason.Contains("快捷键")
                ? "RESULT: 快捷键解锁 OK"
                : reason.Contains("倒计时") || reason.Contains("看门狗")
                    ? "RESULT: 强制超时兜底 OK"
                    : $"RESULT: 其它路径（{reason}）");
            ShutdownApp();
        };

        overlay.Show();

        if (options.InjectHotkey)
        {
            DispatcherTimer.RunOnce(() =>
            {
                HarnessLog.Write("注入 Ctrl+Shift+Alt+U ...");
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendHotkey(
                    ClassIsland.QuickActions.Platform.HotkeyChord.DefaultVirtualKey,
                    ClassIsland.QuickActions.Platform.HotkeyChord.DefaultModifiers);
            }, TimeSpan.FromSeconds(2));
        }

        // 测试进程自身的兜底：遮罩没关就退出，别把测试挂死。
        DispatcherTimer.RunOnce(() =>
        {
            HarnessLog.Write("TIMEOUT: 遮罩未关闭（说明连兜底都失效，问题严重）");
            ShutdownApp();
        }, TimeSpan.FromSeconds(seconds + 8));
    }

    /// <summary>模块一自检：静音读/写/还原 + 内存清理。结果写日志，不改用户最终状态。</summary>
    private static void RunSystemSelfTest()
    {
        var audio = new ClassIsland.QuickActions.Services.AudioMuteService();

        HarnessLog.Write("== 系统控制自检 ==");
        var initial = audio.Read();
        HarnessLog.Write($"1) 读静音状态 = {Describe(initial.Muted)}（合成={initial.Synthetic} 设备诊断={initial.Diagnostics}）");

        if (initial.Muted is null)
        {
            HarnessLog.Write("!! 完全读不到静音状态（设备与虚拟按键都不可用）");
        }
        else
        {
            var afterToggle = audio.Toggle();
            var readBack = audio.Read();
            HarnessLog.Write($"2) 翻转 → 返回={Describe(afterToggle)} 回读={Describe(readBack.Muted)}（合成={readBack.Synthetic}）");

            var restore = audio.Toggle();
            var readRestore = audio.Read();
            HarnessLog.Write($"3) 再翻转还原 → 返回={Describe(restore)} 回读={Describe(readRestore.Muted)}");

            var ok = afterToggle == !initial.Muted && readBack.Muted == !initial.Muted && readRestore.Muted == initial.Muted;
            HarnessLog.Write(ok ? "RESULT: 静音读写链路 OK" : "RESULT: 静音读写链路不一致（见上）");
        }

        var mem = ClassIsland.QuickActions.Services.MemoryCleaner.Clean();
        HarnessLog.Write(
            $"4) 内存清理：工作集 {mem.BeforeBytes / 1024 / 1024}MB → {mem.AfterBytes / 1024 / 1024}MB，" +
            $"托管堆 {mem.ManagedBeforeBytes / 1024 / 1024}MB → {mem.ManagedAfterBytes / 1024 / 1024}MB（{mem.Describe()}）");
        HarnessLog.Write("== 自检结束 ==");
    }

    private static string Describe(bool? muted) => muted switch
    {
        true => "已静音",
        false => "未静音",
        _ => "读不到",
    };

    private static void ShutdownApp()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(0);

    public override void OnFrameworkInitializationCompleted()
    {
        var options = HarnessOptions.Parse(Environment.GetCommandLineArgs()[1..]);
        HarnessLog.Init(options.LogPath);
        HarnessLog.Write($"edge={options.Edge} expanded={options.StartExpanded} backdrop={options.Backdrop}");

        var configFolder = options.ConfigFolder
                           ?? Path.Combine(Path.GetTempPath(), "QuickActions.Harness");
        Directory.CreateDirectory(configFolder);

        PluginLog.Init(configFolder);
        PluginLog.Info($"== Harness 启动 == edge={options.Edge} expanded={options.StartExpanded}");

        if (options.SelfTestLockSeconds > 0)
        {
            RunLockSelfTest(options);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestSystem)
        {
            RunSystemSelfTest();
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.IconPath is { Length: > 0 } iconPath)
        {
            IconMaker.Save(iconPath);
            HarnessLog.Write("icon written: " + iconPath);
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var settings = new QuickActionsSettings
        {
            Edge = options.Edge,
            ExpandOnStartup = false,
            CollapseOnOutsideClick = options.AutoHide,
        };
        if (options.ExpandDurationMs > 0)
        {
            settings.ExpandDurationMs = options.ExpandDurationMs;
            settings.CollapseDurationMs = options.ExpandDurationMs;
        }

        settings.Normalize();

        var system = new ClassIsland.QuickActions.Services.SystemControlService(settings);
        var sidebar = new SidebarWindow(settings, () => HarnessLog.Write("persist requested by window"), system);
        sidebar.Closed += (_, _) =>
        {
            HarnessLog.Write("sidebar closed → shutdown");
            ShutdownApp();
        };

        Window? backdrop = null;
        if (options.Backdrop)
        {
            backdrop = new BackdropWindow();
            backdrop.Show();
        }

        sidebar.Show();

        if (options.StartExpanded)
        {
            sidebar.Expand(animate: false);
        }

        if (options.ExpandAfterMs > 0)
        {
            DispatcherTimer.RunOnce(() => sidebar.Expand(), TimeSpan.FromMilliseconds(options.ExpandAfterMs));
        }

        if (options.CollapseAfterMs > 0)
        {
            DispatcherTimer.RunOnce(() => sidebar.Collapse(), TimeSpan.FromMilliseconds(options.CollapseAfterMs));
        }

        // 静音状态截图用：临时静音 N 毫秒后自动恢复（避免把老师电脑一直静着）。
        if (options.MuteHoldMs > 0)
        {
            var audio = new ClassIsland.QuickActions.Services.AudioMuteService();
            var before = audio.Read();
            var applied = before.Muted == false ? audio.Toggle() : null;
            HarnessLog.Write($"mute-hold: before={Describe(before.Muted)} applied={Describe(applied)} now={Describe(audio.Read().Muted)}");

            DispatcherTimer.RunOnce(() =>
            {
                if (applied is not null)
                {
                    audio.Toggle();
                }

                var restored = audio.Read();
                HarnessLog.Write($"mute-hold restored: {Describe(restored.Muted)}");
                PluginLog.Info($"mute-hold 恢复：{Describe(restored.Muted)}");
            }, TimeSpan.FromMilliseconds(options.MuteHoldMs));
        }

        // 不抢焦点的证据：窗口出来 1 秒后，看看前台到底是谁。
        DispatcherTimer.RunOnce(() => sidebar.LogFocusState("显示 1 秒后"), TimeSpan.FromMilliseconds(1000));
        DispatcherTimer.RunOnce(() => HarnessLog.Write("geometry: " + sidebar.GeometryDiagnostics), TimeSpan.FromMilliseconds(1200));

        HarnessLog.Write("sidebar shown; 屏幕=" + sidebar.Screens.Primary?.Bounds);
        base.OnFrameworkInitializationCompleted();
    }
}
