// ─── QQ 音乐原生桥（WPF UIAutomation + 窗口消息）─────────────────────────
// 为什么 QQ 音乐不能只走 SMTC（本机 22.81 实测）：
//   · TryChangePlaybackPositionAsync 返回 true，但进度条压根不动（假成功）；
//   · TryChangeShuffleActiveAsync(true) 返回 true，但读回 IsShuffleActive 仍是 false，
//     播放器也不声明 IsShuffleEnabled —— 随机播放被吞掉；
//   · 只有 AutoRepeatMode（列表/单曲/关闭）是真生效的。
// Melos 的做法是直接操作 QQ 音乐原生控件，这里按同样思路做了精简移植：
//   · 进度：用 UIA 找到底部「已播时钟 | 轨道 Pane | 总时长」三件套，按比例向主窗口
//     发送 WM_MOUSEMOVE / WM_LBUTTONDOWN / WM_LBUTTONUP（QQ 的 TXGui 滑块能接受）；
//     点完用原生时钟回读确认，没跳再补点一次。
//   · 播放模式：读右下角模式按钮（顺序播放/列表循环/单曲循环/随机播放）的名字，
//     向按钮发点击 → QQ 弹出模式菜单（独立 HWND）→ 用 WindowFromPoint 找到弹窗
//     再点目标项；不依赖 /playmode 命令行（22.81 实测无效）。
// 说明：UI Automation 跨进程查询较慢（本机 QQ 22.81 全树查询约 0.7~1 秒），
// 所以模式读取缓存、进度条几何缓存，只在附着的首次读/窗口尺寸变化后重查。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Services;

internal static class QqMusicBridge
{
    public const string ModeSequential = "顺序播放";
    public const string ModeRepeatAll = "列表循环";
    public const string ModeRepeatOne = "单曲循环";
    public const string ModeShuffle = "随机播放";

    public static readonly string[] ModeNames =
        { ModeSequential, ModeRepeatAll, ModeRepeatOne, ModeShuffle };

    private static readonly object Gate = new();

    private static IntPtr _cachedWindow;
    private static DateTime _windowAt;

    private static AutomationElement? _modeButton;
    private static string _modeName = string.Empty;
    private static DateTime _modeAt;

    private static IntPtr _barWindow;
    private static int _barClientWidth;
    private static int _barClientHeight;
    private static int _barDpi;
    private static BarInfo? _bar;
    private static double _barDurationSeconds;
    private static AutomationElement? _elapsedElement;
    private static AutomationElement? _trackElement;
    private static DateTime _barAt;

    public static string NextMode(string current) => current switch
    {
        ModeSequential => ModeRepeatAll,
        ModeRepeatAll => ModeRepeatOne,
        ModeRepeatOne => ModeShuffle,
        ModeShuffle => ModeSequential,
        _ => ModeSequential,
    };

    /// <summary>把模式名映射成短标签（给界面按钮用）。</summary>
    public static string ToShortLabel(string mode) => mode switch
    {
        ModeRepeatAll => "列表",
        ModeRepeatOne => "单曲",
        ModeShuffle => "随机",
        _ => "顺序",
    };

    // ── 窗口定位 ──────────────────────────────────────────────────────────

    /// <summary>找到 QQ 音乐主窗口（类名 TXGuiFoundation 且足够大；弹窗/歌词窗都很小会被排除）。</summary>
    public static bool TryFindWindow(out IntPtr window)
    {
        if (_cachedWindow != IntPtr.Zero && IsWindow(_cachedWindow)
            && (DateTime.UtcNow - _windowAt).TotalSeconds < 5)
        {
            window = _cachedWindow;
            return true;
        }

        var pids = new HashSet<uint>();
        try
        {
            foreach (var p in Process.GetProcessesByName("QQMusic"))
            {
                pids.Add((uint)p.Id);
            }
        }
        catch
        {
            // 忽略
        }

        if (pids.Count == 0)
        {
            window = IntPtr.Zero;
            return false;
        }

        var best = IntPtr.Zero;
        long bestArea = 0;
        EnumWindows((h, _) =>
        {
            try
            {
                GetWindowThreadProcessId(h, out var pid);
                if (!pids.Contains(pid))
                {
                    return true;
                }

                var cls = new StringBuilder(128);
                GetClassNameW(h, cls, cls.Capacity);
                if (!cls.ToString().Contains("TXGuiFoundation", StringComparison.Ordinal))
                {
                    return true;
                }

                GetWindowRect(h, out var r);
                var w = r.Right - r.Left;
                var ht = r.Bottom - r.Top;
                if (w < 500 || ht < 300)
                {
                    return true;
                }

                var area = (long)w * ht;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = h;
                }
            }
            catch
            {
                // 忽略单个窗口
            }

            return true;
        }, IntPtr.Zero);

