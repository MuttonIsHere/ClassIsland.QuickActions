// ─── 演示软件 COM 桥（晚绑定，零依赖）────────────────────────────────────
//
// 为什么不用 Microsoft.WindowsAPICodePack：那个库跟 Office 自动化没有关系，而且已停更。
// 为什么不用 ROT 遍历：ClassSlideSync 的历史事故（访问冲突、fastfail）全都出在
// 自定义 IMoniker / IRunningObjectTable 的 vtable 槽位上。你刚经历过两次致命 Bug，
// 这里再用手工 vtable 就是在赌命。
//
// 所以本桥只用两条最稳的通道：
//   1) oleaut32!GetActiveObject —— 拿到正在运行的那个实例，不会偷偷拉起新的 Office；
//   2) 晚绑定（Type.InvokeMember）—— 不引 PIA，不挑 32/64 位，WPS 也能走。
//
// 能力边界（如实写在界面上）：
//   · 只读「当前活动的放映/文稿」，多实例时不保证选到你想要的那一份；
//   · 希沃白板没有公开的页码接口，本版只识别窗口并提示"暂不支持"；
//   · 任何 COM 异常都被吞成一句中文提示，绝不让它冒到大屏。

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed record SlideSnapshot(
    string FilePath,
    string FileName,
    int CurrentPage,
    int TotalPages,
    bool Showing,
    string Suite);

public sealed class SlideBridge
{
    private const BindingFlags GetFlags = BindingFlags.GetProperty;
    private const BindingFlags CallFlags = BindingFlags.InvokeMethod;

    private static readonly (string ProgId, string Name)[] Candidates =
    {
        ("PowerPoint.Application", "PowerPoint"),
        ("Kwpp.Application", "WPS 演示"),
        ("WPP.Application", "WPS 演示"),
    };

