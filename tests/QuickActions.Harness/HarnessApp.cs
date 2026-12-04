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

    /// <summary>模块一自检：静音读/写/还原 + 内存清理。结果写日志，不改用户最终状态。</summary>
    private static void RunSystemSelfTest()
    {
        var audio = new ClassIsland.QuickActions.Services.AudioMuteService();

        HarnessLog.Write("== 系统控制自检 ==");
        var initial = audio.ReadMuted();
        HarnessLog.Write($"1) 读静音状态 = {Describe(initial)}");

        if (initial is null)
        {
            HarnessLog.Write("!! 拿不到默认播放设备，静音链路无法验证");
        }
        else
        {
            var toggled = audio.SetMuted(!initial.Value);
            var afterToggle = audio.ReadMuted();
            HarnessLog.Write($"2) 切换为 {(initial.Value ? "取消静音" : "静音")} → applied={toggled} 回读={Describe(afterToggle)}");

            var restored = audio.SetMuted(initial.Value);
            var afterRestore = audio.ReadMuted();
            HarnessLog.Write($"3) 还原为 {Describe(initial)} → applied={restored} 回读={Describe(afterRestore)}");

            var ok = afterToggle == !initial && afterRestore == initial;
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
            var before = audio.ReadMuted();
            var applied = audio.SetMuted(true);
            HarnessLog.Write($"mute-hold: before={before} applied={applied} now={audio.ReadMuted()}");

            DispatcherTimer.RunOnce(() =>
            {
                audio.SetMuted(before ?? false);
                var restored = audio.ReadMuted();
                HarnessLog.Write($"mute-hold restored: {restored}");
                PluginLog.Info($"mute-hold 恢复：{restored}");
            }, TimeSpan.FromMilliseconds(options.MuteHoldMs));
        }

        // 不抢焦点的证据：窗口出来 1 秒后，看看前台到底是谁。
        DispatcherTimer.RunOnce(() => sidebar.LogFocusState("显示 1 秒后"), TimeSpan.FromMilliseconds(1000));
        DispatcherTimer.RunOnce(() => HarnessLog.Write("geometry: " + sidebar.GeometryDiagnostics), TimeSpan.FromMilliseconds(1200));

        HarnessLog.Write("sidebar shown; 屏幕=" + sidebar.Screens.Primary?.Bounds);
        base.OnFrameworkInitializationCompleted();
    }
}
