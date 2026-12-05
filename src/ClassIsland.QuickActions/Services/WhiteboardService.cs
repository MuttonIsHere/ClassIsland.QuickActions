// ─── 白板服务（模块二门面）────────────────────────────────────────────────
// 管两个窗口的生命周期与联动：
//   · WhiteboardWindow：全屏画布，负责"接管 / 穿透"两种形态；
//   · InkToolbarWindow：悬浮工具栏，只在画笔模式出现。
//
// 关键约定：
//   1. 画布必须先 Show 再 SetDrawingMode —— 拿 HWND 才能改 ex-style；
//   2. 工具栏后 Show，并显式 SetWindowPos(HWND_TOPMOST) 顶一次，
//      否则它可能被同为 Topmost 的画布压住，点不到；
//   3. 退出画笔模式只关工具栏、把画布切回穿透 —— 已经画好的批注**保留**在屏幕上，
//      老师可以继续讲；要清掉按工具栏的「清空」或侧边栏再次进入后清空。
//
// 为什么保留批注：老师常常"讲完这段再退出画笔"，此时批注还该留在课件上。
// 直接清空是不可逆操作，不该由"退出"这个动作隐式触发。

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class WhiteboardService : IDisposable
{
    private readonly QuickActionsSettings _settings;
    private readonly Action? _persist;

    private WhiteboardWindow? _canvas;
    private InkToolbarWindow? _toolbar;

    public WhiteboardService(QuickActionsSettings settings, Action? persist = null)
    {
        _settings = settings;
        _persist = persist;
    }

    public bool IsPenMode { get; private set; }

    public int StrokeCount => _canvas?.Canvas.StrokeCount ?? 0;

    /// <summary>侧边栏按钮调用：进 / 出画笔模式。</summary>
    public void Toggle()
    {
        if (IsPenMode)
        {
            ExitPenMode();
        }
        else
        {
            EnterPenMode();
        }
    }

    public void EnterPenMode()
    {
        try
        {
            if (_canvas is null)
            {
                _canvas = new WhiteboardWindow();
                _canvas.Closed += (_, _) => _canvas = null;
            }

            _canvas.Show();
            ApplyInitialInkStyle();
            _canvas.SetDrawingMode(true);

            EnsureToolbar();

            IsPenMode = true;
            PluginLog.Info($"白板：进入画笔模式（笔迹 {StrokeCount} 条）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("进入画笔模式失败", ex);
            IsPenMode = false;
        }
    }

    public void ExitPenMode()
    {
        try
        {
            CloseToolbar();

            // 画布不关，只切回穿透：批注继续留在屏幕上。
            _canvas?.SetDrawingMode(false);

            IsPenMode = false;
            PluginLog.Info($"白板：退出画笔模式（保留 {StrokeCount} 条批注）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("退出画笔模式失败", ex);
        }
    }

    public void ClearInk()
    {
        try
        {
            _canvas?.Canvas.Clear();
            PluginLog.Info("白板：已清空笔迹");
        }
        catch (Exception ex)
        {
            PluginLog.Error("清空笔迹失败", ex);
        }
    }

    private void EnsureToolbar()
    {
        if (_toolbar is null)
        {
            _toolbar = new InkToolbarWindow();
            _toolbar.ColorChanged += color =>
            {
                _canvas?.Canvas.SetColor(color);
                _settings.InkColorHex = ToHex(color);
                _persist?.Invoke();
                _canvas?.UpdateBanner();
            };
            _toolbar.WidthChanged += level =>
            {
                _canvas?.Canvas.SetWidthLevel(level);
                _settings.InkWidthLevel = level;
                _persist?.Invoke();
                _canvas?.UpdateBanner();
            };
            _toolbar.ToolChanged += tool =>
            {
                _canvas?.Canvas.SetTool(tool);
                _canvas?.UpdateBanner();
            };
            _toolbar.ClearRequested += ClearInk;
            _toolbar.ExitRequested += ExitPenMode;
            _toolbar.Closed += (_, _) => _toolbar = null;
        }

        _toolbar.Show();
        _toolbar.PlaceAtTopCenter();
        _toolbar.SyncTool(_canvas?.Canvas.Tool ?? InkTool.Pen);

        // 显式把工具栏顶到最上层：画布同为 Topmost，仅靠 Show 顺序并不可靠。
        BringToFront(_toolbar);

        // SizeToContent 的宽度要等一帧才准，补一次定位。
        Avalonia.Threading.Dispatcher.UIThread.Post(_toolbar.PlaceAtTopCenter);
    }

    private void CloseToolbar()
    {
        if (_toolbar is null)
        {
            return;
        }

        try
        {
            _toolbar.Close();
        }
        catch (Exception ex)
        {
            PluginLog.Error("关闭白板工具栏失败（已忽略）", ex);
        }

        _toolbar = null;
    }

    private void ApplyInitialInkStyle()
    {
        if (_canvas is null)
        {
            return;
        }

        if (Color.TryParse(_settings.InkColorHex, out var color))
        {
            _canvas.Canvas.SetColor(color);
        }

        _canvas.Canvas.SetWidthLevel(_settings.InkWidthLevel);
    }

    private static void BringToFront(Window window)
    {
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle is null)
            {
                return;
            }

            NativeMethods.SetWindowPos(
                handle.Handle,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch
        {
            // 顶不上去也不影响功能，工具栏仍在。
        }
    }

    private static string ToHex(Color color) => $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    public void Dispose()
    {
        CloseToolbar();
        try
        {
            _canvas?.Close();
        }
        catch
        {
            // 关闭失败交给进程退出。
        }

        _canvas = null;
    }
}
