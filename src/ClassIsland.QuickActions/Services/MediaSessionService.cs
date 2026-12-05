// ─── 媒体控制（Windows SMTC）──────────────────────────────────────────────
// 用 GlobalSystemMediaTransportControlsSessionManager 读「当前正在播放的会话」，
// 这是系统级接口：网易云 / QQ 音乐 / 浏览器 / 播放器 都走它，不需要各接一遍。
//
// 事件驱动，不轮询：
//   · Manager.CurrentSessionChanged → 换播放器了
//   · Session.MediaPropertiesChanged → 换歌了（标题/歌手）
//   · Session.PlaybackInfoChanged   → 播放/暂停/停止
// 只有"当前会话"的这三个事件会被订阅，切走时立刻退订，避免持有死会话。
//
// WinRT 的异步与事件都在线程池线程上回来，本类**不做 UI 线程编组**，
// 由订阅方（侧边栏）自己 Dispatcher.Post —— 这样本类可以被无 UI 的测试直接调用。
//
// 依赖：TFM 必须是 net8.0-windows10.0.19041.0，cipo 里要带
// Microsoft.Windows.SDK.NET.dll 与 WinRT.Runtime.dll（构建输出里已有，会被打进 cipx）。

using System;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using ClassIsland.QuickActions.Logging;
using Windows.Media.Control;

namespace ClassIsland.QuickActions.Services;

public sealed class MediaSessionService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private bool _initialized;
    private bool _disposed;

    /// <summary>状态有任何变化（换歌 / 播放暂停 / 换会话）时触发，可能来自任意线程。</summary>
    public event Action? StateChanged;

    public bool IsAvailable { get; private set; }

    public bool HasSession { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string Artist { get; private set; } = string.Empty;

    public bool IsPlaying { get; private set; }

    /// <summary>界面文案：读不到会话时一律「暂未检测到媒体」，不报错、不吓人。</summary>
    public string StatusText => !IsAvailable || !HasSession
        ? "暂未检测到媒体"
        : IsPlaying
            ? "正在播放"
            : "已暂停";

    /// <summary>初始化会话管理器（只做一次）。失败不抛，只把 IsAvailable 置 false。</summary>
    public async Task InitializeAsync()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        _initialized = true;

        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;

            IsAvailable = true;
            Attach(_manager.GetCurrentSession());
            PluginLog.Info("媒体控制：SMTC 会话管理器已就绪");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            _initialized = false;
            PluginLog.Error("媒体控制：初始化 SMTC 失败（模块保持不可用）", ex);
        }
    }

    /// <summary>
    /// 主动刷新：重新向系统请求一次 SessionManager 并附着当前会话。
    /// 每次展开侧边栏时调用 —— SMTC 会话经常会「过期」（播放器重启 / 切歌 / 权限没给到），
    /// 光靠事件订阅可能一直等不到第一次事件，主动拉一次最可靠。
    /// 全程异常捕获：失败只降级成「暂未检测到媒体」，绝不把异常冒到界面。
    /// </summary>
    public async Task RefreshAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (manager is null)
            {
                IsAvailable = false;
                PluginLog.Warn("媒体控制：刷新时系统未返回会话管理器");
                RaiseStateChanged();
                return;
            }

            if (_manager is not null)
            {
                try
                {
                    _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                }
                catch
                {
                    // 旧管理器可能已失效，退订失败无所谓。
                }
            }

            _manager = manager;
            manager.CurrentSessionChanged += OnCurrentSessionChanged;
            IsAvailable = true;
            _initialized = true;
            Attach(manager.GetCurrentSession());
            PluginLog.Info("媒体控制：展开侧边栏时主动刷新会话完成");
        }
        catch (Exception ex)
        {
            // 不把 IsAvailable 永久钉死 —— 下次展开还会再试。
            HasSession = false;
            Title = string.Empty;
            Artist = string.Empty;
            IsPlaying = false;
            PluginLog.Warn("媒体控制：主动刷新失败（保持「暂未检测到媒体」）：" + ex.Message);
            RaiseStateChanged();
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        try
        {
            Attach(sender.GetCurrentSession());
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体控制：切换会话失败：" + ex.Message);
        }
    }

    private void Attach(GlobalSystemMediaTransportControlsSession? session)
    {
        Detach();

        _session = session;
        HasSession = session is not null;

        if (session is null)
        {
            Title = string.Empty;
            Artist = string.Empty;
            IsPlaying = false;
            RaiseStateChanged();
            return;
        }

        session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        session.PlaybackInfoChanged += OnPlaybackInfoChanged;

        RefreshPlaybackInfo();
        _ = RefreshMediaPropertiesAsync();
        RaiseStateChanged();
    }

    private void Detach()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        }
        catch
        {
            // 会话已经死了，退订失败无所谓。
        }

        _session = null;
    }

    private async void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        await RefreshMediaPropertiesAsync();
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        RefreshPlaybackInfo();
        RaiseStateChanged();
    }

    private async Task RefreshMediaPropertiesAsync()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            Title = props?.Title ?? string.Empty;
            Artist = props?.Artist ?? string.Empty;
            RaiseStateChanged();
        }
        catch (Exception ex)
        {
            // 歌切到一半会话被关掉是常态，降级成空信息即可。
            PluginLog.Warn("媒体控制：读取曲目信息失败：" + ex.Message);
        }
    }

    private void RefreshPlaybackInfo()
    {
        try
        {
            var info = _session?.GetPlaybackInfo();
            IsPlaying = info?.PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception ex)
        {
            IsPlaying = false;
            PluginLog.Warn("媒体控制：读取播放状态失败：" + ex.Message);
        }
    }

    public void TogglePlayPause()
        => FireAndForget(async session => await session.TryTogglePlayPauseAsync(), "播放/暂停");

    public void Next()
        => FireAndForget(async session => await session.TrySkipNextAsync(), "下一首");

    public void Previous()
        => FireAndForget(async session => await session.TrySkipPreviousAsync(), "上一首");

    private void FireAndForget(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action, string name)
    {
        var session = _session;
        if (session is null)
        {
            PluginLog.Warn($"媒体控制：{name} 失败，当前没有会话");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (!await action(session))
                {
                    PluginLog.Warn($"媒体控制：{name} 被播放器拒绝");
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error($"媒体控制：{name} 异常", ex);
            }
        });
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        _disposed = true;

        try
        {
            if (_manager is not null)
            {
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
        }
        catch
        {
            // 忽略
        }

        Detach();
        _manager = null;
    }
}
