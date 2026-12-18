// ─── QuickActionsSettings —— 侧边栏配置模型 ───────────────────────────────
// 第一阶段只保留「形态/交互」相关的可调项：停靠边、尺寸、动画时长、点外部收回。
// 第二阶段接系统 API 时不要再把这些加进来，另开 ActionsSection（按钮清单/顺序/启用）。
//
// 约定：
//   · 所有尺寸单位是 DIP（与 Avalonia 布局一致），落盘也是 DIP；
//   · 反序列化后必须调用 Normalize()，防止用户手改 JSON 写出 3000px 的板子把屏幕糊死；
//   · 字段名保持 PascalCase，JsonSerializer 用 camelCase 策略落盘（见 SettingsStore）。

using System;

namespace ClassIsland.QuickActions.Settings;

/// <summary>侧边栏停靠的屏幕边缘。</summary>
public enum SidebarEdge
{
    /// <summary>屏幕最左侧（默认）。</summary>
    Left = 0,

    /// <summary>屏幕最右侧。</summary>
    Right = 1,
}

/// <summary>
/// 快捷操作控制中心的配置。
/// 设计原则：默认值即可用，不要求用户进设置页。
/// </summary>
public sealed class QuickActionsSettings
{
    /// <summary>插件总开关。关闭后不创建任何窗口（下次启动生效，避免设置页把自己所在的窗口关掉）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>停靠边。</summary>
    public SidebarEdge Edge { get; set; } = SidebarEdge.Left;

    /// <summary>展开后的面板宽度（DIP）。规范区间 200–300。</summary>
    public double PanelWidth { get; set; } = 264;

    /// <summary>展开后的面板高度（DIP），垂直居中显示。</summary>
    public double PanelHeight { get; set; } = 620;

    /// <summary>收起时露出的把手宽度（DIP）。规范区间 5–10，默认取下限附近。</summary>
    public double HandleWidth { get; set; } = 10;

    /// <summary>展开动画时长（毫秒）。阻尼曲线在 DampedEasing 内。</summary>
    public int ExpandDurationMs { get; set; } = 460;

    /// <summary>收起动画时长（毫秒）。收起比展开略快，手感更利落。</summary>
    public int CollapseDurationMs { get; set; } = 380;

    /// <summary>点击面板外任意位置时自动收回。</summary>
    public bool CollapseOnOutsideClick { get; set; } = true;

    /// <summary>面板展开时是否显示「停靠边」切换chip（第一阶段给调试用，正式版可关）。</summary>
    public bool ShowDockChip { get; set; } = true;

    /// <summary>启动时是否自动展开（默认收起，绝不挡主界面）。</summary>
    public bool ExpandOnStartup { get; set; }

    // ── 模块开关（老师可以只留基础功能）────────────────────────────────

    /// <summary>模块一：系统控制（锁屏 / 清内存）。</summary>
    public bool EnableSystemControl { get; set; } = true;

    /// <summary>
    /// 液态玻璃质感（半透明磨砂 + 1px 内高光 + 药丸按钮）。
    /// 关闭后退回纯色面板 —— 老机器 / 核显 / 远程桌面下更轻。
    /// </summary>
    public bool EnableGlassEffect { get; set; } = true;

    /// <summary>模块排序（逗号分隔的四个代号：media,teaching,ink,system）。</summary>
    public string ModuleOrder { get; set; } = "media,teaching,ink,system";

    // ── 媒体与歌词 ────────────────────────────────────────────────────────

    /// <summary>歌词当前行字号（10–15），上下句按比例缩小。</summary>
    public double LyricsFontSize { get; set; } = 11.5;

    /// <summary>逐字高亮（KTV 效果）：当前行按播放进度从左到右点亮。</summary>
    public bool EnableKtvHighlight { get; set; } = true;

    /// <summary>对唱分列：识别「男：/女：」标签，男声左对齐、女声右对齐。</summary>
    public bool EnableDuetLayout { get; set; } = true;

    /// <summary>歌词与歌名的字重：light / normal / medium / semibold。</summary>
    public string FontWeightChoice { get; set; } = "normal";

