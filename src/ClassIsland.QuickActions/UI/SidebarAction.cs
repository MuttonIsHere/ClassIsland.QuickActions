// 面板里的大按钮模型。第一阶段只描述"长什么样"，第二阶段再接 Id → 真实动作。
// 用 Avalonia 的 IBrush 而不是字符串颜色：DataTemplate 里直接绑定，不绕转换器。

using Avalonia.Media;

namespace ClassIsland.QuickActions.UI;

public sealed class SidebarAction
{
    /// <summary>稳定标识，第二阶段按它分派到真实系统动作（mute / lock / cleanup / ...）。</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Subtitle { get; init; }

    /// <summary>SVG path 数据的迷你图标（24×24 视口，描边渲染）。</summary>
    public required string IconPath { get; init; }

    /// <summary>图标描边色。</summary>
    public required IBrush Accent { get; init; }

    /// <summary>图标底块色（半透明，压在深色面板上）。</summary>
    public required IBrush IconBackground { get; init; }
}
