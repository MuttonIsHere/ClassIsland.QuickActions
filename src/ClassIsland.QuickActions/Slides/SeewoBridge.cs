// ─── 希沃白板 5（EasiNote）MCP 桥 ──────────────────────────────────────────
// 移植自 ClassSlideSync 作者 (kkt446) 的 Core/SeewoBridge.cs —— Issue #4 回复里给出的官方通道：
//   · 配置：%APPDATA%\Seewo\SeewoAIVoiceAssistant\McpServers\EasiNote.mcp.json 里的回环 url，
//     拿不到再探端口 7916 / 7917 / 13247 / 19463 / 27733 的 /mcp；
//   · 协议：MCP streamable HTTP JSON-RPC：initialize → notifications/initialized → tools/list → tools/call，
//     响应可能是 JSON 或 SSE（text/event-stream）；initialize 不能带 MCP-Protocol-Version（实测 5.2.4 会 400）；
//   · 工具：en_find_shells（壳列表；workingMode == "Display" 才算在放映）、
//     get_current_courseware_info（课件名/页数）、get_slide_info（当前页，Markdown "序号(1-base): 4"），
//     跳页前若在编辑态先 en_goto_app_ui(Display)，再按 tools/list 的 inputSchema 拼参数调 goto_slide；
//   · 缓存 500ms、单次超时 1500ms、探测总预算 2500ms、一次取数超过 1200ms 则冷却 6s。
// 本机没有装希沃，所以只做了协议级自检（harness 起 mock MCP 服务端），没做真机放映测试。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Slides;

public sealed class SeewoState
{
    public bool Found;
    public bool Showing;
    public string Title = string.Empty;
    public int Current;
    public int SlideCount;
    public string WorkingMode = string.Empty;
    public string ShellId = string.Empty;
    public string Endpoint = string.Empty;
    public string Diag = string.Empty;
    public bool Running;
}

public sealed class SeewoBridge : IDisposable
{
    public const string KeyPrefix = "希沃:";
    public const string SuiteName = "希沃白板";

    private const string ProtocolVersion = "2024-11-05";
    private const int RequestTimeoutMs = 1500;
    private const int ProbeTtlMs = 30000;
    private const int RetryProbeMs = 1000;
    private const int MaxBodyBytes = 512 * 1024;
    private const int DiscoverBudgetMs = 2500;
    private const int SlowStateMs = 1200;
    private const int CooldownSeconds = 6;

    private static readonly int[] CandidatePorts = { 7916, 7917, 13247, 19463, 27733 };
    private static readonly HttpClient Http = CreateHttp();

    private readonly CancellationTokenSource _disposed = new();
    private readonly object _initGate = new();

    private string _baseUrl = string.Empty;
    private string _sessionId = string.Empty;
    private bool _initialized;
    private bool _disposedFlag;
    private List<ToolDef> _tools = new();
    private DateTime _nextProbeAt = DateTime.MinValue;
    private int _nextId;
    private string _lastDiag = string.Empty;
    private string _lastError = string.Empty;
    private string _lastTitle = string.Empty;
    private string _lastShellId = string.Empty;
    private int _lastSlideCount;
    private SeewoState? _cachedState;
    private DateTime _cachedAt = DateTime.MinValue;
    private DateTime _cooldownUntil = DateTime.MinValue;

    public static bool IsSeewoKey(string key)
        => !string.IsNullOrEmpty(key) && key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    public static string KeyFor(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var t = title.Trim();
        return t.StartsWith(KeyPrefix, StringComparison.Ordinal) ? t : KeyPrefix + t;
    }

    public static string DisplayName(string? key)
        => string.IsNullOrEmpty(key) ? string.Empty : IsSeewoKey(key) ? key[KeyPrefix.Length..] : key;

    // ── 状态读取 ──────────────────────────────────────────────────────────

    /// <summary>读一次希沃状态；永不抛异常，失败时 Found=false 且 Diag 带原因。</summary>
    public SeewoState GetState()
    {
        var now = DateTime.UtcNow;

        // 熔断期间一个 HTTP 都不发，直接拿上一次结果顶着（卡片不卡，页码暂停刷新）
        if (now < _cooldownUntil)
        {
            return _cachedState ?? new SeewoState();
        }

        if (_cachedState is not null && (now - _cachedAt).TotalMilliseconds < 500)
        {
            return _cachedState;
        }

        var sw = Stopwatch.StartNew();
        var st = GetStateUncached();
        sw.Stop();
        _cachedState = st;
        _cachedAt = DateTime.UtcNow;

        if (sw.ElapsedMilliseconds > SlowStateMs)
        {
            _cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);
            PluginLog.Warn($"希沃白板：取状态耗时 {sw.ElapsedMilliseconds}ms（>{SlowStateMs}ms），冷却 {CooldownSeconds}s");
        }

