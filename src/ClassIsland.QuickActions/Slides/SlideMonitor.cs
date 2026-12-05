// ─── 课件监听（低频轮询，只在有演示窗口时才碰 COM）────────────────────────
// 节奏设计（对应"禁止后台空转"）：
//   · 每 2 秒一次；先用 SuiteDetector 扫窗口（微秒级，无 COM）；
//   · 只有确认 PowerPoint / WPS 在跑，才去问 COM 要页码；
//   · 没有演示软件时，整轮只花一次 EnumWindows。
//
// COM 调用放在线程池线程上做（Office 偶发卡顿 100ms+，不能堵 UI）；
// 结果通过事件回传，由侧边栏编组到 UI 线程。
//
// 页码写入台账加了去重：同一份课件同一页只写一次，避免每 2 秒刷一次磁盘。

using System;
using System.Collections.Generic;
using System.Threading;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed class SlideMonitor : IDisposable
{
    private readonly SlideBridge _bridge = new();
    private readonly SlideLedger _ledger;
    private readonly System.Threading.Timer _timer;

    private int _busy;
    private string _lastRememberedKey = string.Empty;
    private int _tickCount;

    public SlideMonitor(SlideLedger ledger, int intervalMs = 2000)
    {
        _ledger = ledger;
        _timer = new System.Threading.Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
        IntervalMs = Math.Clamp(intervalMs, 800, 10000);
    }

    public int IntervalMs { get; }

    /// <summary>最近一次读到的快照；null = 当前没有可用课件。</summary>
    public SlideSnapshot? Snapshot { get; private set; }

    /// <summary>这份课件的历史记录（上次停在第几页）。</summary>
    public SlideRecord? Record { get; private set; }

    /// <summary>给界面看的一句话。</summary>
    public string StatusText { get; private set; } = "正在检测课件…";

    /// <summary>是否可以"从上次那页继续"。</summary>
    public bool CanResume => Snapshot is not null && (Record is not null || Snapshot.Showing);

    /// <summary>台账里的全部课件记录（上课联动挑选「未讲完」的课件用）。</summary>
    public IReadOnlyList<SlideRecord> Records => _ledger.All();

    /// <summary>状态变化（可能来自线程池线程，订阅方自己编组）。</summary>
    public event Action? Changed;

    public void Start() => _timer.Change(300, IntervalMs);

    public void Stop() => _timer.Change(Timeout.Infinite, Timeout.Infinite);

    private void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            _tickCount++;

            // 进程名缓存每 30 分钟清一次（PID 会被复用）
            if (_tickCount % 900 == 0)
            {
                SuiteDetector.ClearCache();
            }

            var suite = SuiteDetector.Detect();

            if (suite.Kind == SuiteKind.None)
            {
                Publish(null, null, "没有检测到课件");
                return;
            }

            if (suite.Kind == SuiteKind.Seewo)
            {
                // 希沃白板没有公开的页码接口（ClassSlideSync 走的是它自家的 MCP 桥）。
                Publish(null, null, "希沃白板：暂不支持页码续播");
                return;
            }

            if (suite.Kind == SuiteKind.Wps)
            {
                // WPS 演示的 COM 放映接口（SlideShowWindows / View.CurrentShowPosition）不完整，
                // 原插件 ClassSlideSync 在 WPS 上同样读不到页数。这里明确降级，绝不假装能读、
                // 更不误报「上次停在第 1 页」误导老师。
                Publish(null, null, "WPS 演示：暂不支持页码续播");
                return;
            }

            var snapshot = _bridge.TrySnapshot(out var error);
            if (snapshot is null)
            {
                Publish(null, null, string.IsNullOrWhiteSpace(error) ? "暂不支持当前课件" : error);
                return;
            }

            if (snapshot.Showing && snapshot.CurrentPage > 0)
            {
                RememberIfChanged(snapshot);
            }

            var record = _ledger.Find(snapshot.FilePath, snapshot.FileName);
            Publish(snapshot, record, BuildStatus(snapshot, record));
        }
        catch (Exception ex)
        {
            // 兜底：COM / 反射任何异常都不许冒出去，界面统一显示"暂不支持"。
            PluginLog.Error("课件监听轮询异常", ex);
            Publish(null, null, "暂不支持当前课件");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private void RememberIfChanged(SlideSnapshot snapshot)
    {
        var key = $"{snapshot.FilePath}|{snapshot.CurrentPage}";
        if (string.Equals(key, _lastRememberedKey, StringComparison.Ordinal))
        {
            return;
        }

        _lastRememberedKey = key;
        _ledger.Remember(snapshot.FilePath, snapshot.FileName, snapshot.CurrentPage, snapshot.TotalPages, snapshot.Suite);
    }

    private static string BuildStatus(SlideSnapshot snapshot, SlideRecord? record)
    {
        if (snapshot.Showing)
        {
            var total = snapshot.TotalPages > 0 ? $" / {snapshot.TotalPages}" : string.Empty;
            return $"第 {snapshot.CurrentPage}{total} 页 · 正在放映";
        }

        if (record is not null && record.LastPage > 0)
        {
            return $"上次停在第 {record.LastPage} 页";
        }

        return "还没讲过这份课件";
    }

    private void Publish(SlideSnapshot? snapshot, SlideRecord? record, string status)
    {
        var changed = StatusText != status
                      || Snapshot?.FilePath != snapshot?.FilePath
                      || Snapshot?.CurrentPage != snapshot?.CurrentPage
                      || Record?.LastPage != record?.LastPage;

        Snapshot = snapshot;
        Record = record;
        StatusText = status;

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>续播：从记录的页开始放。返回给用户看的一句话。</summary>
    public string Resume()
    {
        var snapshot = Snapshot;
        if (snapshot is null)
        {
            return "当前没有可用的课件";
        }

        var page = Record?.LastPage ?? 1;
        if (page < 1)
        {
            page = 1;
        }

        var ok = _bridge.TryResume(snapshot.FilePath, snapshot.FileName, page, out var error);
        if (ok)
        {
            return $"已从第 {page} 页开始放映";
        }

        return string.IsNullOrWhiteSpace(error) ? "续播失败（暂不支持当前课件）" : $"续播失败：{error}";
    }

    /// <summary>从台账里指定的一条记录续播（上课联动卡片用，不要求当前有活跃快照）。</summary>
    public string ResumeRecord(SlideRecord record)
    {
        if (record is null)
        {
            return "没有可续播的记录";
        }

        var page = Math.Max(1, record.LastPage);
        var ok = _bridge.TryResume(record.Path, record.Name, page, out var error);
        if (ok)
        {
            return $"已从第 {page} 页开始放映";
        }

        return string.IsNullOrWhiteSpace(error) ? "续播失败（课件可能未打开）" : $"续播失败：{error}";
    }

    public void Dispose()
    {
        try
        {
            _timer.Dispose();
        }
        catch
        {
            // 忽略
        }
    }
}
