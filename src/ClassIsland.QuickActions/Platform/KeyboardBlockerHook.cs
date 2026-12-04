// ─── 键盘拦截钩子（WH_KEYBOARD_LL）─────────────────────────────────────────
// 锁屏遮罩期间把它挂上：除了「允许放行的键」以外全部在原地点吞掉（返回 1），
// 对下层程序零影响 —— PPT 收不到任何按键。
//
// 必须认清的边界：
//   · Ctrl+Alt+Del 属于 SAS（Secure Attention Sequence），用户态拦不住，这是 Windows 的设计；
//     按下后任务管理器可能盖住遮罩。所以遮罩另配了「自动解锁超时」作为安全网。
//   · 钩子回调在安装线程的消息循环上跑，必须极快且绝不抛异常（抛出去会带走宿主进程）。
//   · 安装失败时必须放弃锁屏，否则会出现「锁上了解不开」——这是本类最重要的调用约定。

using System;
using System.Runtime.InteropServices;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Platform;

public sealed class KeyboardBlockerHook : IDisposable
{
    private readonly NativeMethods.HookProc _proc;
    private IntPtr _hook;

    public KeyboardBlockerHook()
    {
        _proc = OnHook;
    }

    /// <summary>返回 true 表示吞掉这个键。参数是虚拟键码。</summary>
    public Func<int, bool>? ShouldSwallow { get; set; }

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
                NativeMethods.WH_KEYBOARD_LL,
                _proc,
                NativeMethods.GetModuleHandle(null),
                0);

            if (_hook == IntPtr.Zero)
            {
                PluginLog.Error($"安装键盘钩子失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
                return false;
            }

            PluginLog.Info($"键盘拦截钩子已安装（hhk=0x{_hook.ToInt64():X}）");
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("安装键盘钩子异常", ex);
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
            PluginLog.Error("卸载键盘钩子异常（已忽略）", ex);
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
                if (message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    if (ShouldSwallow?.Invoke((int)info.vkCode) == true)
                    {
                        return new IntPtr(1);
                    }
                }
            }
        }
        catch
        {
            // 钩子里绝不能让异常冒出去。
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
