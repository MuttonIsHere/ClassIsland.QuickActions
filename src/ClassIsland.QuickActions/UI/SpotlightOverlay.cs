// ─── 聚光灯遮罩控件（羽化挖洞的核心）──────────────────────────────────────
//
// 关键：不用「黑遮罩窗口 + 圆洞窗口」两个窗口（v0.3.0 双窗口 z-order 事故的教训），
// 而是单窗口 + OnRender 合成：
//   1) 先用半透明黑铺满全屏（MaskBrush，#B0000000）；
//   2) 再用一个 RadialGradientBrush 在鼠标位置画一个椭圆 —— 中心 0% 透明、72% 之前保持透明、
//      边缘羽化到与遮罩同色的 #B0000000。
// 两相叠加 = 一个「边缘柔和过渡」的圆形透明区。移动鼠标只改中心点，不重建几何，纯 GPU 合成。

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ClassIsland.QuickActions.UI;

public sealed class SpotlightOverlay : Control
{
    private static readonly SolidColorBrush MaskBrush = new(Color.FromArgb(176, 0, 0, 0));

    private readonly RadialGradientBrush _holeBrush = new()
    {
        // 相对椭圆 bounding box：中心 (0.5,0.5) 就是椭圆圆心，半径 0.5 覆盖到椭圆边缘。
        Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
            new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.72),
            new GradientStop(Color.FromArgb(176, 0, 0, 0), 1),
        },
    };

    private Point _center = new(960, 540);
    private double _radius = 180;

    /// <summary>把高亮区移到指定点（DIP）。半径会被夹到安全区间。</summary>
    public void SetHighlight(Point center, double radius)
    {
        _center = center;
        _radius = Math.Clamp(radius, 40, 600);
        InvalidateVisual();
    }

    public Point Center => _center;

    public double Radius => _radius;

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        context.FillRectangle(MaskBrush, bounds);
        context.DrawEllipse(_holeBrush, null, _center, _radius, _radius);
    }
}
