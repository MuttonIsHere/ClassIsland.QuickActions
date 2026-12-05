// ─── 悬浮工具栏 ───────────────────────────────────────────────────────────
// 单行：5 个常用色 + 自定义色 → 三档粗细 → 橡皮 / 清空 / 退出。
// 刻意做成独立窗口而不是画布里的控件：画布在"You want 穿透"时需要整块 WS_EX_TRANSPARENT，
// 那会把里面的按钮一起变成穿透的；工具栏必须是随时可点的，所以分层。

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.UI;

public partial class InkToolbarWindow : Window
{
    private static readonly string[] ExtraColors =
    {
        "#BF5AF2", "#FF9F0A", "#64D2FF", "#FF375F", "#A2845E", "#5E5CE6",
        "#00C7BE", "#FF6482", "#8E8E93", "#D4A017", "#2E7D32", "#002147",
    };

    private readonly Dictionary<string, Border> _chips = new();

    private Color _color = Color.Parse("#FF3B30");
    private InkTool _tool = InkTool.Pen;
    private int _level = 1;

    public InkToolbarWindow()
    {
        InitializeComponent();

        _chips["#FF3B30"] = ChipRed;
        _chips["#0A84FF"] = ChipBlue;
        _chips["#1C1C1E"] = ChipBlack;
        _chips["#30D158"] = ChipGreen;
        _chips["#FFD60A"] = ChipYellow;

        BuildPalette();
        PalettePopup.PlacementTarget = ChipCustom;
        SelectColor(_color, silent: true);
        SelectLevel(_level, silent: true);
        UpdateToolVisual();
    }

    public Color CurrentColor => _color;

    public int CurrentLevel => _level;

    public InkTool CurrentTool => _tool;

    public event Action<Color>? ColorChanged;

    public event Action<int>? WidthChanged;

    public event Action<InkTool>? ToolChanged;

    public event Action? ClearRequested;

    public event Action? ExitRequested;

    /// <summary>贴在工作区顶部居中（DIP → 物理像素要乘缩放）。</summary>
    public void PlaceAtTopCenter()
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is null)
            {
                return;
            }

            var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var widthPx = (int)Math.Round(ClientSize.Width * scale);
            var area = screen.WorkingArea;

            Position = new PixelPoint(
                area.X + Math.Max(0, (area.Width - widthPx) / 2),
                area.Y + (int)Math.Round(14 * scale));
        }
        catch (Exception ex)
        {
            PluginLog.Error("工具栏定位失败（已忽略）", ex);
        }
    }

    /// <summary>画布状态回流（例如右键切回画笔时）。</summary>
    public void SyncTool(InkTool tool)
    {
        _tool = tool;
        UpdateToolVisual();
    }

    private void BuildPalette()
    {
        foreach (var hex in ExtraColors)
        {
            var swatch = new Border
            {
                Width = 36,
                Height = 24,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.Parse(hex)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#33FFFFFF")),
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = hex,
            };

            swatch.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                if (Color.TryParse(hex, out var color))
                {
                    SelectColor(color);
                }

                PalettePopup.IsOpen = false;
            };

            PaletteHost.Children.Add(swatch);
        }
    }

    private void OnColorPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border { Tag: string hex } || !Color.TryParse(hex, out var color))
        {
            return;
        }

        SelectColor(color);
    }

    private void SelectColor(Color color, bool silent = false)
    {
        _color = color;

        foreach (var (hex, chip) in _chips)
        {
            var isSelected = Color.TryParse(hex, out var chipColor) && chipColor == color;
            chip.BorderBrush = isSelected
                ? new SolidColorBrush(Color.Parse("#F2F7FD"))
                : Brushes.Transparent;
        }

        if (!silent)
        {
            ColorChanged?.Invoke(color);
            PluginLog.Info($"白板颜色 → {color}");
        }
    }

    private void OnCustomColorPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        PalettePopup.IsOpen = true;
    }

    private void OnApplyHexPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        var text = (HexBox.Text ?? string.Empty).Trim();
        if (!text.StartsWith('#'))
        {
            text = "#" + text;
        }

        if (Color.TryParse(text, out var color))
        {
            SelectColor(color);
            PalettePopup.IsOpen = false;
            return;
        }

        HexBox.Watermark = "格式不对，例：#E91E63";
    }

    private void OnWidthPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Border { Tag: string tag } || !int.TryParse(tag, out var level))
        {
            return;
        }

        SelectLevel(level);
    }

    private void SelectLevel(int level, bool silent = false)
    {
        _level = Math.Clamp(level, 0, 2);

        var selectedBrush = new SolidColorBrush(Color.Parse("#2A5D9BD6"));
        var normalBrush = new SolidColorBrush(Color.Parse("#12FFFFFF"));

        WidthThin.Background = _level == 0 ? selectedBrush : normalBrush;
        WidthMedium.Background = _level == 1 ? selectedBrush : normalBrush;
        WidthThick.Background = _level == 2 ? selectedBrush : normalBrush;

        if (!silent)
        {
            WidthChanged?.Invoke(_level);
            PluginLog.Info($"白板粗细 → {_level}");
        }
    }

    private void OnEraserPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _tool = _tool == InkTool.Pen ? InkTool.Eraser : InkTool.Pen;
        UpdateToolVisual();
        ToolChanged?.Invoke(_tool);
        PluginLog.Info($"白板工具 → {_tool}");
    }

    private void UpdateToolVisual()
    {
        EraserButton.Background = _tool == InkTool.Pen
            ? new SolidColorBrush(Color.Parse("#12FFFFFF"))
            : new SolidColorBrush(Color.Parse("#2AF0A83C"));
    }

    private void OnClearPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ClearRequested?.Invoke();
    }

    private void OnExitPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        ExitRequested?.Invoke();
    }
}
