// ─── 歌词服务：QQ 音乐搜索 + LRC 拉取 + 时间轴解析 ──────────────────────────
//
// 扒自 MediaIsland（refs/MediaIsland）的 QqMusicLyricsProvider：
//   · 搜索  GET c.y.qq.com/soso/fcgi-bin/search_for_qq_cp?w=歌名 歌手  → data.song.list[].songmid
//   · 取词  GET c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=…&nobase64=1 → lyric(LRC 文本)
//   · 解析  [mm:ss.xx]文本，支持一行多时间标签；HTML 实体反转义。
//
// 只做「上句 / 当前句 / 下句」，不做逐字卡拉 OK。

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Services;

public sealed class LyricsService : IDisposable
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly Regex TimeTag = new(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex Jsonp = new(@"^[\s\S]*?\((.*)\)[\s\S]*?$", RegexOptions.Compiled);

    private readonly List<(TimeSpan Time, string Text)> _lines = new();
    private string _key = string.Empty;
    private CancellationTokenSource? _cts;

    public bool HasLyrics => _lines.Count > 0;

    public string Current { get; private set; } = string.Empty;

    public string Previous { get; private set; } = string.Empty;

    public string Next { get; private set; } = string.Empty;

    public string Status { get; private set; } = string.Empty;

    public event Action? Changed;

    /// <summary>换歌时拉一次歌词；同歌直接复用。</summary>
    public async Task EnsureAsync(string title, string artist)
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
        Current = Previous = Next = string.Empty;
        Status = "正在匹配歌词…";
        Changed?.Invoke();

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            var mid = await SearchSongMidAsync(title, artist, token);
            if (string.IsNullOrWhiteSpace(mid))
            {
                Status = "暂无歌词";
                Changed?.Invoke();
                return;
            }

            var lrc = await FetchLrcAsync(mid, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            ParseLrc(lrc);
            Status = HasLyrics ? string.Empty : "暂无歌词";
        }
        catch (Exception ex)
        {
            PluginLog.Warn("歌词：拉取失败（显示暂无歌词）：" + ex.Message);
            Status = "暂无歌词";
        }

        Changed?.Invoke();
    }

    /// <summary>按播放位置刷新三行。</summary>
    public void Update(TimeSpan position)
    {
        if (_lines.Count == 0)
        {
            return;
        }

        var index = -1;
        for (var i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Time <= position)
            {
                index = i;
            }
            else
            {
                break;
            }
        }

        var cur = index >= 0 ? _lines[index].Text : string.Empty;
        var prev = index > 0 ? _lines[index - 1].Text : string.Empty;
        var next = index + 1 < _lines.Count ? _lines[index + 1].Text : string.Empty;

        if (cur == Current && prev == Previous && next == Next)
        {
            return;
        }

        Current = cur;
        Previous = prev;
        Next = next;
        Changed?.Invoke();
    }

    private static async Task<string?> SearchSongMidAsync(string title, string artist, CancellationToken token)
    {
        var query = $"{title} {artist}".Trim();
        var url = "https://c.y.qq.com/soso/fcgi-bin/search_for_qq_cp?format=json&n=5&p=1&w="
                  + Uri.EscapeDataString(query);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        using var response = await Http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(token);
        var json = Jsonp.Match(body) is { Success: true } m ? m.Groups[1].Value : body;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object
            || !song.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("songmid", out var midNode))
            {
                continue;
            }

            var mid = midNode.GetString();
            if (!string.IsNullOrWhiteSpace(mid))
            {
                return mid;
            }
        }

        return null;
    }

    private static async Task<string> FetchLrcAsync(string mid, CancellationToken token)
    {
        var url = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid="
                  + Uri.EscapeDataString(mid) + "&g_tk=5381&format=json&nobase64=1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        using var response = await Http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            return string.Empty;
        }

        var body = await response.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("lyric", out var node))
        {
            return string.Empty;
        }

        return WebUtility.HtmlDecode(node.GetString() ?? string.Empty);
    }

    private void ParseLrc(string lrc)
    {
        _lines.Clear();
        if (string.IsNullOrWhiteSpace(lrc))
        {
            return;
        }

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

            var text = TimeTag.Replace(line, string.Empty).Trim();
            if (text.Length == 0)
            {
                continue;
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

                _lines.Add((new TimeSpan(0, 0, minute, second, Math.Min(ms, 999)), text));
            }
        }

        _lines.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        return http;
    }

    public void Dispose()
    {
        _cts?.Cancel();
    }
}
