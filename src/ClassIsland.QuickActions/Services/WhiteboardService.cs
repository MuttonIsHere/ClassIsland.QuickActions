// ─── 白板服务（模块二门面）────────────────────────────────────────────────
// v0.3.1：不再管理"工具栏窗口"——工具栏已经并进 WhiteboardWindow 内部。
// 现在这里只做三件事：创建/复用画布窗口、进/出画笔模式、把窗口状态同步进设置。
//
// 为什么砍掉独立工具栏窗口：两个同为 Topmost 的窗口之间的 z-order 不可靠，
// v0.3.0 的"卡死"正是这么来的。合成一个窗口后，工具栏永远在画布之上（Grid 顺序决定），
// 不存在"点不到退出按钮"的可能。

using System;
using Avalonia.Media;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class WhiteboardService : IDisposable
{
    private readonly QuickActionsSettings _settings;
    private readonly Action? _persist;

    private WhiteboardWindow? _canvas;

    public WhiteboardService(QuickActionsSettings settings, Action? persist = null)
    {
        _settings = settings;
        _persist = persist;
    }

    public bool IsPenMode { get; private set; }

    public int ItemCount => _canvas?.Canvas.ItemCount ?? 0;

    /// <summary>当前画布窗口（自检/诊断用）。</summary>
    public WhiteboardWindow? Window => _canvas;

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
                var window = new WhiteboardWindow();
                var reference = window;
                window.ExitRequested += () => ExitPenMode();
                window.Canvas.StrokesChanged += () => SyncSettings(reference);
                window.Closed += (_, _) => _canvas = null;
                _canvas = window;
            }

            _canvas.Show();
            ApplyInitialInkStyle(_canvas);
            _canvas.SetDrawingMode(true);

            IsPenMode = true;
            PluginLog.Info($"白板：进入画笔模式（画布上 {ItemCount} 个对象）");
        }
        catch (Exception ex)
        {
            IsPenMode = false;
            PluginLog.Error("进入画笔模式失败", ex);
        }
    }

    public void ExitPenMode()
    {
        try
        {
            // 画布不关，只切回穿透：批注继续留在屏幕上。
            _canvas?.SetDrawingMode(false);
            IsPenMode = false;
            SyncSettings(_canvas);
            PluginLog.Info($"白板：退出画笔模式（保留 {ItemCount} 个批注对象）");
        }
        catch (Exception ex)
        {
            PluginLog.Error("退出画笔模式失败", ex);
        }
    }

    private void ApplyInitialInkStyle(WhiteboardWindow window)
    {
        if (Color.TryParse(_settings.InkColorHex, out var color))
        {
            window.SetColor(color);
        }

        window.SetWidthLevel(_settings.InkWidthLevel);
    }

    private void SyncSettings(WhiteboardWindow? window)
    {
        if (window is null)
        {
            return;
        }

        var color = window.Canvas.Color;
        _settings.InkColorHex = $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
        _settings.InkWidthLevel = window.Canvas.WidthLevel;
        _persist?.Invoke();
    }

    public void Dispose()
    {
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
