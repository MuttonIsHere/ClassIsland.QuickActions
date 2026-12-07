// ─── AI 服务：OpenAI 兼容 /chat/completions ───────────────────────────────
//
// 复用 QqClassSync 的稳定性约定（8 秒超时 / 串行 / 429 冷却），但用途不同：
//   · TranslateLinesAsync —— 整首歌外语歌词一次性翻成中文（按歌缓存，换歌才重翻）
//   · DailyQuoteAsync     —— 每天一句班级寄语（按日期缓存到插件配置目录）
//   · TestAsync           —— 设置页「测试连接」
//
// 隐私红线（沿用 QqClassSync）：日志只写「成功 / 失败 + 原因」，绝不打印 Key、
// 也不打印请求/响应原文。

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;

namespace ClassIsland.QuickActions.Services;

public sealed class AiService
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RateLimitCooldown = TimeSpan.FromSeconds(60);

    private readonly QuickActionsSettings _settings;
    private readonly string _configFolder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _cooldownUntilUtc = DateTime.MinValue;

    private readonly Dictionary<string, string[]> _translationCache = new(StringComparer.OrdinalIgnoreCase);
    private string _quoteDate = string.Empty;
    private string _quoteText = string.Empty;

    public AiService(QuickActionsSettings settings, string configFolder)
    {
        _settings = settings;
        _configFolder = configFolder;
    }

    /// <summary>配置是否齐全（地址 + 模型 + Key 都得有）。</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_settings.AiBaseUrl)
        && !string.IsNullOrWhiteSpace(_settings.AiModel)
        && !string.IsNullOrWhiteSpace(_settings.AiApiKey);

    /// <summary>当日寄语（可能为空；调用方决定显示与否）。</summary>
    public string DailyQuote => _quoteText;

    public event Action? QuoteChanged;

    // ══ 歌词翻译 ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 把整首歌的歌词翻成中文。返回与 lines 等长的数组（翻不出来的位置给空串）。
    /// 同一首歌（title|artist）翻过就不再请求。
    /// </summary>
    public async Task<string[]?> TranslateLinesAsync(
        string title, string artist, IReadOnlyList<string> lines, CancellationToken token = default)
    {
        if (!IsConfigured || lines.Count == 0)
        {
            return null;
        }

        var key = $"{title}|{artist}";
        if (_translationCache.TryGetValue(key, out var cached) && cached.Length == lines.Count)
        {
            return cached;
        }

        // 一次最多送 60 行，超长歌词只翻前半段（副歌在后半段的歌也能覆盖到，够用）。
        var count = Math.Min(lines.Count, 60);
        var payload = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            payload.Append(i).Append(". ").Append(lines[i]).Append('\n');
        }

        const string system =
            "你是歌词翻译器。输入是按序号排列的歌词行，请逐行翻译成自然、口语化的简体中文。" +
            "只输出 JSON 数组，每个元素是 {\"i\":序号,\"t\":\"译文\"}，不要解释、不要 Markdown。" +
            "已经是中文的行，译文原样返回该行。译文不要加序号。";

        var content = await ChatAsync(system, payload.ToString(), 1600, token);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var result = new string[lines.Count];
        try
        {
            var json = ExtractJsonArray(content);
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!item.TryGetProperty("i", out var iNode) || !iNode.TryGetInt32(out var index))
                {
                    continue;
                }

                if (index < 0 || index >= result.Length)
                {
                    continue;
                }

                if (item.TryGetProperty("t", out var tNode) && tNode.ValueKind == JsonValueKind.String)
                {
                    result[index] = (tNode.GetString() ?? string.Empty).Trim();
                }
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warn("AI 翻译：返回内容解析失败（" + ex.GetType().Name + "）");
            return null;
        }

        _translationCache[key] = result;

        // 缓存只留最近 6 首，避免一整晚连播把内存顶起来。
        // 注意：不能边遍历 Keys 边 Remove（会抛 InvalidOperationException），先取键再删。
        while (_translationCache.Count > 6)
        {
            var stale = _translationCache.Keys.FirstOrDefault();
            if (stale is null)
            {
                break;
            }

            _translationCache.Remove(stale);
        }

        return result;
    }

    // ══ 每日寄语 ═══════════════════════════════════════════════════════════

    /// <summary>确保今天有一句寄语（一天只请求一次，结果落盘到插件配置目录）。</summary>
    public async Task EnsureDailyQuoteAsync(string? className = null, CancellationToken token = default)
    {
        if (!IsConfigured || !_settings.EnableAiDailyQuote)
        {
            return;
        }

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_quoteDate == today && !string.IsNullOrWhiteSpace(_quoteText))
        {
            return;
        }

        var cached = ReadQuoteCache(today);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            _quoteDate = today;
            _quoteText = cached;
            QuoteChanged?.Invoke();
            return;
        }

        const string system =
            "你是班主任身边的班级寄语写手。写一句给中学生看的每日寄语：25 字以内，短、具体、有画面感，" +
            "可以温和励志，也可以是一针见血但不伤人的「毒鸡汤」。只输出这一句话本身，" +
            "不要引号、不要解释、不要署名，不要 emoji 以外的特殊符号。";

        var user = $"今天是 {DateTime.Now:yyyy年M月d日 dddd}，班级：{className ?? "本班"}。" +
                   "请给一句今天的寄语。";

        var content = await ChatAsync(system, user, 120, token);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var quote = content.Trim().Trim('"', '“', '”', '「', '」').Replace("\n", " ").Trim();
        if (quote.Length > 60)
        {
            quote = quote[..60];
        }

        _quoteDate = today;
        _quoteText = quote;
        WriteQuoteCache(today, quote);
        QuoteChanged?.Invoke();
    }

    // ══ 连通性测试 ═════════════════════════════════════════════════════════

    /// <summary>设置页「测试连接」：发一句最短的请求，返回 (是否成功, 描述)。</summary>
    public async Task<(bool Ok, string Message)> TestAsync()
    {
        if (!IsConfigured)
        {
            return (false, "请先填好 Base URL、模型名称和 API Key。");
        }

        var reply = await ChatAsync("你是连通性测试助手。", "只回复两个字：可用", 16);
        return string.IsNullOrWhiteSpace(reply)
            ? (false, "调不通：检查 Key / 地址 / 模型名（详情见插件日志）。")
            : (true, "连接正常，模型已回复：" + reply.Trim());
    }

    // ══ 底层请求 ═══════════════════════════════════════════════════════════

    private async Task<string?> ChatAsync(string system, string user, int maxTokens, CancellationToken token = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        if (DateTime.UtcNow < _cooldownUntilUtc)
        {
            return null;
        }

        // 串行 + 只允许一次在途请求：两个功能同时唤醒也不会把接口打爆。
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(6), token))
        {
            return null;
        }

        try
        {
            var url = AiProviderPresets.NormalizeUrl(_settings.AiBaseUrl) + "/chat/completions";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.AiApiKey);

            var body = new
            {
                model = _settings.AiModel,
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user },
                },
                temperature = 0.7,
                max_tokens = maxTokens,
                stream = false,
            };

            request.Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(RequestTimeout);

            using var response = await Http.SendAsync(request, cts.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _cooldownUntilUtc = DateTime.UtcNow + RateLimitCooldown;
                PluginLog.Warn("AI：触发限流（429），冷却 60 秒");
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                PluginLog.Warn($"AI：HTTP {(int)response.StatusCode}（Key/地址/模型名可能有误）");
                return null;
            }

            var text = await response.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (!first.TryGetProperty("message", out var message)
                || !message.TryGetProperty("content", out var contentNode))
            {
                return null;
            }

            return contentNode.GetString();
        }
        catch (OperationCanceledException)
        {
            PluginLog.Warn("AI：请求超时（12 秒）");
            return null;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("AI：调用失败（" + ex.GetType().Name + "）");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>模型爱在 JSON 外面裹 Markdown 代码块，这里把数组本体抠出来。</summary>
    private static string ExtractJsonArray(string content)
    {
        var start = content.IndexOf('[');
        var end = content.LastIndexOf(']');
        return start >= 0 && end > start ? content[start..(end + 1)] : content;
    }

    private string CachePath => Path.Combine(_configFolder, "ai-quote.json");

    private string ReadQuoteCache(string today)
    {
        try
        {
            if (!File.Exists(CachePath))
            {
                return string.Empty;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
            if (doc.RootElement.TryGetProperty("date", out var date)
                && doc.RootElement.TryGetProperty("text", out var text)
                && date.GetString() == today)
            {
                return text.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // 缓存坏了就当没有。
        }

        return string.Empty;
    }

    private void WriteQuoteCache(string date, string text)
    {
        try
        {
            Directory.CreateDirectory(_configFolder);
            File.WriteAllText(CachePath,
                JsonSerializer.Serialize(new { date, text }), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("AI 寄语：写缓存失败：" + ex.Message);
        }
    }
}
