// ─── 设置页 ───────────────────────────────────────────────────────────────
// 位置：设置 → 插件 → 快捷操作控制中心（SettingsPageCategory.External）。
// 用纯 C# 搭控件树（与插件其它部分一致，不额外引入 .axaml 资源，避免宿主主题差异带来的坑）。
//
// 交互约定：
//   · 「保存并应用」= 写回共享 settings → 钳制 → 立即热应用（尺寸/停靠边当场变）→ 落盘；
//   · 「展开 / 收起」= 预览用，不改配置；
//   · 页面实例可能被宿主复用，OnAttachedToVisualTree 里重新从共享 settings 读一遍。

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Enums.SettingsWindow;
using ClassIsland.QuickActions.Services;
using ClassIsland.QuickActions.Settings;
using ClassIsland.Shared;

namespace ClassIsland.QuickActions;

/// <summary>
/// 参数顺序已核对：SettingsPageInfo(id, name, category) —— 第一个是 id。
/// </summary>
[SettingsPageInfo("quickactions.settings", "快捷操作控制中心", SettingsPageCategory.External)]
public sealed class QuickActionsSettingsPage : SettingsPageBase
{
    private static readonly string[] EdgeOptions = { "左侧边缘", "右侧边缘" };

    private readonly QuickActionsSettings _settings;
    private readonly QuickActionsSettingsStore? _store;
    private readonly SidebarService? _sidebar;

    private CheckBox? _moduleSystemCheck;
    private CheckBox? _moduleMuteCheck;
    private CheckBox? _glassCheck;
    private ComboBox? _themeModeBox;
    private TextBox? _customColorBox;
    private ListBox? _moduleOrderList;

    private static readonly string[] ModuleOrderKeys = { "media", "teaching", "ink", "system" };
    private static readonly string[] ModuleOrderNames = { "🎵 媒体与控制", "📊 课件与教学", "✏️ 课堂批注", "⚙️ 系统综合" };
    private readonly List<string> _moduleOrder = new() { "media", "teaching", "ink", "system" };
    private CheckBox? _moduleWhiteboardCheck;
    private CheckBox? _moduleMediaCheck;
    private CheckBox? _moduleSlideCheck;
    private CheckBox? _moduleSpotlightCheck;
    private CheckBox? _moduleTimerCheck;
    private CheckBox? _moduleScreenshotCheck;
    private TextBox? _lockPasswordBox;
    private CheckBox? _clearPasswordCheck;
    private TextBox? _lockHotkeyBox;
    private NumericUpDown? _lockAutoUnlockBox;
    private ComboBox? _edgeBox;
    private NumericUpDown? _widthBox;
    private NumericUpDown? _heightBox;
    private NumericUpDown? _handleBox;
    private NumericUpDown? _expandBox;
    private NumericUpDown? _collapseBox;
    private CheckBox? _outsideClickCheck;
    private CheckBox? _expandOnStartupCheck;
    private CheckBox? _dockChipCheck;
    private CheckBox? _enabledCheck;
    private TextBlock? _statusText;

    public QuickActionsSettingsPage(QuickActionsSettings settings, QuickActionsSettingsStore store, SidebarService sidebar)
    {
        _settings = settings ?? new QuickActionsSettings();
        _store = store;
        _sidebar = sidebar;
        BuildSafely();
    }

    /// <summary>宿主若不走构造函数注入，用服务定位器兜底（取不到就退化为只读页，绝不抛）。</summary>
    public QuickActionsSettingsPage()
    {
        _settings = TryResolve<QuickActionsSettings>() ?? new QuickActionsSettings();
        _store = TryResolve<QuickActionsSettingsStore>();
        _sidebar = TryResolve<SidebarService>();
        BuildSafely();
    }

