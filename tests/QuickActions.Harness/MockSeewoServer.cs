// 自检用的假「希沃 EasiNote MCP 服务端」：本机没装希沃，用 TcpListener 模拟
// streamable HTTP JSON-RPC（initialize / notifications/initialized / tools/list / tools/call），
// 同时覆盖 JSON 与 SSE 两种响应、Mcp-Session-Id 校验、en_goto_app_ui 切授课、goto_slide 跳页。

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace QuickActions.Harness;

internal sealed class MockSeewoServer : IDisposable
{
    public const string SessionId = "mock-session-1";
    public const string ShellId = "shell-1";
    public const string CoursewareName = "测试课件A";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private int _requests;
    private int _initializeCount;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/mcp";
    public string Mode { get; set; } = "Display";
    public int CurrentPage { get; set; } = 4;
    public int TotalPages { get; set; } = 12;
    public int Requests => Volatile.Read(ref _requests);
    public int InitializeCount => Volatile.Read(ref _initializeCount);
    public bool RequireSession { get; set; } = true;
    public string? LastError { get; private set; }

    public MockSeewoServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClient(client));
        }
    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            using var stream = client.GetStream();
            stream.ReadTimeout = 3000;
            stream.WriteTimeout = 3000;

            var header = new StringBuilder();
            var buf = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (stream.Read(buf, 0, 1) <= 0)
                {
                    return;
                }

                header.Append((char)buf[0]);
                if (header.Length > 16384)
                {
                    return;
                }
            }

            var lines = header.ToString().Split("\r\n");
            var requestLine = lines[0].Split(' ');
            var method = requestLine.Length > 0 ? requestLine[0] : string.Empty;
            var path = requestLine.Length > 1 ? requestLine[1] : string.Empty;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var idx = lines[i].IndexOf(':');
                if (idx > 0)
                {
                    headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
                }
            }

            var length = 0;
            if (headers.TryGetValue("Content-Length", out var cl))
            {
                int.TryParse(cl, out length);
            }

            var bodyBytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = stream.Read(bodyBytes, read, length - read);
                if (n <= 0)
                {
                    break;
                }

                read += n;
            }

            var body = Encoding.UTF8.GetString(bodyBytes, 0, read);
            Interlocked.Increment(ref _requests);

            if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) || path != "/mcp")
            {
                WriteResponse(stream, 404, "application/json", "{\"error\":\"not found\"}", null);
                return;
            }

            string responseBody;
            var isSse = false;
            try
            {
                (responseBody, isSse) = HandleRpc(body, headers);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                WriteResponse(stream, 500, "application/json", "{\"error\":\"" + Escape(ex.Message) + "\"}", null);
                return;
            }

            WriteResponse(stream, 200, isSse ? "text/event-stream" : "application/json", responseBody, SessionId);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            try
            {
                client.Close();
            }
            catch
            {
                // 忽略
            }
        }
    }

    private (string Body, bool IsSse) HandleRpc(string body, Dictionary<string, string> headers)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var method = root.TryGetProperty("method", out var m) ? m.GetString() ?? string.Empty : string.Empty;
        var id = root.TryGetProperty("id", out var idEl)
            ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : "\"" + idEl.GetString() + "\"")
            : "null";

        if (method == "initialize")
        {
            Interlocked.Increment(ref _initializeCount);
            // 客户端不该带 MCP-Protocol-Version（EasiNote 5.2.4 会 400）
            if (headers.ContainsKey("MCP-Protocol-Version"))
            {
                LastError = "client sent MCP-Protocol-Version on initialize";
            }

            var resp = "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"mock-easinote\",\"version\":\"5.2.4\"}}}";
            return (resp, false);
        }

        if (RequireSession && (!headers.TryGetValue("Mcp-Session-Id", out var sess) || sess != SessionId))
        {
            throw new InvalidOperationException("missing or wrong Mcp-Session-Id");
        }

        if (method == "notifications/initialized")
        {
            return ("", false);
        }

        if (method == "tools/list")
        {
            var tools = new object[]
            {
                new { name = "en_find_shells", inputSchema = new { type = "object", properties = new { searchingMode = new { type = "string" } } } },
                new { name = "get_current_courseware_info", inputSchema = new { type = "object", properties = new { shellId = new { type = "string" } } } },
                new { name = "get_slide_info", inputSchema = new { type = "object", properties = new { shellId = new { type = "string" } } } },
                new { name = "en_goto_app_ui", inputSchema = new { type = "object", properties = new { ui = new { type = "string" } } } },
                new { name = "goto_slide", inputSchema = new { type = "object", properties = new { slideNumber = new { type = "integer" }, shellId = new { type = "string" } } } },
            };
            var resp = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = JsonSerializer.Deserialize<JsonElement>(id), result = new { tools } });
            return (resp, false);
        }

        if (method == "tools/call")
        {
            var prms = root.GetProperty("params");
            var name = prms.GetProperty("name").GetString() ?? string.Empty;
            var args = prms.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

            string resultJson;
            switch (name)
            {
                case "en_find_shells":
                    resultJson = JsonSerializer.Serialize(new
                    {
                        content = new object[] { new { type = "text", text = "共 1 个壳" } },
                        structuredContent = new { shells = new[] { new { id = ShellId, coursewareName = CoursewareName, workingMode = Mode } } },
                    });
                    break;

                case "get_current_courseware_info":
                    if (args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("shellId", out var sid)
                        && sid.GetString() != ShellId)
                    {
                        resultJson = JsonSerializer.Serialize(new { isError = true, content = new object[] { new { type = "text", text = "没有绑定 shellId" } } });
                        break;
                    }

                    resultJson = JsonSerializer.Serialize(new
                    {
                        structuredContent = new
                        {
                            shellContext = new { id = ShellId, coursewareName = CoursewareName, workingMode = Mode },
                        },
                        content = new object[]
                        {
                            new { type = "text", text = "- 课件名称: " + CoursewareName + "\n- 总页数: " + TotalPages + "\n- 工作模式: " + Mode },
                        },
                    });
                    break;

                case "get_slide_info":
                    resultJson = JsonSerializer.Serialize(new
                    {
                        content = new object[]
                        {
                            new { type = "text", text = "- 序号(1-base): " + CurrentPage + "\n- 工作模式: " + Mode },
                        },
                    });
                    break;

                case "en_goto_app_ui":
                    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("ui", out var ui))
                    {
                        Mode = ui.GetString() == "Display" ? "Display" : "Edit";
                    }

                    resultJson = JsonSerializer.Serialize(new { content = new object[] { new { type = "text", text = "已切换到 " + Mode } } });
                    break;

                case "goto_slide":
                    var page = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("slideNumber", out var sn) ? sn.GetInt32() : -1;
                    var shellOk = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("shellId", out var gsid) && gsid.GetString() == ShellId;
                    if (!shellOk || page < 1 || page > TotalPages)
                    {
                        resultJson = JsonSerializer.Serialize(new { isError = true, content = new object[] { new { type = "text", text = "bad goto arguments" } } });
                        break;
                    }

                    CurrentPage = page;
                    resultJson = JsonSerializer.Serialize(new { content = new object[] { new { type = "text", text = "已跳到第 " + page + " 页" } } });
                    break;

                default:
                    resultJson = JsonSerializer.Serialize(new { isError = true, content = new object[] { new { type = "text", text = "unknown tool " + name } } });
                    break;
            }

            var toolResult = JsonSerializer.Deserialize<JsonElement>(resultJson);
            var respObj = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = JsonSerializer.Deserialize<JsonElement>(id), result = toolResult });

            // 让 tools/call 走 SSE：先推一条通知，再给真正的响应 —— 检验客户端 SSE 解析
            var sse = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"progress\":1}}\n\n"
                      + "event: message\ndata: " + respObj + "\n\n";
            return (sse, true);
        }

        throw new InvalidOperationException("unknown method " + method);
    }

    private static void WriteResponse(Stream stream, int status, string contentType, string body, string? sessionId)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(status == 200 ? "OK" : "Error").Append("\r\n");
        head.Append("Content-Type: ").Append(contentType).Append("; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        head.Append("Connection: close\r\n");
        if (sessionId is not null)
        {
            head.Append("Mcp-Session-Id: ").Append(sessionId).Append("\r\n");
        }

        head.Append("\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        stream.Write(headBytes, 0, headBytes.Length);
        if (bodyBytes.Length > 0)
        {
            stream.Write(bodyBytes, 0, bodyBytes.Length);
        }

        stream.Flush();
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
            _listener.Stop();
        }
        catch
        {
            // 忽略
        }
    }
}
