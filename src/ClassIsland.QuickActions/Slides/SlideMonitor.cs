// ─── 课件监听（自适应轮询）────────────────────────────────────────────────
//
// v2.1.5 调速 + 防丢：
//   旧版固定 2 秒轮询 → 翻页后最多 2 秒界面才更新（体感「很慢」），
//   而且「翻到第 N 页后立刻退出放映」时，这 2 秒空窗里最后几页可能没写进台账（丢数据）。
//
// 现在按状态切换节奏（单次定时器自重排，不重叠）：
//   · 正在放映     → fast（默认 300ms）—— 翻页几乎即时反映、台账几乎不漏页
//   · 课件开着未放映 → warm（默认 1200ms）—— 等老师点「放映」时反应也快
//   · 没有演示软件    → idle（默认 3000ms）—— 空转成本只有一次 EnumWindows（微秒级）
//
// 另外：
//   · 续播成功后立刻把目标页写进台账（不等下一次轮询），并 60ms 后立即补读一次；
//   · 每轮只做一次 SuiteDetector（微秒级），确认有演示窗口才碰 COM；
//   · 同一页只写一次磁盘（去重 key = 路径|页码）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed class SlideMonitor : IDisposable
{
    private readonly SlideBridge _bridge = new();
    private readonly SeewoBridge _seewo = new();
    private readonly SlideLedger _ledger;
    private readonly System.Threading.Timer _timer;

    private readonly int _fastMs;
    private readonly int _warmMs;
    private readonly int _idleMs;

    private int _busy;
    private volatile bool _stopped = true;
    private string _lastRememberedKey = string.Empty;
    private int _tickCount;
    private DateTime _lastDiagnosticUtc = DateTime.MinValue;
    private DateTime _lastNoWindowLogUtc = DateTime.MinValue;
    private SuiteKind _lastSuiteKind = SuiteKind.None;
    private long _lastPollCostMs;
    private int _nullReadStreak;

    public SlideMonitor(SlideLedger ledger, int intervalMs = 2000)
    {
        _ledger = ledger;
        _timer = new System.Threading.Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);

        // intervalMs 作为「课件开着但未放映」的基准节奏；放映中明显更快
        _warmMs = Math.Clamp(intervalMs, 400, 10000);
        _fastMs = Math.Clamp(intervalMs / 12, 120, 300);  // 默认 166ms：翻页几乎即时、临退场漏页窗口更小
        _idleMs = Math.Max(_warmMs * 2, 2500);
    }

    public int IntervalMs => _warmMs;

    /// <summary>放映中的轮询间隔（毫秒），自检/日志用。</summary>
    public int FastIntervalMs => _fastMs;

    /// <summary>最近一次轮询耗时（毫秒，含 COM 读取），诊断用。</summary>
    public long LastPollCostMs => Interlocked.Read(ref _lastPollCostMs);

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

    public void Start()
    {
        _stopped = false;
        _timer.Change(150, Timeout.Infinite);
    }

    public void Stop()
    {
        _stopped = true;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            // 上一轮还没跑完（COM 卡了）：稍后再看，绝不并发叠 COM
            ScheduleNext(80);
            return;
        }

        var sw = Stopwatch.StartNew();

        try
        {
            _tickCount++;

            // 进程名缓存每 30 分钟清一次（PID 会被复用）
            if (_tickCount % 900 == 0)
            {
                SuiteDetector.ClearCache();
            }

            var suite = SuiteDetector.Detect();
            _lastSuiteKind = suite.Kind;

            if (suite.Kind == SuiteKind.None)
            {
                Publish(null, null, "未找到 PowerPoint / WPS 窗口");
                LogNoWindow();
                return;
            }

            if (suite.Kind == SuiteKind.Seewo)
            {
                // 希沃白板 5：走 EasiNote 自带的进程内 MCP HTTP 服务（作者 kkt446 给的通道）
                PollSeewo(suite);
                return;
            }

            var snapshot = _bridge.TrySnapshot(out var error);
            if (snapshot is null)
            {
                _nullReadStreak++;
                var reason = string.IsNullOrWhiteSpace(error) ? "暂不支持当前课件" : error;
                Publish(null, null, $"{suite.DisplayName}：{reason}");
                LogDiagnostic(suite, reason);
                return;
            }

            _nullReadStreak = 0;

            if (snapshot.Showing && snapshot.CurrentPage > 0)
            {
                RememberIfChanged(snapshot);
            }

            var record = _ledger.Find(snapshot.FilePath, snapshot.FileName);
            Publish(snapshot, record, BuildStatus(snapshot, record));
            LogDiagnostic(suite,
                $"page={snapshot.CurrentPage}/{snapshot.TotalPages} showing={snapshot.Showing} file={snapshot.FileName}");
        }
        catch (Exception ex)
        {
            // 兜底：COM / 反射任何异常都不许冒出去，界面统一显示"暂不支持"。
            PluginLog.Error("课件监听轮询异常", ex);
            Publish(null, null, "暂不支持当前课件");
        }
        finally
        {
            Interlocked.Exchange(ref _lastPollCostMs, sw.ElapsedMilliseconds);
            Interlocked.Exchange(ref _busy, 0);
            ScheduleNext();
        }
    }

    /// <summary>
    /// 希沃白板：读 EasiNote 的 MCP 服务，把状态折成与 PPT/WPS 相同的快照 + 台账。
    /// 台账键用「希沃:课件名」（没有文件路径；云课件本来也没有本地路径）。
    /// </summary>
    private void PollSeewo(SuiteOnScreen suite)
    {
        var st = _seewo.GetState();
        if (!st.Found)
        {
            Publish(null, null, "希沃白板：未找到 MCP 服务（先打开希沃白板里的课件）");
            LogDiagnostic(suite, "Seewo MCP 未连接：" + st.Diag);
            return;
        }

        if (string.IsNullOrWhiteSpace(st.Title))
        {
            Publish(null, null, "希沃白板：没有打开课件");
            LogDiagnostic(suite, "Seewo 无课件（" + st.WorkingMode + "）");
            return;
        }

        var key = SeewoBridge.KeyFor(st.Title);
        var page = Math.Max(0, st.Current);
        var total = Math.Max(0, st.SlideCount);
        var snapshot = new SlideSnapshot(key, st.Title, page, total, st.Showing, SeewoBridge.SuiteName, "MCP");

        if (snapshot.Showing && snapshot.CurrentPage > 0)
        {
            RememberIfChanged(snapshot);
        }

        var record = _ledger.Find(key, st.Title);
        Publish(snapshot, record, BuildStatus(snapshot, record));
        LogDiagnostic(suite,
            $"seewo page={page}/{total} showing={st.Showing} mode={st.WorkingMode} via=MCP");
    }

    /// <summary>按当前状态排下一轮（单次定时器，不重叠）。</summary>
    private void ScheduleNext(int? overrideMs = null)
    {
        if (_stopped)
        {
            return;
        }

        int delay;
        if (overrideMs is { } ms)
        {
            delay = ms;
        }
        else if (Snapshot?.Showing == true)
        {
            delay = _fastMs;      // 放映中：快，别让老师等
        }
        else if (_lastSuiteKind != SuiteKind.None)
        {
            // 课件开着没放映：中等节拍；
            // 但如果刚还在放映、这一两轮突然读不到（结束放映的过渡瞬间，COM 短暂返回空），
            // 别直接掉回 warm（1.2 秒），用 400ms 快节奏接住，避免「退出了界面还显示在放映」。
            delay = _nullReadStreak is > 0 and <= 6 ? Math.Min(_fastMs * 2, 500) : _warmMs;
        }
        else
        {
            delay = _idleMs;      // 没有演示软件：慢，省 CPU
        }

        try
        {
            _timer.Change(delay, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // 已 Dispose，忽略
        }
    }

    /// <summary>没有任何演示窗口时的日志（每 30 秒最多一条，避免刷屏）。</summary>
    private void LogNoWindow()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastNoWindowLogUtc).TotalSeconds < 30)
        {
            return;
        }

        _lastNoWindowLogUtc = now;
        PluginLog.Info("课件诊断：未找到 PowerPoint / WPS 窗口" +
                       "（EnumWindows 未命中 powerpnt / pptview / wpp / kwpp / easinote 等进程或窗口类）");
    }

    /// <summary>课件链路诊断：每 30 秒最多写一条，包含进程名 / 窗口类名 / 结果 / 轮询耗时。</summary>
    private void LogDiagnostic(SuiteOnScreen suite, string result)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastDiagnosticUtc).TotalSeconds < 30)
        {
            return;
        }

        _lastDiagnosticUtc = now;
        PluginLog.Info($"课件诊断：suite={suite.Kind} proc={suite.ProcessName} " +
                       $"class={suite.WindowClass} title={suite.WindowTitle} → {result} " +
                       $"（本轮耗时 {LastPollCostMs}ms，节拍 fast={_fastMs}/warm={_warmMs}/idle={_idleMs}ms）");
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
            if (snapshot.CurrentPage <= 0)
            {
                return "正在放映（页码未知）";
            }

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

        if (string.Equals(snapshot.Suite, SeewoBridge.SuiteName, StringComparison.Ordinal)
            || SeewoBridge.IsSeewoKey(snapshot.FilePath))
        {
            var seewoError = _seewo.GotoSlide(page);
            if (seewoError.Length == 0)
            {
                RememberPageNow(snapshot.FilePath, snapshot.FileName, page, snapshot.TotalPages, snapshot.Suite);
                return $"已从第 {page} 页开始放映";
            }

            return "续播失败：" + seewoError;
        }

        var ok = _bridge.TryResume(snapshot.FilePath, snapshot.FileName, page, out var error);
        if (ok)
        {
            RememberPageNow(snapshot.FilePath, snapshot.FileName, page, snapshot.TotalPages, snapshot.Suite);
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
        if (string.Equals(record.Suite, SeewoBridge.SuiteName, StringComparison.Ordinal)
            || SeewoBridge.IsSeewoKey(record.Path))
        {
            var seewoError = _seewo.GotoSlide(page);
            if (seewoError.Length == 0)
            {
                RememberPageNow(record.Path, record.Name, page, record.TotalPages, record.Suite);
                return $"已从第 {page} 页开始放映";
            }

            return "续播失败：" + seewoError;
        }

        var ok = _bridge.TryResume(record.Path, record.Name, page, out var error);
        if (ok)
        {
            RememberPageNow(record.Path, record.Name, page, record.TotalPages, record.Suite);
            return $"已从第 {page} 页开始放映";
        }

        return string.IsNullOrWhiteSpace(error) ? "续播失败（课件可能未打开）" : $"续播失败：{error}";
    }

    /// <summary>
    /// 续播成功立刻落账（不等下一轮轮询）：
    /// 老师刚点「继续」就退出放映的话，目标页也不会丢。
    /// </summary>
    private void RememberPageNow(string path, string name, int page, int total, string suite)
    {
        try
        {
            _lastRememberedKey = $"{path}|{page}";
            _ledger.Remember(path, name, page, total, suite);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("课件续页：续播落账失败（忽略）：" + ex.Message);
        }

        // 立刻补读一次，让界面马上切到「正在放映第 N 页」
        ScheduleNext(60);
    }

    public void Dispose()
    {
        try
        {
            _stopped = true;
            _timer.Dispose();
            _seewo.Dispose();
        }
        catch
        {
            // 忽略
        }
    }
}
