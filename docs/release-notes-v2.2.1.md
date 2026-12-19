# v2.2.1 — 进度条真能拖、播放模式回归、图标对齐、启动 QQ 音乐修复

> 发布于 2026-12-19。目标：把「进度条拖不动 / 播放模式被砍掉 / 图标偏移 / 快捷中心打不开 QQ 音乐」四件事一次做实。

## 1. 进度条：QQ 音乐走原生滑块（SMTC 是假成功）

真机实测 QQ 音乐 22.81：

| 接口 | 返回 | 实际 |
|---|---|---|
| `TryChangePlaybackPositionAsync` | `true` | 进度条**不动**（目标 93.5s，4 秒后读回 4.8s） |
| `TryChangeShuffleActiveAsync(true)` | `true` | 读回 `IsShuffleActive=false`，随机播放被吞 |
| `TryChangeAutoRepeatModeAsync` | `true` | 列表/单曲/关闭**真生效** |

所以本版对 QQ 音乐改走原生控件（思路同 Melos，精简移植）：

- 用 WPF `System.Windows.Automation` 在主窗口里找到底部「已播时钟 | 轨道 Pane | 总时长」三件套，
  按比例向窗口发 `WM_MOUSEMOVE` / `WM_LBUTTONDOWN` / `WM_LBUTTONUP`（QQ 的 TXGui 滑块接受消息，不需要抢焦点）；
- 点完读 QQ 原生时钟（`00:11`）确认，**没跳就再补点一次**；
- 比例按 QQ 自己显示的总时长换算 —— 本地文件 SMTC 时长是 0 也能拖；
- 其它播放器仍然走 SMTC。

实测：`00:11 → 目标 01:52（60%）`，原生时钟读回 `01:52`；集成路径 `SeekAsync` 返回 true。

**拖完不回弹**：提交后先按「目标 + 期间走过的时间」投影显示，SMTC 时间轴追上（±1.5s）或最多 8 秒后交还真实值。
QQ 音乐的 SMTC 时间轴会滞后好几秒，旧版拖完立刻弹回原位就是这么来的。

## 2. 播放模式：顺序 / 列表 / 单曲 / 随机 全部回来

控制行新增**播放模式胶囊**（顺序 → 列表 → 单曲 → 随机 → 顺序），非「顺序」时用封面主色高亮，悬停有完整名称。

- 普通播放器：`TryChangeAutoRepeatModeAsync` + `TryChangeShuffleActiveAsync` 组合；播放器不接随机开关就跳过随机那一档；
- **QQ 音乐**：点右下模式按钮弹出原生菜单 → 用 `WindowFromPoint` 找到菜单弹窗（独立 HWND）→ 点目标项；
  判定用「菜单弹窗是否关闭」，比整树再查一次 UIA 快得多，实际模式由后台回读兜底校正。
  `/playmode` 命令行在 22.81 上实测无效，本版不依赖它。

实测（QQ 音乐 22.81）：`顺序 → 列表 → 单曲 → 随机 → 顺序` 四档全部切换成功并读回一致。

## 3. 图标偏移

- 四个分组标题的 emoji（🎵📊✏️⚙️）换成**矢量图标**，不再随系统 emoji 字体上下飘；
- 折叠箭头由字符 `▾/▸` 换成 `Path`，左右上下都按几何中心对齐；
- 主播放键三角图标光学居中由右偏 2px 改为 1px；
- 进度条滑块按自身宽度居中（原来固定减 5px，滑块一大就偏）；
- 进度条加高到 18px、拖拽时轨道描边加亮 + 滑块放大，给「已抓住」的反馈。

## 4. 快捷中心打不开 QQ 音乐（真因）

旧代码只查 `C:\Program Files (x86)\Tencent\QQMusic\...` 这类默认路径，找不到就退回 `qqmusic://` 协议，
而本机 QQ 音乐装在 `D:\QQMusic\QQMusic.exe` 且**没有注册 qqmusic:// 协议**，所以点了没反应。

现在按顺序解析：注册表 `App Paths` → 卸载表（QQ 音乐只登记这里：`InstallLocation=D:\QQMusic` / `DisplayIcon`）
→ 各固定盘常见目录（不再只猜 C 盘）→ 开始菜单快捷方式（`.lnk` 也能直接拉起）→ 协议（仅在已注册时）。
网易云同样受益（它走 `App Paths` → `D:\CloudMusic\cloudmusic.exe`）。

实测：QQ 音乐 316ms 拉起进程，网易云 320ms 拉起进程。

## 5. 顺手修：v2.2.0 的新字体其实没接上

`ResolveFontFamily` 仍在指向已删除的 HarmonyOS 字体，界面实际回退成了微软雅黑。
本版改为 `avares://…/Assets/Fonts/Inter#Inter, avares://…/Assets/Fonts/Noto#Noto Sans SC, …`，
自检用 `FontManager.TryGetGlyphTypeface` 确认实际字形族是 **Inter**（中文由 Noto Sans SC 承接）。

## 自检（全部通过）

| 项 | 结果 |
|---|---|
| Release 编译 | 0 警告 0 错误 |
| 联动热更新（注入 JSON） | 改生日 664ms / 改调课 665ms → ALL_PASS |
| 联动真实目录 | 读回 `周建羽 · 2026-12-20 · 1 天` |
| 课件续页 PowerPoint 真机 | 1/19 → 续播 3/19 → 放映中跳 5/19 → 结束放映 1/19，全 PASS |
| 课件续页无 Office | 优雅降级 + 中文原因 |
| QQ 音乐播放模式 | 顺序/列表/单曲/随机 四档切换并读回一致 |
| QQ 音乐原生拖拽 | 00:11 → 01:52，原生时钟确认 |
| 启动器 | QQ 音乐 PASS、网易云 PASS |
| 白板 | 局部擦除 6→7 条、回折无白洞、1.12ms/帧 |
| 字体 | 实际字形族 Inter |

## 工程变化 / 已知限制

- 插件工程与 Harness 加了 `<UseWPF>true</UseWPF>`：只用 `System.Windows.Automation`，
  宿主 ClassIsland 是 WindowsDesktop 自包含（自带 `UIAutomationClient/WindowsBase`），包体不会变大；
- UIA 整树查询约 1 秒，只在会话附着或窗口尺寸变化时做；模式点击走「菜单关闭」判定，约 0.5 秒；
- QQ 音乐主窗口必须存在（最小化到托盘时窗口仍在，仍可拖拽/切模式）；窗口被彻底关闭时退回 SMTC。
