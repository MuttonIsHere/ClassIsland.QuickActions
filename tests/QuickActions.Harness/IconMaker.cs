// 生成插件图标（256×256 PNG）。借用 Harness 的 Avalonia 渲染管线，
// 不引 System.Drawing / ImageSharp 之类的额外依赖。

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

        var root = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(58),
            ClipToBounds = true,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#4BA6F0"), 0),
                    new GradientStop(Color.Parse("#1668BC"), 0.55),
                    new GradientStop(Color.Parse("#0B3F6E"), 1),
                },
            },
        };

        var layer = new Grid();

        // 顶部高光
        layer.Children.Add(new Border
        {
            Margin = new Thickness(0, 0, 0, 110),
            CornerRadius = new CornerRadius(58),
            Background = new RadialGradientBrush
            {
                Center = new RelativePoint(0.3, 0.08, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.3, 0.08, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.9, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.9, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(90, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
                },
            },
        });

        layer.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12.5,2.5 L5.5,12.5 H10.5 L9,21 L17.5,10 H12.2 Z"),
            Fill = new SolidColorBrush(Color.Parse("#F2F8FF")),
            Stretch = Stretch.Uniform,
            Width = 108,
            Height = 118,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        });

        root.Child = layer;

        root.Measure(new Size(size, size));
        root.Arrange(new Rect(0, 0, size, size));
        root.UpdateLayout();

        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        bitmap.Render(root);
        bitmap.Save(path);
    }
}