    /// <summary>上课时检测到课件有上次进度，自动滑出侧边栏提示续播。</summary>
    public bool EnableSlideAutoPrompt { get; set; } = true;

    /// <summary>自动提示停留秒数（5–30），超时无操作自动收起。</summary>
    public int SlidePromptSeconds { get; set; } = 10;

    /// <summary>歌词区是否收起（只留当前句）。</summary>
    public bool LyricsCollapsed { get; set; }

    /// <summary>界面字体：harmonyos（内置）/ yahei / segoe / custom。</summary>
    public string FontChoice { get; set; } = "melos";

    /// <summary>FontChoice = custom 时使用的系统字体族名（例如 "MiSans"）。</summary>
    public string CustomFontFamily { get; set; } = string.Empty;

    // ── AI 大模型 ────────────────────────────────────────────────────────

    /// <summary>选中的服务商预设名（只用于回填下拉框，真实地址看 AiBaseUrl）。</summary>
    public string AiPreset { get; set; } = "DeepSeek";

    /// <summary>OpenAI 兼容 Base URL（含 /v1 之类后缀，末尾不带 /）。</summary>
    public string AiBaseUrl { get; set; } = "https://api.deepseek.com/v1";

    /// <summary>模型名称（如 deepseek-chat / glm-4）。</summary>
    public string AiModel { get; set; } = "deepseek-chat";

    /// <summary>API Key（明文存在插件配置目录，仅本机）。</summary>
    public string AiApiKey { get; set; } = string.Empty;

    /// <summary>AI 歌词翻译：外语歌词在下方显示中文翻译。</summary>
    public bool EnableAiLyricsTranslation { get; set; }

    /// <summary>AI 每日寄语：每天生成一句班级寄语显示在侧边栏。</summary>
    public bool EnableAiDailyQuote { get; set; }

    /// <summary>主题色模式：cover=跟随封面 / blue=系统蓝 / custom=自定义。</summary>
    public string ThemeMode { get; set; } = "cover";

    /// <summary>自定义主题色（#RRGGBB），ThemeMode=custom 时生效。</summary>
    public string CustomThemeColor { get; set; } = "#3D9BEA";

    /// <summary>
    /// 实验性：是否显示「一键静音」按钮。<b>默认关闭</b> ——
    /// 部分声卡驱动在「解除静音」时会把主音量拨到 100%，容易把老师耳朵震聋。
    /// 默认砍掉这个按钮，想要的老师在设置里手动开。
    /// </summary>
    public bool EnableMuteButton { get; set; }

    /// <summary>模块二：白板画笔。</summary>
    public bool EnableWhiteboard { get; set; } = true;

    /// <summary>上次用的笔色（#RRGGBB 或 #AARRGGBB）。</summary>
    public string InkColorHex { get; set; } = "#FF3B30";

    /// <summary>上次用的粗细档位：0 细 / 1 中 / 2 粗。</summary>
    public int InkWidthLevel { get; set; } = 1;

    /// <summary>模块三：媒体控制（未实现，先留开关）。</summary>
    public bool EnableMedia { get; set; } = true;

    /// <summary>模块四：课件续页（未实现，先留开关）。</summary>
    public bool EnableSlideResume { get; set; } = true;

    // ── 教学神器（v1.1）────────────────────────────────────────────────

    /// <summary>聚光灯：全屏遮罩 + 鼠标周围羽化高亮圆。</summary>
    public bool EnableSpotlight { get; set; } = true;

    /// <summary>快捷倒计时：5/10/15 分钟。</summary>
    public bool EnableTimer { get; set; } = true;

    /// <summary>一键截屏：截屏 + 保存 + 剪贴板。</summary>
    public bool EnableScreenshot { get; set; } = true;

    /// <summary>截屏保存目录；空串表示用系统「图片」目录下的 Screenshots 子目录。</summary>
    public string ScreenshotFolder { get; set; } = string.Empty;

    // ── 锁屏 ────────────────────────────────────────────────────────────

