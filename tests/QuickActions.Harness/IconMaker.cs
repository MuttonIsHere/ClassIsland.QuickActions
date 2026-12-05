// 生成插件图标（256×256 PNG，透明背景）。借用 Harness 的 Avalonia 渲染管线，
// 不引 System.Drawing / ImageSharp 之类的额外依赖。
//
// 方向：赛博控制台风 —— 深蓝黑圆角仪表盘 + 青色发光描边，中心一道闪电，
// 底部三条发光进度条（蓝=系统控制 / 紫=白板 / 青=媒体），呼应三大模块。

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace QuickActions.Harness;

internal static class IconMaker
{
    public static void Save(string path)
    {
        const int size = 256;

        // ── 深色仪表盘底（圆角矩形，四角保持透明）──
        var panel = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(56),
            BorderBrush = new SolidColorBrush(Color.FromArgb(96, 0, 224, 255)),
            BorderThickness = new Thickness(2),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#0E1424"), 0),
                    new GradientStop(Color.Parse("#17233E"), 0.52),
                    new GradientStop(Color.Parse("#0A101E"), 1),
                },
            },
            // 外圈青色光晕（发光仪表盘）
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 0,
                Blur = 26,
                Spread = 0,
                Color = Color.FromArgb(110, 0, 210, 255),
            }),
        };

        var layer = new Grid { Margin = new Thickness(42, 40, 42, 40) };

        // ── 顶部闪电（快捷 / 高效）──
        var bolt = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12.5,2.5 L5.5,12.5 H10.5 L9,21 L17.5,10 H12.2 Z"),
            Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#EAF9FF"), 0),
                    new GradientStop(Color.Parse("#7FE0FF"), 1),
                },
            },
            Stroke = new SolidColorBrush(Color.FromArgb(90, 120, 230, 255)),
            StrokeThickness = 3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = 62,
            Height = 66,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };

        // 闪电底下垫一层同形光晕（Path 没有 BoxShadow，用半透明放大描边模拟）
        var boltGlow = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12.5,2.5 L5.5,12.5 H10.5 L9,21 L17.5,10 H12.2 Z"),
            Fill = new SolidColorBrush(Color.FromArgb(46, 0, 220, 255)),
            StrokeThickness = 14,
            Stroke = new SolidColorBrush(Color.FromArgb(46, 0, 220, 255)),
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = 62,
            Height = 66,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };

        layer.Children.Add(boltGlow);
        layer.Children.Add(bolt);

        // ── 三条发光进度条（蓝 / 紫 / 青）──
        var bars = new StackPanel
        {
            Spacing = 15,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
        };
        bars.Children.Add(MakeBar(176, 176, "#2E8AE0", "#8FD0FF", 90, 210, 255));
        bars.Children.Add(MakeBar(176, 127, "#9B7AFF", "#D6C4FF", 180, 130, 255));
        bars.Children.Add(MakeBar(176, 84, "#00D9F2", "#8FF4FF", 0, 220, 255));
        layer.Children.Add(bars);

        panel.Child = layer;

        panel.Measure(new Size(size, size));
        panel.Arrange(new Rect(0, 0, size, size));
        panel.UpdateLayout();

        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        bitmap.Render(panel);
        bitmap.Save(path);
    }

    /// <summary>造一条发光进度条：暗色轨道 + 渐变发光填充 + 同色光晕。</summary>
    private static Control MakeBar(double trackWidth, double fillWidth, string fromHex, string toHex,
        byte glowR, byte glowG, byte glowB)
    {
        var track = new Border
        {
            Width = trackWidth,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#141C30")),
        };

        var fill = new Border
        {
            Width = fillWidth,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse(fromHex), 0),
                    new GradientStop(Color.Parse(toHex), 1),
                },
            },
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 0,
                Blur = 12,
                Spread = 1,
                Color = Color.FromArgb(120, glowR, glowG, glowB),
            }),
        };

        var grid = new Grid { Width = trackWidth, Height = 20 };
        grid.Children.Add(track);
        grid.Children.Add(fill);
        return grid;
    }
}
