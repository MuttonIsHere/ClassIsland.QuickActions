// ─── 设置页 ───────────────────────────────────────────────────────────────
// 位置：设置 → 插件 → 快捷操作控制中心（SettingsPageCategory.External）。
//
// v2.0.0 重排：参考 QqClassSync / BirthdayPlus 的设置页，把一堆平铺控件收进四个
// Expander 分组（常规与外观 / 媒体与歌词 / 课堂工具 / AI 大模型），页面顶部只留
// 「保存并应用」「展开收起」两个动作和状态行。
//
// 交互约定（沿用旧版）：
//   · 「保存并应用」= 写回共享 settings → 钳制 → 立即热应用 → 落盘；
//   · 「展开 / 收起」= 预览用，不改配置；
//   · 页面实例可能被宿主复用，OnAttachedToVisualTree 里重新从共享 settings 读一遍。

using System;
using System.Collections.Generic;
using System.Linq;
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

[SettingsPageInfo("quickactions.settings", "快捷操作控制中心", SettingsPageCategory.External)]
public sealed class QuickActionsSettingsPage : SettingsPageBase
{
    private static readonly string[] EdgeOptions = { "左侧边缘", "右侧边缘" };
    private static readonly string[] ModuleOrderKeys = { "media", "teaching", "ink", "system" };
    private static readonly string[] ModuleOrderNames = { "🎵 媒体与控制", "📊 课件与教学", "✏️ 课堂批注", "⚙️ 系统综合" };

    private readonly QuickActionsSettings _settings;
    private readonly QuickActionsSettingsStore? _store;
    private readonly SidebarService? _sidebar;
    private readonly AiService? _ai;
    private readonly List<string> _moduleOrder = new() { "media", "teaching", "ink", "system" };

    // 常规与外观
    private CheckBox? _enabledCheck;
    private ComboBox? _edgeBox;
    private NumericUpDown? _widthBox;
    private NumericUpDown? _heightBox;
    private NumericUpDown? _handleBox;
    private NumericUpDown? _expandBox;
    private NumericUpDown? _collapseBox;
    private CheckBox? _outsideClickCheck;
    private CheckBox? _expandOnStartupCheck;
    private CheckBox? _dockChipCheck;
    private CheckBox? _glassCheck;
    private ComboBox? _fontChoiceBox;
    private TextBox? _fontCustomBox;
    private ComboBox? _themeModeBox;
    private TextBox? _customColorBox;
    private ListBox? _moduleOrderList;
    private CheckBox? _moduleSystemCheck;
    private CheckBox? _moduleMuteCheck;

    // 媒体与歌词
    private CheckBox? _moduleMediaCheck;
    private NumericUpDown? _lyricsFontBox;
    private ComboBox? _fontWeightBox;
    private CheckBox? _lyricsCollapsedCheck;
    private CheckBox? _ktvCheck;
    private CheckBox? _duetCheck;

    // 课堂工具
    private CheckBox? _moduleWhiteboardCheck;
    private CheckBox? _moduleSlideCheck;
    private CheckBox? _moduleSpotlightCheck;
    private CheckBox? _moduleTimerCheck;
    private CheckBox? _moduleScreenshotCheck;
    private TextBox? _lockPasswordBox;
    private CheckBox? _clearPasswordCheck;
    private TextBox? _lockHotkeyBox;
    private NumericUpDown? _lockAutoUnlockBox;
    private CheckBox? _autoPromptCheck;
    private NumericUpDown? _autoPromptSecondsBox;

    // AI
    private ComboBox? _aiPresetBox;
    private TextBox? _aiBaseBox;
    private TextBox? _aiModelBox;
    private TextBox? _aiKeyBox;
    private CheckBox? _aiTranslateCheck;
    private CheckBox? _aiQuoteCheck;

    private TextBlock? _aiStatusText;
    private TextBlock? _statusText;

