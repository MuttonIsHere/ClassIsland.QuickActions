// ─── SidebarService —— 侧边栏的"宿主"（单例）──────────────────────────────
// 职责边界：
//   · 决定何时创建/销毁窗口（只在 UI 线程操作）；
//   · 持有唯一一份 QuickActionsSettings，并在改动后落盘；
//   · 给设置页提供"立即展开/收起"的抓手。
//
// 为什么不在 PluginBase.Initialize 里直接 new 窗口：
//   Initialize 发生在宿主 ConfigureServices 阶段，Avalonia 的 UI 线程还没跑起来，
//   此时建 Window 会拿到未初始化的平台后端。所以统一等 AppStarted（或主窗口已存在）再建。

using System;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class SidebarService : IDisposable
{
    private readonly QuickActionsSettings _settings;
    private readonly QuickActionsSettingsStore _store;
    private readonly SystemControlService? _system;
    private readonly WhiteboardService? _whiteboard;
    private readonly MediaSessionService? _media;
    private readonly Slides.SlideMonitor? _slides;
    private readonly SpotlightService? _spotlight;
    private readonly TimerService? _timer;
    private readonly ScreenshotService? _screenshot;
    private readonly LessonHookService? _lessonHook;
    private readonly EcosystemService? _ecosystem;
    private readonly LyricsService? _lyrics;
    private readonly AiService? _ai;

    private SidebarWindow? _window;

    public SidebarService(
        QuickActionsSettings settings,
        QuickActionsSettingsStore store,
        SystemControlService? system = null,
        WhiteboardService? whiteboard = null,
        MediaSessionService? media = null,
        Slides.SlideMonitor? slides = null,
        SpotlightService? spotlight = null,
        TimerService? timer = null,
        ScreenshotService? screenshot = null,
        LessonHookService? lessonHook = null,
        EcosystemService? ecosystem = null,
        LyricsService? lyrics = null,
        AiService? ai = null)
    {
        _settings = settings;
        _store = store;
        _system = system;
        _whiteboard = whiteboard;
        _media = media;
        _slides = slides;
        _spotlight = spotlight;
        _timer = timer;
        _screenshot = screenshot;
        _lessonHook = lessonHook;
        _ecosystem = ecosystem;
        _lyrics = lyrics;
        _ai = ai;
    }

    public QuickActionsSettings Settings => _settings;

    public bool IsRunning => _window is not null;

    public bool IsExpanded => _window?.IsExpanded ?? false;

    /// <summary>在 UI 线程创建并显示侧边栏。重复调用安全。</summary>
    public void Start()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            StartCore();
        }
        else
        {
            Dispatcher.UIThread.Post(StartCore);
        }
    }

    private void StartCore()
    {
        try
        {
            if (_window is not null)
            {
                _window.Show();
                return;
            }

            if (!_settings.Enabled)
            {
                PluginLog.Warn("settings.Enabled=false，跳过创建侧边栏");
                return;
            }

            _window = new SidebarWindow(_settings, Persist, _system, _whiteboard, _media, _slides, _spotlight, _timer, _screenshot, _lessonHook, _ecosystem, _lyrics, _ai);
            _window.Closed += (_, _) =>
            {
                PluginLog.Info("侧边栏窗口已关闭");
                _window = null;
            };
            _window.Show();
            PluginLog.Info("侧边栏已创建");
        }
        catch (Exception ex)
        {
            PluginLog.Error("创建侧边栏窗口失败", ex);
        }
    }

    public void Stop()
    {
        void CloseCore()
        {
            try
            {
                _window?.Close();
                _window = null;
            }
            catch (Exception ex)
            {
                PluginLog.Error("关闭侧边栏窗口失败（已忽略）", ex);
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseCore();
        }
        else
        {
            Dispatcher.UIThread.Post(CloseCore);
        }
    }

    /// <summary>设置页保存后调用：热应用尺寸/停靠边，并落盘。</summary>
    public void ApplySettings()
    {
        void ApplyCore()
        {
            _window?.ApplySettings();
            Persist();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyCore();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyCore);
        }
    }

    public void ToggleSidebar()
    {
        void ToggleCore()
        {
            if (_window is null)
            {
                StartCore();
                return;
            }

            _window.Toggle();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ToggleCore();
        }
        else
        {
            Dispatcher.UIThread.Post(ToggleCore);
        }
    }

    private void Persist() => _store.TrySave(_settings);

    public void Dispose() => Stop();
}
