// ─── 插件入口 ─────────────────────────────────────────────────────────────
// 已用反射核对过 ClassIsland.Core 2.1.0.1 的真实签名（tools/ApiDump）：
//   · PluginBase 有 protected 无参构造 + public virtual Initialize(HostBuilderContext, IServiceCollection)
//   · 入口类打 [PluginEntrance]
//   · ClassIsland.Core.AppBase 有 public static AppBase Current 与 event EventHandler AppStarted
//
// 初始化时机：宿主 ConfigureServices 阶段（UI 还没起来），所以这里只做"注册 + 读配置 + 写日志"，
// 窗口创建统一推迟到 AppStarted。

using System;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Services;
using ClassIsland.QuickActions.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.QuickActions;

[PluginEntrance]
public sealed class QuickActionsPlugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        try
        {
            PluginLog.Init(PluginConfigFolder);

            var store = new QuickActionsSettingsStore(PluginConfigFolder);
            var settings = store.Load();
            var system = new SystemControlService(settings);
            var whiteboard = new WhiteboardService(settings, () => store.TrySave(settings));
            var media = new MediaSessionService();

            // 模块四：课件台账与监听（台账放在插件配置目录，卸载插件也不会丢）
            var ledger = new Slides.SlideLedger(PluginConfigFolder);
            var slides = new Slides.SlideMonitor(ledger);
            if (settings.EnableSlideResume)
            {
                slides.Start();
            }

            var spotlight = new SpotlightService();
            var timer = new TimerService();
            var screenshot = new ScreenshotService(settings);
            var lessonHook = new LessonHookService();
            var ecosystem = new EcosystemService(PluginConfigFolder);
            var ai = new AiService(settings, PluginConfigFolder);
            var lyrics = new LyricsService(settings, ai);
            var sidebar = new SidebarService(settings, store, system, whiteboard, media, slides, spotlight, timer, screenshot, lessonHook, ecosystem, lyrics, ai);

            services.AddSingleton(store);
            services.AddSingleton(settings);
            services.AddSingleton(system);
            services.AddSingleton(whiteboard);
            services.AddSingleton(media);
            services.AddSingleton(slides);
            services.AddSingleton(spotlight);
            services.AddSingleton(timer);
            services.AddSingleton(screenshot);
            services.AddSingleton(lessonHook);
            services.AddSingleton(ecosystem);
            services.AddSingleton(ai);
            services.AddSingleton(lyrics);
            services.AddSingleton(sidebar);

            // 设置页单独兜底：注册失败不能影响侧边栏本身。
            try
            {
                services.AddSettingsPage<QuickActionsSettingsPage>();
                PluginLog.Info("设置页已注册：设置 → 插件 → 快捷操作控制中心");
            }
            catch (Exception ex)
            {
                PluginLog.Error("注册设置页失败（侧边栏功能继续工作）", ex);
            }

            if (!settings.Enabled)
            {
                PluginLog.Warn("配置里 Enabled=false，本次不创建侧边栏（改 QuickActions.json 或设置页后重启生效）");
                return;
            }

            var app = AppBase.Current;
            if (app is null)
            {
                PluginLog.Error("AppBase.Current 为空，无法确定 UI 线程，侧边栏未创建");
                return;
            }

            if (app.MainWindow is not null)
            {
                // 插件热重载/后加载：宿主已经跑起来了，直接建。
                lessonHook.TryAttach();
                sidebar.Start();
            }
            else
            {
                app.AppStarted += (_, _) =>
                {
                    PluginLog.Info("收到 AppStarted，开始创建侧边栏");
                    lessonHook.TryAttach();
                    sidebar.Start();
                };
            }

            PluginLog.Info(
                $"快捷操作控制中心初始化完成：edge={settings.Edge} " +
                $"面板={settings.PanelWidth}×{settings.PanelHeight} 把手={settings.HandleWidth}px " +
                $"动画={settings.ExpandDurationMs}/{settings.CollapseDurationMs}ms");
        }
        catch (Exception ex)
        {
            // 绝不让插件异常炸宿主：记录后宿主继续启动（本插件功能不可用）。
            try
            {
                PluginLog.Error("插件初始化异常（已捕获，宿主继续启动）", ex);
            }
            catch
            {
                // 日志都失败只能放弃。
            }
        }
    }
}