        return st;
    }

    private SeewoState GetStateUncached()
    {
        var st = new SeewoState();
        if (_disposedFlag)
        {
            st.Diag = "seewo: client disposed";
            return st;
        }

        try
        {
            if (!EnsureSessionForCall())
            {
                st.Diag = "seewo: no mcp server";
                return st;
            }

            st.Found = true;
            st.Running = true;
            st.Endpoint = _baseUrl;

            // 1) en_find_shells：拿 shellId 与 workingMode（searchingMode=All 让编辑态课件也能看见）
            var shells = CallTool("en_find_shells", new Dictionary<string, object?> { ["searchingMode"] = "All" });
            if (shells.Ok)
            {
                using var doc = JsonDocument.Parse(shells.Body);
                ParseShells(doc.RootElement, st);
            }
            else
            {
                HandleCallFailure(shells);
            }

            if (st.ShellId.Length > 0)
            {
                _lastShellId = st.ShellId;
            }
            else if (_lastShellId.Length > 0)
            {
                st.ShellId = _lastShellId;
            }

            // 2) 课件名 / 页数 / 工作模式
            var infoArgs = new Dictionary<string, object?>();
            if (st.ShellId.Length > 0)
            {
                infoArgs["shellId"] = st.ShellId;
            }

            var info = CallTool("get_current_courseware_info", infoArgs);
            if (info.Ok)
            {
                using var doc = JsonDocument.Parse(info.Body);
                ParseCourseware(doc.RootElement, st);
            }
            else
            {
                HandleCallFailure(info);
                if (st.Title.Length == 0)
                {
                    // 退出授课的一瞬间 MCP 偶发丢壳：沿用上一次课件名/页数，别把卡片清空
                    if (_lastTitle.Length > 0 && !shells.Ok)
                    {
                        st.Title = _lastTitle;
                        st.SlideCount = _lastSlideCount;
                        st.ShellId = _lastShellId;
                        st.Diag = "seewo: " + Short(info.Error);
                    }
                    else
                    {
                        st.Diag = "seewo: " + Short(info.Error);
                        return st;
                    }
                }
            }

            if (st.ShellId.Length > 0)
            {
                _lastShellId = st.ShellId;
            }

            // 3) 当前页：get_slide_info 返回 Markdown（"- 序号(1-base): 4" + "- 工作模式: Display|Edit"）
            var slideArgs = new Dictionary<string, object?>();
            if (st.ShellId.Length > 0)
            {
                slideArgs["shellId"] = st.ShellId;
            }

            var slide = CallTool("get_slide_info", slideArgs);
            if (slide.Ok)
            {
                using var doc = JsonDocument.Parse(slide.Body);
                ParseSlideInfo(doc.RootElement, st);
            }
            else
            {
                // 拿不到当前页不算致命：标题/页数仍能显示
                HandleCallFailure(slide);
            }

            _lastError = string.Empty;
            Normalize(st);

            if (st.Title.Length == 0)
            {
                st.Showing = false;
                st.Diag = "seewo: no courseware open (" + Mode(st) + ")";
                LogDiag(st.Diag);
                return st;
            }

            _lastTitle = st.Title;
            if (st.SlideCount > 0)
            {
                _lastSlideCount = st.SlideCount;
            }

            st.Diag = st.Showing
                ? $"seewo: {st.Title} page {st.Current}/{st.SlideCount} ({Mode(st)})"
                : $"seewo: {st.Title} idle {st.SlideCount} pages ({Mode(st)})";
            LogDiag(st.Diag);
        }
        catch (Exception ex)
        {
            DropEndpoint("state failed");
            st.Found = false;
            st.Diag = "seewo: no mcp server";
            PluginLog.Warn("希沃白板：读取状态失败：" + ex.GetType().Name + " " + Short(ex.Message));
        }

        return st;
    }

    /// <summary>让希沃白板跳到指定页。成功返回空串，失败返回给老师看的一句话。永不抛异常。</summary>
    public string GotoSlide(int index)
    {
        if (index <= 0)
        {
            return "页码无效";
        }

        if (_disposedFlag)
        {
            return "希沃白板连接已关闭";
        }

        try
        {
            if (!EnsureSessionForCall())
            {
                return "希沃白板没有响应（MCP 服务未找到）";
            }

            var tools = _tools;
            if (tools.Count == 0)
            {
                LoadTools();
                tools = _tools;
            }

            // 台账里只有「希沃:课件名」，没有 shellId：跳页前先绕过缓存读一次当前壳
            if (_lastShellId.Length == 0)
            {
                var cur = GetStateUncached();
                if (cur.ShellId.Length > 0)
                {
                    _lastShellId = cur.ShellId;
                }
            }

            if (_lastShellId.Length == 0)
            {
                return "希沃里还没打开这份课件：先在希沃白板里打开它，再点跳转";
            }

            // 在编辑视图里点跳转 → 先切到授课（Display），再跳页
            var before = GetState();
            if (before.Found && before.Title.Length > 0 && !before.Showing
                && tools.Exists(t => t.Name == "en_goto_app_ui"))
            {
                var ui = CallTool("en_goto_app_ui", new Dictionary<string, object?> { ["ui"] = "Display" });
                if (ui.Ok)
                {
                    Thread.Sleep(400);
                    _cachedAt = DateTime.MinValue;
                    PluginLog.Info("希沃白板：跳页前已切到授课视图（Display）");
                }
            }

            var tool = FindJumpTool();
            if (tool is null)
            {
                return "希沃白板没有提供跳页接口";
            }

            var args = BuildJumpArgs(tool, index, _lastShellId);
            if (args is null)
            {
                return "希沃白板的跳页接口参数不兼容";
            }

            var r = CallTool(tool.Name, args);
            if (!r.Ok)
            {
                HandleCallFailure(r);
                return "希沃跳页失败：" + Short(r.Error);
            }

            return string.Empty;
        }
        catch (Exception ex)
        {
            return "希沃跳页出错：" + Short(ex.Message);
        }
    }

    // ── 端点发现 ──────────────────────────────────────────────────────────

    private bool EnsureEndpoint()
    {
        if (_baseUrl.Length > 0)
        {
            return true;
        }

        if (DateTime.UtcNow < _nextProbeAt)
        {
            return false;
        }

        _nextProbeAt = DateTime.UtcNow.AddMilliseconds(ProbeTtlMs);
        return Discover();
    }

    private bool Discover()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probe = Stopwatch.StartNew();

        foreach (var cfg in ReadConfigEndpoints())
        {
            if (cfg.Url.Length == 0 || !seen.Add(cfg.Url))
            {
                continue;
            }

            if (probe.ElapsedMilliseconds >= DiscoverBudgetMs)
            {
                PluginLog.Warn($"希沃白板：探测预算 {DiscoverBudgetMs}ms 用尽");
                break;
            }

            if (TryEndpoint(cfg.Url))
            {
                return true;
            }
        }

        for (var i = 0; i < CandidatePorts.Length; i++)
        {
            var url = "http://127.0.0.1:" + CandidatePorts[i] + "/mcp";
            if (!seen.Add(url))
            {
                continue;
            }

            if (probe.ElapsedMilliseconds >= DiscoverBudgetMs)
            {
                break;
            }

            if (TryEndpoint(url))
            {
                return true;
            }
        }

        _nextProbeAt = DateTime.UtcNow.AddMilliseconds(ProbeTtlMs);
        PluginLog.Info("希沃白板：未找到 MCP 服务（配置与候选端口都没应答）");
        return false;
    }

    private bool TryEndpoint(string url)
    {
        _baseUrl = url;
        _sessionId = string.Empty;
        _initialized = false;
        _tools = new List<ToolDef>();

        if (Initialize())
        {
            PluginLog.Info("希沃白板：MCP 服务已连接 " + url);
            _lastError = string.Empty;
            return true;
        }

        _baseUrl = string.Empty;
        _sessionId = string.Empty;
        _initialized = false;
        return false;
    }

    private void DropEndpoint(string why)
    {
        _baseUrl = string.Empty;
        _sessionId = string.Empty;
        _initialized = false;
        _tools = new List<ToolDef>();
        _nextProbeAt = DateTime.UtcNow.AddMilliseconds(RetryProbeMs);
        PluginLog.Warn("希沃白板：" + Short(why));
    }

    private static List<McpConfig> ReadConfigEndpoints()
    {
        var list = new List<McpConfig>();
        try
        {
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(appData))
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            }

            if (string.IsNullOrEmpty(appData))
            {
                return list;
            }

            var path = Path.Combine(appData, "Seewo", "SeewoAIVoiceAssistant", "McpServers", "EasiNote.mcp.json");
            if (!File.Exists(path))
            {
                return list;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Trim().Length == 0)
            {
                return list;
            }

            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            WalkConfig(doc.RootElement, list, 0);
        }
        catch
        {
            // 半写入的配置（EasiNote 正在启动）直接忽略；候选端口仍会尝试
        }

        return list;
    }

    private static void WalkConfig(JsonElement e, List<McpConfig> list, int depth)
    {
        if (depth > 8)
        {
            return;
        }

        if (e.ValueKind == JsonValueKind.Object)
        {
            var url = string.Empty;
            var proc = string.Empty;
            var pid = 0;
            foreach (var p in e.EnumerateObject())
            {
                var n = p.Name;
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    var s = p.Value.GetString() ?? string.Empty;
                    if (IsUrlName(n))
                    {
                        url = s;
                    }
                    else if (n.Equals("processName", StringComparison.OrdinalIgnoreCase)
                             || n.Equals("process", StringComparison.OrdinalIgnoreCase))
                    {
                        proc = s;
                    }
                    else if (n.Equals("pid", StringComparison.OrdinalIgnoreCase) && int.TryParse(s, out var parsed))
                    {
                        pid = parsed;
                    }
                }
                else if (p.Value.ValueKind == JsonValueKind.Number
                         && n.Equals("pid", StringComparison.OrdinalIgnoreCase)
                         && p.Value.TryGetInt32(out var numberPid))
                {
                    pid = numberPid;
                }

                WalkConfig(p.Value, list, depth + 1);
            }

            var normalized = NormalizeUrl(url);
            if (normalized.Length > 0 && !list.Exists(c => c.Url.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new McpConfig { Url = normalized, Pid = pid, ProcessName = proc });
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                WalkConfig(item, list, depth + 1);
            }
        }
    }

    private static bool IsUrlName(string n)
        => n.Equals("url", StringComparison.OrdinalIgnoreCase)
           || n.Equals("serverUrl", StringComparison.OrdinalIgnoreCase)
           || n.Equals("endpoint", StringComparison.OrdinalIgnoreCase)
           || n.Equals("address", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        raw = raw.Trim();
        if (raw.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            raw = "http://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return string.Empty;
        }

        if (!uri.IsLoopback)
        {
            return string.Empty;   // 只连本机回环
        }

        var b = new UriBuilder(uri);
        if (string.IsNullOrEmpty(b.Path) || b.Path == "/")
        {
            b.Path = "/mcp";
        }

        return b.Uri.AbsoluteUri;
    }

    // ── MCP 传输 ──────────────────────────────────────────────────────────

    private bool EnsureSessionForCall()
    {
        if (_disposedFlag)
        {
            return false;
        }

        lock (_initGate)
        {
            if (_disposedFlag)
            {
                return false;
            }

            if (_baseUrl.Length == 0 && !EnsureEndpoint())
            {
                return false;
            }

            if (_initialized)
            {
                return true;
            }

            if (!Initialize())
            {
                DropEndpoint("initialize failed");
                return false;
            }

            return true;
        }
    }

    private bool Initialize()
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = "initialize",
                ["params"] = new Dictionary<string, object?>
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new Dictionary<string, object?>(),
                    ["clientInfo"] = new Dictionary<string, object?>
                    {
                        ["name"] = "ClassIsland.QuickActions",
                        ["version"] = "2.2.2",
                    },
                },
            };

            var url = _baseUrl;
            if (url.Length == 0)
            {
                return false;
            }

            var r = Post(url, JsonSerializer.Serialize(payload), withSession: false);
            if (!r.Ok)
            {
                PluginLog.Warn("希沃白板：initialize 失败：" + Short(r.Error));
                return false;
            }

            if (r.SessionId.Length > 0)
            {
                _sessionId = r.SessionId;
            }

            var hasResult = false;
            using (var doc = JsonDocument.Parse(r.Body))
            {
                hasResult = doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("result", out _);
            }

            if (!hasResult)
            {
                PluginLog.Warn("希沃白板：initialize 响应没有 result：" + Short(r.Body));
                return false;
            }

            _initialized = true;

            // Notification：无 id，服务端一般回 202 空体；best-effort
            try
            {
                var note = new Dictionary<string, object?>
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/initialized",
                };
                Post(url, JsonSerializer.Serialize(note), withSession: true);
            }
            catch
            {
                // 忽略
            }

            LoadTools();
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("希沃白板：initialize 异常：" + Short(ex.Message));
            return false;
        }
    }

    private void LoadTools()
    {
        if (!_initialized)
        {
            return;
        }

        var r = CallRpc("tools/list", null, allowReinit: false);
        if (!r.Ok)
        {
            PluginLog.Warn("希沃白板：tools/list 失败：" + Short(r.Error));
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("tools", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var list = new List<ToolDef>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("name", out var nameEl)
                    || nameEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var name = nameEl.GetString();
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var schema = item.TryGetProperty("inputSchema", out var schemaEl) ? schemaEl.GetRawText() : string.Empty;
                list.Add(new ToolDef { Name = name, SchemaJson = schema });
            }

            _tools = list;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("希沃白板：tools/list 解析失败：" + Short(ex.Message));
        }
    }

    private RpcResult CallTool(string name, Dictionary<string, object?> args)
    {
        var prms = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["arguments"] = args ?? new Dictionary<string, object?>(),
        };

        var r = CallRpc("tools/call", prms, allowReinit: true);
        if (!r.Ok)
        {
            return r;
        }

        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            if (!TryGetResult(doc.RootElement, out var result, out var error))
            {
                return RpcResult.Fail(false, error, 200);
            }

            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("isError", out var isError)
                && isError.ValueKind == JsonValueKind.True)
            {
                var text = CollectText(result).Trim();
                return RpcResult.Fail(false, text.Length > 0 ? text : "tool returned isError", 200);
            }

            return RpcResult.Success(result.GetRawText());
        }
        catch (Exception ex)
        {
            return RpcResult.Fail(false, "bad tool response: " + Short(ex.Message), 200);
        }
    }

    private RpcResult CallRpc(string method, object? prms, bool allowReinit)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = method,
        };
        if (prms is not null)
        {
            payload["params"] = prms;
        }

        var json = JsonSerializer.Serialize(payload);
        var url = _baseUrl;
        if (url.Length == 0)
        {
            return RpcResult.Fail(true, "no endpoint");
        }

        var r = Post(url, json, withSession: true);
        if (!r.Ok && allowReinit && (r.Transport || r.Status == 400 || r.Status == 404 || LooksLikeSessionError(r.Body)))
        {
            _initialized = false;
            _sessionId = string.Empty;
            if (Initialize())
            {
                url = _baseUrl;
                if (url.Length > 0)
                {
                    r = Post(url, json, withSession: true);
                }
            }
        }

        return r;
    }

    private RpcResult Post(string url, string payload, bool withSession)
    {
        if (_disposedFlag)
        {
            return RpcResult.Fail(true, "client disposed");
        }

        HttpRequestMessage? req = null;
        try
        {
            req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            req.Headers.TryAddWithoutValidation("User-Agent", "ClassIsland.QuickActions/2.2.2 SeewoMCP");

            // 注意：不要在 initialize 上带 MCP-Protocol-Version —— 实测 EasiNote 5.2.4 会直接 400
            if (withSession && _sessionId.Length > 0)
            {
                req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
            cts.CancelAfter(RequestTimeoutMs);

            HttpResponseMessage resp;
            try
            {
                resp = Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return RpcResult.Fail(true, "timeout after " + RequestTimeoutMs + " ms");
            }
            catch (Exception ex)
            {
                return RpcResult.Fail(true, ex.GetType().Name + ": " + Short(ex.Message));
            }

            using (resp)
            {
                var status = (int)resp.StatusCode;
                var sess = string.Empty;
                if (resp.Headers.TryGetValues("Mcp-Session-Id", out var vals))
                {
                    foreach (var v in vals)
                    {
                        sess = v;
                        break;
                    }
                }

                string body;
                try
                {
                    body = resp.Content is null ? string.Empty : resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    return RpcResult.Fail(true, "timeout reading body after " + RequestTimeoutMs + " ms");
                }
                catch (Exception ex)
                {
                    return RpcResult.Fail(true, "read failed: " + Short(ex.Message));
                }

                if (body.Length > MaxBodyBytes)
                {
                    body = body[..MaxBodyBytes];
                }

                var mediaType = string.Empty;
                try
                {
                    mediaType = resp.Content?.Headers.ContentType?.MediaType ?? string.Empty;
                }
                catch
                {
                    // 忽略
                }

                var result = new RpcResult
                {
                    Status = status,
                    SessionId = sess,
                    Body = ExtractJson(body, mediaType),
                };

                if (status >= 200 && status < 300)
                {
                    result.Ok = true;
                    return result;
                }

                result.Error = "http " + status + (result.Body.Length > 0 ? ": " + Short(result.Body) : string.Empty);
                return result;
            }
        }
        catch (Exception ex)
        {
            return RpcResult.Fail(true, ex.GetType().Name + ": " + Short(ex.Message));
        }
        finally
        {
            try
            {
                req?.Dispose();
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>Streamable HTTP 可能回 application/json 或 text/event-stream（SSE）：取真正的响应 JSON。</summary>
    private static string ExtractJson(string body, string mediaType)
    {
        if (string.IsNullOrEmpty(body))
        {
            return string.Empty;
        }

        var trimmed = body.Trim();
        var sse = (!string.IsNullOrEmpty(mediaType)
                   && mediaType.IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                  || trimmed.StartsWith("data:", StringComparison.Ordinal)
                  || trimmed.IndexOf("\ndata:", StringComparison.Ordinal) >= 0;
        if (!sse)
        {
            return trimmed;
        }

        var events = new List<string>();
        var sb = new StringBuilder();
        foreach (var rawLine in body.Replace("\r", string.Empty).Split('\n'))
        {
            if (rawLine.StartsWith("data:", StringComparison.Ordinal))
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(rawLine[5..].TrimStart());
            }
            else if (rawLine.Length == 0 && sb.Length > 0)
            {
                events.Add(sb.ToString());
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            events.Add(sb.ToString());
        }

        // 从后往前挑带 result/error 的那条（SSE 里常先推一条通知再给响应）
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var ev = events[i].Trim();
            if (IsJsonValue(ev) && (ev.IndexOf("\"result\"", StringComparison.Ordinal) >= 0
                                    || ev.IndexOf("\"error\"", StringComparison.Ordinal) >= 0))
            {
                return ev;
            }
        }

        foreach (var t in events)
        {
            var ev = t.Trim();
            if (IsJsonValue(ev))
            {
                return ev;
            }
        }

        return events.Count > 0 ? events[^1].Trim() : trimmed;
    }

    private static bool IsJsonValue(string s) => s.Length > 0 && (s[0] == '{' || s[0] == '[');

    private static bool LooksLikeSessionError(string body)
        => !string.IsNullOrEmpty(body) && body.IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool TryGetResult(JsonElement root, out JsonElement result, out string error)
    {
        result = default;
        error = string.Empty;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "response is not a JSON object";
            return false;
        }

        if (root.TryGetProperty("error", out var err))
        {
            var msg = string.Empty;
            if (err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("message", out var m)
                && m.ValueKind == JsonValueKind.String)
            {
                msg = m.GetString() ?? string.Empty;
            }

            if (msg.Length == 0)
            {
                msg = err.GetRawText();
            }

            error = "rpc error: " + Short(msg);
            return false;
        }

        if (!root.TryGetProperty("result", out result))
        {
            error = "no result in response";
            return false;
        }

        return true;
    }

    private void HandleCallFailure(RpcResult r)
    {
        if (r.Transport || r.Status == 400 || r.Status == 404)
        {
            DropEndpoint("request failed");
        }

        PluginLog.Warn("希沃白板：" + Short(r.Error));
    }

    private int NextId() => Interlocked.Increment(ref _nextId);

    // ── 结果解析 ──────────────────────────────────────────────────────────

    private static void ParseShells(JsonElement root, SeewoState st)
    {
        var pickId = string.Empty;
        var pickName = string.Empty;
        var pickMode = string.Empty;

        if (TryStructured(root, out var sc)
            && sc.TryGetProperty("shells", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            var firstId = string.Empty;
            var firstName = string.Empty;
            var firstMode = string.Empty;
            var haveFirst = false;

            foreach (var sh in arr.EnumerateArray())
            {
                if (sh.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = Str(sh, "id");
                var name = Clean(Str(sh, "coursewareName"));
                var mode = Str(sh, "workingMode");
                if (name.Length == 0)
                {
                    continue;
                }

                if (!haveFirst)
                {
                    firstId = id;
                    firstName = name;
                    firstMode = mode;
                    haveFirst = true;
                }

                if (pickId.Length == 0 && ModeIsDisplay(mode))
                {
                    pickId = id;
                    pickName = name;
                    pickMode = mode;
                }
            }

            if (pickId.Length == 0 && firstId.Length > 0)
            {
                pickId = firstId;
                pickName = firstName;
                pickMode = firstMode;
            }

            if (pickName.Length > 0)
            {
                st.ShellId = pickId;
                if (st.Title.Length == 0)
                {
                    st.Title = pickName;
                }

                if (st.WorkingMode.Length == 0)
                {
                    st.WorkingMode = pickMode;
                }

                if (ModeIsDisplay(pickMode))
                {
                    st.Showing = true;
                }

                return;
            }
        }

        // Fallback：payload 里任何 coursewareName
        var first = string.Empty;
        WalkFields(root, (name, value) =>
        {
            if (value.ValueKind == JsonValueKind.String
                && (name.Equals("coursewareName", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("coursewareTitle", StringComparison.OrdinalIgnoreCase)))
            {
                var s = Clean(value.GetString() ?? string.Empty);
                if (s.Length > 0 && first.Length == 0)
                {
                    first = s;
                }
            }
        }, 0);
        if (st.Title.Length == 0 && first.Length > 0)
        {
            st.Title = first;
        }
    }

    private static void ParseCourseware(JsonElement root, SeewoState st)
    {
        if (TryStructured(root, out var sc)
            && sc.TryGetProperty("shellContext", out var ctx)
            && ctx.ValueKind == JsonValueKind.Object)
        {
            var id = Str(ctx, "id");
            var name = Clean(Str(ctx, "coursewareName"));
            var mode = Str(ctx, "workingMode");
            if (st.ShellId.Length == 0 && id.Length > 0)
            {
                st.ShellId = id;
            }

            if (st.Title.Length == 0 && name.Length > 0)
            {
                st.Title = name;
            }

            if (st.WorkingMode.Length == 0 && mode.Length > 0)
            {
                st.WorkingMode = mode;
            }
        }

        var text = CollectText(root);
        WalkFields(root, (name, value) => ApplyField(name, value, st), 0);

        var trimmed = text.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                WalkFields(doc.RootElement, (name, value) => ApplyField(name, value, st), 0);
            }
            catch
            {
                // 不是 JSON 就按 Markdown 解析
            }
        }
        else
        {
            ParseMarkdown(text, st, courseware: true);
        }

        Normalize(st);
    }

    private static void ParseSlideInfo(JsonElement root, SeewoState st)
    {
        var text = CollectText(root);
        WalkFields(root, (name, value) => ApplyField(name, value, st), 0);

        var trimmed = text.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                WalkFields(doc.RootElement, (name, value) => ApplyField(name, value, st), 0);
            }
            catch
            {
                // 忽略
            }
        }
        else
        {
            ParseMarkdown(text, st, courseware: false);
        }

        Normalize(st);
    }

    private static bool TryStructured(JsonElement result, out JsonElement structured)
    {
        structured = default;
        return result.ValueKind == JsonValueKind.Object
               && result.TryGetProperty("structuredContent", out structured)
               && structured.ValueKind == JsonValueKind.Object;
    }

    private static string Str(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
        {
            return string.Empty;
        }

        if (v.ValueKind == JsonValueKind.String)
        {
            return (v.GetString() ?? string.Empty).Trim();
        }

        if (v.ValueKind == JsonValueKind.Number)
        {
            return v.GetRawText();
        }

        return string.Empty;
    }

    private static void ApplyField(string name, JsonElement value, SeewoState st)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var n = name.ToLowerInvariant();
        if (value.ValueKind == JsonValueKind.String)
        {
            var s = value.GetString();
            if (string.IsNullOrEmpty(s))
            {
                return;
            }

            s = s.Trim();
            if (n == "title" || n == "coursewarename" || n == "coursewaretitle" || n == "coursename")
            {
                if (st.Title.Length == 0)
                {
                    st.Title = Clean(s);
                }
            }
            else if (n == "workingmode" || n == "workmode" || n == "shellworkingmode")
            {
                if (st.WorkingMode.Length == 0)
                {
                    st.WorkingMode = s;
                }
            }
            else if (n == "shellid")
            {
                if (st.ShellId.Length == 0)
                {
                    st.ShellId = s;
                }
            }
            else if (n == "currentslide" || n == "currentpage" || n == "pagenumber" || n == "page")
            {
                if (int.TryParse(s, out var v))
                {
                    st.Current = v;
                }
            }
            else if (n == "slidecount" || n == "pagecount" || n == "totalpages" || n == "totalslides")
            {
                if (int.TryParse(s, out var v2))
                {
                    st.SlideCount = v2;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Number)
        {
            var v = Number(value);
            if (n == "slidecount" || n == "pagecount" || n == "totalpages" || n == "totalslides")
            {
                st.SlideCount = v;
            }
            else if (n == "currentslide" || n == "currentpage" || n == "pagenumber" || n == "page")
            {
                st.Current = v;
            }
            else if (n == "slideindex")
            {
                st.Current = v + 1;   // 0-based
            }
        }
        else if (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
        {
            if (n == "isshowing" || n == "showing" || n == "presenting" || n == "ispresenting")
            {
                st.Showing = value.GetBoolean();
            }
        }
    }

    private static void ParseMarkdown(string text, SeewoState st, bool courseware)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var rawLine in text.Replace("\r", string.Empty).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            line = line.TrimStart('#', '-', '*', '>', ' ').Trim();
            line = line.Replace("**", string.Empty).Replace("__", string.Empty).Replace("`", string.Empty).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (courseware)
            {
                if (st.Title.Length == 0)
                {
                    var m = Regex.Match(line,
                        @"(?:课件名称|课件名|课程名称|标题|courseware\s*name|title)\s*[:：]\s*(.+)$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (!m.Success)
                    {
                        m = Regex.Match(line, @"^(?:课件|courseware)\s*[:：]\s*(.+)$",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    }

                    if (m.Success)
                    {
                        st.Title = Clean(m.Groups[1].Value);
                    }
                }

                if (st.SlideCount <= 0)
                {
                    var m = Regex.Match(line, @"(?:总页数|幻灯片总数|页数|共)\s*[:：]?\s*(\d+)\s*页?",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (m.Success)
                    {
                        st.SlideCount = ParseInt(m.Groups[1].Value);
                    }
                }
            }

            if (st.WorkingMode.Length == 0)
            {
                var m = Regex.Match(line, @"(?:workingMode|工作模式|当前模式)\s*[:：]\s*([A-Za-z\u4e00-\u9fa5]+)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (m.Success)
                {
                    st.WorkingMode = m.Groups[1].Value.Trim();
                    if (ModeIsDisplay(st.WorkingMode))
                    {
                        st.Showing = true;
                    }
                }
            }

            if (st.Current <= 0)
            {
                // 实测 get_slide_info 的关键行：`- 序号(1-base): 4`
                var m = Regex.Match(line, @"序号\s*\(\s*1\s*-\s*base\s*\)\s*[:：]\s*(\d+)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!m.Success)
                {
                    m = Regex.Match(line, @"(?:当前页码|当前页|页码|current\s*page|page\s*number|page)\s*[:：]?\s*(\d+)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                }

                if (m.Success)
                {
                    st.Current = ParseInt(m.Groups[1].Value);
                }
                else
                {
                    m = Regex.Match(line, @"第\s*(\d+)\s*页", RegexOptions.CultureInvariant);
                    if (m.Success)
                    {
                        st.Current = ParseInt(m.Groups[1].Value);
                    }
                }
            }

            if (st.SlideCount <= 0)
            {
                var m = Regex.Match(line, @"(\d+)\s*/\s*(\d+)", RegexOptions.CultureInvariant);
                if (m.Success)
                {
                    if (st.Current <= 0)
                    {
                        st.Current = ParseInt(m.Groups[1].Value);
                    }

                    st.SlideCount = ParseInt(m.Groups[2].Value);
                }
                else
                {
                    m = Regex.Match(line, @"(?:共|总页数|总页)\s*[:：]?\s*(\d+)\s*页?",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (m.Success)
                    {
                        st.SlideCount = ParseInt(m.Groups[1].Value);
                    }
                }
            }
        }
    }

    private static void WalkFields(JsonElement e, Action<string, JsonElement> visit, int depth)
    {
        if (depth > 12)
        {
            return;
        }

        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                visit(p.Name, p.Value);
                WalkFields(p.Value, visit, depth + 1);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                WalkFields(item, visit, depth + 1);
            }
        }
    }

    private static string CollectText(JsonElement e)
    {
        var sb = new StringBuilder();
        CollectText(e, sb, 0);
        return sb.ToString();
    }

    private static void CollectText(JsonElement e, StringBuilder sb, int depth)
    {
        if (depth > 12)
        {
            return;
        }

        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name.Equals("text", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                {
                    var s = p.Value.GetString();
                    if (!string.IsNullOrEmpty(s))
                    {
                        sb.AppendLine(s);
                    }
                }
                else
                {
                    CollectText(p.Value, sb, depth + 1);
                }
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                CollectText(item, sb, depth + 1);
            }
        }
    }

    private static void Normalize(SeewoState st)
    {
        if (st.Current < 0)
        {
            st.Current = 0;
        }

        if (st.SlideCount < 0)
        {
            st.SlideCount = 0;
        }

        if (st.SlideCount > 0 && st.Current > st.SlideCount)
        {
            st.Current = st.SlideCount;
        }

        // workingMode == Display 才算在放映；不拿「有页码」去猜
        if (ModeIsDisplay(st.WorkingMode))
        {
            st.Showing = true;
        }

        if (string.IsNullOrEmpty(st.WorkingMode))
        {
            st.WorkingMode = st.Showing ? "Display" : string.Empty;
        }
    }

    private static bool ModeIsDisplay(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        var m = mode.ToLowerInvariant();
        return m.Contains("display") || m.Contains("show") || m.Contains("present")
               || m.Contains("fullscreen") || mode.Contains("放映");
    }

    private static string Mode(SeewoState st) => st.WorkingMode.Length > 0 ? st.WorkingMode : "unknown";

    private static int Number(JsonElement v)
    {
        if (v.TryGetInt32(out var i))
        {
            return i;
        }

        if (v.TryGetDouble(out var d))
        {
            return (int)Math.Round(d);
        }

        return 0;
    }

    private static int ParseInt(string s) => int.TryParse(s, out var v) ? v : 0;

    private static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        s = s.Trim().Trim('"', '\'', '“', '”', '`').Trim();
        return s.Length > 200 ? s[..200] : s;
    }

    private static string Short(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 300 ? s[..300] : s;
    }

    // ── 跳页工具选择与参数 ────────────────────────────────────────────────

    private ToolDef? FindJumpTool()
    {
        var list = _tools;
        foreach (var t in list)
        {
            if (t.Name.Equals("goto_slide", StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        foreach (var t in list)
        {
            var n = t.Name.ToLowerInvariant();
            if (n.Contains("get") || n.Contains("list") || n.Contains("info"))
            {
                continue;
            }

            if ((n.Contains("goto") || n.Contains("go_to") || n.Contains("jump") || n.Contains("navigate")
                 || n.Contains("seek") || (n.Contains("slide") && (n.Contains("show") || n.Contains("set") || n.Contains("select"))))
                && !n.Contains("next") && !n.Contains("prev"))
            {
                return t;
            }
        }

        return null;
    }

    private static Dictionary<string, object?>? BuildJumpArgs(ToolDef tool, int index, string shellId)
    {
        string[] candidates = { "slideNumber", "page", "pageNumber", "index", "slide", "number", "slideIndex" };
        if (!string.IsNullOrEmpty(tool.SchemaJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(tool.SchemaJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("properties", out var props)
                    && props.ValueKind == JsonValueKind.Object)
                {
                    var pageName = string.Empty;
                    foreach (var c in candidates)
                    {
                        if (props.TryGetProperty(c, out _))
                        {
                            pageName = c;
                            break;
                        }
                    }

                    if (pageName.Length == 0)
                    {
                        return null;   // schema 里没有页码参数：不兼容
                    }

                    var args = new Dictionary<string, object?> { [pageName] = index };
                    if (shellId.Length > 0 && props.TryGetProperty("shellId", out _))
                    {
                        args["shellId"] = shellId;
                    }

                    return args;
                }
            }
            catch
            {
                // 回退默认参数
            }
        }

        var fallback = new Dictionary<string, object?> { ["page"] = index };
        if (shellId.Length > 0)
        {
            fallback["shellId"] = shellId;
        }

        return fallback;
    }

    private void LogDiag(string msg)
    {
        if (msg == _lastDiag)
        {
            return;
        }

        _lastDiag = msg;
        PluginLog.Info("希沃白板：" + msg);
    }

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,   // 回环绝不能被系统代理劫持
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 4,
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        if (_disposedFlag)
        {
            return;
        }

        _disposedFlag = true;
        try
        {
            _disposed.Cancel();
        }
        catch
        {
            // 忽略
        }

        try
        {
            _disposed.Dispose();
        }
        catch
        {
            // 忽略
        }
    }

    private sealed class ToolDef
    {
        public string Name = string.Empty;
        public string SchemaJson = string.Empty;
    }

    private sealed class McpConfig
    {
        public string Url = string.Empty;
        public int Pid;
        public string ProcessName = string.Empty;
    }

    private sealed class RpcResult
    {
        public bool Ok;
        public bool Transport;
        public int Status;
        public string Body = string.Empty;
        public string Error = string.Empty;
        public string SessionId = string.Empty;

        public static RpcResult Success(string body)
            => new() { Ok = true, Status = 200, Body = body ?? string.Empty };

        public static RpcResult Fail(bool transport, string error, int status = 0)
            => new() { Ok = false, Transport = transport, Error = error ?? string.Empty, Status = status };
    }
}
