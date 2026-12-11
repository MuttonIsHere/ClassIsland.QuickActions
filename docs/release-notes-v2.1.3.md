# QuickActions v2.1.3 —— WPS 真机跑通了（含 4 处实测修复）

> v2.1.2 是「照作者的代码抄」，v2.1.3 是**在装了 WPS 12.1.0.29690 的机器上真跑过**的版本。
> 本机没有 PowerPoint，所以 PowerPoint 部分仍是按作者源码对齐、未实机验证。

## 一、真机实测结果（WPS 12.1.0.29690，D:\WPS Office）

用的是一份 15 页的真实课件，完整走了老师的两条路径：

```
3) 屏幕上的演示软件：Wps（WPS 演示 进程=wpp）
4) COM 读取：欧洲VAT汇总.pptx 第 3/15 页 放映中=True 套件=WPS 演示
5) 续播不存在的课件：ok=False 提示=「课件没有打开（当前放映的是另一份课件）」

LIVE-2 快照：欧洲VAT汇总.pptx 第 3/15 页 放映=True
          路线=SlideShowWindows.Item(1).View / View.CurrentShowPosition
LIVE-2b 结束放映：ok=True
LIVE-2c 结束放映后快照：欧洲VAT汇总.pptx 第 1/15 页 放映=False 套件=WPS 演示
LIVE-3 续播到第 3 页：ok=True
LIVE-4 续播后快照：第 3/15 页 放映=True → PASS
```

也就是说：**「课件开着但没放映 → 点继续 → 自动 Run 并跳到第 3 页」这条真实路径已经在 WPS 上跑通**。

## 二、实测抓到并修掉的 4 个 Bug

| # | 现象 | 根因 | 修法 |
|---|---|---|---|
| 1 | 放映态下页码分母变 **0**、文件名为空（`第 5/0 页`） | WPS 放映时 `View.Presentation` 拿不到（拿到的对象读 `Slides` 为 0） | 回退到 `Application.ActivePresentation` 取 `Slides.Count` 与 `FullName` |
| 2 | 「续播不存在的课件」返回**成功** | `FindPresentation` 找不到时无脑回退 `ActivePresentation`，于是把当前打开的别份课件给放了 | 只有路径/文件名确实对得上才回退，否则报「课件没有打开」 |
| 3 | 放映 A 时点「继续 B」会直接跳到 B 的页码 | 只要检测到放映就直接 `GotoSlide`，没核对是不是同一份课件 | 新增 `IsShowingSameDeck()`：路径/文件名对不上就不跳，明确提示「当前放映的是另一份课件」 |
| 4 | 界面把 WPS 显示成 **PowerPoint** | WPS 同时注册了 `PowerPoint.Application`，`Name` 也谎报 | 读自动化服务器 `Path`，路径含 `wps` 就判为 WPS 演示 |
| 5（附带） | 编辑态（未放映）识别不到 WPS 窗口 | WPS 12.1 的 Qt 窗口类名是 `Qt5QWindowIcon`，实际还有带版本号的变体 | 类名匹配放宽为 `qwindowicon`，仍要求进程是 wps/wpp 且标题像课件 |

另外给自检加了 `TryExitShow()`（结束放映）与 `--slide-exit` 命令，验证「未放映 → Run → GotoSlide」这条链路必须用到。

## 三、日志（现在能直接定位问题）

- 抓不到窗口：`课件诊断：未找到 PowerPoint / WPS 窗口（…）`
- 每次成功：`ProgID / route / how / page / SlideShowWindows 数量`
- 每个 COM 成员失败只记一次：`<成员> 失败（HRESULT 0x…）`
- 套件纠偏：`ProgID=PowerPoint.Application 但可执行文件是 …\wps.exe → 判定为 WPS 演示`

## 四、仍未验证 / 仍不支持

- **PowerPoint 未实机验证**（本机没装 Office）：路径、参数、时序与作者源码一致，代码分支与 WPS 共用。
- **希沃白板**仍无公开页码接口，只识别窗口并如实提示（已在作者 Issue 下追问替代通道）。
- 农历 / 多实例（同时开两份 PPT）不在本版范围。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.1.3/ClassIsland.QuickActions.cipx
```
