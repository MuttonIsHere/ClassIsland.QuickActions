// ─── 白板服务（模块二门面）────────────────────────────────────────────────
// v0.3.1：不再管理"工具栏窗口"——工具栏已经并进 WhiteboardWindow 内部。
// 现在这里只做三件事：创建/复用画布窗口、进/出画笔模式、把窗口状态同步进设置。
//
// 为什么砍掉独立工具栏窗口：两个同为 Topmost 的窗口之间的 z-order 不可靠，
// v0.3.0 的"卡死"正是这么来的。合成一个窗口后，工具栏永远在画布之上（Grid 顺序决定），
// 不存在"点不到退出按钮"的可能。

using System;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class WhiteboardService : IDisposable
{
    private readonly QuickActionsSettings _settings;
    private readonly Action? _persist;
    private readonly DispatcherTimer _guardTimer;

    private WhiteboardWindow? _canvas;

    public WhiteboardService(QuickActionsSettings settings, Action? persist = null)
    {
        _settings = settings;
        _persist = persist;

        // 兜底守卫：每秒检查一次，只要不处于画笔模式、画布却还可见，就强制隐藏。
        // 这是「幽灵画布」的最后一道保险，即便状态判断在任何地方出了岔子也能兜住。
        _guardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _guardTimer.Tick += (_, _) => GuardTick();
        _guardTimer.Start();
    }

    private void GuardTick()
    {
        try
        {
            if (!IsPenMode && _canvas is { } window && window.IsVisible)
            {
                PluginLog.Warn("白板：守卫发现非画笔模式下画布仍可见，强制隐藏");
                window.Hide();
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error("白板：守卫检查异常", ex);
        }
    }

    public bool IsPenMode { get; private set; }

    /// <summary>
    /// 画笔模式状态变化时触发（进/出都触发）。侧边栏订阅它来刷新按钮文字——
    /// 这样在白板里点退出（红叉 / 双 Esc）后，侧边栏按钮能立刻变回「白板批注」。
    /// </summary>
    public event Action? PenModeChanged;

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

            ApplyInitialInkStyle(_canvas);
            _canvas.SetDrawingMode(true);   // 内部会 Show()

            IsPenMode = true;
            PenModeChanged?.Invoke();
            PluginLog.Info($"白板：进入画笔模式（画布上 {ItemCount} 个对象）");
        }
        catch (Exception ex)
        {
            IsPenMode = false;
            PenModeChanged?.Invoke();
            PluginLog.Error("进入画笔模式失败", ex);
        }
    }

    public void ExitPenMode()
    {
        try
        {
            SyncSettings(_canvas);
        }
        catch (Exception ex)
        {
            PluginLog.Error("退出画笔：保存设置失败", ex);
        }
        finally
        {
            // finally 兜底：无论保存是否成功，都强制隐藏画布 + 清空笔画，杜绝幽灵画布。
            IsPenMode = false;
            try
            {
                _canvas?.SetDrawingMode(false);   // 内部 try-finally：清空笔画 + Hide()
            }
            catch (Exception ex)
            {
                PluginLog.Error("退出画笔模式失败", ex);
                _canvas?.Hide();                  // 再兜一层：直接隐藏
            }

            PenModeChanged?.Invoke();
            PluginLog.Info("白板：退出画笔模式（画布已隐藏并清空）");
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
        _guardTimer.Stop();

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
