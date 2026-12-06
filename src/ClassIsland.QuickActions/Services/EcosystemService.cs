// ─── 全生态联动：只读兄弟插件的本地 JSON，读不到就自动隐藏（绝不报错）────────
//
// 数据源（已核对三个参考仓库源码）：
//   · BirthdayPlus   → <Plugins>/mutton.birthdayplus/birthday.json
//                      { Students: [ { Name, Birthday:"MM-dd", IsLunar } ] }
//   · QqClassSync    → <Plugins>/qq.classsync/TempPatches.json
//                      { Records: [ { Date, Lesson, OriginalSubjectName, NewSubjectName, CreatedAt } ] }
//   · XiaoChengLink  → 不写 JSON，读小橙看班 Data.idb（32 位 PowerShell 桥），
//                      侧边栏无法直读 → 考试模块保持隐藏（防呆）。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Services;

/// <summary>某位同学的下一次生日。</summary>
public sealed record UpcomingBirthday(string Name, DateTime Date, int DaysLeft);

/// <summary>一条今天的调课记录。</summary>
public sealed record PatchNotice(int Lesson, string From, string To, DateTime CreatedAt);

public sealed class EcosystemService
{
    private readonly string _pluginsRoot;

    public EcosystemService(string quickActionsConfigFolder)
    {
        try
        {
            _pluginsRoot = Path.GetDirectoryName(quickActionsConfigFolder) ?? string.Empty;
        }
        catch
        {
            _pluginsRoot = string.Empty;
        }
    }

    public UpcomingBirthday? NextBirthday { get; private set; }

    public PatchNotice? LatestPatch { get; private set; }

    /// <summary>考试联动暂不可用（小橙看班是 Data.idb，非可读 JSON）。</summary>
    public bool ExamAvailable => false;

    public string ExamText => string.Empty;

    public string Diagnostics =>
        $"root={_pluginsRoot} birthday={(NextBirthday is null ? "无" : $"{NextBirthday.Name}·{NextBirthday.DaysLeft}天")} patch={(LatestPatch is null ? "无" : $"第{LatestPatch.Lesson}节")}";

    /// <summary>刷新全部联动数据；任何异常都吞掉，保证侧边栏不受影响。</summary>
    public void Refresh()
    {
        NextBirthday = ReadBirthday();
        LatestPatch = ReadPatch();
    }

    // ── 生日 ──────────────────────────────────────────────────────────────

    private UpcomingBirthday? ReadBirthday()
    {
        try
        {
            var path = Path.Combine(_pluginsRoot, "mutton.birthdayplus", "birthday.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            JsonElement students;
            if (root.ValueKind == JsonValueKind.Array)
            {
                students = root;
            }
            else if (!root.TryGetProperty("Students", out students) && !root.TryGetProperty("students", out students))
            {
                return null;
            }

            if (students.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var today = DateTime.Today;
            UpcomingBirthday? best = null;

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

                // 农历生日暂不参与（需要离线农历表，这里只算公历 MM-dd）。
                var lunar = s.TryGetProperty("IsLunar", out var l) && l.ValueKind == JsonValueKind.True;
                if (lunar)
                {
                    continue;
                }

                if (!TryParseMonthDay(birthday, out var month, out var day))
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
            PluginLog.Warn("联动：读生日数据失败（模块隐藏）：" + ex.Message);
            return null;
        }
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

    // ── 调课 ──────────────────────────────────────────────────────────────

    private PatchNotice? ReadPatch()
    {
        try
        {
            var path = Path.Combine(_pluginsRoot, "qq.classsync", "TempPatches.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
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
                    || !DateTime.TryParse(dateNode.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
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
                              && DateTime.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var cv)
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
            PluginLog.Warn("联动：读调课数据失败（模块隐藏）：" + ex.Message);
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;
}
