// ─── 一键清理内存 ──────────────────────────────────────────────────────────
// 做两件在 Windows 上真正有意义的事：
//   1) 托管堆：GC.Collect(2, Forced, blocking) + WaitForPendingFinalizers + 再收一次；
//   2) 工作集：EmptyWorkingSet(当前进程) —— 把我们自己（也就是 ClassIsland 宿主进程）
//      里闲置的物理页换出，任务管理器里的内存占用立刻下降。
//
// 说明与取舍：
//   · 不遍历别的进程去 EmptyWorkingSet。那需要 PROCESS_SET_QUOTA 权限，杀软会当成可疑行为，
//     而且把别人的工作集清掉只会让它们下次访问时疯狂缺页，反而更卡。
//   · 清理完不承诺"变快"，只能承诺"占用下降"——所以返回值带上前后字节数，UI 照实显示。

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Services;

public readonly record struct MemoryCleanupResult(
    long BeforeBytes,
    long AfterBytes,
    long ManagedBeforeBytes,
    long ManagedAfterBytes)
{
    public long FreedBytes => Math.Max(0, BeforeBytes - AfterBytes);

    public string Describe()
        => FreedBytes >= 1024 * 1024
            ? $"已释放 {FreedBytes / 1024.0 / 1024.0:F1} MB（{BeforeBytes / 1024 / 1024} → {AfterBytes / 1024 / 1024} MB）"
            : $"占用已是最低（{AfterBytes / 1024 / 1024} MB）";
}

public static class MemoryCleaner
{
    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static MemoryCleanupResult Clean()
    {
        var process = Process.GetCurrentProcess();
        process.Refresh();

        var before = process.WorkingSet64;
        var managedBefore = GC.GetTotalMemory(forceFullCollection: false);

        try
        {
            // 三次回收：第一次收活对象，第二次收第一次触发的 finalizer 释放出来的对象。
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("托管堆回收失败（继续清理工作集）：" + ex.Message);
        }

        try
        {
            if (!EmptyWorkingSet(GetCurrentProcess()))
            {
                PluginLog.Warn($"EmptyWorkingSet 失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("EmptyWorkingSet 调用异常：" + ex.Message);
        }

        process.Refresh();
        var after = process.WorkingSet64;
        var managedAfter = GC.GetTotalMemory(forceFullCollection: false);

        var result = new MemoryCleanupResult(before, after, managedBefore, managedAfter);
        PluginLog.Info(
            $"内存清理：工作集 {before / 1024 / 1024}MB → {after / 1024 / 1024}MB，" +
            $"托管堆 {managedBefore / 1024 / 1024}MB → {managedAfter / 1024 / 1024}MB");
        return result;
    }
}
