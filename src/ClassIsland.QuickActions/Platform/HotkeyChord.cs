// ─── 解锁快捷键的解析与匹配（纯函数）─────────────────────────────────────
// 为什么单独抽出来：锁屏死锁事故的直接触发点就是"快捷键没认出来"，而这段逻辑
// 藏在 UI 里根本没法验证。抽成纯函数后可以被 tools/GeometryTests 逐条断言。
//
// 事故复盘（重要，别再犯）：
//   旧实现用 GetAsyncKeyState(VK_CONTROL) 判断 Ctrl 是否按住。但我们在低级键盘钩子里
//   把 Ctrl / Alt 的 keydown 吞掉了，系统据此没有更新异步键状态 —— 于是 GetAsyncKeyState
//   返回 0，组合键永远匹配不上，所有按键又都被吞，结果就是键盘彻底没反应。
//   现在改成：钩子里自己维护修饰键状态（每一侧的 down/up 都记账），完全不依赖 GetAsyncKeyState。

using System;
using System.Collections.Generic;

namespace ClassIsland.QuickActions.Platform;

/// <summary>修饰键集合。</summary>
[Flags]
public enum ChordModifiers
{
    None = 0,
    Control = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

public static class HotkeyChord
{
    /// <summary>默认组合：刻意避开 Ctrl+Alt+L（很多软件抢）、也避开单 Ctrl+Alt。</summary>
    public const string DefaultText = "Ctrl+Shift+Alt+U";

    /// <summary>'U' 的虚拟键码。</summary>
    public const int DefaultVirtualKey = 0x55;

    public const ChordModifiers DefaultModifiers = ChordModifiers.Control | ChordModifiers.Shift | ChordModifiers.Alt;

    /// <summary>把 "Ctrl+Shift+Alt+U" 这类文本解析成 (虚拟键码, 修饰键)。解析失败返回 false。</summary>
    public static bool TryParse(string? text, out int virtualKey, out ChordModifiers modifiers)
    {
        virtualKey = 0;
        modifiers = ChordModifiers.None;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var tokens = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keySeen = false;

        foreach (var raw in tokens)
        {
            var token = raw.Trim().ToLowerInvariant();
            switch (token)
            {
                case "ctrl":
                case "control":
                    modifiers |= ChordModifiers.Control;
                    continue;
                case "shift":
                    modifiers |= ChordModifiers.Shift;
                    continue;
                case "alt":
                case "menu":
                    modifiers |= ChordModifiers.Alt;
                    continue;
                case "win":
                case "windows":
                    modifiers |= ChordModifiers.Win;
                    continue;
            }

            // F1–F24
            if (token.Length is >= 2 and <= 3 && token[0] == 'f' && int.TryParse(token[1..], out var f) && f is >= 1 and <= 24)
            {
                if (keySeen)
                {
                    return false;
                }

                virtualKey = 0x70 + (f - 1);
                keySeen = true;
                continue;
            }

            // 单字符键：A–Z / 0–9
            if (token.Length == 1)
            {
                var c = char.ToUpperInvariant(token[0]);
                if (!char.IsLetterOrDigit(c))
                {
                    return false;
                }

                if (keySeen)
                {
                    return false;
                }

                virtualKey = c;
                keySeen = true;
                continue;
            }

            return false;
        }

        // 必须有一个非修饰键作为主键，且至少一个修饰键（纯单键解锁容易误触）。
        return keySeen && modifiers != ChordModifiers.None;
    }

    /// <summary>把 (键码, 修饰键) 还原成人看的文字，用于界面提示。</summary>
    public static string Format(int virtualKey, ChordModifiers modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ChordModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ChordModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ChordModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ChordModifiers.Win)) parts.Add("Win");

        parts.Add(virtualKey switch
        {
            >= 0x70 and <= 0x87 => "F" + (virtualKey - 0x70 + 1),
            >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
            >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
            _ => "VK" + virtualKey,
        });

        return string.Join("+", parts);
    }

    /// <summary>
    /// 判断这次按下的键是否命中配置的组合。
    /// 规则：主键必须相同，且**配置要求的修饰键必须都按着**；多按了别的修饰键也算命中
    /// （否则老师手抖多按一个 Shift 就解不开，正好复现事故）。
    /// </summary>
    public static bool Matches(int configuredKey, ChordModifiers configuredModifiers, ChordModifiers currentModifiers, int pressedKey)
        => pressedKey == configuredKey && (currentModifiers & configuredModifiers) == configuredModifiers;

    public static (int VirtualKey, ChordModifiers Modifiers) ParseOrDefault(string? text)
        => TryParse(text, out var vk, out var mods) ? (vk, mods) : (DefaultVirtualKey, DefaultModifiers);
}
