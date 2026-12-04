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

        var sidebar = new SidebarWindow(settings, () => HarnessLog.Write("persist requested by window"));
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

        // 不抢焦点的证据：窗口出来 1 秒后，看看前台到底是谁。
        DispatcherTimer.RunOnce(() => sidebar.LogFocusState("显示 1 秒后"), TimeSpan.FromMilliseconds(1000));
        DispatcherTimer.RunOnce(() => HarnessLog.Write("geometry: " + sidebar.GeometryDiagnostics), TimeSpan.FromMilliseconds(1200));

        HarnessLog.Write("sidebar shown; 屏幕=" + sidebar.Screens.Primary?.Bounds);
        base.OnFrameworkInitializationCompleted();
    }
}
