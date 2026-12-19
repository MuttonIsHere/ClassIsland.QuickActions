# v2.2.2 — 希沃白板 5（EasiNote）也能读页码、续播了

> 依据 ClassSlideSync 作者 kkt446 在 Issue #4 的回复（2026-12-19）：希沃走 EasiNote 5 自带的进程内 MCP HTTP 服务。
> 本版把这条通道移植进 QuickActions；WPS 页码通道顺序核对后与作者现版一致。

## 希沃白板：从「暂不支持」到能读页码、能跳页

- **端点发现**：先读 `%APPDATA%\Seewo\SeewoAIVoiceAssistant\McpServers\EasiNote.mcp.json`
  （url / serverUrl / endpoint / address，空路径自动补 `/mcp`，只接受 http(s) 回环地址）；
  读不到再探 `127.0.0.1` 的 `7916 / 7917 / 13247 / 19463 / 27733` 的 `/mcp`。
- **协议**：MCP streamable HTTP JSON-RPC —— `initialize`（**不带** `MCP-Protocol-Version`，EasiNote 5.2.4 会 400）
  → `notifications/initialized` → `tools/list` → `tools/call`；响应兼容 `application/json` 与 `text/event-stream`（SSE 里优先取带 result/error 的那条）；带 `Mcp-Session-Id`，会话失效（400/404）自动重新握手一次。
- **工具**：
  - `en_find_shells`（`searchingMode=All`）拿壳列表与 `workingMode`，`Display` 才算在放映；多壳时优先选 Display 的；
  - `get_current_courseware_info` 拿课件名 / 页数；
  - `get_slide_info` 解析 Markdown（`- 序号(1-base): 4` / `- 工作模式: Display`）；
  - 跳页：编辑态先 `en_goto_app_ui(ui=Display)` 切授课，再按 `tools/list` 的 `inputSchema` 拼 `goto_slide(shellId, slideNumber…)` 参数；没有 `goto_slide` 时按名字兜底找 goto/jump/navigate 类工具。
- **稳定性**：状态缓存 500ms（一次取数 3 个 HTTP）；单次超时 1500ms；一轮探测总预算 2500ms；
  一次取数超过 1200ms 冷却 6s；退出授课瞬间 MCP 丢壳时沿用上一次课件名/页数，不把卡片清空。
- **台账/续播**：台账键用 `希沃:课件名`（云课件没有本地路径）；续播卡片、上课联动「继续放映」都走这条通道。

## WPS 页码通道

核对我们的顺序与作者现版一致：`View.CurrentShowPosition` → `View.Slide.SlideIndex` →
`Presentation.SlideShowWindow.View.CurrentShowPosition`，末页 `SlideCount+1` 夹紧；
每次成功读取都把「谁答的」写进日志 `how=…`。

## 自检

本机没装希沃，所以希沃部分做了 **协议级 mock 自检**（Harness 起一个假 EasiNote MCP 服务端：
JSON + SSE 混合响应、强制 `Mcp-Session-Id`、拒收 `MCP-Protocol-Version`、带壳列表/课件信息/页码/切授课/跳页）：

| 项 | 结果 |
|---|---|
| SEEWO-1 状态（mock 显示态） | found / showing=true / 「测试课件A」4/12 / Display / shell-1 → PASS |
| SEEWO-2 GotoSlide(7)（SSE 响应） | err=""，mock 当前页=7 → PASS |
| SEEWO-3 缓存过期重读 | 7 → PASS |
| SEEWO-4 编辑态 | showing=false / Edit → PASS |
| SEEWO-5 编辑态跳页 | 先 en_goto_app_ui(Display) 再跳 → mock 变 Display 且当前页=3 → PASS |
| SEEWO-6 切回授课再读 | showing=true 3/12 → PASS |
| SEEWO-7 握手 | initialize 1 次、18 个请求、无错误 → PASS |
| Release 编译 | 0 警告 0 错误 |

## 已知限制

- 希沃真机放映还没有条件验证（本机无 EasiNote）。教室机上先开希沃白板打开课件，日志搜 `希沃白板：`，
  正常会看到 `seewo: <课件名> page N/M (Display)`；失败会写明是「未找到 MCP 服务 / 没有打开课件 / 没有提供跳页接口 / 跳页失败」。
- 希沃跳页只能作用在已经打开的课件上（MCP 不能替用户启动云课件）；没打开时卡片会提示先在希沃里打开。