    private static T? TryResolve<T>() where T : class
    {
        try
        {
            return IAppHost.TryGetService<T>();
        }
        catch
        {
            return null;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        try
        {
            WriteSettingsToControls();
        }
        catch
        {
            // 刷新失败不影响页面可用。
        }
    }

    private void BuildSafely()
    {
        try
        {
            Content = BuildPage();
        }
        catch (Exception ex)
        {
            Content = new TextBlock
            {
                Text = "「快捷操作控制中心」设置页初始化失败：" + ex.Message +
                       "\n可直接编辑插件配置目录下的 QuickActions.json。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(24),
            };
        }
    }

    private Control BuildPage()
    {
        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
            Margin = new Thickness(24, 16, 24, 24),
        };

        root.Children.Add(new TextBlock
        {
            Text = "快捷操作控制中心",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Margin = new Thickness(0, 0, 0, 4),
        });

        root.Children.Add(new TextBlock
        {
            Text = "桌面边缘侧边栏：平时只在屏幕边缘露出一条 10px 把手，点一下才拉出控制面板。" +
                   "窗口置顶但永不抢焦点，点面板外的任意位置会自动收回。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 0, 0, 12),
        });

        // ── 模块开关 ──
        root.Children.Add(Label("启用的模块"));
        _moduleSystemCheck = new CheckBox
        {
            Content = "系统控制：防呆锁屏 / 清理内存",
            Margin = new Thickness(0, 2, 0, 2),
        };
        root.Children.Add(_moduleSystemCheck);

        _moduleMuteCheck = new CheckBox
        {
            Content = "实验性：显示「一键静音」按钮（部分驱动解除静音会把音量拉满，慎用）",
            Margin = new Thickness(22, 0, 0, 2),
        };
        root.Children.Add(_moduleMuteCheck);

        // ── 外观：液态玻璃 ──
        root.Children.Add(Label("外观"));
        _glassCheck = new CheckBox
        {
            Content = "启用液态玻璃质感（半透明 + 1px 内高光；老机器/远程桌面可关闭）",
            IsChecked = true,
            Margin = new Thickness(0, 2, 0, 8),
        };
        root.Children.Add(_glassCheck);

        // ── 主题色（莫奈取色）──
        root.Children.Add(Label("主题色"));
        _themeModeBox = new ComboBox
        {
            Width = 220,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 4),
        };
        _themeModeBox.Items.Add("跟随封面（莫奈取色）");
        _themeModeBox.Items.Add("系统蓝");
        _themeModeBox.Items.Add("自定义颜色");
        root.Children.Add(_themeModeBox);

