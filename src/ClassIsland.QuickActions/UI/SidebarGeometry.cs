// ─── SidebarGeometry —— 侧边栏几何换算（纯函数，无 UI 依赖）───────────────
// 为什么单独抽出来：DPI 换算是这个项目最容易出错的地方。
// 上一版胶囊就踩过「WorkingArea/Position 是物理像素、Width/Height 是 DIP」混算的坑，
// 在 150% 缩放下窗口直接飞出屏幕。所以这段必须是可以脱离 Avalonia 单独跑断言的形式。
//
// 输入：工作区（物理像素）、屏幕缩放、配置尺寸（DIP）、停靠边、展开状态
// 输出：窗口应设的 DIP 尺寸 + 应设的物理像素坐标
//
// 不变量（tools/GeometryTests 里逐条断言）：
//   · 展开时的可见边永远贴住工作区的对应边；
//   · 收起时同样贴住，且宽度等于把手宽；
//   · 窗口垂直居中于工作区，且不会顶出工作区上下边界；
//   · 负坐标（左侧副屏）原样保留，不做「修正」；
//   · 缩放非法（0/NaN）时按 1.0 处理，绝不产生除零或 NaN 坐标。

using System;
using ClassIsland.QuickActions.Settings;

namespace ClassIsland.QuickActions.UI;

/// <summary>窗口应该摆在哪、多大。尺寸同时给出 DIP（给 Width/ClientSize）与物理像素（给命中测试/日志）。</summary>
public readonly record struct SidebarLayout(double WidthDip, double HeightDip, int WidthPx, int HeightPx, int X, int Y);

public static class SidebarGeometry
{
    /// <summary>面板内侧给投影留的余量（DIP）。</summary>
    public const double ShadowPad = 26;

    /// <summary>面板上下留白（DIP）。</summary>
    public const double VerticalPad = 20;

    /// <summary>把手高度（DIP）。</summary>
    public const double HandleHeight = 112;

    /// <summary>
    /// 按当前状态算出窗口尺寸与位置。
    /// collapsedExtraWidth：收起态在把手旁额外占的宽度（比如正在播放时把歌名竖排出来）。
    /// 只在收起态生效，展开态忽略。
    /// </summary>
    public static SidebarLayout Compute(
        int workAreaX,
        int workAreaY,
        int workAreaWidth,
        int workAreaHeight,
        double scaling,
        double panelWidth,
        double panelHeight,
        double handleWidth,
        SidebarEdge edge,
        bool expanded,
        double collapsedExtraWidth = 0)
    {
        var scale = scaling > 0 && double.IsFinite(scaling) ? scaling : 1.0;

        var widthDip = expanded ? panelWidth + ShadowPad : handleWidth + collapsedExtraWidth;
        var heightDip = panelHeight + VerticalPad * 2;

        // 明确用「四舍五入远离零」：默认的银行家舍入会把 12.5 变成 12、7.5 变成 8，
        // 同一份配置在不同缩放上表现不一致，很难排查。宁可规则简单可预期。
        var widthPx = Math.Max(1, (int)Math.Round(widthDip * scale, MidpointRounding.AwayFromZero));
        var heightPx = Math.Max(1, (int)Math.Round(heightDip * scale, MidpointRounding.AwayFromZero));

        // 贴边：左停靠贴左，右停靠贴右。
        var x = edge == SidebarEdge.Left
            ? workAreaX
            : workAreaX + workAreaWidth - widthPx;

        // 垂直居中；工作区比窗口还矮时贴顶，不出现负偏移。
        var y = workAreaY + Math.Max(0, (workAreaHeight - heightPx) / 2);

        return new SidebarLayout(widthDip, heightDip, widthPx, heightPx, x, y);
    }

    /// <summary>收起时面板相对窗口的横向偏移量（左停靠为负，右停靠为正）。</summary>
    public static double CollapsedOffset(double panelWidth, SidebarEdge edge)
        => (panelWidth + ShadowPad) * (edge == SidebarEdge.Left ? -1 : 1);
}
