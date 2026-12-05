// ─── 快捷倒计时服务（教学神器之二门面）──────────────────────────────────────

using System;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Services;

public sealed class TimerService : IDisposable
{
    private TimerWindow? _window;

    public bool IsOpen => _window is not null;

    public void Show()
    {
        try
        {
            if (_window is null)
            {
                var window = new TimerWindow();
                window.Closed += (_, _) => _window = null;
                _window = window;
            }

            _window.Show();
            PluginLog.Info("倒计时：打开");
        }
        catch (Exception ex)
        {
            PluginLog.Error("打开倒计时失败", ex);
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
