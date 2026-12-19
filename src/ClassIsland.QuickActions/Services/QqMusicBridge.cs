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
    private static AutomationElement? _elapsedElement;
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
            if (_modeName.Length > 0 && (DateTime.UtcNow - _modeAt).TotalSeconds < 15)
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

        if (!TryGetCachedOrReadMode(out var current, out error))
        {
            return false;
        }

        var target = NextMode(current);
        return TrySelectMode(target, out newMode, out error);
    }

    /// <summary>直接指定目标模式（自检用；正常交互走 TryCycleMode）。</summary>
    public static bool TrySelectMode(string target, out string newMode, out string error)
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

            if (_modeButton is null)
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

            var rect = CurrentRect(_modeButton);
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                error = "播放模式按钮不可见";
                return false;
            }

            // 1) 点模式按钮 → 弹出模式菜单
            ClickScreen(window, (int)Math.Round(rect.Left + rect.Width / 2),
                (int)Math.Round(rect.Top + rect.Height / 2));

            // 2) 等菜单项（按文本找，QQ 的菜单项是「Button(空名) > Text(模式名)」）
            AutomationElement? item = null;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1400)
            {
                Thread.Sleep(70);
                item = root.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.NameProperty, target)));
                if (item is not null)
                {
                    break;
                }
            }

            if (item is null)
            {
                error = $"模式菜单里没有「{target}」";
                return false;
            }

            // 3) 菜单是独立弹窗 HWND：用 WindowFromPoint 找到它再点
            var irect = item.Current.BoundingRectangle;
            var sx = (int)Math.Round(irect.Left + irect.Width / 2);
            var sy = (int)Math.Round(irect.Top + irect.Height / 2);
            var popup = WindowFromPoint(new POINT { X = sx, Y = sy });
            if (popup == IntPtr.Zero)
            {
                popup = window;
            }

            // 弹窗刚弹出时偶发第一次点击落空：等 120ms 点一次，菜单没关再补一次。
            // 判定用「菜单弹窗是否已经消失」——比再整树查一次 UIA（约 1 秒）快得多；
            // 实际模式由服务层随后台 RefreshQqModeAsync 用整树查询兜底校正。
            Thread.Sleep(120);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ClickScreen(popup, sx, sy);
                Thread.Sleep(200);

                var under = WindowFromPoint(new POINT { X = sx, Y = sy });
                if (under == IntPtr.Zero || under == window)
                {
                    // 菜单已关闭 = 这一下被吃掉了（绝不能对着主窗口原坐标再点，会误触界面）
                    _modeName = target;
                    _modeAt = DateTime.UtcNow;
                    newMode = target;
                    PluginLog.Info($"QQ 音乐：播放模式 → {target}（菜单已关闭，交给后台回读确认）");
                    return true;
                }

                popup = under;   // 仍是菜单弹窗：再点一次
            }

            // 两次点击后菜单仍在：整树查一次兜底（慢但准确）
            if (TryFindModeButton(root, out var button, out var actual))
            {
                _modeButton = button;
                _modeName = actual;
                _modeAt = DateTime.UtcNow;
                if (string.Equals(actual, target, StringComparison.Ordinal))
                {
                    newMode = actual;
                    PluginLog.Info($"QQ 音乐：播放模式 → {actual}");
                    return true;
                }
            }

            error = $"已点击「{target}」，但读回仍是「{_modeName}」";
            newMode = _modeName;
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
    /// 用 QQ 音乐原生进度条跳到 targetSeconds（按 QQ 自己显示的总时长换算比例，
    /// 本地文件 SMTC 时长为 0 时也能用）。点完用原生时钟回读确认，没跳再补点一次。
    /// </summary>
    public static bool TrySeek(IntPtr window, double targetSeconds,
        out double actualSeconds, out double totalSeconds, out string error)
    {
        actualSeconds = 0;
        totalSeconds = 0;
        error = string.Empty;

        lock (Gate)
        {
            var prevDpi = IntPtr.Zero;
            try
            {
                prevDpi = EnterWindowDpi(window);
                if (!EnsureBar(window, out error))
                {
                    return false;
                }

                var bar = _bar!.Value;
                totalSeconds = bar.DurationSeconds;
                var fraction = Math.Clamp(targetSeconds / Math.Max(1.0, bar.DurationSeconds), 0, 1);
                var target = fraction * bar.DurationSeconds;

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var x = bar.X + (int)Math.Round((bar.Width - 1) * fraction);
                    var y = bar.Y;

                    SendPointer(window, 0x0200, 0, x, y);   // WM_MOUSEMOVE：对齐 TXGui 悬停命中区
                    SendPointer(window, 0x0201, 1, x, y);   // WM_LBUTTONDOWN
                    SendPointer(window, 0x0202, 0, x, y);   // WM_LBUTTONUP

                    var wait = attempt == 0 ? 950 : 700;
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < wait)
                    {
                        Thread.Sleep(90);
                        if (TryReadElapsed(out var elapsed))
                        {
                            actualSeconds = elapsed;
                            if (Math.Abs(elapsed - target) <= Math.Max(2.0, bar.DurationSeconds * 0.02))
                            {
                                return true;
                            }
                        }
                    }
                }

                error = $"原生进度条点击后读回 {actualSeconds:F1}s，与目标 {target:F1}s 不符";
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
            _elapsedElement = null;
        }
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

        if (_bar is not null && _barWindow == window
            && _barClientWidth == width && _barClientHeight == height && _barDpi == dpi
            && (DateTime.UtcNow - _barAt).TotalSeconds < 600
            && _elapsedElement is not null)
        {
            return true;
        }

        var origin = new POINT();
        if (!ClientToScreen(window, ref origin))
        {
            error = "ClientToScreen 失败";
            return false;
        }

        var root = AutomationElement.FromHandle(window);
        AutomationElementCollection all;
        try
        {
            all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        }
        catch (Exception ex)
        {
            error = "UIA 枚举失败：" + Describe(ex);
            return false;
        }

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
                var track = inner?.Current.BoundingRectangle ?? siblings[1].Current.BoundingRectangle;
                if (track.Width < 60 || track.Height <= 0)
                {
                    continue;
                }

                var inset = (int)Math.Round(6 * (dpi <= 0 ? 96 : dpi) / 96d);
                var barX = (int)Math.Round(track.Left - origin.X) + inset;
                var barY = (int)Math.Round(track.Top + track.Height / 2 - origin.Y);
                var barWidth = (int)Math.Round(track.Width) - 2 * inset;
                if (barWidth < 20)
                {
                    continue;
                }

                _bar = new BarInfo(barX, barY, barWidth, totalSeconds);
                _barWindow = window;
                _barClientWidth = width;
                _barClientHeight = height;
                _barDpi = dpi;
                _elapsedElement = siblings[0];
                _barAt = DateTime.UtcNow;
                PluginLog.Info($"QQ 音乐：找到原生进度条 x={barX} y={barY} w={barWidth} 总长={totalSeconds}s dpi={dpi}");
                return true;
            }
            catch
            {
                // 单个节点读不到就继续找下一个
            }
        }

        error = "未找到 QQ 音乐底部进度条";
        return false;
    }

    private static bool TryReadElapsed(out double seconds)
    {
        seconds = 0;
        var el = _elapsedElement;
        if (el is null)
        {
            return false;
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
            return false;
        }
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
