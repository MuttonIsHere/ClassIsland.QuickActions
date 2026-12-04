// 背景窗：假装成一张正在放映的课件，用来验证两件事：
//   1) 侧边栏 Topmost，能压在课件上面；
//   2) 侧边栏弹出时，前台窗口仍然是这个课件（不抢焦点）。
// 它没有任何业务意义，只出现在 Harness 里。

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace QuickActions.Harness;

internal sealed class BackdropWindow : Window
{
    public BackdropWindow()
    {
        Title = "第三章 细胞的能量供应和利用 - PowerPoint";
        SystemDecorations = SystemDecorations.Full;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 后台进程无法抢前台焦点，所以用 Topmost 把它「顶」到最上层当背景板；
        // 侧边栏在此之后 Show，且同为 Topmost，压在上面。
        Topmost = true;
        // 刻意不铺满全屏：只占左边一块，既是"课件"，又不至于把用户正在用的东西全盖住。
        Width = 1120;
        Height = 780;
        Position = new PixelPoint(0, 120);
        Background = new SolidColorBrush(Color.Parse("#FBFCFE"));
        Content = BuildSlide();
    }

    private static Control BuildSlide()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("6,*,Auto") };

        root.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#2563EB"), 0),
                    new GradientStop(Color.Parse("#38BDF8"), 1),
                },
            },
        });

        var body = new Grid
        {
            Margin = new Thickness(110, 84, 110, 40),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };

        var text = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = "第 三 章",
            FontSize = 15,
            LetterSpacing = 6,
            Foreground = new SolidColorBrush(Color.Parse("#2563EB")),
        });
        text.Children.Add(new TextBlock
        {
            Text = "细胞的能量供应和利用",
            FontSize = 46,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#1F2937")),
        });
        text.Children.Add(new Border
        {
            Width = 96,
            Height = 5,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse("#38BDF8")),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 8),
        });
        text.Children.Add(new TextBlock
        {
            Text = "第一节 · 降低化学反应活化能的酶",
            FontSize = 21,
            Foreground = new SolidColorBrush(Color.Parse("#4B5563")),
        });

        var lines = new StackPanel { Spacing = 14, Margin = new Thickness(0, 34, 0, 0) };
        foreach (var width in new[] { 520.0, 460.0, 560.0 })
        {
            lines.Children.Add(new Border
            {
                Width = width,
                Height = 12,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.Parse("#E7EDF5")),
                HorizontalAlignment = HorizontalAlignment.Left,
            });
        }

        text.Children.Add(lines);

        body.Children.Add(text);

        var placeholder = new Border
        {
            Width = 420,
            Height = 300,
            CornerRadius = new CornerRadius(22),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(40, 0, 0, 0),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#DBEAFE"), 0),
                    new GradientStop(Color.Parse("#E0F2FE"), 1),
                },
            },
        };
        placeholder.Child = new TextBlock
        {
            Text = "图片占位",
            FontSize = 16,
            Foreground = new SolidColorBrush(Color.Parse("#93B4D8")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(placeholder, 1);
        body.Children.Add(placeholder);

        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var footer = new TextBlock
        {
            Text = "16 / 42",
            FontSize = 13,
            Margin = new Thickness(110, 0, 110, 22),
            Foreground = new SolidColorBrush(Color.Parse("#9CA3AF")),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        return root;
    }
}
