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
using Microsoft.Win32;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace ClassIsland.QuickActions.Services;

/// <summary>播放模式：顺序播放 / 列表循环 / 单曲循环 / 随机播放。</summary>
public enum MediaPlayMode
{
    Sequential,
    RepeatAll,
    RepeatOne,
    Shuffle,
}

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
    private bool _shuffleActive;
    private bool _shuffleSupported;
    private string _sourceAppId = string.Empty;
    private string _qqModeName = string.Empty;   // QQ 音乐原生模式名（SMTC 对随机/顺序谎报，必须走原生读）
    private TimeSpan _qqNativeTotal;             // QQ 原生进度条读到的总时长（SMTC 对本地文件可能给 0）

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

    /// <summary>当前播放模式（随机优先于循环模式）。QQ 音乐优先用原生界面读到的模式。</summary>
    public MediaPlayMode PlayMode
    {
        get
        {
            if (IsQqMusicSession && TryMapQqMode(_qqModeName) is { } qqMode)
            {
                return qqMode;
            }

            return _shuffleActive
                ? MediaPlayMode.Shuffle
                : _repeatMode switch
                {
                    MediaPlaybackAutoRepeatMode.Track => MediaPlayMode.RepeatOne,
                    MediaPlaybackAutoRepeatMode.List => MediaPlayMode.RepeatAll,
                    _ => MediaPlayMode.Sequential,
                };
        }
    }

    private static MediaPlayMode? TryMapQqMode(string modeName) => modeName switch
    {
        QqMusicBridge.ModeRepeatAll => MediaPlayMode.RepeatAll,
        QqMusicBridge.ModeRepeatOne => MediaPlayMode.RepeatOne,
        QqMusicBridge.ModeShuffle => MediaPlayMode.Shuffle,
        QqMusicBridge.ModeSequential => MediaPlayMode.Sequential,
        _ => null,
    };

    /// <summary>当前模式的短中文标签（2 字，给侧边栏按钮用）。</summary>
    public string PlayModeLabel => PlayMode switch
    {
        MediaPlayMode.RepeatAll => "列表",
        MediaPlayMode.RepeatOne => "单曲",
        MediaPlayMode.Shuffle => "随机",
        _ => "顺序",
    };

    /// <summary>当前模式的完整中文名（状态栏/提示用）。</summary>
    public string PlayModeFullName => PlayMode switch
    {
        MediaPlayMode.RepeatAll => "列表循环",
        MediaPlayMode.RepeatOne => "单曲循环",
        MediaPlayMode.Shuffle => "随机播放",
        _ => "顺序播放",
    };

    public bool IsShuffleActive => _shuffleActive;

    /// <summary>播放器是否声明支持随机切换（SMTC Controls.IsShuffleEnabled）。</summary>
    public bool CanShuffle => _shuffleSupported || IsQqMusicSession;

    /// <summary>当前会话来源应用 ID（例如 QQMusic.exe），用于诊断与特殊适配。</summary>
    public string SourceAppId => _sourceAppId;

    /// <summary>正在播放的是否为 QQ 音乐（SMTC 对它的循环/随机与进度跳转支持不完整）。</summary>
    public bool IsQqMusicSession => _sourceAppId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)
                                    || _sourceAppId.Contains("QQ音乐", StringComparison.Ordinal);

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
        _qqModeName = string.Empty;
        _qqNativeTotal = TimeSpan.Zero;
        try
        {
            _sourceAppId = session?.SourceAppUserModelId ?? string.Empty;
        }
        catch
        {
            _sourceAppId = string.Empty;
        }

        if (session is not null && IsQqMusicSession)
        {
            // QQ 音乐的原生模式（含随机）只能从界面读：后台读一次，读回来再刷新 UI。
            _ = RefreshQqModeAsync(session);
        }

        if (session is null)
        {
            Title = string.Empty;
            Artist = string.Empty;
            IsPlaying = false;
            ResetThumbnail();
            _position = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            _repeatMode = MediaPlaybackAutoRepeatMode.None;
            _shuffleActive = false;
            _shuffleSupported = false;
            _sourceAppId = string.Empty;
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
            var originalTitle = Title;
            var props = await session.TryGetMediaPropertiesAsync();
            var newTitle = props?.Title ?? string.Empty;
            Title = newTitle;
            Artist = props?.Artist ?? string.Empty;
            if (!string.Equals(originalTitle, newTitle, StringComparison.Ordinal))
            {
                // 换歌：上一首的原生时长作废
                _qqNativeTotal = TimeSpan.Zero;
            }

            await LoadThumbnailAsync(props?.Thumbnail);
            RaiseStateChanged();
        }
        catch (Exception ex)
        {
            // 歌切到一半会话被关掉是常态，降级成空信息即可。
            PluginLog.Warn("媒体控制：读取曲目信息失败：" + ex.Message);
        }
    }

    /// <summary>主动重读一次播放状态 / 循环 / 随机（自检与界面刷新用）。</summary>
    public void RefreshPlaybackInfo()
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

            _shuffleActive = info?.IsShuffleActive ?? false;
            _shuffleSupported = info?.Controls?.IsShuffleEnabled == true;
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
            if (total <= TimeSpan.Zero)
            {
                total = timeline.EndTime;
            }

            if (IsQqMusicSession)
            {
                // QQ 本地文件 SMTC 时长可能为 0：别把原生读到的总时长冲掉
                if (total > TimeSpan.Zero)
                {
                    _duration = total;
                }
                else if (_qqNativeTotal > TimeSpan.Zero)
                {
                    _duration = _qqNativeTotal;
                }
            }
            else
            {
                _duration = total;
            }
        }
        catch
        {
            // 某些播放器不提供时间轴，保持旧值即可。
        }
    }

    /// <summary>
    /// 拖拽进度条后跳转。普通播放器走 SMTC（100ns tick）；
    /// QQ 音乐的 SMTC 跳转是假成功（返回 true 但进度不动），走原生滑块点击。
    /// <paramref name="ratio"/> 是用户拖到的比例（0~1）：QQ 直接用比例点原生进度条，
    /// 不依赖 SMTC 给出的总时长（本地文件可能为 0 或滞后），保证落点跟手。
    /// </summary>
    public Task<bool> SeekAsync(TimeSpan position, double? ratio = null)
    {
        var session = _session;
        if (session is null)
        {
            return Task.FromResult(false);
        }

        if (position < TimeSpan.Zero)
        {
            position = TimeSpan.Zero;
        }

        var duration = _duration;
        if (duration > TimeSpan.Zero && position > duration)
        {
            position = duration;
        }

        if (IsQqMusicSession)
        {
            var target = position;
            var targetRatio = ratio ?? (duration > TimeSpan.Zero
                ? Math.Clamp(target.TotalSeconds / duration.TotalSeconds, 0, 1)
                : 0);
            targetRatio = Math.Clamp(targetRatio, 0, 1);

            return Task.Run(() =>
            {
                try
                {
                    if (!QqMusicBridge.TryFindWindow(out var hwnd))
                    {
                        PluginLog.Warn("媒体控制：QQ 音乐原生跳转失败：未找到主窗口");
                        return false;
                    }

                    var ok = QqMusicBridge.TrySeekByRatio(hwnd, targetRatio,
                        out var actual, out var total, out var error);
                    if (!ok)
                    {
                        // 绝不回退 SMTC：QQ 音乐的 SMTC 跳转返回 true 但进度不动，会把失败伪装成成功
                        PluginLog.Warn($"媒体控制：QQ 音乐原生跳转失败（比例 {targetRatio:F3}）：{error}");
                        return false;
                    }

                    if (total > 0)
                    {
                        _qqNativeTotal = TimeSpan.FromSeconds(total);
                        _duration = _qqNativeTotal;
                    }

                    _position = TimeSpan.FromSeconds(Math.Max(0, actual));
                    PluginLog.Info($"媒体控制：QQ 音乐原生跳转成功（比例 {targetRatio:F3}，目标 {targetRatio * total:F1}s，读回 {actual:F1}s / 总长 {total:F1}s）");
                    RaiseStateChanged();
                    return true;
                }
                catch (Exception ex)
                {
                    PluginLog.Warn("媒体控制：QQ 音乐原生跳转异常：" + ex.Message);
                    return false;
                }
            });
        }

        return Task.Run(() => SeekViaSmtcAsync(session, position));
    }

    private async Task<bool> SeekViaSmtcAsync(GlobalSystemMediaTransportControlsSession session, TimeSpan position)
    {
        try
        {
            var ok = await session.TryChangePlaybackPositionAsync(Math.Max(0, position.Ticks));
            if (ok)
            {
                _position = position;
                RaiseStateChanged();
            }
            else
            {
                PluginLog.Warn("媒体控制：播放器拒绝进度跳转（返回 false）");
            }

            return ok;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体控制：跳转进度失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 轮换播放模式：顺序播放 → 列表循环 → 单曲循环 → 随机播放 → 顺序播放。
    /// 走系统 SMTC；播放器声明不支持随机时自动跳过随机那一档。
    /// </summary>
    public async Task<string> CyclePlayModeAsync()
    {
        var session = _session;
        if (session is null)
        {
            return "暂未检测到媒体会话";
        }

        if (IsQqMusicSession)
        {
            return await CycleQqPlayModeAsync();
        }

        // 以最新系统状态为准（用户可能刚在播放器里改过模式）。
        RefreshPlaybackInfo();

        var target = NextPlayMode(PlayMode, _shuffleSupported);
        var ok = await ApplyPlayModeAsync(session, target);

        if (!ok && target == MediaPlayMode.Shuffle)
        {
            // 播放器不接随机开关：退回顺序播放，别卡死在这一档。
            target = MediaPlayMode.Sequential;
            ok = await ApplyPlayModeAsync(session, target);
        }

        var label = PlayModeToName(target);
        if (ok)
        {
            PluginLog.Info($"媒体控制：播放模式 → {label}");
            return $"播放模式：{label}";
        }

        RefreshPlaybackInfo();
        RaiseStateChanged();
        return "该播放器不支持切换播放模式";
    }

    private async Task<string> CycleQqPlayModeAsync()
    {
        var result = await Task.Run(() =>
        {
            var ok = QqMusicBridge.TryCycleMode(out var mode, out var error);
            return (Ok: ok, Mode: mode, Error: error);
        });

        if (!result.Ok)
        {
            PluginLog.Warn("媒体控制：QQ 音乐切换播放模式失败：" + result.Error);
            return "播放模式切换失败：" + result.Error;
        }

        _qqModeName = result.Mode;
        RaiseStateChanged();

        // 后台再读一次确认（UIA 慢，不阻塞按钮反馈）
        if (_session is { } session)
        {
            _ = RefreshQqModeAsync(session);
        }

        var label = PlayModeFullName;
        PluginLog.Info($"媒体控制：播放模式 → {label}");
        return $"播放模式：{label}";
    }

    private async Task RefreshQqModeAsync(GlobalSystemMediaTransportControlsSession forSession)
    {
        try
        {
            await Task.Delay(350);
            var result = await Task.Run(() =>
            {
                var ok = QqMusicBridge.TryReadMode(out var mode, out var error);
                return (Ok: ok, Mode: mode, Error: error);
            });

            if (!ReferenceEquals(_session, forSession))
            {
                return;
            }

            if (!result.Ok)
            {
                PluginLog.Warn("媒体控制：QQ 音乐读取播放模式失败：" + result.Error);
                return;
            }

            if (!string.Equals(_qqModeName, result.Mode, StringComparison.Ordinal))
            {
                _qqModeName = result.Mode;
                RaiseStateChanged();
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("媒体控制：QQ 音乐读取播放模式异常：" + ex.Message);
        }
    }

    private static MediaPlayMode NextPlayMode(MediaPlayMode current, bool shuffleSupported)
    {
        return current switch
        {
            MediaPlayMode.Sequential => MediaPlayMode.RepeatAll,
            MediaPlayMode.RepeatAll => MediaPlayMode.RepeatOne,
            MediaPlayMode.RepeatOne => shuffleSupported ? MediaPlayMode.Shuffle : MediaPlayMode.Sequential,
            _ => MediaPlayMode.Sequential,
        };
    }

    private static string PlayModeToName(MediaPlayMode mode) => mode switch
    {
        MediaPlayMode.RepeatAll => "列表循环",
        MediaPlayMode.RepeatOne => "单曲循环",
        MediaPlayMode.Shuffle => "随机播放",
        _ => "顺序播放",
    };

    private async Task<bool> ApplyPlayModeAsync(GlobalSystemMediaTransportControlsSession session, MediaPlayMode target)
    {
        var wantShuffle = target == MediaPlayMode.Shuffle;
        var wantRepeat = target switch
        {
            MediaPlayMode.RepeatAll => MediaPlaybackAutoRepeatMode.List,
            MediaPlayMode.RepeatOne => MediaPlaybackAutoRepeatMode.Track,
            MediaPlayMode.Shuffle => MediaPlaybackAutoRepeatMode.List,
            _ => MediaPlaybackAutoRepeatMode.None,
        };

        var ok = true;

        if (wantShuffle != _shuffleActive)
        {
            try
            {
                var accepted = await session.TryChangeShuffleActiveAsync(wantShuffle);
                if (accepted)
                {
                    _shuffleActive = wantShuffle;
                }
                else
                {
                    ok = false;
                    PluginLog.Warn($"媒体控制：播放器拒绝切换随机播放（目标={wantShuffle}）");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                PluginLog.Warn("媒体控制：切换随机播放失败：" + ex.Message);
            }
        }

        if (wantRepeat != _repeatMode)
        {
            try
            {
                var accepted = await session.TryChangeAutoRepeatModeAsync(wantRepeat);
                if (accepted)
                {
                    _repeatMode = wantRepeat;
                }
                else
                {
                    ok = false;
                    PluginLog.Warn($"媒体控制：播放器拒绝切换循环模式（目标={wantRepeat}）");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                PluginLog.Warn("媒体控制：切换循环模式失败：" + ex.Message);
            }
        }

        if (ok)
        {
            RaiseStateChanged();
        }

        return ok;
    }

    // ── 音量（虚拟按键，绝不动 API）──────────────────────────────────────────

    public void VolumeUp() => NativeMethods.TapKey(NativeMethods.VK_VOLUME_UP);

    public void VolumeDown() => NativeMethods.TapKey(NativeMethods.VK_VOLUME_DOWN);

    // ── 启动音乐软件 / 唤起歌词 ─────────────────────────────────────────────

    /// <summary>无播放时一键启动音乐软件。kind = "netease" / "qqmusic"。</summary>
    public static string LaunchMusicApp(string kind)
    {
        var isQq = !string.Equals(kind, "netease", StringComparison.OrdinalIgnoreCase);
        var display = isQq ? "QQ 音乐" : "网易云音乐";
        try
        {
            var path = ResolveMusicAppPath(isQq);
            if (path is not null)
            {
                var dir = Path.GetDirectoryName(path);
                Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = string.IsNullOrEmpty(dir) ? null : dir,
                });
                PluginLog.Info($"媒体控制：已启动 {display}（{path}）");
                return isQq ? "正在启动 QQ 音乐…" : "正在启动网易云音乐…";
            }

            // 没找到 exe：最后才试 URI scheme（只有装了协议处理才会成功；本机 QQ 音乐没注册 qqmusic://）。
            var scheme = isQq ? "qqmusic" : "orpheus";
            if (IsSchemeRegistered(scheme))
            {
                Process.Start(new ProcessStartInfo(isQq ? "qqmusic://" : "orpheus://") { UseShellExecute = true });
                PluginLog.Info($"媒体控制：已用协议唤起 {display}（{scheme}://）");
                return isQq ? "正在唤起 QQ 音乐…" : "正在唤起网易云音乐…";
            }

            PluginLog.Warn($"媒体控制：未找到 {display} 安装位置（已查 App Paths / 卸载表 / 各盘常见目录 / 开始菜单快捷方式）");
            return $"未找到 {display}，请确认已安装";
        }
        catch (Exception ex)
        {
            PluginLog.Warn($"媒体控制：启动{display}失败：{ex.Message}");
            return "启动失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 找音乐软件的真实 exe：App Paths → 卸载表（QQ 音乐只登记这里，如 D://QQMusic）→
    /// 各固定盘常见目录 → 开始菜单快捷方式。返回 .lnk 时也能直接 ShellExecute。
    /// </summary>
    private static string? ResolveMusicAppPath(bool qqMusic)
    {
        var exe = qqMusic ? "QQMusic.exe" : "cloudmusic.exe";
        var names = qqMusic
            ? new[] { "QQ音乐", "QQMusic" }
            : new[] { "网易云音乐", "CloudMusic", "Netease" };

        // 1) App Paths（网易云会写这里；QQ 音乐通常不写）
        foreach (var fromMachine in new[] { true, false })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(
                        fromMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view);
                    using var key = baseKey.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                    var resolved = NormalizeExePath(key?.GetValue(null) as string, exe);
                    if (resolved is not null)
                    {
                        return resolved;
                    }
                }
                catch
                {
                    // 忽略单个注册表分支
                }
            }
        }

        // 2) 卸载表：InstallLocation / DisplayIcon（QQ 音乐 22.x 只在这里登记 D://QQMusic）
        foreach (var fromMachine in new[] { true, false })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(
                        fromMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view);
                    using var uninstall = baseKey.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall is null)
                    {
                        continue;
                    }

                    foreach (var subName in uninstall.GetSubKeyNames())
                    {
                        using var sub = uninstall.OpenSubKey(subName);
                        if (sub is null)
                        {
                            continue;
                        }

                        var displayName = sub.GetValue("DisplayName") as string ?? string.Empty;
                        if (!ContainsAny(displayName, names))
                        {
                            continue;
                        }

                        var fromIcon = NormalizeExePath(sub.GetValue("DisplayIcon") as string, exe);
                        if (fromIcon is not null)
                        {
                            return fromIcon;
                        }

                        var location = (sub.GetValue("InstallLocation") as string ?? string.Empty).Trim().Trim('"');
                        if (location.Length > 0)
                        {
                            var candidate = NormalizeExePath(Path.Combine(location, exe), exe);
                            if (candidate is not null)
                            {
                                return candidate;
                            }
                        }
                    }
                }
                catch
                {
                    // 忽略
                }
            }
        }

        // 3) 各固定盘常见安装目录（不猜 C 盘：D://QQMusic、D://CloudMusic 这类同样能命中）
        string[] relativePaths = qqMusic
            ? new[]
            {
                @"QQMusic\QQMusic.exe",
                @"Tencent\QQMusic\QQMusic.exe",
                @"Program Files\Tencent\QQMusic\QQMusic.exe",
                @"Program Files (x86)\Tencent\QQMusic\QQMusic.exe",
                @"Program Files\QQMusic\QQMusic.exe",
                @"Program Files (x86)\QQMusic\QQMusic.exe",
                @"Program Files\Tencent\QQMusic\Bin\QQMusic.exe",
            }
            : new[]
            {
                @"CloudMusic\cloudmusic.exe",
                @"Netease\CloudMusic\cloudmusic.exe",
                @"NetEase\CloudMusic\cloudmusic.exe",
                @"Program Files\Netease\CloudMusic\cloudmusic.exe",
                @"Program Files (x86)\Netease\CloudMusic\cloudmusic.exe",
                @"Program Files\NetEase\CloudMusic\cloudmusic.exe",
                @"Program Files (x86)\NetEase\CloudMusic\cloudmusic.exe",
            };

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                foreach (var rel in relativePaths)
                {
                    try
                    {
                        var candidate = Path.Combine(drive.RootDirectory.FullName, rel);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch
                    {
                        // 忽略无权限目录
                    }
                }
            }
        }
        catch
        {
            // 忽略
        }

        // 4) 开始菜单快捷方式（返回 .lnk 也能直接 ShellExecute）
        try
        {
            var menuRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            };
            foreach (var root in menuRoots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    continue;
                }

                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    if (!ContainsAny(name, names))
                    {
                        continue;
                    }

                    // 跳过卸载快捷方式，别把卸载器当播放器启动
                    if (name.Contains("卸载", StringComparison.Ordinal)
                        || name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    return lnk;
                }
            }
        }
        catch
        {
            // 忽略
        }

        return null;
    }

    private static bool ContainsAny(string text, string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把注册表里的值整理成存在的 exe（DisplayIcon 可能带 ",0" 后缀，也可能是目录）。</summary>
    private static string? NormalizeExePath(string? raw, string? preferExeName = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        var comma = value.LastIndexOf(',');
        if (comma > 0 && int.TryParse(value[(comma + 1)..].Trim(), out _))
        {
            value = value[..comma];
        }

        value = value.Trim().Trim('"');
        if (value.Length == 0)
        {
            return null;
        }

        if (Directory.Exists(value))
        {
            if (preferExeName is null)
            {
                return null;
            }

            var inDir = Path.Combine(value, preferExeName);
            return File.Exists(inDir) ? inDir : null;
        }

        if (File.Exists(value))
        {
            var ext = Path.GetExtension(value);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static bool IsSchemeRegistered(string scheme)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(scheme);
            return key is not null;
        }
        catch
        {
            return false;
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
