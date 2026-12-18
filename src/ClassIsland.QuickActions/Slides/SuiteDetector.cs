// ─── 演示软件探测（不碰 COM 的廉价判据）──────────────────────────────────
//
// v2.1.2 按原作者 kkt446 的 ClassSlideSync 源码对齐（Core/PptBridge.cs）：
//   · PowerPoint 主窗口类名 `PPTFrameClass`，放映窗口 `screenClass`；
//   · WPS 演示主窗口类名 **`PP12FrameClass`**，而且 2026-10-15 实测它挂在 **wps.exe** 上——
//     `wpp.exe` 只是后台引擎/OLE 服务，它的顶层窗口一个都不可见；
//   · 所以判据必须是「窗口类名 + 进程名」，不能只按进程名：
//     否则 `wpscloudsvr.exe` / `wpsoffice.exe` / `ksolaunch.exe` 这些开机常驻的家伙
//     会被误认成「老师在演示」，卡片永远关不掉；
//   · 进程名白名单**故意只有** POWERPNT / wpp 两个（其余 WPS 常驻进程排除）。
//
// 希沃白板：真实进程 EasiNote.exe / EasiNote5.exe，类名含 EasiNote；无公开页码接口。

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

/// <summary>屏幕上发现的演示软件（带诊断字段）。</summary>
public sealed record SuiteOnScreen(
    SuiteKind Kind,
    string DisplayName,
    string ProcessName,
    string WindowClass = "",
    string WindowTitle = "");

public static class SuiteDetector
{
    private static readonly Dictionary<uint, string> ProcessNameCache = new();

    /// <summary>PowerPoint 主窗口 / 放映窗口。</summary>
    private static readonly string[] PowerPointClasses = { "pptframeclass", "screenclass", "pp11frameclass" };

    /// <summary>WPS 演示主窗口 / 放映窗口（Qt 版可能同时出现 Qt5QWindowIcon）。</summary>
    private static readonly string[] WpsClasses = { "pp12frameclass", "kwpp", "wppshow" };

    /// <summary>希沃白板窗口类名。</summary>
    private static readonly string[] SeewoClasses = { "easinote", "seewo" };

    /// <summary>辅助/浮层类窗口：不是主窗口，命中会被忽略（避免日志里出现 Net UI Tool Window 这种假信息）。</summary>
    private static readonly string[] IgnoredClasses =
    {
        "net ui tool window", "tooltips_class32", "sysshadow", "gdi+ window",
        "msctls_statusbar32", "ime", "cicerouiwndframe",
    };

    /// <summary>屏幕上是否有演示软件窗口。没有返回 Kind=None。</summary>
    public static SuiteOnScreen Detect()
    {
        SuiteKind best = SuiteKind.None;
        var bestProcess = string.Empty;
        var bestClass = string.Empty;
        var bestTitle = string.Empty;
        var bestScore = 0;   // 2 = 类名直接命中，1 = 进程名兜底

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

                var process = GetProcessName(pid);
                var className = GetClassName(hWnd);
                var title = NativeMethods.GetWindowTitle(hWnd);

                var lowerClass = (className ?? string.Empty).ToLowerInvariant();
                foreach (var ignored in IgnoredClasses)
                {
                    if (lowerClass.Contains(ignored, StringComparison.Ordinal))
                    {
                        return true;   // 辅助窗口：跳过，别拿它当主窗口信息
                    }
                }

                var kind = Classify(process, className, title, out var score);
                if (kind == SuiteKind.None)
                {
                    return true;
                }

                // 类名命中优先于进程名兜底；同类里也优先带标题的像样主窗口
                var better = best == SuiteKind.None
                             || kind < best
                             || (kind == best && score > bestScore);
                if (better)
                {
                    best = kind;
                    bestProcess = process;
                    bestClass = className;
                    bestTitle = title;
                    bestScore = score;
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
            SuiteKind.PowerPoint => new SuiteOnScreen(best, "PowerPoint", bestProcess, bestClass, bestTitle),
            SuiteKind.Wps => new SuiteOnScreen(best, "WPS 演示", bestProcess, bestClass, bestTitle),
            SuiteKind.Seewo => new SuiteOnScreen(best, "希沃白板", bestProcess, bestClass, bestTitle),
            _ => new SuiteOnScreen(SuiteKind.None, string.Empty, string.Empty),
        };
    }

    /// <summary>类名优先，进程名兜底（并且排除 WPS 常驻进程）。</summary>
    private static SuiteKind Classify(string? processName, string? className, string? title, out int score)
    {
        score = 1;
        var p = (processName ?? string.Empty).ToLowerInvariant();
        var c = (className ?? string.Empty).ToLowerInvariant();
        title ??= string.Empty;

        foreach (var token in PowerPointClasses)
        {
            if (c.Contains(token, StringComparison.Ordinal))
            {
                score = 2;
                return SuiteKind.PowerPoint;
            }
        }

        foreach (var token in WpsClasses)
        {
            if (c.Contains(token, StringComparison.Ordinal))
            {
                score = 2;
                return SuiteKind.Wps;
            }
        }

        foreach (var token in SeewoClasses)
        {
            if (c.Contains(token, StringComparison.Ordinal))
            {
                score = 2;
                return SuiteKind.Seewo;
            }
        }

        // 进程名兜底：只认 POWERPNT 与 wpp（wps.exe 有窗口时上面已按类名命中）
        if (p.Equals("powerpnt", StringComparison.Ordinal) || p.Equals("pptview", StringComparison.Ordinal))
        {
            return SuiteKind.PowerPoint;
        }

        if (p.Equals("wpp", StringComparison.Ordinal) || p.Equals("kwpp", StringComparison.Ordinal))
        {
            return SuiteKind.Wps;
        }

        if (p.StartsWith("easinote", StringComparison.Ordinal)
            || p.Equals("easiclass", StringComparison.Ordinal)
            || p.Equals("eesld", StringComparison.Ordinal))
        {
            return SuiteKind.Seewo;
        }

        // Qt 版 WPS 的文档窗口：类名很通用，必须同时是「演示软件自己的进程」+ 标题像课件
        // 类名可能是 Qt5QWindowIcon / Qt5152QWindowIcon（带版本号），统一认 qwindowicon
        if (c.Contains("qwindowicon", StringComparison.Ordinal)
            && (p.Equals("wps", StringComparison.Ordinal) || p.Equals("wpp", StringComparison.Ordinal))
            && (title.Contains(".ppt", StringComparison.OrdinalIgnoreCase)
                || title.Contains("WPS", StringComparison.OrdinalIgnoreCase)))
        {
            score = 2;
            return SuiteKind.Wps;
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

    private static string GetClassName(IntPtr hWnd)
    {
        try
        {
            var buffer = new StringBuilder(256);
            var length = NativeMethods.GetClassName(hWnd, buffer, buffer.Capacity);
            return length > 0 ? buffer.ToString(0, length) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>清理进程名缓存（进程号会被复用，半小时清一次足够）。</summary>
    public static void ClearCache() => ProcessNameCache.Clear();
}