    /// <summary>解锁口令的 SHA-256 十六进制；空串表示只允许 Ctrl+Alt+L 解锁。</summary>
    public string LockPasswordHash { get; set; } = string.Empty;

    /// <summary>强制自动解锁秒数（安全网，防止把教室电脑锁死）。默认 120 秒。</summary>
    public int LockAutoUnlockSeconds { get; set; } = 120;

    /// <summary>解锁快捷键文本（默认 Ctrl+Shift+Alt+U，刻意避开被其它软件抢的组合）。</summary>
    public string LockHotkey { get; set; } = Platform.HotkeyChord.DefaultText;

    /// <summary>把配置钳制到安全区间。任何来源（JSON / 设置页）的值都必须过一遍。</summary>
    public void Normalize()
    {
        PanelWidth = Math.Clamp(double.IsFinite(PanelWidth) ? PanelWidth : 264, 200, 300);
        PanelHeight = Math.Clamp(double.IsFinite(PanelHeight) ? PanelHeight : 620, 320, 900);
        HandleWidth = Math.Clamp(double.IsFinite(HandleWidth) ? HandleWidth : 10, 5, 10);
        ExpandDurationMs = Math.Clamp(ExpandDurationMs, 120, 1200);
        CollapseDurationMs = Math.Clamp(CollapseDurationMs, 120, 1200);

        if (!Enum.IsDefined(Edge))
        {
            Edge = SidebarEdge.Left;
        }

        InkWidthLevel = Math.Clamp(InkWidthLevel, 0, 2);
        // 注意：本文件会被 tools/GeometryTests 直接链接（那里没有 Avalonia 依赖），
        // 所以这里只做纯字符串校验，不要引 Avalonia.Media。
        if (!IsHexColor(InkColorHex))
        {
            InkColorHex = "#FF3B30";
        }

        LockAutoUnlockSeconds = Math.Clamp(LockAutoUnlockSeconds, 30, 600);
        LockPasswordHash = (LockPasswordHash ?? string.Empty).Trim();

        // 歌词字号：太小看不见、太大把卡片撑爆。
        LyricsFontSize = Math.Clamp(
            double.IsFinite(LyricsFontSize) && LyricsFontSize > 0 ? LyricsFontSize : 11.5, 9.5, 15);

        // 字体选择：只做白名单归一，未知值退回内置 HarmonyOS Sans。
        FontChoice = (FontChoice ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "melos" => "melos",
            "harmonyos" => "melos",   // 旧默认字体不再内置 → 迁到 Melos 同款 Inter + Noto Sans SC
            "yahei" => "yahei",
            "segoe" => "segoe",
            "custom" => "custom",
            _ => "melos",
        };
        CustomFontFamily = (CustomFontFamily ?? string.Empty).Trim();

        SlidePromptSeconds = Math.Clamp(SlidePromptSeconds, 5, 30);

        FontWeightChoice = (FontWeightChoice ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "medium" => "medium",
            "semibold" => "semibold",
            _ => "normal",
        };

        // AI 配置：只做格式清理，绝不校验 Key 是否有效（离线也要能存）。
        AiBaseUrl = (AiBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (AiBaseUrl.Length == 0)
        {
            AiBaseUrl = "https://api.deepseek.com/v1";
        }

        AiModel = (AiModel ?? string.Empty).Trim();
        AiApiKey = (AiApiKey ?? string.Empty).Trim();
        AiPreset = string.IsNullOrWhiteSpace(AiPreset) ? "Custom" : AiPreset.Trim();

        // 快捷键解析不了就退回默认，绝不留一个"配了但按不出来"的组合。
        if (!Platform.HotkeyChord.TryParse(LockHotkey, out _, out _))
        {
            LockHotkey = Platform.HotkeyChord.DefaultText;
        }
    }

    /// <summary>校验 #RRGGBB / #AARRGGBB（不依赖 Avalonia）。</summary>
    public static bool IsHexColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value[0] != '#')
        {
            return false;
        }

        if (value.Length is not (7 or 9))
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>深拷贝（设置页「还原默认」用）。</summary>
    public QuickActionsSettings Clone() => (QuickActionsSettings)MemberwiseClone();
}
