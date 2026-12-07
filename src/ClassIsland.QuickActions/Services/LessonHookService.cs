// ─── 上课联动：接入 ClassIsland 的 ILessonsService ─────────────────────────
//
// 拿服务的方式：ClassIsland 的 App 有 public static T GetService<T>()，
// 但插件编译期只能见到 AppBase，所以运行时反射调用 AppBase.Current 的具体类型
// （ClassIsland.App）上的 GetService<ILessonsService>()。
// 全程异常捕获：拿不到就降级成「不自动提示」，绝不影响侧边栏主功能。

using System;
using System.Reflection;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.QuickActions.Logging;
using ClassIsland.Shared.Enums;

namespace ClassIsland.QuickActions.Services;

public sealed class LessonHookService : IDisposable
{
    private ILessonsService? _lessons;
    private bool _subscribed;

    /// <summary>进入上课状态时触发（可能来自主计时器线程，订阅方自己编组）。</summary>
    public event Action? ClassStarted;

    public bool IsAttached => _lessons is not null;

    public TimeState CurrentState
    {
        get
        {
            try
            {
                return _lessons?.CurrentState ?? TimeState.None;
            }
            catch
            {
                return TimeState.None;
            }
        }
    }

    /// <summary>是否正处「上课中」。用字符串比较，避免把宿主枚举类型暴露给无宿主环境（自检）。</summary>
    public bool IsOnClass
    {
        get
        {
            try
            {
                return _lessons?.CurrentState.ToString() == "OnClass";
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>当前科目名（反射读，避免绑定具体类型成员，兼容不同版本）。</summary>
    public string CurrentSubjectName
    {
        get
        {
            try
            {
                var subject = _lessons?.CurrentSubject;
                if (subject is null)
                {
                    return string.Empty;
                }

                var name = subject.GetType().GetProperty("Name");
                return name?.GetValue(subject)?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    public bool TryAttach()
    {
        if (_lessons is not null)
        {
            return true;
        }

        try
        {
            var app = AppBase.Current;
            if (app is null)
            {
                PluginLog.Warn("上课联动：AppBase.Current 为空，暂不接入");
                return false;
            }

            var getService = app.GetType().GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
            if (getService is null || !getService.IsGenericMethodDefinition)
            {
                PluginLog.Warn("上课联动：找不到 App.GetService<T>()，暂不接入");
                return false;
            }

            _lessons = getService.MakeGenericMethod(typeof(ILessonsService)).Invoke(null, null) as ILessonsService;
            if (_lessons is null)
            {
                PluginLog.Warn("上课联动：宿主未提供 ILessonsService，暂不接入");
                return false;
            }

            if (!_subscribed)
            {
                _lessons.OnClass += OnClass;
                _lessons.CurrentTimeStateChanged += OnStateChanged;
                _subscribed = true;
            }

            PluginLog.Info("上课联动：已接入 ILessonsService");
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("上课联动：接入失败（自动提示降级为不可用）：" + ex.Message);
            _lessons = null;
            return false;
        }
    }

    private void OnClass(object? sender, EventArgs e)
    {
        PluginLog.Info("上课联动：检测到上课事件");
        ClassStarted?.Invoke();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        try
        {
            if (_lessons?.CurrentState == TimeState.OnClass)
            {
                ClassStarted?.Invoke();
            }
        }
        catch
        {
            // 状态读取失败忽略。
        }
    }

    public void Dispose()
    {
        if (_lessons is null || !_subscribed)
        {
            return;
        }

        try
        {
            _lessons.OnClass -= OnClass;
            _lessons.CurrentTimeStateChanged -= OnStateChanged;
        }
        catch
        {
            // 忽略
        }

        _subscribed = false;
        _lessons = null;
    }
}
