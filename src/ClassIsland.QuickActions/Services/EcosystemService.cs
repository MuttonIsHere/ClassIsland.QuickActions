// ─── 全生态联动：只读兄弟插件的本地文件，读不到就自动隐藏（绝不报错）────────
//
// 数据源（v2.0.1 逐个对照源码核实，不再靠猜）：
//   · BirthdayPlus   → <插件配置目录>/mutton.birthdayplus/<DataFileName>
//                      文件名来自它自己的 settings.json 的 DataFileName 字段（默认 birthday.json，
//                      也可能是 birthday.csv 或用户改名后的文件）；结构见 BirthdayRepository。
//   · QqClassSync    → <插件配置目录>/qq.classsync/TempPatches.json
//                      （源码 Plugin.cs: LessonUndoJournal.Load(Path.Combine(PluginConfigFolder, "TempPatches.json"))）
//   · XiaoChengLink  → 插件 id = xiaocheng.link，只写 settings.json；考试状态来自
//                      inArtBoard 的 Data.idb（SQLite，靠 32 位 PowerShell 桥读取），
//                      不是 JSON → 侧边栏无法直读，考试模块保持隐藏（防呆）。
//
// v2.0.1 修的两个致命点：
//   ① 路径不再只认「自己配置目录的父目录」：会向上探测多个候选根 + 读 BirthdayPlus 的真实
//      DataFileName，选中第一个存在的文件，并把**绝对路径**写进日志；
//   ② 不再只在面板展开时刷一次：FileSystemWatcher（递归监听 Plugins 目录）+ 10 秒兜底轮询，
//      兄弟插件改完文件，侧边栏立刻跟着变。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Services;

/// <summary>某位同学的下一次生日。</summary>
public sealed record UpcomingBirthday(string Name, DateTime Date, int DaysLeft);

/// <summary>一条今天的调课记录。</summary>
public sealed record PatchNotice(int Lesson, string From, string To, DateTime CreatedAt);

public sealed class EcosystemService : IDisposable
{
    private const int PollSeconds = 10;

    private readonly string _quickActionsConfigFolder;
    private readonly List<string> _pluginsRoots = new();

    private FileSystemWatcher? _watcher;
    private Timer? _pollTimer;
    private Timer? _debounceTimer;
    private int _busy;

    private string _lastLoggedBirthdayPath = string.Empty;
    private string _lastLoggedPatchPath = string.Empty;
    private bool _examLogged;

    public EcosystemService(string quickActionsConfigFolder)
    {
        _quickActionsConfigFolder = quickActionsConfigFolder;
        BuildRootCandidates();

        NextBirthday = null;
        LatestPatch = null;
        Refresh();

        StartWatching();
    }

    public UpcomingBirthday? NextBirthday { get; private set; }

    public PatchNotice? LatestPatch { get; private set; }

    /// <summary>考试联动仍不可直读（小橙看班是 Data.idb，非 JSON）。</summary>
    public bool ExamAvailable => false;

    public string ExamText => string.Empty;

    /// <summary>真正读到的文件绝对路径（诊断/日志用）。</summary>
    public string BirthdayPath { get; private set; } = string.Empty;

    public string PatchPath { get; private set; } = string.Empty;

    public string Diagnostics =>
        $"roots=[{string.Join(" | ", _pluginsRoots)}] " +
        $"birthday={(BirthdayPath.Length == 0 ? "未找到" : BirthdayPath)}" +
        $"({(NextBirthday is null ? "无数据" : $"{NextBirthday.Name}·{NextBirthday.DaysLeft}天")}) " +
        $"patch={(PatchPath.Length == 0 ? "未找到" : PatchPath)}" +
        $"({(LatestPatch is null ? "无数据" : $"第{LatestPatch.Lesson}节")}) " +
        $"exam={(ExamAvailable ? "可用" : "不可直读")}";

    /// <summary>联动数据变化（可能来自线程池线程，订阅方自己编组到 UI）。</summary>
    public event Action? Changed;

    // ══ 路径解析 ═══════════════════════════════════════════════════════════

