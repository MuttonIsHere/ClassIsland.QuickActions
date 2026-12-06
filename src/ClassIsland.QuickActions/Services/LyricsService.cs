// ─── 歌词引擎：多源搜索 + 模糊匹配 + 时间轴 + 对唱识别 ─────────────────────
//
// 源（扒自 refs/MediaIsland）：
//   · QQ 音乐  搜索 c.y.qq.com/soso/fcgi-bin/search_for_qq_cp → songmid
//              取词 c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=…&nobase64=1
//   · 网易云  搜索 music.163.com/api/search/get/web?s=… → id
//              取词 music.163.com/api/song/lyric?id=…&lv=-1
//
// 匹配（扒自 LyricsTextNormalizer / LyricsCandidateScorer）：
//   · 全角空格、括号、连字符、feat./ft. 统一拆分；
//   · leet 归一（0→o、1→i、3→e、4→a、5→s、7→t），所以 "s0rrow" 能匹配 "Sorrow"；
//   · 标题 +80 / 包含 +45 / 全不沾 -70，歌手、专辑、时长各加分，低于 60 分不认。
//
// 输出给 UI：上/当前/下三行 + 当前行起止时间（算 KTV 进度）+ 对唱角色（男/女/合）。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;

namespace ClassIsland.QuickActions.Services;

/// <summary>一行歌词：起止时间、文本、对唱角色（"男" / "女" / "合" / 空）。</summary>
public sealed record LyricLine(TimeSpan Start, TimeSpan End, string Text, string Speaker);