    [DllImport("oleaut32.dll", PreserveSig = false)]
    private static extern void GetActiveObject(ref Guid rclsid, IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    [DllImport("ole32.dll", PreserveSig = false)]
    private static extern void CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

    /// <summary>读当前状态。没有可用的演示软件 / COM 报错时返回 null，并给出中文原因。</summary>
    public SlideSnapshot? TrySnapshot(out string error)
    {
        error = string.Empty;
        object? app = null;

        try
        {
            app = GetActiveApplication(out var suite);
            if (app is null)
            {
                error = "没有正在运行的演示软件";
                return null;
            }

            // 先看有没有在放映
            var windows = TryGetProp(app, "SlideShowWindows");
            var windowCount = AsInt(TryGetProp(windows, "Count"));

            if (windowCount > 0)
            {
                var showWindow = TryCall(windows, "Item", 1);
                var view = TryGetProp(showWindow, "View");
                var position = AsInt(TryGetProp(view, "CurrentShowPosition"));
                var presentation = TryGetProp(view, "Presentation") ?? TryGetProp(showWindow, "Presentation");

                var fullName = AsString(TryGetProp(presentation, "FullName"));
                var total = AsInt(TryGetProp(TryGetProp(presentation, "Slides"), "Count"));

                // PowerPoint 在末页再按"下一页"会返回 SlideCount+1，必须夹紧。
                if (total > 0 && position > total)
                {
                    position = total;
                }

                if (position < 1)
                {
                    position = 1;
                }

                return new SlideSnapshot(fullName, SafeFileName(fullName), position, total, true, suite);
            }

            // 没放映：读当前打开的文稿（老师刚打开还没开始讲）
            var active = TryGetProp(app, "ActivePresentation");
            if (active is null)
            {
                error = "演示软件已启动但没有打开课件";
                return null;
            }

            var activeName = AsString(TryGetProp(active, "FullName"));
            var activeTotal = AsInt(TryGetProp(TryGetProp(active, "Slides"), "Count"));

            return new SlideSnapshot(activeName, SafeFileName(activeName), 1, activeTotal, false, suite);
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            PluginLog.Warn("课件续页：读取状态失败 —— " + error);
            return null;
        }
        finally
        {
            Release(app);
        }
    }

    /// <summary>从指定页开始放映。失败返回 false，error 给界面用。</summary>
    public bool TryResume(string filePath, string fileName, int page, out string error)
    {
        error = string.Empty;
        object? app = null;

        try
        {
            app = GetActiveApplication(out _);
            if (app is null)
            {
                error = "演示软件没有在运行";
                return false;
            }

            var presentation = FindPresentation(app, filePath, fileName);
            if (presentation is null)
            {
                error = "课件没有打开";
                return false;
            }

            // 已经在放映：直接跳页（-1 = msoTrue，重播动画）
            var windows = TryGetProp(app, "SlideShowWindows");
            if (AsInt(TryGetProp(windows, "Count")) > 0)
            {
                var view = TryGetProp(TryCall(windows, "Item", 1), "View");
                TryCall(view, "GotoSlide", page, -1);
                PluginLog.Info($"课件续页：已在放映，跳到第 {page} 页");
                return true;
            }

            // 没放映：Run 起来再跳。
            // 注意：**不要**设 SlideShowSettings.StartingSlide —— 设了之后 Run 起不来（ClassSlideSync 实测）。
            var settings = TryGetProp(presentation, "SlideShowSettings");
            var started = TryCall(settings, "Run");

            object? view2 = TryGetProp(started, "View");
            if (view2 is null)
            {
                // 某些版本 Run 返回 null，等窗口出现再取 View
                for (var i = 0; i < 15 && view2 is null; i++)
                {
                    System.Threading.Thread.Sleep(200);
                    var wins = TryGetProp(app, "SlideShowWindows");
                    if (AsInt(TryGetProp(wins, "Count")) > 0)
                    {
                        view2 = TryGetProp(TryCall(wins, "Item", 1), "View");
                    }
                }
            }

            if (view2 is null)
            {
                error = "放映没有启动成功";
                return false;
            }

            TryCall(view2, "GotoSlide", page, -1);
            PluginLog.Info($"课件续页：从头启动放映并跳到第 {page} 页");
            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            PluginLog.Warn("课件续页：跳页失败 —— " + error);
            return false;
        }
        finally
        {
            Release(app);
        }
    }

    // ── 内部 ──────────────────────────────────────────────────────────────

    private static object? GetActiveApplication(out string suite)
    {
        foreach (var (progId, name) in Candidates)
        {
            object? com = null;
            try
            {
                CLSIDFromProgID(progId, out var clsid);
                GetActiveObject(ref clsid, IntPtr.Zero, out com);
                if (com is not null)
                {
                    suite = name;
                    return com;
                }
            }
            catch
            {
                // 该 ProgID 没有运行中的实例，继续试下一个。
                Release(com);
            }
        }

        suite = string.Empty;
        return null;
    }

    private static object? FindPresentation(object app, string filePath, string fileName)
    {
        var presentations = TryGetProp(app, "Presentations");
        var count = AsInt(TryGetProp(presentations, "Count"));

        object? byName = null;

        for (var i = 1; i <= count; i++)
        {
            var presentation = TryCall(presentations, "Item", i);
            if (presentation is null)
            {
                continue;
            }

            var full = AsString(TryGetProp(presentation, "FullName"));
            if (!string.IsNullOrEmpty(full) && !string.IsNullOrEmpty(filePath)
                && string.Equals(full, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return presentation;
            }

            if (byName is null && !string.IsNullOrEmpty(fileName)
                && string.Equals(SafeFileName(full), fileName, StringComparison.OrdinalIgnoreCase))
            {
                byName = presentation;
            }
        }

        return byName ?? TryGetProp(app, "ActivePresentation");
    }

    private static object? TryGetProp(object? target, string name)
    {
        if (target is null)
        {
            return null;
        }

        try
        {
            return target.GetType().InvokeMember(name, GetFlags, null, target, null);
        }
        catch
        {
            return null;
        }
    }

    private static object? TryCall(object? target, string name, params object[] args)
    {
        if (target is null)
        {
            return null;
        }

        try
        {
            return target.GetType().InvokeMember(name, CallFlags, null, target, args);
        }
        catch
        {
            return null;
        }
    }

    private static int AsInt(object? value)
    {
        try
        {
            return value switch
            {
                null => 0,
                int i => i,
                short s => s,
                long l => (int)l,
                float f => (int)f,
                double d => (int)d,
                _ => int.TryParse(value.ToString(), out var parsed) ? parsed : 0,
            };
        }
        catch
        {
            return 0;
        }
    }

    private static string AsString(object? value)
    {
        try
        {
            return value?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string SafeFileName(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFileName(path);
        }
        catch
        {
            return path;
        }
    }

    /// <summary>把 COM / 反射异常翻译成一句能看懂的中文。</summary>
    private static string Describe(Exception ex)
    {
        var inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;

        if (inner is COMException com)
        {
            return com.HResult switch
            {
                unchecked((int)0x800401E3) => "演示软件没有在运行（RPC 服务器不可用）",
                unchecked((int)0x80010001) => "演示软件正忙（被弹窗或另一次操作占用）",
                unchecked((int)0x800A01A8) => "对象已失效（课件可能已被关闭）",
                _ => $"COM 错误 0x{com.HResult:X8}",
            };
        }

        return inner.GetType().Name + "：" + inner.Message;
    }

    private static void Release(object? com)
    {
        if (com is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(com))
            {
                // 用减引用而不是 FinalRelease：Office 可能还有别的引用者。
                Marshal.ReleaseComObject(com);
            }
        }
        catch
        {
            // 释放失败交给 GC。
        }
    }
}
