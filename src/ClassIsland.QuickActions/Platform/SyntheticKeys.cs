// ─── 合成按键（诊断 / 自检用）─────────────────────────────────────────────
// 用途只有两个：
//   1) 静音三级降级的最后一级：拿不到 Core Audio 设备时模拟按下系统静音键；
//   2) 锁屏自检：向系统注入配置的解锁组合键，端到端验证"钩子认得出来"这条链路。
//
// 用 keybd_event 而不是 SendInput：这个场景只需要 Down/Up 两个动作，
// SendInput 要凑一整套 INPUT 结构体，收益不抵复杂度。
//
// 注意：注入的按键会带有 LLKHF_INJECTED 标志，我们**不**因此放行或屏蔽它们 ——
// 锁屏判定对注入键一视同仁（自检依赖这一点）。

using System;
using System.Threading;

namespace ClassIsland.QuickActions.Platform;

public static class SyntheticKeys
{
    private const uint KeyUpFlag = 0x0002;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;

    /// <summary>把光标移到屏幕坐标（物理像素）。</summary>
    public static void MoveCursor(int x, int y) => NativeMethods.SetCursorPos(x, y);

    /// <summary>在屏幕坐标处点一下左键。</summary>
    public static void SendClick(int x, int y)
    {
        NativeMethods.SetCursorPos(x, y);
        Thread.Sleep(30);
        NativeMethods.mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
        Thread.Sleep(40);
        NativeMethods.mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
    }

    /// <summary>按住左键从 from 拖到 to（屏幕物理像素），steps 控制采样密度。</summary>
    public static void SendDrag(int x1, int y1, int x2, int y2, int steps = 18, int stepDelayMs = 12)
    {
        steps = Math.Max(2, steps);
        NativeMethods.SetCursorPos(x1, y1);
        Thread.Sleep(40);

        NativeMethods.mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN

        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var x = (int)Math.Round(x1 + (x2 - x1) * t);
            var y = (int)Math.Round(y1 + (y2 - y1) * t);
            NativeMethods.SetCursorPos(x, y);
            Thread.Sleep(stepDelayMs);
        }

        Thread.Sleep(40);
        NativeMethods.mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
    }

    /// <summary>模拟按下并松开一个键。</summary>
    public static void SendKey(int virtualKey)
    {
        NativeMethods.keybd_event((byte)virtualKey, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        NativeMethods.keybd_event((byte)virtualKey, 0, KeyUpFlag, UIntPtr.Zero);
    }

    /// <summary>模拟按下系统静音键（VK_VOLUME_MUTE）。</summary>
    public static void SendVolumeMute()
    {
        NativeMethods.keybd_event((byte)NativeMethods.VK_VOLUME_MUTE, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event((byte)NativeMethods.VK_VOLUME_MUTE, 0, KeyUpFlag, UIntPtr.Zero);
    }

    /// <summary>
    /// 模拟按下"修饰键 + 主键"的组合，用于验证解锁快捷键链路。
    /// 顺序：修饰键依次按下 → 主键按下/抬起 → 修饰键逆序抬起。
    /// </summary>
    public static void SendHotkey(int virtualKey, ChordModifiers modifiers)
    {
        var pressed = new System.Collections.Generic.List<byte>();

        try
        {
            if (modifiers.HasFlag(ChordModifiers.Control))
            {
                NativeMethods.keybd_event(VkControl, 0, 0, UIntPtr.Zero);
                pressed.Add(VkControl);
            }

            if (modifiers.HasFlag(ChordModifiers.Shift))
            {
                NativeMethods.keybd_event(VkShift, 0, 0, UIntPtr.Zero);
                pressed.Add(VkShift);
            }

            if (modifiers.HasFlag(ChordModifiers.Alt))
            {
                NativeMethods.keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
                pressed.Add(VkMenu);
            }

            if (modifiers.HasFlag(ChordModifiers.Win))
            {
                NativeMethods.keybd_event(VkLWin, 0, 0, UIntPtr.Zero);
                pressed.Add(VkLWin);
            }

            Thread.Sleep(40);

            NativeMethods.keybd_event((byte)virtualKey, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
            NativeMethods.keybd_event((byte)virtualKey, 0, KeyUpFlag, UIntPtr.Zero);
        }
        finally
        {
            for (var i = pressed.Count - 1; i >= 0; i--)
            {
                NativeMethods.keybd_event(pressed[i], 0, KeyUpFlag, UIntPtr.Zero);
            }
        }
    }
}