    private void BuildRootCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    _pluginsRoots.Add(full);
                }
            }
            catch
            {
                // 路径非法就跳过。
            }
        }

        try
        {
            // 我们的配置目录形如 <data>/Config/Plugins/quickactions.sidebar
            var config = Path.GetFullPath(_quickActionsConfigFolder);

            // ① 父目录（最常见：Config/Plugins）
            Add(Path.GetDirectoryName(config));

            // ② 再上一层（有些人把插件目录放在 <data>/Plugins）
            var up1 = Path.GetDirectoryName(Path.GetDirectoryName(config));
            Add(up1);

            // ③ 从自己往上最多找 4 级，遇到名为 Plugins 的目录就登记
            var cursor = config;
            for (var i = 0; i < 4 && !string.IsNullOrEmpty(cursor); i++)
            {
                if (string.Equals(Path.GetFileName(cursor), "Plugins", StringComparison.OrdinalIgnoreCase))
                {
                    Add(cursor);
                }

                cursor = Path.GetDirectoryName(cursor);
            }
        }
        catch
        {
            // 解析失败就只保留空列表 → 所有模块自动隐藏。
        }
    }

    private static string ReadBirthdayFileName(string folder)
    {
        // BirthdayPlus 的 settings.json 里有 DataFileName（默认 birthday.json，可被用户改成 csv 或别的名字）
        try
        {
            var path = Path.Combine(folder, "settings.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("DataFileName", out var node)
                    && node.ValueKind == JsonValueKind.String)
                {
                    var name = (node.GetString() ?? string.Empty).Trim().Trim('"');
                    if (name.Length > 0)
                    {
                        return name;
                    }
                }
            }
        }
        catch
        {
            // settings.json 坏了就用默认名。
        }

        return "birthday.json";
    }

    /// <summary>在所有候选根里找第一个存在的生日文件 / 调课文件，返回绝对路径。</summary>
    private void ResolvePaths()
    {
        BirthdayPath = string.Empty;
        PatchPath = string.Empty;

        foreach (var root in _pluginsRoots)
        {
            if (BirthdayPath.Length == 0)
            {
                var folder = Path.Combine(root, "mutton.birthdayplus");
                if (Directory.Exists(folder))
                {
                    var fileName = ReadBirthdayFileName(folder);
                    var candidate = Path.Combine(folder, fileName);
                    if (File.Exists(candidate))
                    {
                        BirthdayPath = candidate;
                    }
                    else
                    {
                        // DataFileName 被改坏时退回默认名再试一次
                        var fallback = Path.Combine(folder, "birthday.json");
                        if (File.Exists(fallback))
                        {
                            BirthdayPath = fallback;
                        }
                    }
                }
            }

            if (PatchPath.Length == 0)
            {
                var candidate = Path.Combine(root, "qq.classsync", "TempPatches.json");
                if (File.Exists(candidate))
                {
                    PatchPath = candidate;
                }
            }

            if (BirthdayPath.Length > 0 && PatchPath.Length > 0)
            {
                break;
            }
        }

        if (BirthdayPath.Length > 0 && !string.Equals(BirthdayPath, _lastLoggedBirthdayPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastLoggedBirthdayPath = BirthdayPath;
            PluginLog.Info("联动：生日数据文件 = " + BirthdayPath);
        }

        if (PatchPath.Length > 0 && !string.Equals(PatchPath, _lastLoggedPatchPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastLoggedPatchPath = PatchPath;
            PluginLog.Info("联动：调课台账文件 = " + PatchPath);
        }

        if (!_examLogged)
        {
            _examLogged = true;
            LogExamDiagnostics();
        }
    }

    private void LogExamDiagnostics()
    {
        try
        {
            var settings = _pluginsRoots
                .Select(r => Path.Combine(r, "xiaocheng.link", "settings.json"))
                .FirstOrDefault(File.Exists);

            var idb = new[]
                {
                    @"D:\inArtBoard\Data.idb",
                    @"D:\inArtBoard\Data\Data.idb",
                    @"C:\inArtBoard\Data.idb",
                    @"C:\inArtBoard\Data\Data.idb",
                }
                .FirstOrDefault(File.Exists);

            PluginLog.Info($"联动：考试状态源检查 —— xiaocheng.link 设置={(settings ?? "未找到")}，" +
                           $"Data.idb={(idb ?? "未找到（inArtBoard 未部署）")}；" +
                           "考试状态需 32 位 PowerShell 读 SQLite，侧边栏不直读 → 模块隐藏。");
        }
        catch
        {
            // 诊断失败不影响功能。
        }
    }

    // ══ 读取 ═══════════════════════════════════════════════════════════════

    /// <summary>刷新全部联动数据；任何异常都吞掉，保证侧边栏不受影响。</summary>
    public void Refresh()
    {
        ResolvePaths();

        var birthday = ReadBirthday(BirthdayPath);
        var patch = ReadPatch(PatchPath);

        var changed = !Equals(birthday, NextBirthday) || !Equals(patch, LatestPatch);
        NextBirthday = birthday;
        LatestPatch = patch;

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        // 兄弟插件是「写临时文件再替换」，偶发会用短暂的锁；重试三次基本都能读上。
        for (var i = 0; i < 3; i++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (i < 2)
            {
                Thread.Sleep(60);
            }
            catch (UnauthorizedAccessException) when (i < 2)
            {
                Thread.Sleep(60);
            }
        }

        return File.ReadAllText(path);
    }

    private UpcomingBirthday? ReadBirthday(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = ReadAllTextWithRetry(path);
            var students = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? ParseBirthdayCsv(text)
                : ParseBirthdayJson(text);

            if (students.Count == 0)
            {
                return null;
            }

            var today = DateTime.Today;
            UpcomingBirthday? best = null;

            foreach (var (name, birthday, lunar) in students)
            {
                // 农历生日暂不参与（需要离线农历表，这里只算公历 MM-dd）。
                if (lunar || !TryParseMonthDay(birthday, out var month, out var day))
                {
                    continue;
                }

                var next = new DateTime(today.Year, month, day);
                if (next < today)
                {
                    next = next.AddYears(1);
                }

                var days = (next - today).Days;
                if (best is null || days < best.DaysLeft)
                {
                    best = new UpcomingBirthday(name, next, days);
                }
            }

            return best;
        }
        catch (Exception ex)
        {
            PluginLog.Warn($"联动：读生日数据失败（{path}）：{ex.Message}");
            return null;
        }
    }

    private static List<(string Name, string Birthday, bool Lunar)> ParseBirthdayJson(string text)
    {
        var list = new List<(string, string, bool)>();

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        JsonElement students;
        if (root.ValueKind == JsonValueKind.Array)
        {
            students = root;
        }
        else if (!root.TryGetProperty("Students", out students)
                 && !root.TryGetProperty("students", out students))
        {
            return list;
        }

        if (students.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var s in students.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(s, "Name") ?? GetString(s, "name");
            var birthday = GetString(s, "Birthday") ?? GetString(s, "birthday");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(birthday))
            {
                continue;
            }

            // BirthdayPlus 实际落盘是小写字段名：students / name / birthday / isLunar
            // （2026-12 实测 49 人的 birthday.json）——大小写都要认。
            var lunar = (s.TryGetProperty("IsLunar", out var l) && l.ValueKind == JsonValueKind.True)
                        || (s.TryGetProperty("isLunar", out var l2) && l2.ValueKind == JsonValueKind.True)
                        || (s.TryGetProperty("islunar", out var l3) && l3.ValueKind == JsonValueKind.True);
            list.Add((name.Trim(), birthday.Trim(), lunar));
        }

        return list;
    }

    /// <summary>CSV：Name,Birthday[,IsLunar]（兼容带表头）。</summary>
    private static List<(string Name, string Birthday, bool Lunar)> ParseBirthdayCsv(string text)
    {
        var list = new List<(string, string, bool)>();

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split(',');
            if (parts.Length < 2)
            {
                continue;
            }

            var name = parts[0].Trim().Trim('"');
            var birthday = parts[1].Trim().Trim('"');
            if (name.Length == 0 || birthday.Length == 0
                || name.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lunar = parts.Length > 2
                        && (parts[2].Trim().Trim('"') is "1" or "true" or "True" or "是");

            list.Add((name, birthday, lunar));
        }

        return list;
    }

    private static bool TryParseMonthDay(string text, out int month, out int day)
    {
        month = 0;
        day = 0;
        var parts = text.Split('-', '/', '.');
        if (parts.Length < 2)
        {
            return false;
        }

        return int.TryParse(parts[^2], out month)
               && int.TryParse(parts[^1], out day)
               && month is >= 1 and <= 12
               && day is >= 1 and <= 31;
    }

    private PatchNotice? ReadPatch(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = ReadAllTextWithRetry(path);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("Records", out var records)
                && !doc.RootElement.TryGetProperty("records", out records))
            {
                return null;
            }

            if (records.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var today = DateTime.Today;
            PatchNotice? best = null;

            foreach (var r in records.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!r.TryGetProperty("Date", out var dateNode) || dateNode.ValueKind != JsonValueKind.String
                    || !DateTime.TryParse(dateNode.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date))
                {
                    continue;
                }

                if (date.Date != today)
                {
                    continue;
                }

                var lesson = r.TryGetProperty("Lesson", out var ln) && ln.TryGetInt32(out var lv) ? lv : 0;
                var from = GetString(r, "OriginalSubjectName") ?? string.Empty;
                var to = GetString(r, "NewSubjectName") ?? string.Empty;
                var created = r.TryGetProperty("CreatedAt", out var c) && c.ValueKind == JsonValueKind.String
                              && DateTime.TryParse(c.GetString(), CultureInfo.InvariantCulture,
                                  DateTimeStyles.None, out var cv)
                    ? cv
                    : DateTime.MinValue;

                if (best is null || created > best.CreatedAt)
                {
                    best = new PatchNotice(lesson, from, to, created);
                }
            }

            return best;
        }
        catch (Exception ex)
        {
            PluginLog.Warn($"联动：读调课数据失败（{path}）：{ex.Message}");
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    // ══ 热更新：文件监听 + 兜底轮询 ════════════════════════════════════════

    private void StartWatching()
    {
        // ① FileSystemWatcher：递归监听 Plugins 目录里的 *.json，
        //    兄弟插件写完文件（临时文件替换）后 600ms 内就能触发一次刷新。
        foreach (var root in _pluginsRoots)
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                _watcher = new FileSystemWatcher(root, "*.json")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
                                   | NotifyFilters.CreationTime | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };

                _watcher.Changed += OnFileTouched;
                _watcher.Created += OnFileTouched;
                _watcher.Renamed += OnFileTouched;
                _watcher.Deleted += OnFileTouched;

                PluginLog.Info("联动：已监听插件目录 " + root);
                break;
            }
            catch (Exception ex)
            {
                PluginLog.Warn("联动：文件监听启动失败（改用 10 秒轮询）：" + ex.Message);
                _watcher = null;
            }
        }

        // ② 兜底轮询：监听失败、或是插件目录后建、或是网络盘不触发事件时仍然能追上。
        _pollTimer ??= new Timer(_ => SafeRefresh(), null, TimeSpan.FromSeconds(PollSeconds),
            TimeSpan.FromSeconds(PollSeconds));
    }

    private void OnFileTouched(object sender, FileSystemEventArgs e)
    {
        try
        {
            // 防抖：一次保存可能触发好几个事件，600ms 内只刷一次。
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => SafeRefresh(), null, 600, Timeout.Infinite);
        }
        catch
        {
            // 忽略。
        }
    }

    private void SafeRefresh()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            PluginLog.Warn("联动：刷新异常（忽略）：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public void Dispose()
    {
        try
        {
            _watcher?.Dispose();
            _pollTimer?.Dispose();
            _debounceTimer?.Dispose();
        }
        catch
        {
            // 忽略。
        }
    }
}
