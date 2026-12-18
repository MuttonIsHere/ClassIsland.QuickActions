// ─── 演示软件 COM 桥（晚绑定，零依赖）────────────────────────────────────
//
// v2.1.2 按原作者 kkt446 的 ClassSlideSync（Core/PptBridge.cs）对齐：
//
// ① 实例定位：GetActiveObject(PowerPoint.Application / Kwpp.Application / WPP.Application)。
//    WPS 的 `Application.Name` 会谎报成 "Microsoft PowerPoint"，**只能按 ProgID 认身份**。
//
// ② 拿放映视图（作者实测的坑）：`SlideShowWindows.Item(1).View` 经 IDispatch 可能返回 null，
//    必须依次退：Item(1).View → Item(1).Presentation.SlideShowWindow.View →
//    ActivePresentation.SlideShowWindow.View；成功路线要写日志，不要猜。
//
// ③ 读页码：View.CurrentShowPosition → View.Slide.SlideIndex →
//    Presentation.SlideShowWindow.View.CurrentShowPosition；末页再按「下一页」会返回
//    SlideCount+1，**必须夹紧**（上游 Issue #2）。
//
// ④ 跳页：`GotoSlide(Index, ResetSlide)` 是**两参数**，ResetSlide=0 保留目标页动画进度，
//    -1 重播；先试 0，失败再试 -1。
//
// ⑤ 启动放映：**绝不设 StartingSlide**（作者三次实测：设了之后 Run() 再也起不来）；
//    先等 Slides.Count>0，再 Run()，再等 SlideShowWindows.Count>0（9 秒），最后 GotoSlide。
//    Run() 返回的放映对象要留住引用，否则放映可能自己结束。

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed record SlideSnapshot(
    string FilePath,
    string FileName,
    int CurrentPage,
    int TotalPages,
    bool Showing,
    string Suite,
    string Route = "");

public sealed class SlideBridge
{
    private const BindingFlags GetFlags = BindingFlags.GetProperty;
    private const BindingFlags CallFlags = BindingFlags.InvokeMethod;

    private static readonly HashSet<string> DiagnosedMembers = new();

    /// <summary>Run() 返回的放映窗口引用：一被释放，放映可能自己结束（作者实测）。</summary>
    private static object? _keepAliveShow;

    private static readonly (string ProgId, string Suite)[] Candidates =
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

    // ══ 读状态 ═════════════════════════════════════════════════════════════

