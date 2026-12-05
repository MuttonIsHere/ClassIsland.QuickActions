// ─── 演示软件探测（不碰 COM 的廉价判据）──────────────────────────────────
// 只做一件事：屏幕上有没有 PowerPoint / WPS / 希沃 的可见窗口。
// 用窗口 → 进程名，成本是微秒级，可以每 2 秒跑一次而不心疼；
// 只有确认"有演示软件在跑"时，上层才会去碰 COM（读页码那一步很贵，还可能卡）。
//
// 故意不去区分"放映窗口"还是"编辑窗口"：MS Office 的放映窗口类名在不同版本里不一样，
// 靠进程名判断更稳；真正的放映状态由 COM 的 SlideShowWindows.Count 决定。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.Slides;

public enum SuiteKind
{
    None,
    PowerPoint,
    Wps,
    Seewo,
}

public sealed record SuiteOnScreen(SuiteKind Kind, string DisplayName, string ProcessName);

public static class SuiteDetector
{
    private static readonly Dictionary<uint, string> ProcessNameCache = new();

    /// <summary>屏幕上是否有演示软件窗口。没有返回 None。</summary>
    public static SuiteOnScreen Detect()
    {
        SuiteKind best = SuiteKind.None;
        string bestProcess = string.Empty;

        try
        {
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }

                NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
                if (pid == 0)
                {
                    return true;
                }

                var name = GetProcessName(pid);
                if (string.IsNullOrEmpty(name))
                {
                    return true;
                }

                var kind = Classify(name);
                if (kind == SuiteKind.None)
                {
                    return true;
                }

                // 优先级：PowerPoint > WPS > 希沃（同时开着时以真正的幻灯片软件为准）
                if (kind < best || best == SuiteKind.None)
                {
                    best = kind;
                    bestProcess = name;
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            return new SuiteOnScreen(SuiteKind.None, string.Empty, string.Empty);
        }

        return best switch
        {
            SuiteKind.PowerPoint => new SuiteOnScreen(best, "PowerPoint", bestProcess),
            SuiteKind.Wps => new SuiteOnScreen(best, "WPS 演示", bestProcess),
            SuiteKind.Seewo => new SuiteOnScreen(best, "希沃白板", bestProcess),
            _ => new SuiteOnScreen(SuiteKind.None, string.Empty, string.Empty),
        };
    }

    private static SuiteKind Classify(string processName)
    {
        var n = processName.ToLowerInvariant();

        if (n is "powerpnt")
        {
            return SuiteKind.PowerPoint;
        }

        // WPS 演示的进程名是 wpp；wps 是文字/表格那一套，只有窗口标题才看得出是不是演示
        if (n is "wpp" or "wps")
        {
            return SuiteKind.Wps;
        }

        if (n.Contains("seewo") || n.Contains("eesld") || n.Contains("hiwhiteboard"))
        {
            return SuiteKind.Seewo;
        }

        return SuiteKind.None;
    }

    private static string GetProcessName(uint pid)
    {
        if (ProcessNameCache.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            ProcessNameCache[pid] = name;
            return name;
        }
        catch
        {
            // 进程刚好退出、或是受保护进程，忽略。
            return string.Empty;
        }
    }

    /// <summary>清理进程名缓存（进程号会被复用，半小时清一次足够）。</summary>
    public static void ClearCache() => ProcessNameCache.Clear();
}