    public QuickActionsSettingsPage(QuickActionsSettings settings, QuickActionsSettingsStore store, SidebarService sidebar)
    {
        _settings = settings ?? new QuickActionsSettings();
        _store = store;
        _sidebar = sidebar;
        _ai = TryResolve<AiService>();
        BuildSafely();
    }

    /// <summary>宿主若不走构造函数注入，用服务定位器兜底。</summary>
    public QuickActionsSettingsPage()
    {
        _settings = TryResolve<QuickActionsSettings>() ?? new QuickActionsSettings();
        _store = TryResolve<QuickActionsSettingsStore>();
        _sidebar = TryResolve<SidebarService>();
        _ai = TryResolve<AiService>();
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
                Text = "设置页构建失败：" + ex.Message,
                Margin = new Thickness(24),
                TextWrapping = TextWrapping.Wrap,
            };
        }
    }

    // ══ 页面骨架 ═══════════════════════════════════════════════════════════

    private Control BuildPage()
    {
        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10,
            Margin = new Thickness(24, 18, 24, 28),
        };

        root.Children.Add(new TextBlock
        {
            Text = "快捷操作控制中心",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
        });

        root.Children.Add(new TextBlock
        {
            Text = "屏幕边缘的置顶控制塔：平时只露一条把手，点一下拉出媒体歌词、课件续页、白板批注与系统工具。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
            Margin = new Thickness(0, 0, 0, 2),
        });

        // 顶部动作条：滚动时也一直看得见，不用滚到底才找到「保存」。
        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 2, 0, 4),
        };
        var save = new Button { Content = "保存并应用", Padding = new Thickness(18, 8, 18, 8) };
        save.Click += OnSaveClick;
        var preview = new Button { Content = "展开 / 收起（预览）", Padding = new Thickness(18, 8, 18, 8) };
        preview.Click += OnPreviewClick;
        actionRow.Children.Add(save);
        actionRow.Children.Add(preview);
        root.Children.Add(actionRow);

        _statusText = new TextBlock
        {
            Text = BuildConfigPathHint(),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.6,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4),
        };
        root.Children.Add(_statusText);

        root.Children.Add(Section("1 · 常规与外观", "停靠位置、面板尺寸、动画与液态玻璃；关掉不用的模块后侧边栏不再显示对应分区。",
            BuildAppearance(), expanded: true));
        root.Children.Add(Section("2 · 媒体与歌词", "媒体卡开关、歌词字号、KTV 逐字高亮与对唱分列。",
            BuildMedia(), expanded: false));
        root.Children.Add(Section("3 · 课堂工具", "白板、聚光灯、倒计时、截屏、课件续页，以及防呆锁屏。",
            BuildTeaching(), expanded: false));
        root.Children.Add(Section("4 · AI 大模型", "任意 OpenAI 兼容接口。可做歌词翻译与每日寄语；不配也能正常用，只是这两项不生效。",
            BuildAi(), expanded: false));

        WriteSettingsToControls();

        return new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static Expander Section(string title, string subtitle, Control content, bool expanded)
    {
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 2, 0, 2) };
        header.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold });
        header.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Opacity = 0.62, TextWrapping = TextWrapping.Wrap });

        return new Expander
        {
            Header = header,
            Content = new Border
            {
                Padding = new Thickness(14, 10, 14, 14),
                Child = content,
            },
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 4),
        };
    }

    private static StackPanel Stack(double spacing = 6) => new()
    {
        Orientation = Orientation.Vertical,
        Spacing = spacing,
    };

    // ══ 1 · 常规与外观 ═════════════════════════════════════════════════════

    private Control BuildAppearance()
    {
        var panel = Stack(8);

        _enabledCheck = new CheckBox { Content = "启用侧边栏（关闭后重启 ClassIsland 不再创建窗口）" };
        panel.Children.Add(_enabledCheck);

        _edgeBox = new ComboBox
        {
            ItemsSource = EdgeOptions,
            MinWidth = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("停靠位置", _edgeBox, "默认停靠在屏幕最左侧、垂直居中，切换后立即移动。"));

        _widthBox = Numeric("200 – 300", 200, 300, 2);
        _heightBox = Numeric("320 – 900", 320, 900, 4);
        _handleBox = Numeric("5 – 10", 5, 10, 1);
        panel.Children.Add(Field("面板宽度 / 高度（像素）", Row(_widthBox, _heightBox),
            "默认 264 × 620。越宽热区越大，适合触摸屏。"));
        panel.Children.Add(Field("把手宽度（像素）", _handleBox, "收起时露出的宽度，越小越不挡视线。"));

        _expandBox = Numeric("120 – 1200", 120, 1200, 20);
        _collapseBox = Numeric("120 – 1200", 120, 1200, 20);
        panel.Children.Add(Field("展开 / 收起动画（毫秒）", Row(_expandBox, _collapseBox),
            "欠阻尼弹簧曲线（轻微超调后贴回）。收起略快，手感更利落。"));

        _outsideClickCheck = new CheckBox { Content = "点击面板外任意位置时自动收回" };
        _expandOnStartupCheck = new CheckBox { Content = "启动 ClassIsland 时自动展开面板" };
        _dockChipCheck = new CheckBox { Content = "面板底部显示「停靠边切换」按钮" };
        panel.Children.Add(_outsideClickCheck);
        panel.Children.Add(_expandOnStartupCheck);
        panel.Children.Add(_dockChipCheck);

        _glassCheck = new CheckBox
        {
            Content = "液态玻璃质感（半透明 + 1px 内高光；老机器 / 远程桌面可关闭）",
        };
        panel.Children.Add(Field("外观", _glassCheck, "关掉后是不透明深色底，最省显存。"));

        _fontChoiceBox = new ComboBox { MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left };
        _fontChoiceBox.Items.Add("Melos 同款：Inter + Noto Sans SC（推荐）");
        _fontChoiceBox.Items.Add("系统 微软雅黑 UI");
        _fontChoiceBox.Items.Add("系统 Segoe UI（英文数字更精致）");
        _fontChoiceBox.Items.Add("自定义字体名");
        _fontCustomBox = new TextBox
        {
            Watermark = "系统里已安装的字体族名，例如 MiSans",
            Width = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("界面字体", StackWith(_fontChoiceBox, _fontCustomBox),
            "默认改用 Melos 播放器同款字体栈：Inter（拉丁/数字）+ Noto Sans SC（中文），随插件嵌入、不依赖系统。字体名填错不会崩，会自动退回系统字体。"));

        _themeModeBox = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        _themeModeBox.Items.Add("跟随封面（莫奈取色）");
        _themeModeBox.Items.Add("系统蓝");
        _themeModeBox.Items.Add("自定义颜色");
        _customColorBox = new TextBox
        {
            Watermark = "自定义颜色 #RRGGBB",
            Width = 220,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("主题色", StackWith(_themeModeBox, _customColorBox),
            "跟随封面时，闪电条、进度条、把手、顶部光晕一起变。"));

        panel.Children.Add(new TextBlock
        {
            Text = "模块排序",
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 8, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "选中一行后用「上移 / 下移」调整侧边栏里的先后顺序，保存后生效。",
            FontSize = 12,
            Opacity = 0.62,
            TextWrapping = TextWrapping.Wrap,
        });

        _moduleOrderList = new ListBox { Height = 148 };
        panel.Children.Add(_moduleOrderList);

        var orderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var up = new Button { Content = "上移" };
        up.Click += (_, _) => MoveModuleOrder(-1);
        var down = new Button { Content = "下移" };
        down.Click += (_, _) => MoveModuleOrder(1);
        orderButtons.Children.Add(up);
        orderButtons.Children.Add(down);
        panel.Children.Add(orderButtons);

        _moduleSystemCheck = new CheckBox { Content = "系统控制：防呆锁屏 / 清理内存" };
        _moduleMuteCheck = new CheckBox { Content = "实验性：显示「一键静音」按钮（部分驱动解除静音会把音量拉满，慎用）" };
        panel.Children.Add(_moduleSystemCheck);
        panel.Children.Add(_moduleMuteCheck);

        return panel;
    }

    // ══ 2 · 媒体与歌词 ═════════════════════════════════════════════════════

    private Control BuildMedia()
    {
        var panel = Stack(8);

        _moduleMediaCheck = new CheckBox { Content = "显示媒体卡（SMTC 当前播放 + 上一首 / 播放 / 下一首）" };
        panel.Children.Add(_moduleMediaCheck);

        _lyricsFontBox = new NumericUpDown
        {
            Minimum = 9.5m,
            Maximum = 15m,
            Increment = 0.5m,
            FormatString = "0.0",
            Watermark = "9.5 – 15",
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 140,
        };
        panel.Children.Add(Field("歌词字号", _lyricsFontBox,
            "当前行是这个字号，上下行按 84% 自动缩小。默认 11.5。"));

        _fontWeightBox = new ComboBox { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
        _fontWeightBox.Items.Add("纤细（Light）");
        _fontWeightBox.Items.Add("常规（Regular）");
        _fontWeightBox.Items.Add("中等（Medium）");
        _fontWeightBox.Items.Add("半粗（SemiBold）");
        panel.Children.Add(Field("歌词字重", _fontWeightBox,
            "同时作用于当前行歌词与歌名。默认常规。"));

        _lyricsCollapsedCheck = new CheckBox { Content = "默认收起歌词区（点歌词区右上角箭头可随时展开）" };
        panel.Children.Add(Field("歌词区", _lyricsCollapsedCheck,
            "收起后只保留当前一句，上下句与 AI 译文都隐藏，给课件区腾出空间。"));

        _ktvCheck = new CheckBox { Content = "KTV 逐字高亮（单行歌词按进度点亮；换行成多行时整句统一色）" };
        _duetCheck = new CheckBox { Content = "对唱分列（识别「男：/女：」标签，男声左对齐、女声右对齐）" };
        panel.Children.Add(Field("歌词动效", StackWith(_ktvCheck, _duetCheck),
            "对唱标签来自歌词文件本身；没有标签的歌按独唱处理。"));

        return panel;
    }

    // ══ 3 · 课堂工具 ═══════════════════════════════════════════════════════

    private Control BuildTeaching()
    {
        var panel = Stack(8);

        _moduleWhiteboardCheck = new CheckBox { Content = "白板批注（笔锋 / 三档粗细 / 滑动橡皮）" };
        _moduleSlideCheck = new CheckBox { Content = "课件续页（记页码 + 一键从上次那页放映）" };
        _moduleSpotlightCheck = new CheckBox { Content = "聚光灯（全屏遮罩 + 羽化高亮圆）" };
        _moduleTimerCheck = new CheckBox { Content = "快捷倒计时（5 / 10 / 15 分钟）" };
        _moduleScreenshotCheck = new CheckBox { Content = "一键截屏（保存 + 复制到剪贴板）" };

        _autoPromptCheck = new CheckBox
        {
            Content = "上课检测到课件有「上次进度」时，自动滑出侧边栏提示续播",
        };
        panel.Children.Add(Field("课件自动提示", _autoPromptCheck,
            "只在「上课中 + 课件在屏 + 有进度记录」时触发；滑出不抢 PPT 焦点。"));

        _autoPromptSecondsBox = Numeric("5 – 30", 5, 30, 1);
        panel.Children.Add(Field("提示停留时间（秒）", _autoPromptSecondsBox,
            "这 N 秒内老师没碰面板就自动收起；一旦点了面板/进了画笔模式，倒计时立刻作废。"));

        panel.Children.Add(Field("启用的工具", StackWith(
                _moduleWhiteboardCheck, _moduleSlideCheck, _moduleSpotlightCheck,
                _moduleTimerCheck, _moduleScreenshotCheck),
            "关掉的项目不进侧边栏，底层监听也一并停止。"));

        panel.Children.Add(new TextBlock
        {
            Text = "防呆锁屏",
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 10, 0, 0),
        });

        _lockPasswordBox = new TextBox
        {
            PasswordChar = '●',
            Watermark = "解锁口令（留空则只能用快捷键）",
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 260,
        };
        _clearPasswordCheck = new CheckBox { Content = "清除已设置的口令" };
        panel.Children.Add(Field("解锁口令", StackWith(_lockPasswordBox, _clearPasswordCheck),
            "已设置口令时输入框留空表示「不修改」。"));

        _lockHotkeyBox = new TextBox
        {
            Watermark = "Ctrl+Shift+Alt+U",
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 260,
        };
        panel.Children.Add(Field("解锁快捷键", _lockHotkeyBox,
            "写法：修饰键 + 一个字母/数字/F1–F24。默认 Ctrl+Shift+Alt+U，避开常见软件占用的组合。"));

        _lockAutoUnlockBox = Numeric("30 – 600", 30, 600, 10);
        panel.Children.Add(Field("强制自动解锁（秒）", _lockAutoUnlockBox,
            "默认 120 秒，无条件解除锁定并卸载键盘钩子——最后一道保险。"));

        return panel;
    }

    // ══ 4 · AI 大模型 ══════════════════════════════════════════════════════

    private Control BuildAi()
    {
        var panel = Stack(8);

        _aiPresetBox = new ComboBox
        {
            ItemsSource = AiProviderPresets.All,
            MinWidth = 240,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _aiPresetBox.SelectionChanged += OnAiPresetChanged;
        panel.Children.Add(Field("服务商预设", _aiPresetBox,
            "选中后自动填官方 Base URL 与推荐模型；「自定义」不覆盖你已填的内容。"));

        _aiBaseBox = new TextBox
        {
            Watermark = "https://api.deepseek.com/v1",
            Width = 340,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("Base URL", _aiBaseBox, "OpenAI 兼容接口根地址，末尾不要带 /。"));

        _aiModelBox = new TextBox
        {
            Watermark = "deepseek-chat",
            Width = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("模型名称", _aiModelBox, "豆包填控制台的接入点 ID（ep-…）。"));

        _aiKeyBox = new TextBox
        {
            PasswordChar = '●',
            Watermark = "sk-…",
            Width = 340,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(Field("API Key", _aiKeyBox,
            "明文存在插件配置目录（仅本机）。插件日志不会打印 Key 或请求正文。"));

        var testButton = new Button { Content = "测试连接", Padding = new Thickness(14, 6, 14, 6) };
        testButton.Click += OnAiTestClick;
        _aiStatusText = new TextBlock
        {
            Text = "未测试",
            FontSize = 12,
            Opacity = 0.62,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var testRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        testRow.Children.Add(testButton);
        testRow.Children.Add(_aiStatusText);
        panel.Children.Add(Field("连通性", testRow, null));

        _aiTranslateCheck = new CheckBox { Content = "AI 歌词翻译（外语歌词在下方显示中文翻译）" };
        _aiQuoteCheck = new CheckBox { Content = "AI 每日寄语（每天一句，显示在侧边栏底部）" };
        panel.Children.Add(Field("启用功能", StackWith(_aiTranslateCheck, _aiQuoteCheck),
            "翻译每天每首歌只请求一次；寄语按日期缓存到本地，当天不再重复请求。"));

        return panel;
    }

    private void OnAiPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_aiPresetBox?.SelectedItem is not AiProviderPreset preset)
        {
            return;
        }

        if (preset.IsCustom)
        {
            return;
        }

        _aiBaseBox!.Text = preset.BaseUrl;
        if (!string.IsNullOrWhiteSpace(preset.Model))
        {
            _aiModelBox!.Text = preset.Model;
        }

        if (!string.IsNullOrWhiteSpace(preset.Note) && _aiStatusText is not null)
        {
            _aiStatusText.Text = preset.Note;
        }
    }

    private async void OnAiTestClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_ai is null)
            {
                SetAiStatus("找不到 AI 服务（插件未完成初始化）。", false);
                return;
            }

            // 先把手上的值写进内存，测试才是「当前填的这一套」。
            ReadControlsInto(_settings);
            SetAiStatus("正在连接…", true);

            var (ok, message) = await _ai.TestAsync();
            SetAiStatus(message, ok);
        }
        catch (Exception ex)
        {
            SetAiStatus("测试失败：" + ex.Message, false);
        }
    }

    private void SetAiStatus(string message, bool ok)
    {
        if (_aiStatusText is null)
        {
            return;
        }

        _aiStatusText.Text = message;
        _aiStatusText.Foreground = ok ? Brushes.SeaGreen : Brushes.IndianRed;
    }

    // ══ 小工具 ═════════════════════════════════════════════════════════════

    private static Control Field(string label, Control control, string? hint)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical, Spacing = 3, Margin = new Thickness(0, 2, 0, 4) };
        stack.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 13 });
        stack.Children.Add(control);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 12,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return stack;
    }

    private static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var child in children)
        {
            row.Children.Add(child);
        }

        return row;
    }

    private static StackPanel StackWith(params Control[] children)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        foreach (var child in children)
        {
            stack.Children.Add(child);
        }

        return stack;
    }

    private static NumericUpDown Numeric(string watermark, int min, int max, int increment) => new()
    {
        Minimum = min,
        Maximum = max,
        Increment = increment,
        FormatString = "0",
        Watermark = watermark,
        HorizontalAlignment = HorizontalAlignment.Left,
        MinWidth = 120,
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

    // ══ 保存 / 预览 ════════════════════════════════════════════════════════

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
                ? "已保存并立即生效（尺寸、停靠边、动画、歌词与 AI 配置都已应用）。"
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

    // ══ 模块排序 ═══════════════════════════════════════════════════════════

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

    // ══ 读写 ═══════════════════════════════════════════════════════════════

    private void ReadControlsInto(QuickActionsSettings settings)
    {
        settings.Enabled = _enabledCheck?.IsChecked ?? settings.Enabled;
        settings.Edge = _edgeBox?.SelectedIndex == 1 ? SidebarEdge.Right : SidebarEdge.Left;
        if (_widthBox?.Value is { } width) settings.PanelWidth = (double)width;
        if (_heightBox?.Value is { } height) settings.PanelHeight = (double)height;
        if (_handleBox?.Value is { } handle) settings.HandleWidth = (double)handle;
        if (_expandBox?.Value is { } expand) settings.ExpandDurationMs = (int)expand;
        if (_collapseBox?.Value is { } collapse) settings.CollapseDurationMs = (int)collapse;
        settings.CollapseOnOutsideClick = _outsideClickCheck?.IsChecked ?? settings.CollapseOnOutsideClick;
        settings.ExpandOnStartup = _expandOnStartupCheck?.IsChecked ?? settings.ExpandOnStartup;
        settings.ShowDockChip = _dockChipCheck?.IsChecked ?? settings.ShowDockChip;
        settings.EnableGlassEffect = _glassCheck?.IsChecked ?? settings.EnableGlassEffect;
        settings.FontChoice = (_fontChoiceBox?.SelectedIndex ?? 0) switch
        {
            1 => "yahei",
            2 => "segoe",
            3 => "custom",
            _ => "melos",
        };
        if (!string.IsNullOrWhiteSpace(_fontCustomBox?.Text))
        {
            settings.CustomFontFamily = _fontCustomBox.Text.Trim();
        }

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

        settings.ModuleOrder = string.Join(",", _moduleOrder);

        settings.EnableSystemControl = _moduleSystemCheck?.IsChecked ?? settings.EnableSystemControl;
        settings.EnableMuteButton = _moduleMuteCheck?.IsChecked ?? settings.EnableMuteButton;

        settings.EnableMedia = _moduleMediaCheck?.IsChecked ?? settings.EnableMedia;
        if (_lyricsFontBox?.Value is { } fontSize) settings.LyricsFontSize = (double)fontSize;
        settings.EnableKtvHighlight = _ktvCheck?.IsChecked ?? settings.EnableKtvHighlight;
        settings.FontWeightChoice = (_fontWeightBox?.SelectedIndex ?? 1) switch
        {
            0 => "light",
            2 => "medium",
            3 => "semibold",
            _ => "normal",
        };
        settings.LyricsCollapsed = _lyricsCollapsedCheck?.IsChecked ?? settings.LyricsCollapsed;
        settings.EnableDuetLayout = _duetCheck?.IsChecked ?? settings.EnableDuetLayout;

        settings.EnableWhiteboard = _moduleWhiteboardCheck?.IsChecked ?? settings.EnableWhiteboard;
        settings.EnableSlideResume = _moduleSlideCheck?.IsChecked ?? settings.EnableSlideResume;
        settings.EnableSpotlight = _moduleSpotlightCheck?.IsChecked ?? settings.EnableSpotlight;
        settings.EnableTimer = _moduleTimerCheck?.IsChecked ?? settings.EnableTimer;
        settings.EnableScreenshot = _moduleScreenshotCheck?.IsChecked ?? settings.EnableScreenshot;
        settings.EnableSlideAutoPrompt = _autoPromptCheck?.IsChecked ?? settings.EnableSlideAutoPrompt;
        if (_autoPromptSecondsBox?.Value is { } promptSeconds)
        {
            settings.SlidePromptSeconds = (int)promptSeconds;
        }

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

        if (_aiPresetBox?.SelectedItem is AiProviderPreset preset)
        {
            settings.AiPreset = preset.Name;
        }

        settings.AiBaseUrl = (_aiBaseBox?.Text ?? settings.AiBaseUrl).Trim().TrimEnd('/');
        settings.AiModel = (_aiModelBox?.Text ?? settings.AiModel).Trim();
        settings.AiApiKey = (_aiKeyBox?.Text ?? settings.AiApiKey).Trim();
        settings.EnableAiLyricsTranslation = _aiTranslateCheck?.IsChecked ?? settings.EnableAiLyricsTranslation;
        settings.EnableAiDailyQuote = _aiQuoteCheck?.IsChecked ?? settings.EnableAiDailyQuote;
    }

    private void WriteSettingsToControls()
    {
        if (_enabledCheck is not null) _enabledCheck.IsChecked = _settings.Enabled;
        if (_edgeBox is not null) _edgeBox.SelectedIndex = _settings.Edge == SidebarEdge.Right ? 1 : 0;
        if (_widthBox is not null) _widthBox.Value = (decimal)_settings.PanelWidth;
        if (_heightBox is not null) _heightBox.Value = (decimal)_settings.PanelHeight;
        if (_handleBox is not null) _handleBox.Value = (decimal)_settings.HandleWidth;
        if (_expandBox is not null) _expandBox.Value = _settings.ExpandDurationMs;
        if (_collapseBox is not null) _collapseBox.Value = _settings.CollapseDurationMs;
        if (_outsideClickCheck is not null) _outsideClickCheck.IsChecked = _settings.CollapseOnOutsideClick;
        if (_expandOnStartupCheck is not null) _expandOnStartupCheck.IsChecked = _settings.ExpandOnStartup;
        if (_dockChipCheck is not null) _dockChipCheck.IsChecked = _settings.ShowDockChip;
        if (_glassCheck is not null) _glassCheck.IsChecked = _settings.EnableGlassEffect;
        if (_fontChoiceBox is not null) _fontChoiceBox.SelectedIndex = _settings.FontChoice switch
        {
            "yahei" => 1,
            "segoe" => 2,
            "custom" => 3,
            _ => 0,
        };
        if (_fontCustomBox is not null) _fontCustomBox.Text = _settings.CustomFontFamily;
        if (_themeModeBox is not null) _themeModeBox.SelectedIndex = _settings.ThemeMode switch
        {
            "blue" => 1,
            "custom" => 2,
            _ => 0,
        };
        if (_customColorBox is not null) _customColorBox.Text = _settings.CustomThemeColor;

        LoadModuleOrder();

        if (_moduleSystemCheck is not null) _moduleSystemCheck.IsChecked = _settings.EnableSystemControl;
        if (_moduleMuteCheck is not null) _moduleMuteCheck.IsChecked = _settings.EnableMuteButton;

        if (_moduleMediaCheck is not null) _moduleMediaCheck.IsChecked = _settings.EnableMedia;
        if (_lyricsFontBox is not null) _lyricsFontBox.Value = (decimal)_settings.LyricsFontSize;
        if (_ktvCheck is not null) _ktvCheck.IsChecked = _settings.EnableKtvHighlight;
        if (_fontWeightBox is not null) _fontWeightBox.SelectedIndex = _settings.FontWeightChoice switch
        {
            "light" => 0,
            "medium" => 2,
            "semibold" => 3,
            _ => 1,
        };
        if (_lyricsCollapsedCheck is not null) _lyricsCollapsedCheck.IsChecked = _settings.LyricsCollapsed;
        if (_duetCheck is not null) _duetCheck.IsChecked = _settings.EnableDuetLayout;

        if (_moduleWhiteboardCheck is not null) _moduleWhiteboardCheck.IsChecked = _settings.EnableWhiteboard;
        if (_moduleSlideCheck is not null) _moduleSlideCheck.IsChecked = _settings.EnableSlideResume;
        if (_moduleSpotlightCheck is not null) _moduleSpotlightCheck.IsChecked = _settings.EnableSpotlight;
        if (_moduleTimerCheck is not null) _moduleTimerCheck.IsChecked = _settings.EnableTimer;
        if (_moduleScreenshotCheck is not null) _moduleScreenshotCheck.IsChecked = _settings.EnableScreenshot;
        if (_autoPromptCheck is not null) _autoPromptCheck.IsChecked = _settings.EnableSlideAutoPrompt;
        if (_autoPromptSecondsBox is not null) _autoPromptSecondsBox.Value = _settings.SlidePromptSeconds;

        if (_lockAutoUnlockBox is not null) _lockAutoUnlockBox.Value = _settings.LockAutoUnlockSeconds;
        if (_lockHotkeyBox is not null) _lockHotkeyBox.Text = _settings.LockHotkey;
        if (_lockPasswordBox is not null)
        {
            _lockPasswordBox.Text = string.Empty;
            _lockPasswordBox.Watermark = string.IsNullOrEmpty(_settings.LockPasswordHash)
                ? "解锁口令（留空则只能用快捷键）"
                : "已设置口令，留空表示不修改";
        }

        if (_clearPasswordCheck is not null) _clearPasswordCheck.IsChecked = false;

        if (_aiPresetBox is not null)
        {
            var preset = AiProviderPresets.All.FirstOrDefault(p =>
                             string.Equals(p.Name, _settings.AiPreset, StringComparison.OrdinalIgnoreCase))
                         ?? AiProviderPresets.Match(_settings.AiBaseUrl);
            _aiPresetBox.SelectedItem = preset;
        }

        if (_aiBaseBox is not null) _aiBaseBox.Text = _settings.AiBaseUrl;
        if (_aiModelBox is not null) _aiModelBox.Text = _settings.AiModel;
        if (_aiKeyBox is not null) _aiKeyBox.Text = _settings.AiApiKey;
        if (_aiTranslateCheck is not null) _aiTranslateCheck.IsChecked = _settings.EnableAiLyricsTranslation;
        if (_aiQuoteCheck is not null) _aiQuoteCheck.IsChecked = _settings.EnableAiDailyQuote;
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
