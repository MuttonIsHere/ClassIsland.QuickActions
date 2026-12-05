// ─── 聚光灯服务（模块「教学神器」门面）──────────────────────────────────────
// 只做三件事：创建/复用全屏遮罩窗口、进/出聚光灯、暴露状态给侧边栏按钮。

using System;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class SpotlightService : IDisposable
{
    private SpotlightWindow? _window;

    public bool IsActive { get; private set; }

    /// <summary>当前聚光灯窗口（自检/诊断用）。</summary>
    public SpotlightWindow? Window => _window;

    public void Toggle()
    {
        if (IsActive)
        {
            Exit();
        }
        else
        {
            Enter();
        }
    }

    public void Enter()
    {
        try
        {
            if (_window is null)
            {
                var window = new SpotlightWindow();
                window.ExitRequested += Exit;
                window.Closed += (_, _) => _window = null;
                _window = window;
            }

            _window.Show();
            _window.ActivateSpotlight();
            IsActive = true;
            PluginLog.Info("聚光灯：进入");
        }
        catch (Exception ex)
        {
            IsActive = false;
            PluginLog.Error("进入聚光灯失败", ex);
        }
    }

    public void Exit()
    {
        try
        {
            IsActive = false;
            _window?.Close();
            PluginLog.Info("聚光灯：退出");
        }
        catch (Exception ex)
        {
            PluginLog.Error("退出聚光灯失败", ex);
        }
    }

    public void Dispose()
    {
        try
        {
            _window?.Close();
        }
        catch
        {
            // 关闭失败交给进程退出。
        }

        _window = null;
    }
}