        _customColorBox = new TextBox
        {
            Watermark = "自定义颜色 #RRGGBB",
            Width = 220,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 8),
        };
        root.Children.Add(_customColorBox);

        // ── 模块排序 ──
        root.Children.Add(Label("模块排序"));
        root.Children.Add(new TextBlock
        {
            Text = "选中一行后用「上移 / 下移」调整侧边栏里的先后顺序，保存后生效。",
            FontSize = 11.5,
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 4),
        });

        _moduleOrderList = new ListBox { Height = 150, Margin = new Thickness(0, 2, 0, 4) };
        root.Children.Add(_moduleOrderList);

        var orderButtons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
        };
        var upButton = new Button { Content = "上移" };
        upButton.Click += (_, _) => MoveModuleOrder(-1);
        var downButton = new Button { Content = "下移" };
        downButton.Click += (_, _) => MoveModuleOrder(1);
        orderButtons.Children.Add(upButton);
        orderButtons.Children.Add(downButton);
        root.Children.Add(orderButtons);

        LoadModuleOrder();

        _moduleWhiteboardCheck = new CheckBox
        {
            Content = "白板批注：笔锋 / 三档粗细 / 滑动橡皮（模块二）",
            Margin = new Thickness(0, 0, 0, 2),
        };
        root.Children.Add(_moduleWhiteboardCheck);

        _moduleMediaCheck = new CheckBox
        {
            Content = "媒体控制：SMTC 当前播放 + 上一首/播放/下一首（模块三）",
            Margin = new Thickness(0, 0, 0, 2),
        };
        root.Children.Add(_moduleMediaCheck);

        _moduleSlideCheck = new CheckBox
        {
            Content = "课件续页：记录页码 + 一键从上次那页放映（模块四）",
            Margin = new Thickness(0, 0, 0, 8),
        };
        root.Children.Add(_moduleSlideCheck);

        _moduleSpotlightCheck = new CheckBox
        {
            Content = "聚光灯：全屏遮罩 + 羽化高亮圆（教学神器）",
            Margin = new Thickness(0, 0, 0, 2),
        };
        root.Children.Add(_moduleSpotlightCheck);

        _moduleTimerCheck = new CheckBox
        {
            Content = "快捷倒计时：5 / 10 / 15 分钟（教学神器）",
            Margin = new Thickness(0, 0, 0, 2),
        };
        root.Children.Add(_moduleTimerCheck);

        _moduleScreenshotCheck = new CheckBox
        {
            Content = "一键截屏：保存 + 复制到剪贴板（教学神器）",
            Margin = new Thickness(0, 0, 0, 8),
        };
        root.Children.Add(_moduleScreenshotCheck);

        root.Children.Add(Hint("关掉不用的模块，侧边栏里就不显示对应按钮，监听也会一并停止。"));

        // ── 锁屏 ──
        root.Children.Add(Label("防呆锁屏"));
        _lockPasswordBox = new TextBox
        {
            PasswordChar = '●',
            Watermark = "解锁口令（留空则只能用 Ctrl+Alt+L）",
            Margin = new Thickness(0, 0, 0, 4),
        };
        root.Children.Add(_lockPasswordBox);

        _clearPasswordCheck = new CheckBox
        {
            Content = "清除已设置的口令",
            Margin = new Thickness(0, 0, 0, 4),
        };
        root.Children.Add(_clearPasswordCheck);
        root.Children.Add(Hint("已设置口令时口令输入框留空表示「不修改」。锁屏后按 Ctrl+Alt+L 任何时候都能解锁。"));

        root.Children.Add(Label("解锁快捷键"));
        _lockHotkeyBox = new TextBox
        {
            Text = _settings.LockHotkey,
            Watermark = "Ctrl+Shift+Alt+U",
            Margin = new Thickness(0, 0, 0, 4),
        };
        root.Children.Add(_lockHotkeyBox);
        root.Children.Add(Hint("写法：修饰键 + 一个字母/数字/F1–F24，用 + 连接。默认 Ctrl+Shift+Alt+U（避开常见软件占用的组合）。"));
        root.Children.Add(Hint("锁屏后还有另外三条后路：滑动解锁、右下角连点 5 下、以及下面的强制倒计时。"));

        root.Children.Add(Label("强制自动解锁（秒，安全网）"));
        _lockAutoUnlockBox = Numeric("30 – 600", 30, 600, 10);
        root.Children.Add(_lockAutoUnlockBox);
        root.Children.Add(Hint("默认 120 秒。倒计时结束无条件解除锁定并卸载键盘钩子——这条不受任何按键状态影响，是最后一道保险。"));

        // 停靠边
        root.Children.Add(Label("停靠位置"));
        _edgeBox = new ComboBox
        {
            ItemsSource = EdgeOptions,
            MinWidth = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 4),
        };
        root.Children.Add(_edgeBox);
        root.Children.Add(Hint("默认停靠在屏幕最左侧、垂直居中。切换后立即移动，并记到配置文件里。"));

        // 面板尺寸
        root.Children.Add(Label("面板宽度（像素）"));
        _widthBox = Numeric("200 – 300", 200, 300, 2);
        root.Children.Add(_widthBox);
        root.Children.Add(Hint("展开后的面板宽度，默认 264。面板越宽热区越大，适合触摸屏。"));

        root.Children.Add(Label("面板高度（像素）"));
        _heightBox = Numeric("240 – 720", 240, 720, 4);
        root.Children.Add(_heightBox);

        root.Children.Add(Label("把手宽度（像素）"));
        _handleBox = Numeric("5 – 10", 5, 10, 1);
        root.Children.Add(_handleBox);
        root.Children.Add(Hint("收起时露出的宽度。越小越不挡视线，但越难用手点在触摸屏上找到。"));

        // 动画
        root.Children.Add(Label("展开动画时长（毫秒）"));
        _expandBox = Numeric("120 – 1200", 120, 1200, 20);
        root.Children.Add(_expandBox);

        root.Children.Add(Label("收起动画时长（毫秒）"));
        _collapseBox = Numeric("120 – 1200", 120, 1200, 20);
        root.Children.Add(_collapseBox);
        root.Children.Add(Hint("使用欠阻尼弹簧曲线（会轻微超调后贴回）。收起比展开略快，手感更利落。"));

        // 行为开关
        _outsideClickCheck = new CheckBox { Content = "点击面板外任意位置时自动收回", Margin = new Thickness(0, 8, 0, 4) };
        root.Children.Add(_outsideClickCheck);

        _expandOnStartupCheck = new CheckBox { Content = "启动 ClassIsland 时自动展开面板", Margin = new Thickness(0, 0, 0, 4) };
        root.Children.Add(_expandOnStartupCheck);

        _dockChipCheck = new CheckBox { Content = "面板底部显示「停靠边切换」按钮", Margin = new Thickness(0, 0, 0, 4) };
        root.Children.Add(_dockChipCheck);

        _enabledCheck = new CheckBox { Content = "启用侧边栏（关闭后重启 ClassIsland 不再创建窗口）", Margin = new Thickness(0, 0, 0, 8) };
        root.Children.Add(_enabledCheck);

        // 按钮
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 8, 0, 6) };
        var save = new Button { Content = "保存并应用", Padding = new Thickness(18, 8, 18, 8) };
        save.Click += OnSaveClick;
        var preview = new Button { Content = "展开 / 收起（预览）", Padding = new Thickness(18, 8, 18, 8) };
        preview.Click += OnPreviewClick;
        buttons.Children.Add(save);
        buttons.Children.Add(preview);
        root.Children.Add(buttons);

        _statusText = new TextBlock
        {
            Text = BuildConfigPathHint(),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 4, 0, 0),
        };
        root.Children.Add(_statusText);

        WriteSettingsToControls();

        return new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 8, 0, 4),
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Brushes.Gray,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 6),
    };

    private NumericUpDown Numeric(string watermark, int min, int max, int increment) => new()
    {
        Minimum = min,
        Maximum = max,
        Increment = increment,
        FormatString = "0",
        Watermark = watermark,
        HorizontalAlignment = HorizontalAlignment.Left,
        MinWidth = 200,
        Margin = new Thickness(0, 0, 0, 4),
    };

    private string BuildConfigPathHint()
    {
        try
        {
            return _store is null
                ? "配置文件：<插件配置目录>/QuickActions.json"
                : "配置文件：" + _store.FilePath;
        }
        catch
        {
            return "配置文件：<插件配置目录>/QuickActions.json";
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            ReadControlsInto(_settings);
            _settings.Normalize();
            WriteSettingsToControls();

            _sidebar?.ApplySettings();
            var saved = _store?.TrySave(_settings) ?? false;

            SetStatus(saved
                ? "已保存并立即生效（尺寸、停靠边、动画时长都已应用）。"
                : "已应用到内存，但写入配置文件失败（详见插件日志），重启后会丢失。",
                saved);
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message, false);
        }
    }

    private void OnPreviewClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            _sidebar?.ToggleSidebar();
            SetStatus("已发送展开/收起指令（预览不保存配置）。", true);
        }
        catch (Exception ex)
        {
            SetStatus("预览失败：" + ex.Message, false);
        }
    }

    private void LoadModuleOrder()
    {
        _moduleOrder.Clear();
        foreach (var part in (_settings.ModuleOrder ?? string.Empty).Split(',', ';', ' ', '|'))
        {
            var key = part.Trim().ToLowerInvariant();
            if (ModuleOrderKeys.Contains(key) && !_moduleOrder.Contains(key))
            {
                _moduleOrder.Add(key);
            }
        }

        foreach (var key in ModuleOrderKeys)
        {
            if (!_moduleOrder.Contains(key))
            {
                _moduleOrder.Add(key);
            }
        }

        RefreshModuleOrder();
    }

    private void RefreshModuleOrder()
    {
        if (_moduleOrderList is null)
        {
            return;
        }

        var selected = _moduleOrderList.SelectedIndex;
        _moduleOrderList.ItemsSource = _moduleOrder
            .Select(k =>
            {
                var i = Array.IndexOf(ModuleOrderKeys, k);
                return i >= 0 ? ModuleOrderNames[i] : k;
            })
            .ToList();

        if (selected >= 0 && selected < _moduleOrder.Count)
        {
            _moduleOrderList.SelectedIndex = selected;
        }
    }

    private void MoveModuleOrder(int delta)
    {
        if (_moduleOrderList is null)
        {
            return;
        }

        var i = _moduleOrderList.SelectedIndex;
        var j = i + delta;
        if (i < 0 || j < 0 || j >= _moduleOrder.Count)
        {
            return;
        }

        (_moduleOrder[i], _moduleOrder[j]) = (_moduleOrder[j], _moduleOrder[i]);
        RefreshModuleOrder();
        _moduleOrderList.SelectedIndex = j;
    }

    private void ReadControlsInto(QuickActionsSettings settings)
    {
        settings.EnableSystemControl = _moduleSystemCheck?.IsChecked ?? settings.EnableSystemControl;
        settings.EnableMuteButton = _moduleMuteCheck?.IsChecked ?? settings.EnableMuteButton;
        settings.EnableGlassEffect = _glassCheck?.IsChecked ?? settings.EnableGlassEffect;
        settings.ModuleOrder = string.Join(",", _moduleOrder);
        settings.ThemeMode = (_themeModeBox?.SelectedIndex ?? 0) switch
        {
            1 => "blue",
            2 => "custom",
            _ => "cover",
        };
        if (!string.IsNullOrWhiteSpace(_customColorBox?.Text))
        {
            settings.CustomThemeColor = _customColorBox.Text.Trim();
        }
        settings.EnableWhiteboard = _moduleWhiteboardCheck?.IsChecked ?? settings.EnableWhiteboard;
        settings.EnableMedia = _moduleMediaCheck?.IsChecked ?? settings.EnableMedia;
        settings.EnableSlideResume = _moduleSlideCheck?.IsChecked ?? settings.EnableSlideResume;
        settings.EnableSpotlight = _moduleSpotlightCheck?.IsChecked ?? settings.EnableSpotlight;
        settings.EnableTimer = _moduleTimerCheck?.IsChecked ?? settings.EnableTimer;
        settings.EnableScreenshot = _moduleScreenshotCheck?.IsChecked ?? settings.EnableScreenshot;
        settings.LockAutoUnlockSeconds = (int)(_lockAutoUnlockBox?.Value ?? settings.LockAutoUnlockSeconds);
        settings.LockHotkey = (_lockHotkeyBox?.Text ?? settings.LockHotkey).Trim();

        if (_clearPasswordCheck?.IsChecked == true)
        {
            settings.LockPasswordHash = string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(_lockPasswordBox?.Text))
        {
            settings.LockPasswordHash = UI.LockOverlayWindow.HashPassword(_lockPasswordBox.Text);
        }

        settings.Edge = _edgeBox?.SelectedIndex == 1 ? SidebarEdge.Right : SidebarEdge.Left;
        if (_widthBox?.Value is { } width) settings.PanelWidth = (double)width;
        if (_heightBox?.Value is { } height) settings.PanelHeight = (double)height;
        if (_handleBox?.Value is { } handle) settings.HandleWidth = (double)handle;
        if (_expandBox?.Value is { } expand) settings.ExpandDurationMs = (int)expand;
        if (_collapseBox?.Value is { } collapse) settings.CollapseDurationMs = (int)collapse;
        settings.CollapseOnOutsideClick = _outsideClickCheck?.IsChecked ?? settings.CollapseOnOutsideClick;
        settings.ExpandOnStartup = _expandOnStartupCheck?.IsChecked ?? settings.ExpandOnStartup;
        settings.ShowDockChip = _dockChipCheck?.IsChecked ?? settings.ShowDockChip;
        settings.Enabled = _enabledCheck?.IsChecked ?? settings.Enabled;
    }

    private void WriteSettingsToControls()
    {
        if (_moduleSystemCheck is not null) _moduleSystemCheck.IsChecked = _settings.EnableSystemControl;
        if (_moduleMuteCheck is not null) _moduleMuteCheck.IsChecked = _settings.EnableMuteButton;
        if (_glassCheck is not null) _glassCheck.IsChecked = _settings.EnableGlassEffect;
        if (_themeModeBox is not null) _themeModeBox.SelectedIndex = _settings.ThemeMode switch
        {
            "blue" => 1,
            "custom" => 2,
            _ => 0,
        };
        if (_customColorBox is not null) _customColorBox.Text = _settings.CustomThemeColor;
        LoadModuleOrder();
        if (_moduleWhiteboardCheck is not null) _moduleWhiteboardCheck.IsChecked = _settings.EnableWhiteboard;
        if (_moduleMediaCheck is not null) _moduleMediaCheck.IsChecked = _settings.EnableMedia;
        if (_moduleSlideCheck is not null) _moduleSlideCheck.IsChecked = _settings.EnableSlideResume;
        if (_moduleSpotlightCheck is not null) _moduleSpotlightCheck.IsChecked = _settings.EnableSpotlight;
        if (_moduleTimerCheck is not null) _moduleTimerCheck.IsChecked = _settings.EnableTimer;
        if (_moduleScreenshotCheck is not null) _moduleScreenshotCheck.IsChecked = _settings.EnableScreenshot;
        if (_lockAutoUnlockBox is not null) _lockAutoUnlockBox.Value = _settings.LockAutoUnlockSeconds;
        if (_lockHotkeyBox is not null) _lockHotkeyBox.Text = _settings.LockHotkey;
        if (_lockPasswordBox is not null)
        {
            _lockPasswordBox.Text = string.Empty;
            _lockPasswordBox.Watermark = string.IsNullOrEmpty(_settings.LockPasswordHash)
                ? "解锁口令（留空则只能用 Ctrl+Alt+L）"
                : "已设置口令，留空表示不修改";
        }

        if (_clearPasswordCheck is not null) _clearPasswordCheck.IsChecked = false;
        if (_edgeBox is not null) _edgeBox.SelectedIndex = _settings.Edge == SidebarEdge.Right ? 1 : 0;
        if (_widthBox is not null) _widthBox.Value = (decimal)_settings.PanelWidth;
        if (_heightBox is not null) _heightBox.Value = (decimal)_settings.PanelHeight;
        if (_handleBox is not null) _handleBox.Value = (decimal)_settings.HandleWidth;
        if (_expandBox is not null) _expandBox.Value = _settings.ExpandDurationMs;
        if (_collapseBox is not null) _collapseBox.Value = _settings.CollapseDurationMs;
        if (_outsideClickCheck is not null) _outsideClickCheck.IsChecked = _settings.CollapseOnOutsideClick;
        if (_expandOnStartupCheck is not null) _expandOnStartupCheck.IsChecked = _settings.ExpandOnStartup;
        if (_dockChipCheck is not null) _dockChipCheck.IsChecked = _settings.ShowDockChip;
        if (_enabledCheck is not null) _enabledCheck.IsChecked = _settings.Enabled;
    }

    private void SetStatus(string message, bool success)
    {
        try
        {
            if (_statusText is null)
            {
                return;
            }

            _statusText.Text = message;
            _statusText.Foreground = success ? Brushes.SeaGreen : Brushes.IndianRed;
        }
        catch
        {
            // 状态文本更新失败无所谓。
        }
    }
}
