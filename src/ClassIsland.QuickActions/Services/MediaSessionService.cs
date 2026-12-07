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
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace ClassIsland.QuickActions.Services;

public sealed class MediaSessionService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private bool _initialized;
    private bool _disposed;

    // ── 封面 / 时间轴 / 循环 ──
    private Bitmap? _thumbnail;
    private string _thumbnailKey = string.Empty;
    private Color _accentColor = Color.Parse("#5A6B7B");
    private TimeSpan _position;
    private TimeSpan _duration;
    private MediaPlaybackAutoRepeatMode _repeatMode = MediaPlaybackAutoRepeatMode.None;

    /// <summary>状态有任何变化（换歌 / 播放暂停 / 换会话）时触发，可能来自任意线程。</summary>
    public event Action? StateChanged;

    public bool IsAvailable { get; private set; }

    public bool HasSession { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string Artist { get; private set; } = string.Empty;

    public bool IsPlaying { get; private set; }

    /// <summary>专辑封面（解码后的 Avalonia Bitmap，按「歌名|歌手」缓存，换歌才重新解码）。</summary>
    public Bitmap? Thumbnail => _thumbnail;

    /// <summary>封面主色调（用于侧边栏氛围光）。没有封面时回落到默认蓝。</summary>
    public Color AccentColor => _accentColor;

    public TimeSpan Position => _position;

    public TimeSpan Duration => _duration;

    public double ProgressRatio => _duration.TotalSeconds > 0
        ? Math.Clamp(_position.TotalSeconds / _duration.TotalSeconds, 0, 1)
        : 0;

    public MediaPlaybackAutoRepeatMode RepeatMode => _repeatMode;

    public bool IsRepeatOn => _repeatMode != MediaPlaybackAutoRepeatMode.None;

    public bool IsRepeatTrack => _repeatMode == MediaPlaybackAutoRepeatMode.Track;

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
            ResetThumbnail();
            _position = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            _repeatMode = MediaPlaybackAutoRepeatMode.None;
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
        // async void 里漏出的异常会直接打到 Dispatcher → 宿主崩溃。
        // Refresh 自己已有 try，这里再兜一层，任何情况都不能影响大屏。
        try
        {
            await RefreshMediaPropertiesAsync();
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体控制：属性变更处理异常（已忽略）：" + ex.Message);
        }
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
            await LoadThumbnailAsync(props?.Thumbnail);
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

            if (info?.AutoRepeatMode is { } repeat)
            {
                _repeatMode = repeat;
            }
        }
        catch (Exception ex)
        {
            IsPlaying = false;
            PluginLog.Warn("媒体控制：读取播放状态失败：" + ex.Message);
        }
    }

    // ── 封面 ────────────────────────────────────────────────────────────────

    /// <summary>加载专辑封面并按「歌名|歌手」缓存 —— 同一首歌重复触发事件时不再重复解码。</summary>
    private async Task LoadThumbnailAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null)
        {
            ResetThumbnail();
            return;
        }

        var key = $"{Title}|{Artist}";
        if (_thumbnail is not null && key == _thumbnailKey)
        {
            return;
        }

        try
        {
            using var ras = await reference.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            var bitmap = new Bitmap(stream);

            // 换歌时必须把旧封面 Dispose：不释放的话一晚连播几十首就是几十张解码图堆在内存里。
            var old = _thumbnail;
            _thumbnail = bitmap;
            _thumbnailKey = key;
            _accentColor = DominantColor(bitmap);

            try
            {
                old?.Dispose();
            }
            catch
            {
                // 旧图可能正被渲染线程引用，释放失败交给 GC。
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体控制：读取专辑封面失败（忽略）：" + ex.Message);
            ResetThumbnail();
        }
    }

    private void ResetThumbnail()
    {
        try
        {
            _thumbnail?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _thumbnail = null;
        _thumbnailKey = string.Empty;
        _accentColor = Color.Parse("#5A6B7B");
    }

    /// <summary>从封面采样主色调（跳步采样求平均，饱和度过低的像素跳过）。</summary>
    private static Color DominantColor(Bitmap bitmap)
    {
        try
        {
            var size = bitmap.PixelSize;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return Color.Parse("#5A6B7B");
            }

            var stride = size.Width * 4;
            var buffer = new byte[stride * size.Height];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                bitmap.CopyPixels(new Avalonia.PixelRect(0, 0, size.Width, size.Height),
                    handle.AddrOfPinnedObject(), buffer.Length, stride);
            }
            finally
            {
                handle.Free();
            }

            long sumR = 0, sumG = 0, sumB = 0;
            var count = 0;
            var stepX = Math.Max(1, size.Width / 16);
            var stepY = Math.Max(1, size.Height / 16);
            for (var y = 0; y < size.Height; y += stepY)
            {
                for (var x = 0; x < size.Width; x += stepX)
                {
                    var i = y * stride + x * 4; // BGRA
                    var b = buffer[i];
                    var g = buffer[i + 1];
                    var r = buffer[i + 2];
                    var a = buffer[i + 3];
                    if (a < 40)
                    {
                        continue;
                    }

                    sumR += r;
                    sumG += g;
                    sumB += b;
                    count++;
                }
            }

            if (count == 0)
            {
                return Color.Parse("#5A6B7B");
            }

            var cr = (byte)(sumR / count);
            var cg = (byte)(sumG / count);
            var cb = (byte)(sumB / count);

            // 太灰/太暗的封面给一点色彩兜底，否则氛围光看起来像脏灰。
            var max = Math.Max(cr, Math.Max(cg, cb));
            var min = Math.Min(cr, Math.Min(cg, cb));
            if (max - min < 24 || max < 40)
            {
                return Color.Parse("#5A6B7B");
            }

            return Color.FromArgb(255, cr, cg, cb);
        }
        catch
        {
            return Color.Parse("#5A6B7B");
        }
    }

    // ── 时间轴 ──────────────────────────────────────────────────────────────

    /// <summary>刷新播放进度（进度条定时器调用，只读、很便宜）。</summary>
    public void RefreshTimeline()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            var timeline = session.GetTimelineProperties();
            _position = timeline.Position;
            var total = timeline.EndTime - timeline.StartTime;
            _duration = total > TimeSpan.Zero ? total : timeline.EndTime;
        }
        catch
        {
            // 某些播放器不提供时间轴，保持旧值即可。
        }
    }

    /// <summary>拖拽进度条后跳转（TryChangePlaybackPositionAsync，参数是 100ns tick）。</summary>
    public Task<bool> SeekAsync(TimeSpan position)
    {
        var session = _session;
        if (session is null)
        {
            return Task.FromResult(false);
        }

        var ticks = Math.Max(0, position.Ticks);
        return Task.Run(async () =>
        {
            try
            {
                var ok = await session.TryChangePlaybackPositionAsync(ticks);
                if (ok)
                {
                    _position = position;
                    RaiseStateChanged();
                }

                return ok;
            }
            catch (Exception ex)
            {
                PluginLog.Warn("媒体控制：跳转进度失败：" + ex.Message);
                return false;
            }
        });
    }

    /// <summary>切换循环模式：列表循环 ↔ 单曲循环。</summary>
    public void CycleRepeat()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        var next = _repeatMode == MediaPlaybackAutoRepeatMode.List
            ? MediaPlaybackAutoRepeatMode.Track
            : MediaPlaybackAutoRepeatMode.List;

        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await session.TryChangeAutoRepeatModeAsync(next);
                if (ok)
                {
                    _repeatMode = next;
                    RaiseStateChanged();
                }
                else
                {
                    PluginLog.Warn("媒体控制：播放器拒绝了循环模式切换");
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warn("媒体控制：切换循环模式失败：" + ex.Message);
            }
        });
    }

    // ── 音量（虚拟按键，绝不动 API）──────────────────────────────────────────

    public void VolumeUp() => NativeMethods.TapKey(NativeMethods.VK_VOLUME_UP);

    public void VolumeDown() => NativeMethods.TapKey(NativeMethods.VK_VOLUME_DOWN);

    // ── 启动音乐软件 / 唤起歌词 ─────────────────────────────────────────────

    /// <summary>无播放时一键启动音乐软件。kind = "netease" / "qqmusic"。</summary>
    public static string LaunchMusicApp(string kind)
    {
        try
        {
            var paths = kind == "netease"
                ? new[]
                {
                    @"C:\Program Files (x86)\Netease\CloudMusic\cloudmusic.exe",
                    @"C:\Program Files\Netease\CloudMusic\cloudmusic.exe",
                    @"C:\Program Files (x86)\Netease\CloudMusic\CloudMusic.exe",
                }
                : new[]
                {
                    @"C:\Program Files (x86)\Tencent\QQMusic\QQMusic.exe",
                    @"C:\Program Files\Tencent\QQMusic\QQMusic.exe",
                };

            foreach (var path in paths)
            {
                if (File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    return kind == "netease" ? "正在启动网易云音乐…" : "正在启动 QQ 音乐…";
                }
            }

            // 没有固定路径就试 URI scheme（装到别处的也能拉起来）。
            var uri = kind == "netease" ? "orpheus://" : "qqmusic://";
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return kind == "netease" ? "正在唤起网易云音乐…" : "正在唤起 QQ 音乐…";
        }
        catch (Exception ex)
        {
            return "启动失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 尝试激活歌词窗口。
    /// 「实时歌词」是 ClassIsland 主窗口里的组件，通常没有独立窗口标题，
    /// 所以：先找标题含「实时歌词 / 歌词 / MediaIsland」的窗口，
    /// 找不到就退回 **ClassIsland 主窗口**（组件就在它里面）。
    /// </summary>
    public static string TryActivateLyrics()
    {
        try
        {
            IntPtr lyricsWindow = IntPtr.Zero;
            IntPtr classIslandWindow = IntPtr.Zero;

            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }

                var title = NativeMethods.GetWindowTitle(hWnd);
                if (string.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                if (title.Contains("实时歌词", StringComparison.Ordinal)
                    || title.Contains("歌词", StringComparison.Ordinal)
                    || title.Contains("MediaIsland", StringComparison.OrdinalIgnoreCase))
                {
                    lyricsWindow = hWnd;
                    return false;
                }

                if (classIslandWindow == IntPtr.Zero
                    && title.Contains("ClassIsland", StringComparison.OrdinalIgnoreCase))
                {
                    classIslandWindow = hWnd;
                }

                return true;
            }, IntPtr.Zero);

            var target = lyricsWindow != IntPtr.Zero ? lyricsWindow : classIslandWindow;
            if (target != IntPtr.Zero)
            {
                NativeMethods.SetForegroundWindow(target);
                return lyricsWindow != IntPtr.Zero
                    ? "已把歌词窗口置顶"
                    : "已把 ClassIsland 置顶（实时歌词组件在主窗口内）";
            }

            return "未找到歌词窗口，请确认 ClassIsland 已显示「实时歌词」组件";
        }
        catch (Exception ex)
        {
            return "唤起歌词失败：" + ex.Message;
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
