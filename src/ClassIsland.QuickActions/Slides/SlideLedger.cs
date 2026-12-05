// ─── 课件页码台账 ─────────────────────────────────────────────────────────
// 记「哪份课件讲到第几页」。存成一份 JSON，原子写（先写 .tmp 再 Move 覆盖），
// 坏文件改名留档、绝不静默清空 —— 台账是老师一学期的进度，丢一次就很难受。
//
// 归档键的选择（踩过的坑）：
//   优先用「完整路径小写」；课件被挪目录后路径变了，再用「文件名小写」兜底匹配。
//   两条都命中时以路径优先，避免"第3课1"和"第3课2"互相串档。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed class SlideRecord
{
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int LastPage { get; set; }

    public int TotalPages { get; set; }

    public DateTime UpdatedAt { get; set; }

    public string Suite { get; set; } = string.Empty;
}

public sealed class SlideLedgerFile
{
    public int Version { get; set; } = 1;

    public Dictionary<string, SlideRecord> Entries { get; set; } = new();
}

public sealed class SlideLedger
{
    private readonly string _filePath;
    private readonly object _gate = new();
    private SlideLedgerFile _data = new();

    public SlideLedger(string configFolder)
    {
        _filePath = Path.Combine(configFolder, "slide-ledger.json");
        Load();
    }

    public string FilePath => _filePath;

    public IReadOnlyList<SlideRecord> All()
    {
        lock (_gate)
        {
            return _data.Entries.Values.OrderByDescending(r => r.UpdatedAt).ToList();
        }
    }

    /// <summary>查某份课件的记录。路径优先，文件名兜底。</summary>
    public SlideRecord? Find(string? fullPath, string? name)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(fullPath))
            {
                var pathKey = MakePathKey(fullPath);
                if (_data.Entries.TryGetValue(pathKey, out var byPath))
                {
                    return byPath;
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var nameKey = MakeNameKey(name);
            return _data.Entries.Values.FirstOrDefault(r => MakeNameKey(r.Name) == nameKey);
        }
    }

    /// <summary>记一次进度。页码会被夹到 [1, TotalPages]（不知道总页数时只保证 ≥1）。</summary>
    public void Remember(string? fullPath, string? name, int page, int totalPages, string suite)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var safeTotal = Math.Max(0, totalPages);
        var safePage = Math.Max(1, safeTotal > 0 ? Math.Min(page, safeTotal) : page);

        lock (_gate)
        {
            var displayName = !string.IsNullOrWhiteSpace(name)
                ? name!
                : System.IO.Path.GetFileName(fullPath) ?? "未命名课件";

            var record = Find(fullPath, displayName) ?? new SlideRecord();

            record.Path = fullPath ?? record.Path;
            record.Name = displayName;
            record.LastPage = safePage;
            record.TotalPages = safeTotal > 0 ? safeTotal : record.TotalPages;
            record.UpdatedAt = DateTime.Now;
            record.Suite = suite;

            _data.Entries[MakePathKey(record.Path, displayName)] = record;
            SaveLocked();
        }
    }

    private static string MakePathKey(string? path, string? fallbackName = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            return "p:" + path.Trim().ToLowerInvariant();
        }

        return "n:" + (fallbackName ?? string.Empty).Trim().ToLowerInvariant();
    }

    private static string MakeNameKey(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant();

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                _data = new SlideLedgerFile();
                return;
            }

            var json = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<SlideLedgerFile>(json, JsonOptions);
            _data = parsed ?? new SlideLedgerFile();
            _data.Entries ??= new Dictionary<string, SlideRecord>();
            PluginLog.Info($"课件台账已加载：{_data.Entries.Count} 条");
        }
        catch (Exception ex)
        {
            // 坏文件留档，绝不用空台账覆盖掉老师的进度。
            try
            {
                var backup = _filePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(_filePath, backup, overwrite: true);
                PluginLog.Error($"课件台账损坏，已留档 {backup}", ex);
            }
            catch
            {
                PluginLog.Error("课件台账损坏且留档失败", ex);
            }

            _data = new SlideLedgerFile();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var folder = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var json = JsonSerializer.Serialize(_data, JsonOptions);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            PluginLog.Error("保存课件台账失败（本次进度只在内存里）", ex);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
