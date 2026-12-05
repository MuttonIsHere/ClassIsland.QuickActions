// 面板里的大按钮模型。
// 第一版是 init-only 的纯展示对象；模块一要求「图标实时反映状态」，所以改成 INPC：
// 静音状态变化时直接改 Title / Subtitle / IconPath / Accent，绑定会自动刷新，
// 不需要重建整个 Actions 集合（重建会导致按钮闪烁、点击态丢失）。

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;

namespace ClassIsland.QuickActions.UI;

/// <summary>侧边栏四个折叠分区。</summary>
public enum ActionGroup
{
    /// <summary>🎵 媒体与控制（音乐、倒计时）。</summary>
    Media = 0,

    /// <summary>📊 课件与教学（续播、聚光灯、截屏）。</summary>
    Teaching = 1,

    /// <summary>✏️ 课堂批注（白板）。</summary>
    Ink = 2,

    /// <summary>⚙️ 系统综合（锁屏、清理等）。</summary>
    System = 3,
}

public sealed class SidebarAction : INotifyPropertyChanged
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _iconPath = string.Empty;
    private IBrush _accent = Brushes.White;
    private IBrush _iconBackground = Brushes.Transparent;
    private bool _isActive;

    /// <summary>稳定标识，按下时按它分派到真实动作（mute / lock / cleanup / …）。</summary>
    public required string Id { get; init; }

    /// <summary>所属分区（决定它落在哪个折叠卡片里）。</summary>
    public ActionGroup Group { get; init; } = ActionGroup.System;

    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        set => Set(ref _subtitle, value);
    }

    /// <summary>SVG path 数据的迷你图标（24×24 视口，描边渲染）。</summary>
    public string IconPath
    {
        get => _iconPath;
        set => Set(ref _iconPath, value);
    }

    /// <summary>图标描边色。</summary>
    public IBrush Accent
    {
        get => _accent;
        set => Set(ref _accent, value);
    }

    /// <summary>图标底块色（半透明，压在深色面板上）。</summary>
    public IBrush IconBackground
    {
        get => _iconBackground;
        set => Set(ref _iconBackground, value);
    }

    /// <summary>是否处于「激活」状态（例如已静音）。UI 可以据此加高亮。</summary>
    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
