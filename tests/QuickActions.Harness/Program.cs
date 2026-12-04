// ─── Harness 入口 ─────────────────────────────────────────────────────────
// 目的：不装 ClassIsland 也能把插件真正的 SidebarWindow 跑起来看效果、拍截图。
// 参数（都可选）：
//   --edge left|right     停靠边，默认 left
//   --expanded            启动即展开（跳过动画，方便截图）
//   --no-backdrop         不要那个"模拟课件"背景窗
//   --log <file>          额外日志（默认 输出目录/harness.log）
//   --config <folder>     配置目录（默认 %TEMP%\QuickActions.Harness）
//   --expand-after <ms>   延迟自动展开（录动画用）
//   --collapse-after <ms> 延迟自动收起
//   --make-icon <file>    只渲染插件图标 png 然后退出（manifest 用 256×256）

using System;
using Avalonia;

namespace QuickActions.Harness;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<HarnessApp>()
            .UsePlatformDetect()
            .LogToTrace();
}