public sealed class LyricsService : IDisposable
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly Regex TimeTag = new(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex Jsonp = new(@"^[\s\S]*?\((.*)\)[\s\S]*?$", RegexOptions.Compiled);

    // 对唱角色前缀：【男】/ [女] / (合) / 男：/ 女声:
    private static readonly Regex SpeakerTag = new(
        @"^\s*[\[【(（]?\s*(?<who>男声|女声|男|女|合|合唱|M|F|A|B)\s*[\]】)）]?\s*[:：]\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 制作信息行（作词/作曲/编曲…）：三行歌词里它们只是噪音，直接跳过。
    private static readonly Regex MetaLine = new(
        @"^\s*(作词|作曲|编曲|制作人|混音|母带|录音|和声|吉他|贝斯|鼓|监制|出品|OP|SP|Producer|Composer|Lyricist)\s*[:：]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] VersionWords =
    {
        "live", "remix", "cover", "instrumental", "karaoke", "伴奏", "纯音乐",
    };

    private readonly List<LyricLine> _lines = new();
    private readonly QuickActionsSettings? _settings;
    private readonly AiService? _ai;

    private string _key = string.Empty;
    private CancellationTokenSource? _cts;
    private string[]? _translations;
    private int _index = -1;

    public LyricsService(QuickActionsSettings? settings = null, AiService? ai = null)
    {
        _settings = settings;
        _ai = ai;
    }

    public bool HasLyrics => _lines.Count > 0;

    public string Current { get; private set; } = string.Empty;

    public string Previous { get; private set; } = string.Empty;

    public string Next { get; private set; } = string.Empty;

    public string CurrentSpeaker { get; private set; } = string.Empty;

    public string PreviousSpeaker { get; private set; } = string.Empty;

    public string NextSpeaker { get; private set; } = string.Empty;

    /// <summary>当前行播放进度 0–1（KTV 逐字高亮用；没有时间轴时为 0）。</summary>
    public double KtvRatio { get; private set; }

    /// <summary>当前行的中文翻译（AI 翻译未开启或没翻出来时为空）。</summary>
    public string CurrentTranslation =>
        _translations is not null && _index >= 0 && _index < _translations.Length
            ? _translations[_index]
            : string.Empty;

    public string Status { get; private set; } = string.Empty;

    /// <summary>来源标记（QQ / 网易），写日志与 UI 提示用。</summary>
    public string Source { get; private set; } = string.Empty;

    public event Action? Changed;

    /// <summary>换歌时拉一次歌词；同一首歌直接复用（含 AI 译文缓存）。</summary>
    public async Task EnsureAsync(string title, string artist, TimeSpan duration = default, string album = "")
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var key = $"{title}|{artist}";
        if (key == _key)
        {
            return;
        }

        _key = key;
        _lines.Clear();
        _translations = null;
        _index = -1;
        Current = Previous = Next = string.Empty;
        CurrentSpeaker = PreviousSpeaker = NextSpeaker = string.Empty;
        KtvRatio = 0;
        Status = "正在匹配歌词…";
        Source = string.Empty;
        Changed?.Invoke();

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            var hit = await SearchBestAsync(title, artist, album, duration, token);
            if (hit is null)
            {
                Status = string.Empty;   // 空状态由 UI 显示「纯音乐，请欣赏」，不在这里喊
                Changed?.Invoke();
                return;
            }

            var lrc = await FetchLrcAsync(hit, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            ParseLrc(lrc);
            Source = hit.Source;
            Status = string.Empty;
            PluginLog.Info($"歌词：命中 {hit.Source}「{hit.Title} - {hit.Artist}」（{_lines.Count} 行）");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词：拉取失败：" + ex.Message);
            Status = string.Empty;
        }

        Changed?.Invoke();
        _ = TranslateInBackgroundAsync(title, artist, token);
    }

    /// <summary>按播放位置刷新三行与 KTV 进度（每帧调用，只在行变化时触发 Changed）。</summary>
    public void Update(TimeSpan position)
    {
        if (_lines.Count == 0)
        {
            return;
        }

        var index = -1;
        for (var i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Start <= position)
            {
                index = i;
            }
            else
            {
                break;
            }
        }

        var line = index >= 0 ? _lines[index] : null;
        var ratio = 0.0;
        if (line is not null)
        {
            var span = (line.End - line.Start).TotalMilliseconds;
            ratio = span > 50
                ? Math.Clamp((position - line.Start).TotalMilliseconds / span, 0, 1)
                : 1;
        }

        KtvRatio = ratio;

        var cur = line?.Text ?? string.Empty;
        var prev = index > 0 ? _lines[index - 1].Text : string.Empty;
        var next = index + 1 < _lines.Count ? _lines[index + 1].Text : string.Empty;

        if (cur == Current && prev == Previous && next == Next && index == _index)
        {
            return;
        }

        _index = index;
        Current = cur;
        Previous = prev;
        Next = next;
        CurrentSpeaker = line?.Speaker ?? string.Empty;
        PreviousSpeaker = index > 0 ? _lines[index - 1].Speaker : string.Empty;
        NextSpeaker = index + 1 < _lines.Count ? _lines[index + 1].Speaker : string.Empty;
        Changed?.Invoke();
    }

    /// <summary>
    /// KTV 进度本地补间：UI 每 50ms 推进一次，不必等 500ms 的 SMTC 轮询。
    /// </summary>
    public void AdvanceKtv(double seconds)
    {
        if (_index < 0 || _index >= _lines.Count || seconds <= 0)
        {
            return;
        }

        var span = (_lines[_index].End - _lines[_index].Start).TotalSeconds;
        if (span <= 0.05)
        {
            return;
        }

        KtvRatio = Math.Clamp(KtvRatio + seconds / span, 0, 1);
    }

    // ══ 搜索 ═══════════════════════════════════════════════════════════════

    private sealed record Candidate(
        string Source, string Id, string Title, string Artist, string Album, TimeSpan Duration, int Bonus);

    private async Task<Candidate?> SearchBestAsync(
        string title, string artist, string album, TimeSpan duration, CancellationToken token)
    {
        Candidate? best = null;
        var bestScore = int.MinValue;

        foreach (var query in BuildSearchQueries(title, artist, album))
        {
            if (token.IsCancellationRequested)
            {
                return null;
            }

            foreach (var candidate in await SearchQqAsync(query, token))
            {
                var score = ScoreCandidate(candidate, title, artist, album, duration);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            // QQ 已经是高置信命中就不必再问网易了（省一次网络往返）。
            if (bestScore >= 110)
            {
                return best;
            }
        }

        if (bestScore < 60)
        {
            foreach (var query in BuildSearchQueries(title, artist, album))
            {
                if (token.IsCancellationRequested)
                {
                    return null;
                }

                foreach (var candidate in await SearchNeteaseAsync(query, token))
                {
                    var score = ScoreCandidate(candidate, title, artist, album, duration);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = candidate;
                    }
                }

                if (bestScore >= 110)
                {
                    break;
                }
            }
        }

        if (best is not null)
        {
            PluginLog.Info($"歌词：最佳候选「{best.Title} - {best.Artist}」评分 {bestScore}");
        }

        return bestScore >= 60 ? best : null;
    }

    private static async Task<List<Candidate>> SearchQqAsync(string query, CancellationToken token)
    {
        var list = new List<Candidate>();
        try
        {
            var url = "https://c.y.qq.com/soso/fcgi-bin/search_for_qq_cp?format=json&n=10&p=1&w="
                      + Uri.EscapeDataString(query);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = new Uri("https://y.qq.com/");
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                return list;
            }

            var body = await response.Content.ReadAsStringAsync(token);
            var json = Jsonp.Match(body) is { Success: true } m ? m.Groups[1].Value : body;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("song", out var song)
                || !song.TryGetProperty("list", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in songs.EnumerateArray())
            {
                if (!item.TryGetProperty("songmid", out var midNode))
                {
                    continue;
                }

                var mid = midNode.GetString();
                if (string.IsNullOrWhiteSpace(mid))
                {
                    continue;
                }

                var songTitle = item.TryGetProperty("songname", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                var songAlbum = item.TryGetProperty("albumname", out var al) ? (al.GetString() ?? string.Empty) : string.Empty;
                var singers = item.TryGetProperty("singer", out var s) && s.ValueKind == JsonValueKind.Array
                    ? string.Join(" / ", s.EnumerateArray()
                        .Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .Where(x => !string.IsNullOrWhiteSpace(x)))
                    : string.Empty;
                var seconds = item.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var sec) ? sec : 0;

                list.Add(new Candidate("QQ", mid, songTitle, singers, songAlbum, TimeSpan.FromSeconds(seconds), 6));
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词：QQ 搜索失败：" + ex.Message);
        }

        return list;
    }

    private static async Task<List<Candidate>> SearchNeteaseAsync(string query, CancellationToken token)
    {
        var list = new List<Candidate>();
        try
        {
            var url = "https://music.163.com/api/search/get/web?s=" + Uri.EscapeDataString(query)
                      + "&type=1&limit=10&offset=0";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = new Uri("https://music.163.com/");
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                return list;
            }

            var body = await response.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var result)
                || !result.TryGetProperty("songs", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in songs.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idNode))
                {
                    continue;
                }

                var id = idNode.ValueKind == JsonValueKind.Number
                    ? idNode.GetInt64().ToString()
                    : idNode.GetString();
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var songTitle = item.TryGetProperty("name", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                var songAlbum = item.TryGetProperty("album", out var al) && al.TryGetProperty("name", out var an)
                    ? (an.GetString() ?? string.Empty)
                    : string.Empty;
                var singers = item.TryGetProperty("artists", out var s) && s.ValueKind == JsonValueKind.Array
                    ? string.Join(" / ", s.EnumerateArray()
                        .Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .Where(x => !string.IsNullOrWhiteSpace(x)))
                    : string.Empty;
                var ms = item.TryGetProperty("duration", out var d) && d.TryGetInt64(out var dur) ? dur : 0;

                list.Add(new Candidate("网易", id ?? string.Empty, songTitle, singers, songAlbum,
                    TimeSpan.FromMilliseconds(ms), 0));
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词：网易搜索失败：" + ex.Message);
        }

        return list;
    }

    private async Task<string> FetchLrcAsync(Candidate candidate, CancellationToken token)
    {
        try
        {
            if (candidate.Source == "网易")
            {
                var url = "https://music.163.com/api/song/lyric?id=" + Uri.EscapeDataString(candidate.Id)
                          + "&lv=-1&kv=-1&tv=-1";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Referrer = new Uri("https://music.163.com/");
                using var response = await Http.SendAsync(request, token);
                if (!response.IsSuccessStatusCode)
                {
                    return string.Empty;
                }

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return doc.RootElement.TryGetProperty("lrc", out var lrc)
                       && lrc.TryGetProperty("lyric", out var text)
                    ? (text.GetString() ?? string.Empty)
                    : string.Empty;
            }

            var qqUrl = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid="
                        + Uri.EscapeDataString(candidate.Id) + "&g_tk=5381&format=json&nobase64=1";
            using var qqRequest = new HttpRequestMessage(HttpMethod.Get, qqUrl);
            qqRequest.Headers.Referrer = new Uri("https://y.qq.com/");
            using var qqResponse = await Http.SendAsync(qqRequest, token);
            if (!qqResponse.IsSuccessStatusCode)
            {
                return string.Empty;
            }

            var body = await qqResponse.Content.ReadAsStringAsync(token);
            using var qqDoc = JsonDocument.Parse(body);
            return qqDoc.RootElement.TryGetProperty("lyric", out var node)
                ? WebUtility.HtmlDecode(node.GetString() ?? string.Empty)
                : string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词：取词失败：" + ex.Message);
            return string.Empty;
        }
    }

    // ══ 解析 ═══════════════════════════════════════════════════════════════

    private void ParseLrc(string lrc)
    {
        _lines.Clear();
        if (string.IsNullOrWhiteSpace(lrc))
        {
            return;
        }

        var rawLines = new List<(TimeSpan Time, string Text, string Speaker)>();

        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var matches = TimeTag.Matches(line);
            if (matches.Count == 0)
            {
                continue;
            }

            var text = WebUtility.HtmlDecode(TimeTag.Replace(line, string.Empty)).Trim();
            if (text.Length == 0 || MetaLine.IsMatch(text))
            {
                continue;
            }

            var speaker = string.Empty;
            var tag = SpeakerTag.Match(text);
            if (tag.Success)
            {
                speaker = NormalizeSpeaker(tag.Groups["who"].Value);
                text = text[tag.Length..].Trim();
                if (text.Length == 0)
                {
                    continue;
                }
            }

            foreach (Match m in matches)
            {
                var minute = int.Parse(m.Groups[1].Value);
                var second = int.Parse(m.Groups[2].Value);
                var frac = m.Groups[3].Success ? m.Groups[3].Value : "0";
                var ms = frac.Length switch
                {
                    1 => int.Parse(frac) * 100,
                    2 => int.Parse(frac) * 10,
                    _ => int.Parse(frac),
                };

                rawLines.Add((new TimeSpan(0, 0, minute, second, Math.Min(ms, 999)), text, speaker));
            }
        }

        rawLines.Sort((a, b) => a.Time.CompareTo(b.Time));

        for (var i = 0; i < rawLines.Count; i++)
        {
            var current = rawLines[i];
            // 结束时间 = 下一行开始；最后一行给 6 秒，避免 KTV 一秒冲满。
            var end = i + 1 < rawLines.Count
                ? rawLines[i + 1].Time
                : current.Time + TimeSpan.FromSeconds(6);

            // 同一时间戳的重复行（合唱多轨）并成一行，避免闪烁。
            if (i + 1 < rawLines.Count && rawLines[i + 1].Time == current.Time)
            {
                var merged = current.Text;
                var j = i;
                while (j + 1 < rawLines.Count && rawLines[j + 1].Time == current.Time)
                {
                    j++;
                    if (!merged.Contains(rawLines[j].Text, StringComparison.Ordinal))
                    {
                        merged += " / " + rawLines[j].Text;
                    }
                }

                end = j + 1 < rawLines.Count ? rawLines[j + 1].Time : current.Time + TimeSpan.FromSeconds(6);
                i = j;
                _lines.Add(new LyricLine(current.Time, end, merged, current.Speaker));
                continue;
            }

            _lines.Add(new LyricLine(current.Time, end, current.Text, current.Speaker));
        }
    }

    private static string NormalizeSpeaker(string raw)
    {
        var value = raw.Trim().ToUpperInvariant();
        return value switch
        {
            "男" or "男声" or "M" or "A" => "男",
            "女" or "女声" or "F" or "B" => "女",
            "合" or "合唱" => "合",
            _ => string.Empty,
        };
    }

    // ══ AI 翻译（后台，不阻塞播放）═════════════════════════════════════════

    private async Task TranslateInBackgroundAsync(string title, string artist, CancellationToken token)
    {
        if (_ai is null || _settings?.EnableAiLyricsTranslation != true || _lines.Count == 0)
        {
            return;
        }

        // 中文歌词没必要翻（>= 15% 汉字就认定是中文歌）。
        if (LooksChinese(_lines))
        {
            return;
        }

        try
        {
            var texts = _lines.Select(l => l.Text).ToList();
            var translated = await _ai.TranslateLinesAsync(title, artist, texts, token);
            if (translated is null || token.IsCancellationRequested)
            {
                return;
            }

            _translations = translated;
            Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
            // 换歌了，丢掉。
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词翻译：失败（" + ex.GetType().Name + "）");
        }
    }

    private static bool LooksChinese(IReadOnlyList<LyricLine> lines)
    {
        var letters = 0;
        var han = 0;
        foreach (var line in lines.Take(20))
        {
            foreach (var c in line.Text)
            {
                if (char.IsLetter(c))
                {
                    letters++;
                    if (c >= 0x4E00 && c <= 0x9FFF)
                    {
                        han++;
                    }
                }
            }
        }

        return letters > 0 && han >= letters * 0.15;
    }

    // ══ 匹配打分 ═══════════════════════════════════════════════════════════

    private static IEnumerable<string> BuildSearchQueries(string title, string artist, string album)
    {
        var t = NormalizeSearch(title);
        var a = NormalizeSearch(artist);
        var al = NormalizeSearch(album);
        if (t.Length == 0)
        {
            yield break;
        }

        var candidates = new[]
        {
            a.Length == 0 ? null : $"{t} - {a}",
            a.Length == 0 ? null : $"{t} {a}",
            al.Length == 0 ? null : $"{t} {al}",
            t,
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in candidates)
        {
            var normalized = NormalizeSearch(query);
            if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
            {
                yield return normalized;
            }
        }
    }

    private static string NormalizeSearch(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            builder.Append(c is '/' or '\\' or '　' or '・' or '-' or '_' or '(' or ')' or '[' or ']'
                ? ' '
                : c);
        }

        return string.Join(" ", builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>比较用归一：小写 + 去符号 + leet 还原（s0rrow → sorrow）。</summary>
    private static string Comparable(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (!char.IsLetterOrDigit(c) && c != ' ')
            {
                continue;
            }

            builder.Append(c switch
            {
                '0' => 'o',
                '1' => 'i',
                '3' => 'e',
                '4' => 'a',
                '5' => 's',
                '7' => 't',
                '@' => 'a',
                '$' => 's',
                _ => char.ToLowerInvariant(c),
            });
        }

        return string.Join(" ", builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static int ScoreCandidate(
        Candidate candidate, string title, string artist, string album, TimeSpan duration)
    {
        var score = candidate.Bonus;

        var infoTitle = Comparable(title);
        var candTitle = Comparable(candidate.Title);

        if (candTitle.Length > 0 && infoTitle.Length > 0)
        {
            if (candTitle.Equals(infoTitle, StringComparison.OrdinalIgnoreCase))
            {
                score += 80;
            }
            else if (candTitle.Contains(infoTitle, StringComparison.OrdinalIgnoreCase)
                     || infoTitle.Contains(candTitle, StringComparison.OrdinalIgnoreCase))
            {
                score += 45;
            }
            else
            {
                score -= 70;
            }
        }

        var infoArtist = Comparable(artist);
        var candArtist = Comparable(candidate.Artist);
        if (infoArtist.Length > 0 && candArtist.Length > 0)
        {
            if (candArtist.Equals(infoArtist, StringComparison.OrdinalIgnoreCase))
            {
                score += 35;
            }
            else if (candArtist.Contains(infoArtist, StringComparison.OrdinalIgnoreCase)
                     || infoArtist.Contains(candArtist, StringComparison.OrdinalIgnoreCase))
            {
                score += 22;
            }
        }

        var infoAlbum = Comparable(album);
        var candAlbum = Comparable(candidate.Album);
        if (infoAlbum.Length > 0 && candAlbum.Length > 0)
        {
            if (candAlbum.Equals(infoAlbum, StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }
            else if (candAlbum.Contains(infoAlbum, StringComparison.OrdinalIgnoreCase)
                     || infoAlbum.Contains(candAlbum, StringComparison.OrdinalIgnoreCase))
            {
                score += 12;
            }
        }

        if (duration > TimeSpan.Zero && candidate.Duration > TimeSpan.Zero)
        {
            var diff = Math.Abs((duration - candidate.Duration).TotalSeconds);
            score += diff switch
            {
                <= 2 => 45,
                <= 5 => 35,
                <= 10 => 25,
                <= 20 => 10,
                <= 45 => -10,
                _ => -35,
            };
        }

        foreach (var word in VersionWords)
        {
            var infoHas = infoTitle.Contains(word, StringComparison.OrdinalIgnoreCase);
            var candHas = candTitle.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (infoHas != candHas)
            {
                score -= 25;
                break;
            }
        }

        return score;
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(9) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        return http;
    }

    public void Dispose()
    {
        _cts?.Cancel();
    }
}