        window = best;
        if (best != IntPtr.Zero)
        {
            _cachedWindow = best;
            _windowAt = DateTime.UtcNow;
        }

        return best != IntPtr.Zero;
    }

    // ── 播放模式 ──────────────────────────────────────────────────────────

    /// <summary>从 QQ 音乐原生界面读取当前播放模式（按钮名）。</summary>
    public static bool TryReadMode(out string mode, out string error)
    {
        mode = string.Empty;
        error = string.Empty;

        if (!TryFindWindow(out var window))
        {
            error = "未找到 QQ 音乐主窗口";
            return false;
        }

        var prevDpi = IntPtr.Zero;
        try
        {
            prevDpi = EnterWindowDpi(window);
            var root = AutomationElement.FromHandle(window);
            if (!TryFindModeButton(root, out var button, out var name))
            {
                error = "未找到播放模式按钮";
                return false;
            }

            _modeButton = button;
            _modeName = name;
            _modeAt = DateTime.UtcNow;
            mode = name;
            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
        finally
        {
            RestoreDpi(prevDpi);
        }
    }

    /// <summary>读取当前模式（必要时查找）；供切换逻辑用。</summary>
    public static bool TryGetCachedOrReadMode(out string mode, out string error)
    {
        lock (Gate)
        {
            if (_modeName.Length > 0 && (DateTime.UtcNow - _modeAt).TotalSeconds < 2)
            {
                mode = _modeName;
                error = string.Empty;
                return true;
            }

            return TryReadMode(out mode, out error);
        }
    }

    /// <summary>
    /// 切到下一个播放模式：顺序播放 → 列表循环 → 单曲循环 → 随机播放 → 顺序播放。
    /// 通过原生菜单点击实现（不依赖 SMTC 的随机/循环，也不依赖 /playmode 命令行）。
    /// </summary>
    public static bool TryCycleMode(out string newMode, out string error)
    {
        newMode = string.Empty;
        error = string.Empty;

        lock (Gate)
        {
            if (!TryGetCachedOrReadMode(out var current, out error))
            {
                return false;
            }

            var target = NextMode(current);
            return TrySelectModeCore(target, out newMode, out error);
        }
    }

    /// <summary>直接指定目标模式（自检用；正常交互走 TryCycleMode）。</summary>
    public static bool TrySelectMode(string target, out string newMode, out string error)
    {
        lock (Gate)
        {
            return TrySelectModeCore(target, out newMode, out error);
        }
    }

    private static bool TrySelectModeCore(string target, out string newMode, out string error)
    {
        newMode = string.Empty;
        error = string.Empty;

        if (!TryFindWindow(out var window))
        {
            error = "未找到 QQ 音乐主窗口";
            return false;
        }

        var prevDpi = IntPtr.Zero;
        try
        {
            prevDpi = EnterWindowDpi(window);
            var root = AutomationElement.FromHandle(window);

            if (_modeButton is null || (DateTime.UtcNow - _modeAt).TotalSeconds > 30)
            {
                if (!TryFindModeButton(root, out var found, out var currentName))
                {
                    error = "未找到播放模式按钮";
                    return false;
                }

                _modeButton = found;
                _modeName = currentName;
                _modeAt = DateTime.UtcNow;
            }

            var rect = _modeButton is null ? System.Windows.Rect.Empty : CurrentRect(_modeButton);
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                // 缓存的按钮元素失效（换歌/重开窗口）→ 重找一次
                if (!TryFindModeButton(root, out var refreshed, out var refreshedName))
                {
                    error = "未找到播放模式按钮";
                    return false;
                }

                _modeButton = refreshed;
                _modeName = refreshedName;
                _modeAt = DateTime.UtcNow;
                rect = CurrentRect(_modeButton);
            }

            if (rect.Width <= 0 || rect.Height <= 0)
            {
                error = "播放模式按钮不可见";
                return false;
            }

            GetWindowThreadProcessId(window, out var pid);

            // 1) 如果菜单（独立弹窗 HWND）已经在屏幕上就直接用；否则点模式按钮弹出来
            var popup = FindModePopup(pid, window);
            if (popup == IntPtr.Zero)
            {
                ClickScreen(window, (int)Math.Round(rect.Left + rect.Width / 2),
                    (int)Math.Round(rect.Top + rect.Height / 2));
            }

            // 2) 等弹窗出现，并在**弹窗自己的 UIA 树**里找菜单项（之前在主窗口树里找，永远找不到）
            AutomationElement? item = null;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1500)
            {
                Thread.Sleep(70);
                popup = FindModePopup(pid, window);
                if (popup == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    var popupRoot = AutomationElement.FromHandle(popup);
                    item = popupRoot.FindFirst(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                        new PropertyCondition(AutomationElement.NameProperty, target)));
                    item ??= popupRoot.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty, target));
                }
                catch
                {
                    item = null;
                }

                if (item is not null)
                {
                    break;
                }
            }

            if (popup == IntPtr.Zero)
            {
                error = "未找到播放模式菜单窗口";
                return false;
            }

            if (item is null)
            {
                error = $"模式菜单里没有「{target}」";
                CloseModePopup(popup);
                return false;
            }

            // 3) 菜单是独立弹窗 HWND：用它自己的坐标点菜单项
            var irect = item.Current.BoundingRectangle;
            var sx = (int)Math.Round(irect.Left + irect.Width / 2);
            var sy = (int)Math.Round(irect.Top + irect.Height / 2);
            Thread.Sleep(60);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ClickScreen(popup, sx, sy);
                Thread.Sleep(180);

                if (FindModePopup(pid, window) == IntPtr.Zero)
                {
                    // 菜单已关：回读模式按钮名字确认真的切过去了
                    if (TryVerifyMode(window, target, out var actual))
                    {
                        _modeName = target;
                        _modeAt = DateTime.UtcNow;
                        newMode = target;
                        PluginLog.Info($"QQ 音乐：播放模式 → {target}");
                        return true;
                    }

                    error = $"已点击「{target}」，但读回仍是「{_modeName}」";
                    newMode = _modeName;
                    return false;
                }

                popup = FindModePopup(pid, window);
                if (popup == IntPtr.Zero)
                {
                    break;
                }
            }

            CloseModePopup(popup);
            error = $"播放模式菜单未能确认选择「{target}」";
            return false;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
        finally
        {
            RestoreDpi(prevDpi);
        }
    }

    /// <summary>找到 QQ 音乐的播放模式菜单（同进程、可见、独立 TXGuiFoundation 小窗，标题「播放模式选择」）。</summary>
    private static IntPtr FindModePopup(uint pid, IntPtr mainWindow)
    {
        var best = IntPtr.Zero;
        var fallback = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            try
            {
                if (h == mainWindow || h == IntPtr.Zero || !IsWindowVisible(h))
                {
                    return true;
                }

                GetWindowThreadProcessId(h, out var p);
                if (p != pid)
                {
                    return true;
                }

                var cls = new StringBuilder(128);
                GetClassNameW(h, cls, cls.Capacity);
                if (!cls.ToString().Contains("TXGuiFoundation", StringComparison.Ordinal))
                {
                    return true;
                }

                var title = new StringBuilder(128);
                GetWindowTextW(h, title, title.Capacity);
                if (title.ToString().Contains("播放模式", StringComparison.Ordinal))
                {
                    best = h;
                    return false;
                }

                GetWindowRect(h, out var r);
                var w = r.Right - r.Left;
                var ht = r.Bottom - r.Top;
                if (w >= 90 && w <= 420 && ht >= 90 && ht <= 560 && fallback == IntPtr.Zero)
                {
                    fallback = h;
                }
            }
            catch
            {
                // 忽略单个窗口
            }

            return true;
        }, IntPtr.Zero);

        return best != IntPtr.Zero ? best : fallback;
    }

    private static void CloseModePopup(IntPtr popup)
    {
        if (popup == IntPtr.Zero)
        {
            return;
        }

        // 关闭菜单，别把弹窗留在屏幕上
        PostMessageW(popup, 0x0100, (IntPtr)0x1B, IntPtr.Zero);
        PostMessageW(popup, 0x0101, (IntPtr)0x1B, IntPtr.Zero);
    }

    /// <summary>点击菜单项后，用缓存/新找的模式按钮元素确认名字真的变成 target。</summary>
    private static bool TryVerifyMode(IntPtr window, string target, out string actual)
    {
        actual = string.Empty;
        for (var i = 0; i < 8; i++)
        {
            Thread.Sleep(70);
            try
            {
                if (_modeButton is not null)
                {
                    var text = (_modeButton.Current.Name ?? string.Empty).Trim();
                    foreach (var candidate in ModeNames)
                    {
                        if (string.Equals(text, candidate, StringComparison.Ordinal))
                        {
                            actual = candidate;
                            break;
                        }
                    }

                    if (actual == target)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                _modeButton = null;
            }
        }

        try
        {
            var root = AutomationElement.FromHandle(window);
            if (TryFindModeButton(root, out var fresh, out var freshName))
            {
                _modeButton = fresh;
                actual = freshName;
                if (freshName == target)
                {
                    return true;
                }
            }
        }
        catch
        {
            // 保持旧判断
        }

        return actual == target;
    }

    /// <summary>用缓存的模式按钮元素快速读当前模式名（不做整树查询）。</summary>
    private static bool TryReadModeNameFast(out string name)
    {
        name = string.Empty;
        var button = _modeButton;
        if (button is null)
        {
            return false;
        }

        try
        {
            var text = (button.Current.Name ?? string.Empty).Trim();
            foreach (var candidate in ModeNames)
            {
                if (string.Equals(text, candidate, StringComparison.Ordinal))
                {
                    name = candidate;
                    return true;
                }
            }

            return false;
        }
        catch
        {
            _modeButton = null;   // 元素失效（QQ 重启/窗口重建）→ 下次整树重找
            return false;
        }
    }

    private static bool TryFindModeButton(AutomationElement root, out AutomationElement button, out string name)
    {
        button = null!;
        name = string.Empty;

        var nameConditions = new Condition[ModeNames.Length];
        for (var i = 0; i < ModeNames.Length; i++)
        {
            nameConditions[i] = new PropertyCondition(AutomationElement.NameProperty, ModeNames[i]);
        }

        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(nameConditions));

        var found = root.FindFirst(TreeScope.Descendants, condition);
        if (found is null)
        {
            return false;
        }

        var text = (found.Current.Name ?? string.Empty).Trim();
        foreach (var candidate in ModeNames)
        {
            if (string.Equals(text, candidate, StringComparison.Ordinal))
            {
                button = found;
                name = candidate;
                return true;
            }
        }

        return false;
    }

    // ── 进度条（原生滑块）────────────────────────────────────────────────

    /// <summary>
    /// 按比例点 QQ 音乐原生进度条（0~1）。不依赖本地/流媒体时长，也不依赖 SMTC 的时间轴；
    /// 点完用原生时钟回读确认，没跳再补点一次。
    /// </summary>
    public static bool TrySeekByRatio(IntPtr window, double ratio,
        out double actualSeconds, out double totalSeconds, out string error)
    {
        actualSeconds = 0;
        totalSeconds = 0;
        error = string.Empty;
        // 最右端 0.5% 在 QQ 里挨着「下一首」边界：点到 1.0 有时会直接切歌，留一点余量
        ratio = Math.Min(Math.Max(ratio, 0), 0.995);

        lock (Gate)
        {
            var prevDpi = IntPtr.Zero;
            try
            {
                prevDpi = EnterWindowDpi(window);
                if (!EnsureBarWithRetry(window, out error))
                {
                    return false;
                }

                totalSeconds = _bar!.Value.DurationSeconds;
                var target = ratio * totalSeconds;
                var tolerance = Math.Max(1.2, totalSeconds * 0.008);

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    // 每次点击前拿最新几何：缓存元素失效时自动重找
                    if (!EnsureBar(window, out error))
                    {
                        Thread.Sleep(120);
                        if (!EnsureBarWithRetry(window, out error))
                        {
                            return false;
                        }
                    }

                    var bar = _bar!.Value;
                    totalSeconds = bar.DurationSeconds;
                    target = ratio * totalSeconds;
                    tolerance = Math.Max(1.2, totalSeconds * 0.008);
                    var x = bar.X + (int)Math.Round((bar.Width - 1) * ratio);
                    var y = bar.Y;

                    // 鼠标消息之间留一点间隔：连发在高负载时会被 TXGui 丢掉
                    PluginLog.Info($"QQ 音乐：点击进度条 x={x} y={y}（比例 {ratio:F3}，目标 {target:F1}s，第 {attempt + 1} 次）");
                    SendPointer(window, 0x0200, 0, x, y);   // WM_MOUSEMOVE：对齐 TXGui 悬停命中区
                    Thread.Sleep(25);
                    SendPointer(window, 0x0201, 1, x, y);   // WM_LBUTTONDOWN
                    Thread.Sleep(30);
                    SendPointer(window, 0x0202, 0, x, y);   // WM_LBUTTONUP

                    // QQ 的时钟文本更新有约 1.2 秒延迟，等待窗口要盖住它，否则会白白补点第二次
                    var wait = attempt == 0 ? 1700 : 1100;
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < wait)
                    {
                        Thread.Sleep(80);
                        if (TryReadElapsed(out var elapsed, allowRefresh: true))
                        {
                            actualSeconds = elapsed;
                            if (Math.Abs(elapsed - target) <= tolerance)
                            {
                                // 读两次确认：QQ 时钟刷新有短暂过渡值，抓到一次就返回会误判成已经到位
                                Thread.Sleep(70);
                                if (TryReadElapsed(out var confirm, allowRefresh: true)
                                    && Math.Abs(confirm - target) <= tolerance)
                                {
                                    actualSeconds = confirm;
                                    return true;
                                }
                            }
                        }
                    }
                }

                error = $"原生进度条点击后读回 {actualSeconds:F1}s，与目标 {target:F1}s 不符";
                PluginLog.Warn($"QQ 音乐：进度条点击未确认（读回 {actualSeconds:F1}s，目标 {target:F1}s，容差 {tolerance:F1}s）");
                return false;
            }
            catch (Exception ex)
            {
                error = Describe(ex);
                return false;
            }
            finally
            {
                RestoreDpi(prevDpi);
            }
        }
    }

    /// <summary>清掉进度条/时钟缓存（换歌或窗口尺寸变化时内部会自动清）。</summary>
    public static void InvalidateBar()
    {
        lock (Gate)
        {
            _bar = null;
            _barDurationSeconds = 0;
            _elapsedElement = null;
            _trackElement = null;
        }
    }

    private static bool EnsureBarWithRetry(IntPtr window, out string error)
    {
        if (EnsureBar(window, out error))
        {
            return true;
        }

        // UIA 偶尔会整树报「元素不再可用」：等一拍再试一次
        Thread.Sleep(140);
        _elapsedElement = null;
        _trackElement = null;
        _bar = null;
        return EnsureBar(window, out error);
    }

    private static bool EnsureBar(IntPtr window, out string error)
    {
        error = string.Empty;

        if (!GetClientRect(window, out var client))
        {
            error = "读不到 QQ 音乐窗口客户区";
            return false;
        }

        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        var dpi = (int)GetDpiForWindow(window);
        var origin = new POINT();
        if (!ClientToScreen(window, ref origin))
        {
            error = "ClientToScreen 失败";
            return false;
        }

        // 快路径：缓存元素还能读时，只重读一次轨道矩形（几百微秒），不整树枚举
        if (_bar is not null && _barWindow == window
            && _barClientWidth == width && _barClientHeight == height && _barDpi == dpi
            && (DateTime.UtcNow - _barAt).TotalSeconds < 600
            && _elapsedElement is not null && _trackElement is not null && _barDurationSeconds > 0)
        {
            try
            {
                _ = _elapsedElement.Current.Name;   // 失效能最快暴露
                if (TryReadTrackRect(out var cachedRect)
                    && TryBuildBar(cachedRect, origin, dpi, _barDurationSeconds, out var rebuilt))
                {
                    _bar = rebuilt;
                    _barAt = DateTime.UtcNow;
                    return true;
                }
            }
            catch
            {
                // 元素失效 → 走下面整树重找
            }

            _elapsedElement = null;
            _trackElement = null;
            _bar = null;
        }

        string lastError = "未找到 QQ 音乐底部进度条";
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                var root = AutomationElement.FromHandle(window);
                AutomationElementCollection all;
                try
                {
                    all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                }
                catch (Exception ex)
                {
                    lastError = "UIA 枚举失败：" + Describe(ex);
                    all = null!;
                }

                if (all is not null)
                {
                    var bottomThreshold = origin.Y + height * 0.75;
                    foreach (AutomationElement e in all)
                    {
                        try
                        {
                            if (e.Current.ControlType != ControlType.Text)
                            {
                                continue;
                            }

                            var name = (e.Current.Name ?? string.Empty).Trim();
                            if (!TryParseClock(name, out _))
                            {
                                continue;
                            }

                            var rect = e.Current.BoundingRectangle;
                            if (rect.Bottom < bottomThreshold)
                            {
                                continue;
                            }

                            var parent = TreeWalker.ControlViewWalker.GetParent(e);
                            if (parent is null)
                            {
                                continue;
                            }

                            var siblings = parent.FindAll(TreeScope.Children, Condition.TrueCondition);
                            if (siblings.Count != 3)
                            {
                                continue;
                            }

                            if (siblings[0].Current.ControlType != ControlType.Text
                                || siblings[1].Current.ControlType != ControlType.Pane
                                || siblings[2].Current.ControlType != ControlType.Text)
                            {
                                continue;
                            }

                            if (!TryParseClock((siblings[2].Current.Name ?? string.Empty).Trim(), out var totalSeconds)
                                || totalSeconds <= 0)
                            {
                                continue;
                            }

                            var inner = TreeWalker.ControlViewWalker.GetFirstChild(siblings[1]);
                            var trackElement = inner ?? siblings[1];
                            var track = trackElement.Current.BoundingRectangle;
                            if (track.Width < 60 || track.Height <= 0)
                            {
                                continue;
                            }

                            if (!TryBuildBar(track, origin, dpi, totalSeconds, out var bar))
                            {
                                continue;
                            }

                            _bar = bar;
                            _barDurationSeconds = totalSeconds;
                            _barWindow = window;
                            _barClientWidth = width;
                            _barClientHeight = height;
                            _barDpi = dpi;
                            _elapsedElement = siblings[0];
                            _trackElement = trackElement;
                            _barAt = DateTime.UtcNow;
                            PluginLog.Info($"QQ 音乐：找到原生进度条 x={bar.X} y={bar.Y} w={bar.Width} 总长={totalSeconds}s dpi={dpi}");
                            error = string.Empty;
                            return true;
                        }
                        catch
                        {
                            // 单个节点读不到就继续找下一个
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lastError = "UIA 枚举失败：" + Describe(ex);
            }

            if (pass == 0)
            {
                Thread.Sleep(140);
            }
        }

        error = lastError;
        return false;
    }

    private static bool TryReadTrackRect(out System.Windows.Rect rect)
    {
        rect = default;
        var el = _trackElement;
        if (el is null)
        {
            return false;
        }

        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.Width >= 60 && r.Height > 0)
            {
                rect = r;
                return true;
            }
        }
        catch
        {
            _trackElement = null;
        }

        return false;
    }

    /// <summary>
    /// 按 QQ 音乐真实手感换算可点区间（150% DPI 实测标定：左内缩 3 DIP、右内缩 9 DIP；
    /// 以前两边各缩 6 DIP，点得越靠右偏得越多）。
    /// </summary>
    private static bool TryBuildBar(System.Windows.Rect track, POINT origin, int dpi, double totalSeconds, out BarInfo bar)
    {
        bar = default;
        var left = (int)Math.Round(track.Left - origin.X) + ScaleDip(3, dpi);
        var right = (int)Math.Round(track.Right - origin.X) - ScaleDip(9, dpi);
        var y = (int)Math.Round(track.Top + track.Height / 2 - origin.Y);
        var width = right - left;
        if (width < 20)
        {
            return false;
        }

        bar = new BarInfo(left, y, width, totalSeconds);
        return true;
    }

    private static int ScaleDip(int dip, int dpi)
        => (int)Math.Round(dip * (dpi <= 0 ? 96 : dpi) / 96d, MidpointRounding.AwayFromZero);

    private static bool TryReadElapsed(out double seconds, bool allowRefresh = false)
    {
        seconds = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var el = _elapsedElement;
            if (el is null)
            {
                if (!allowRefresh || _barWindow == IntPtr.Zero || !EnsureBarWithRetry(_barWindow, out _))
                {
                    return false;
                }

                el = _elapsedElement;
                if (el is null)
                {
                    return false;
                }
            }

            try
            {
                var text = (el.Current.Name ?? string.Empty).Trim();
                if (!TryParseClock(text, out var whole))
                {
                    return false;
                }

                seconds = whole;
                return true;
            }
            catch
            {
                _elapsedElement = null;
                if (!allowRefresh)
                {
                    break;
                }
            }
        }

        return false;
    }

    // ── Win32 / 小工具 ────────────────────────────────────────────────────

    private static bool TryParseClock(string value, out int seconds)
    {
        seconds = 0;
        var parts = value.Trim().Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], out var minutes) || minutes < 0 || minutes > 1440
            || !int.TryParse(parts[1], out var remainder) || remainder < 0 || remainder >= 60)
        {
            return false;
        }

        seconds = minutes * 60 + remainder;
        return true;
    }

    /// <summary>按屏幕坐标向目标窗口发 移动/左键按下/抬起（坐标为窗口客户区坐标）。</summary>
    private static void ClickScreen(IntPtr hwnd, int screenX, int screenY)
    {
        var pt = new POINT { X = screenX, Y = screenY };
        ScreenToClient(hwnd, ref pt);
        SendPointer(hwnd, 0x0200, 0, pt.X, pt.Y);
        SendPointer(hwnd, 0x0201, 1, pt.X, pt.Y);
        SendPointer(hwnd, 0x0202, 0, pt.X, pt.Y);
    }

    private static bool SendPointer(IntPtr hwnd, uint msg, int wParam, int x, int y)
    {
        var lParam = (IntPtr)((y << 16) | (x & 0xFFFF));
        return SendMessageTimeoutW(hwnd, msg, (IntPtr)wParam, lParam, 0x2 | 0x20, 400, out _) != IntPtr.Zero;
    }

    private static System.Windows.Rect CurrentRect(AutomationElement element)
    {
        try
        {
            return element.Current.BoundingRectangle;
        }
        catch
        {
            return System.Windows.Rect.Empty;
        }
    }

    private static IntPtr EnterWindowDpi(IntPtr window)
    {
        try
        {
            var ctx = GetWindowDpiAwarenessContext(window);
            return ctx == IntPtr.Zero ? IntPtr.Zero : SetThreadDpiAwarenessContext(ctx);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static void RestoreDpi(IntPtr previous)
    {
        if (previous == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SetThreadDpiAwarenessContext(previous);
        }
        catch
        {
            // 忽略
        }
    }

    private static string Describe(Exception ex)
        => ex is COMException com
            ? $"0x{com.HResult:X8} {ex.Message}"
            : $"{ex.GetType().Name}: {ex.Message}";

    private readonly record struct BarInfo(int X, int Y, int Width, double DurationSeconds);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder builder, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder builder, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