    public SlideSnapshot? TrySnapshot(out string error)
    {
        error = string.Empty;
        object? app = null;

        try
        {
            app = GetActiveApplication(out var suite, out var progId);
            if (app is null)
            {
                error = "未找到 PowerPoint / WPS 演示窗口（GetActiveObject 拿不到实例）";
                return null;
            }

            var windows = TryGetProp(app, "SlideShowWindows");
            var windowCount = AsInt(TryGetProp(windows, "Count"));

            var view = ResolveShowView(app, out var route);
            if (view is not null)
            {
                var snapshot = FromView(view, suite, route, TryGetProp(app, "ActivePresentation"), out var diag);
                if (snapshot is not null)
                {
                    PluginLog.Info($"课件诊断：{progId} 放映中 route={route} " +
                                   $"how={diag} page={snapshot.CurrentPage}/{snapshot.TotalPages} " +
                                   $"file={snapshot.FileName}（SlideShowWindows={windowCount}）");
                    return snapshot;
                }

                PluginLog.Warn($"课件诊断：{progId} 有放映视图但读不到页码（route={route}，{diag}，" +
                               $"SlideShowWindows={windowCount}）");
            }

            // 没在放映：读当前打开的文稿（老师刚打开还没开始讲）
            var active = TryGetProp(app, "ActivePresentation");
            if (active is null)
            {
                error = "演示软件已启动，但没有打开任何课件";
                return null;
            }

            var activeName = AsString(TryGetProp(active, "FullName"));
            var activeTotal = AsInt(TryGetProp(TryGetProp(active, "Slides"), "Count"));
            return new SlideSnapshot(activeName, SafeFileName(activeName), 1, activeTotal, false, suite,
                "ActivePresentation");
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

    // ══ 续播 ═══════════════════════════════════════════════════════════════

    public bool TryResume(string filePath, string fileName, int page, out string error)
    {
        error = string.Empty;
        object? app = null;

        try
        {
            app = GetActiveApplication(out var suite, out var progId);
            if (app is null)
            {
                error = "演示软件没有在运行（GetActiveObject 拿不到实例）";
                return false;
            }

            // ① 已经在放映：立刻跳（老师期望屏幕马上动）
            var showingView = ResolveShowView(app, out var route);
            if (showingView is not null && IsShowingSameDeck(showingView, app, filePath, fileName))
            {
                var result = GoToSlide(showingView, page);
                if (result is null)
                {
                    KeepShowAlive(app);
                    PluginLog.Info($"课件续页：已在放映，GotoSlide({page}) 成功（{progId}，route={route}）");
                    return true;
                }

                error = $"跳页失败：{result}（{progId}，route={route}）";
                PluginLog.Warn("课件续页：" + error);
                return false;
            }

            // ② 未放映：等 Slides 就绪 → Run() → 等放映窗口 → 跳页
            var presentation = FindPresentation(app, filePath, fileName);
            if (presentation is null)
            {
                error = showingView is null
                    ? "课件没有打开"
                    : "课件没有打开（当前放映的是另一份课件）";
                return false;
            }

            // 课件刚打开时 Slides 还是空的，这时 Run() 会起一个空放映（屏幕上什么都不出现）
            WaitUntil(() => AsInt(TryGetProp(TryGetProp(presentation, "Slides"), "Count")) > 0, 10000, 100);

            var settings = TryGetProp(presentation, "SlideShowSettings");
            if (settings is null)
            {
                error = "拿不到 SlideShowSettings";
                return false;
            }

            string? last = "放映没有起来";

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var before = TryGetProp(app, "SlideShowWindows");
                if (AsInt(TryGetProp(before, "Count")) <= 0 && TryCall(settings, "Run") is null)
                {
                    // WPS 实测 Run() 返回空，不算失败，继续等窗口
                    PluginLog.Info("课件续页：Run() 返回空，继续等待放映窗口（WPS 常见）");
                }

                // 100ms 一轮：PowerPoint/WPS 的放映窗口通常 1~2 秒才出现，越早发现越早点「播到第 N 页」
                var shown = WaitUntil(
                    () => AsInt(TryGetProp(TryGetProp(app, "SlideShowWindows"), "Count")) > 0
                          || TryGetProp(presentation, "SlideShowWindow") is not null, 9000, 100);

                if (!shown)
                {
                    last = "放映没有起来（9 秒内 SlideShowWindows 仍为 0）";
                    continue;
                }

                var view = ResolveShowView(app, out var route2);
                if (view is null)
                {
                    last = "拿不到放映视图";
                    continue;
                }

                last = GoToSlide(view, page);
                if (last is null)
                {
                    KeepShowAlive(app);
                    PluginLog.Info($"课件续页：启动放映并 GotoSlide({page}) 成功（{progId}，route={route2}，尝试 {attempt + 1}）");
                    return true;
                }
            }

            error = last ?? "放映没有起来";
            PluginLog.Warn($"课件续页：{error}（{progId}）");
            return false;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            PluginLog.Warn("课件续页：续播异常 —— " + error);
            return false;
        }
        finally
        {
            Release(app);
        }
    }

    /// <summary>结束当前放映（自检验证 Run 路径时用；不抛异常）。</summary>
    public bool TryExitShow(out string error)
    {
        error = string.Empty;
        object? app = null;

        try
        {
            app = GetActiveApplication(out _, out _);
            if (app is null)
            {
                error = "演示软件没有在运行";
                return false;
            }

            var view = ResolveShowView(app, out _);
            if (view is null)
            {
                error = "当前没有放映";
                return false;
            }

            if (!TryInvoke(view, "Exit", out _, out var hr))
            {
                error = $"结束放映失败（HRESULT 0x{hr:X8}）";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
        finally
        {
            Release(app);
        }
    }

    // ══ 视图 / 页码 ════════════════════════════════════════════════════════

    /// <summary>
    /// 依次尝试三条路线拿放映视图（作者实测：Item(1).View 经 IDispatch 常返回 null）。
    /// route 记录成功的路线，写日志用。
    /// </summary>
    private static object? ResolveShowView(object app, out string route)
    {
        route = string.Empty;

        var windows = TryGetProp(app, "SlideShowWindows");
        if (AsInt(TryGetProp(windows, "Count")) > 0)
        {
            var showWindow = TryCall(windows, "Item", 1);
            var view = TryGetProp(showWindow, "View");
            if (view is not null)
            {
                route = "SlideShowWindows.Item(1).View";
                return view;
            }

            var presentation = TryGetProp(showWindow, "Presentation");
            var nested = TryGetProp(TryGetProp(presentation, "SlideShowWindow"), "View");
            if (nested is not null)
            {
                route = "SlideShowWindows.Item(1).Presentation.SlideShowWindow.View";
                return nested;
            }
        }

        var active = TryGetProp(app, "ActivePresentation");
        var view2 = TryGetProp(TryGetProp(active, "SlideShowWindow"), "View");
        if (view2 is not null)
        {
            route = "ActivePresentation.SlideShowWindow.View";
            return view2;
        }

        return null;
    }

    /// <summary>从放映视图读页码：三条通道依次退，读不到返回 null（绝不拿「第 1 页」糊弄）。</summary>
    private static SlideSnapshot? FromView(object view, string suite, string route,
        object? fallbackPresentation, out string diag)
    {
        diag = string.Empty;

        // WPS 实测：放映态下 View.Presentation 可能拿不到（拿到的对象读 Slides 是 0）
        // → 回退到 Application.ActivePresentation，否则页码分母和文件名都是空的。
        var presentation = TryGetProp(view, "Presentation");
        var total = AsInt(TryGetProp(TryGetProp(presentation, "Slides"), "Count"));
        if (total <= 0 && fallbackPresentation is not null)
        {
            presentation = fallbackPresentation;
            total = AsInt(TryGetProp(TryGetProp(presentation, "Slides"), "Count"));
        }

        var position = AsInt(TryGetProp(view, "CurrentShowPosition"));
        var how = "View.CurrentShowPosition";

        if (position <= 0)
        {
            position = AsInt(TryGetProp(TryGetProp(view, "Slide"), "SlideIndex"));
            how = "View.Slide.SlideIndex";
        }

        if (position <= 0)
        {
            position = AsInt(TryGetProp(
                TryGetProp(TryGetProp(presentation, "SlideShowWindow"), "View"), "CurrentShowPosition"));
            how = "Presentation.SlideShowWindow.View.CurrentShowPosition";
        }

        if (position <= 0)
        {
            diag = "三条页码通道都返回 0";
            return null;
        }

        // 末页再按「下一页」会返回 SlideCount+1，必须夹紧（上游 Issue #2）
        if (total > 0 && position > total)
        {
            position = total;
        }

        var fullName = AsString(TryGetProp(presentation, "FullName"));
        if (fullName.Length == 0 && fallbackPresentation is not null)
        {
            fullName = AsString(TryGetProp(fallbackPresentation, "FullName"));
        }

        diag = how;
        return new SlideSnapshot(fullName, SafeFileName(fullName), position, total, true, suite, route + " / " + how);
    }

    /// <summary>跳页。成功返回 null，失败返回中文原因（含 HRESULT）。</summary>
    private static string? GoToSlide(object view, int page)
    {
        // GotoSlide(Index, ResetSlide)：ResetSlide=0 保留目标页动画进度，-1 重播
        if (TryInvoke(view, "GotoSlide", out _, out var hr, page, 0))
        {
            return VerifyPosition(view, page) || hr == 0 ? null : $"跳页后回读不一致（HRESULT 0x{hr:X8}）";
        }

        if (TryInvoke(view, "GotoSlide", out _, out var hr2, page, -1))
        {
            return null;
        }

        return $"GotoSlide 失败（HRESULT 0x{hr2:X8}）";
    }

    /// <summary>
    /// 正在放映的是不是请求的那份课件。文件名/路径都为空时视为「就按当前放映的算」。
    /// 不加这层判断的话，放映 A 课件时点「继续」B 课件会被直接跳到 B 的页码上（自检踩到）。
    /// </summary>
    private static bool IsShowingSameDeck(object view, object app, string filePath, string fileName)
    {
        if (string.IsNullOrEmpty(filePath) && string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        var presentation = TryGetProp(view, "Presentation") ?? TryGetProp(app, "ActivePresentation");
        var full = AsString(TryGetProp(presentation, "FullName"));
        if (full.Length == 0)
        {
            return false;
        }

        var pathMatch = !string.IsNullOrEmpty(filePath)
                        && string.Equals(full, filePath, StringComparison.OrdinalIgnoreCase);
        var nameMatch = !string.IsNullOrEmpty(fileName)
                        && string.Equals(SafeFileName(full), fileName, StringComparison.OrdinalIgnoreCase);

        return pathMatch || nameMatch;
    }

    private static bool VerifyPosition(object view, int page)
    {
        var position = AsInt(TryGetProp(view, "CurrentShowPosition"));
        if (position <= 0)
        {
            position = AsInt(TryGetProp(TryGetProp(view, "Slide"), "SlideIndex"));
        }

        return position == page;
    }

    /// <summary>留住放映窗口引用并把窗口叫到前台（作者源码的 RaiseShowWindowSoon 简化版）。</summary>
    private static void KeepShowAlive(object app)
    {
        try
        {
            var windows = TryGetProp(app, "SlideShowWindows");
            if (AsInt(TryGetProp(windows, "Count")) <= 0)
            {
                return;
            }

            var window = TryCall(windows, "Item", 1);
            if (window is null)
            {
                return;
            }

            _keepAliveShow = window;
            TryCall(window, "Activate");
        }
        catch
        {
            // 叫不到前台不影响跳页结果。
        }
    }

    // ══ 内部 ═══════════════════════════════════════════════════════════════

    private static bool WaitUntil(Func<bool> condition, int timeoutMs, int intervalMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (condition())
                {
                    return true;
                }
            }
            catch
            {
                // 课件加载中读属性可能抛，继续等
            }

            Thread.Sleep(intervalMs);
        }

        return false;
    }

    private static object? GetActiveApplication(out string suite, out string progId)
    {
        foreach (var (id, name) in Candidates)
        {
            object? com = null;
            try
            {
                CLSIDFromProgID(id, out var clsid);
                GetActiveObject(ref clsid, IntPtr.Zero, out com);
                if (com is not null)
                {
                    // WPS 会同时注册 PowerPoint.Application（作者实测 Name 也谎报），
                    // 只能按自动化服务器的可执行文件路径纠偏，否则界面会显示成 PowerPoint。
                    var exePath = AsString(TryGetProp(com, "Path"));
                    suite = exePath.Contains("wps", StringComparison.OrdinalIgnoreCase)
                        ? "WPS 演示"
                        : name;
                    progId = id;
                    if (!string.Equals(suite, name, StringComparison.Ordinal))
                    {
                        PluginLog.Info($"课件诊断：ProgID={id} 但可执行文件是 {exePath} → 判定为 {suite}");
                    }

                    return com;
                }
            }
            catch (Exception ex)
            {
                DiagnoseOnce($"GetActiveObject({id})", ex);
                Release(com);
            }
        }

        suite = string.Empty;
        progId = string.Empty;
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

        if (byName is not null)
        {
            return byName;
        }

        // 只有请求的路径/文件名确实对得上时，才允许回退到 ActivePresentation。
        // 否则「续播一份不存在的课件」会被当成成功（自检第 5 项实测踩到）。
        var active = TryGetProp(app, "ActivePresentation");
        if (active is null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(filePath) && string.IsNullOrEmpty(fileName))
        {
            return active;
        }

        var activeFull = AsString(TryGetProp(active, "FullName"));
        var pathMatch = !string.IsNullOrEmpty(filePath)
                        && string.Equals(activeFull, filePath, StringComparison.OrdinalIgnoreCase);
        var nameMatch = !string.IsNullOrEmpty(fileName)
                        && string.Equals(SafeFileName(activeFull), fileName, StringComparison.OrdinalIgnoreCase);

        return pathMatch || nameMatch ? active : null;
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
        catch (Exception ex)
        {
            DiagnoseOnce("属性 " + name, ex);
            return null;
        }
    }

    private static object? TryCall(object? target, string name, params object[] args)
    {
        TryInvoke(target, name, out var result, out _, args);
        return result;
    }

    /// <summary>调用方法：返回「有没有抛异常」（void 方法本来就返回 null，不能用返回值判成败）。</summary>
    private static bool TryInvoke(object? target, string name, out object? result, out int hresult,
        params object[] args)
    {
        result = null;
        hresult = 0;
        if (target is null)
        {
            return false;
        }

        try
        {
            result = target.GetType().InvokeMember(name, CallFlags, null, target, args);
            return true;
        }
        catch (Exception ex)
        {
            hresult = ex is TargetInvocationException { InnerException: COMException inner }
                ? inner.HResult
                : ex.HResult;
            DiagnoseOnce("方法 " + name, ex);
            return false;
        }
    }

    private static void DiagnoseOnce(string member, Exception ex)
    {
        lock (DiagnosedMembers)
        {
            if (!DiagnosedMembers.Add(member))
            {
                return;
            }
        }

        var hr = ex is TargetInvocationException { InnerException: COMException inner }
            ? inner.HResult
            : ex.HResult;
        PluginLog.Warn($"课件续页：{member} 失败（HRESULT 0x{hr:X8}）—— {Describe(ex)}" +
                       "（同类错误不再重复记录）");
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
                unchecked((int)0x80004005) => "未指定的 COM 错误（该版本不支持此接口）",
                _ => $"COM 错误 0x{com.HResult:X8}",
            };
        }

        return inner.GetType().Name + "：" + inner.Message;
    }

    private static void Release(object? com)
    {
        if (com is null || ReferenceEquals(com, _keepAliveShow))
        {
            // 放映窗口引用故意留着（见 _keepAliveShow 注释）
            return;
        }

        try
        {
            if (Marshal.IsComObject(com))
            {
                Marshal.ReleaseComObject(com);
            }
        }
        catch
        {
            // 释放失败交给 GC。
        }
    }
}
