// ─── 修饰键状态跟踪（纯状态机，可测）──────────────────────────────────────
// 存在的唯一理由：**不能**用 GetAsyncKeyState 判断修饰键是否按住。
// 低级键盘钩子把 Ctrl/Alt 的 keydown 吞掉之后，系统的异步键状态不会更新，
// GetAsyncKeyState 会一直返回 0 —— 这正是 v0.2.0 锁屏解不开的直接原因。
//
// 钩子能看到每一个按键的 down 与 up，所以自己记账最可靠：
// 左右两侧分开记，任何一侧按着就算这个修饰键按着。

using System;

namespace ClassIsland.QuickActions.Platform;

public sealed class ModifierTracker
{
    private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;
    private const int VkLShift = 0xA0, VkRShift = 0xA1;
    private const int VkLControl = 0xA2, VkRControl = 0xA3;
    private const int VkLMenu = 0xA4, VkRMenu = 0xA5;
    private const int VkLWin = 0x5B, VkRWin = 0x5C;

    private bool _lShift, _rShift;
    private bool _lCtrl, _rCtrl;
    private bool _lAlt, _rAlt;
    private bool _lWin, _rWin;

    public ChordModifiers Current
    {
        get
        {
            var mods = ChordModifiers.None;
            if (_lCtrl || _rCtrl) mods |= ChordModifiers.Control;
            if (_lShift || _rShift) mods |= ChordModifiers.Shift;
            if (_lAlt || _rAlt) mods |= ChordModifiers.Alt;
            if (_lWin || _rWin) mods |= ChordModifiers.Win;
            return mods;
        }
    }

    /// <summary>吃一个按键事件。down=true 是按下，false 是抬起。</summary>
    public void Handle(int virtualKey, bool down)
    {
        switch (virtualKey)
        {
            // 通用 VK 同时代表左右两侧（注入的按键一般走这条）
            case VkControl: _lCtrl = _rCtrl = down; break;
            case VkShift: _lShift = _rShift = down; break;
            case VkMenu: _lAlt = _rAlt = down; break;

            case VkLControl: _lCtrl = down; break;
            case VkRControl: _rCtrl = down; break;
            case VkLShift: _lShift = down; break;
            case VkRShift: _rShift = down; break;
            case VkLMenu: _lAlt = down; break;
            case VkRMenu: _rAlt = down; break;
            case VkLWin: _lWin = down; break;
            case VkRWin: _rWin = down; break;
        }
    }

    public void Reset()
    {
        _lShift = _rShift = false;
        _lCtrl = _rCtrl = false;
        _lAlt = _rAlt = false;
        _lWin = _rWin = false;
    }
}
