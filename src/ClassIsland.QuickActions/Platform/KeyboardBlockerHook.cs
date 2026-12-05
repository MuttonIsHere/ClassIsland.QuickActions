// ─── 键盘拦截钩子（WH_KEYBOARD_LL）─────────────────────────────────────────
// 锁屏遮罩期间把它挂上：除了「允许放行的键」以外全部在原地点吞掉（返回 1），
// 对下层程序零影响 —— PPT 收不到任何按键。
//
// v0.2.1 的关键改动：钩子自己维护修饰键状态（ModifierTracker），不再用
// GetAsyncKeyState —— 因为把 Ctrl/Alt 的 keydown 吞掉之后，系统的异步键状态不会更新，
// GetAsyncKeyState 永远返回 0，解锁组合键永远匹配不上。这是 v0.2.0 锁屏死锁的直接原因。
//
// 必须认清的边界：
//   · Ctrl+Alt+Del 属于 SAS（Secure Attention Sequence），用户态拦不住，这是 Windows 的设计；
//     按下后任务管理器可能盖住遮罩。所以遮罩另配了「强制自动解锁」作为安全网。
//   · 钩子回调在安装线程的消息循环上跑，必须极快且绝不抛异常（抛出去会带走宿主进程）。
//   · 安装失败时必须放弃锁屏，否则会出现「锁上了解不开」——这是本类最重要的调用约定。

using System;
using System.Runtime.InteropServices;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Platform;

/// <summary>一次按键事件（按下或抬起），带上当时的修饰键状态。</summary>
public readonly record struct KeyStroke(int VirtualKey, ChordModifiers Modifiers, bool IsDown);

public sealed class KeyboardBlockerHook : IDisposable
{
    private readonly NativeMethods.HookProc _proc;
    private readonly ModifierTracker _modifiers = new();
    private IntPtr _hook;

    public KeyboardBlockerHook()
    {
        _proc = OnHook;
    }

    /// <summary>返回 true 表示吞掉这个键。参数带上了当时的修饰键状态。</summary>
    public Func<KeyStroke, bool>? ShouldSwallow { get; set; }

    /// <summary>当前按着的修饰键（供外部诊断用，不用于判定）。</summary>
    public ChordModifiers CurrentModifiers => _modifiers.Current;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public bool Install()
    {
        if (IsInstalled)
        {
            return true;
        }

        try
        {
            _modifiers.Reset();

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
            _modifiers.Reset();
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
                var isDown = message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
                var isUp = message is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;

                if (isDown || isUp)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    var vk = (int)info.vkCode;

                    // 先记账再判定：判定要用「包括本次按键在内」的修饰键状态。
                    _modifiers.Handle(vk, isDown);

                    if (ShouldSwallow?.Invoke(new KeyStroke(vk, _modifiers.Current, isDown)) == true)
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
