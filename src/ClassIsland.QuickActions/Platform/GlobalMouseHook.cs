// ─── 全局低级鼠标钩子（WH_MOUSE_LL）────────────────────────────────────────
// 存在的理由：面板展开后，用户点「面板外」的那一下，消息根本不会送到我们的窗口
// （窗口没激活、也没覆盖到那个位置），所以拿不到任何 Avalonia 事件。
// 唯一不抢焦点的做法就是在输入链上挂一个只读的低级钩子：看到点击坐标落在面板外
// 就收回，然后 CallNextHookEx 原样放行 —— 对 PPT/浏览器零影响。
//
// 约束：
//   · 只在面板展开期间安装，收起立刻卸载（少挂一分钟就少一分风险）；
//   · 回调必须极快且绝不抛异常（异常会顺着消息循环炸掉宿主进程）；
//   · 触摸/笔的轻点通常会被系统合成为鼠标消息，也会经过这里；真正的 WM_POINTER
//     原生触摸不会经过低级鼠标钩子，所以窗口内另有一条 PointerPressed 兜底。
//
// 生命周期：必须由 UI 线程安装/卸载（低级钩子回调在安装线程的消息循环上执行）。

using System;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Platform;

public sealed class GlobalMouseHook : IDisposable
{
    // 委托实例必须由字段持有，否则 GC 回收后原生回调会踩空指针（经典崩溃点）。
    private readonly NativeMethods.HookProc _proc;
    private IntPtr _hook;

    public GlobalMouseHook()
    {
        _proc = OnHook;
    }

    /// <summary>任意鼠标键按下，参数是屏幕物理像素坐标。</summary>
    public event Action<int, int>? ButtonDown;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public bool Install()
    {
        if (IsInstalled)
        {
            return true;
        }

        try
        {
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL,
                _proc,
                NativeMethods.GetModuleHandle(null),
                0);

            if (_hook == IntPtr.Zero)
            {
                PluginLog.Warn($"安装全局鼠标钩子失败（Win32 错误 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}），点外部收回将不可用");
                return false;
            }

            PluginLog.Info($"全局鼠标钩子已安装（hhk=0x{_hook.ToInt64():X}）");
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("安装全局鼠标钩子异常（已忽略，其余功能不受影响）", ex);
            _hook = IntPtr.Zero;
            return false;
        }
    }

    public void Uninstall()
    {
        if (!IsInstalled)
        {
            return;
        }

        try
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
        }
        catch (Exception ex)
        {
            PluginLog.Error("卸载全局鼠标钩子异常（已忽略）", ex);
        }
        finally
        {
            _hook = IntPtr.Zero;
        }
    }

    public void Dispose() => Uninstall();

    private IntPtr OnHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                var message = wParam.ToInt32();
                if (message is NativeMethods.WM_LBUTTONDOWN
                    or NativeMethods.WM_RBUTTONDOWN
                    or NativeMethods.WM_MBUTTONDOWN
                    or NativeMethods.WM_XBUTTONDOWN)
                {
                    var info = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    ButtonDown?.Invoke(info.pt.X, info.pt.Y);
                }
            }
        }
        catch
        {
            // 钩子回调里绝不能让异常冒出去。
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
