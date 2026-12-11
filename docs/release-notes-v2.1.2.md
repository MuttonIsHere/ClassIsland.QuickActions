# QuickActions v2.1.2 —— 课件续页按作者标准答案重做

> 上一版被骂得不冤：WPS 识别与 COM 取页码全凭我猜。这一版是照着 ClassSlideSync 作者在 Issue #4 的回复 + 他的 `Core/PptBridge.cs` 源码重写的。

## 一、抄到的标准答案（作者 Issue #4 回复 + 源码）

1. **身份识别只认 ProgID**：`PowerPoint.Application` / `Kwpp.Application` / `WPP.Application`。
   WPS 的 `Application.Name` 会**谎报**成 `Microsoft PowerPoint`、`Version` 返回 `12.0`，按名字判断必翻车。
2. **WPS 的 `Run()` 返回空对象**：窗口式放映里 `SlideShowSettings.Run()` 正常返回但对象为空，
   约 **100ms 后**才能从 `Presentation.SlideShowWindow` 拿到放映窗口，
   此时 `Application.SlideShowWindows.Count` 才变成 1。
3. **`SlideShowWindows.Item(1).View` 经 IDispatch 可能返回 null**：必须按三条路线依次退
   （Item(1).View → Item(1).Presentation.SlideShowWindow.View → ActivePresentation.SlideShowWindow.View），
   并把**成功的路线**写进日志。
4. **`GotoSlide(Index, ResetSlide)` 是两参数**：`ResetSlide=0` 保留目标页动画进度（推荐），`-1` 重播。
5. **绝不能设 `StartingSlide`**：作者三次实测，设了之后 `Run()` 再也起不来（`SlideShowWindows.Count` 恒为 0）。
   正确顺序：等 `Slides.Count>0` → `Run()` → 等 `SlideShowWindows.Count>0`（最多 9 秒）→ `GotoSlide`。
6. **放映窗口引用要留住**：`Run()` 返回的窗口对象一被释放，放映可能自己结束。
7. **窗口类名才是 WPS 的真判据**：PowerPoint 主窗口 `PPTFrameClass`、WPS 主窗口 `PP12FrameClass`、
   放映窗口 `screenClass`；而且 WPS 12.1 的文档窗口挂在 **wps.exe** 上，`wpp.exe` 只是后台引擎，
   它的顶层窗口一个都不可见。`wpscloudsvr.exe` / `wpsoffice.exe` 这些常驻进程**绝不能**当成「在演示」。

## 二、这一版改了什么

| 模块 | 改动 |
|---|---|
| `SuiteDetector` | 类名优先（`PPTFrameClass` / `PP12FrameClass` / `screenClass` / `EasiNote*`），进程名只认 `POWERPNT` / `wpp` 兜底；Qt 版 WPS 用「类名 + 进程 + 标题含 .ppt / WPS」三重判据；排除全部 WPS 常驻进程 |
| `SlideBridge.TrySnapshot` | 三条路线拿放映视图 + 三条通道读页码（`CurrentShowPosition` → `Slide.SlideIndex` → `Presentation.SlideShowWindow.View.CurrentShowPosition`），全程记录 route/how |
| 页码夹紧 | 末页再按「下一页」返回 `SlideCount+1` → 一律夹到 `SlideCount`（上游 Issue #2 的同款修复） |
| `SlideBridge.TryResume` | 已在放映 → 立刻 `GotoSlide(page, 0)`；未放映 → 等 Slides 就绪（10 秒）→ `Run()` → 等窗口（9 秒 / 2 次尝试）→ `GotoSlide`；成功后留住窗口引用并 `Activate` |
| 日志 | 抓不到进程：`未找到 PowerPoint / WPS 窗口`；COM 失败：`<成员> 失败（HRESULT 0x…）`（每个成员只记一次）；每次成功也记 `ProgID / route / how / page` |

## 三、上课弹出与倒计时（沿用并补齐）

- 触发：上课中 + 演示窗口在屏 + 该课件有「上次停在第 X 页」记录；
- 面板收起 → 自动滑出并显示提示卡；已经展开 → 只显示卡片；
- **上课提示卡也纳入倒计时**（以前那张卡会一直挂着），N 秒无操作自动收回；
- N 秒可在设置页调（5–30，默认 10）；
- 点「继续放映」→ 调上面的 COM 跳转；点面板任意处 / 手动收起 / 进画笔 → 倒计时立即作废。

## 四、自检

```
1) 台账写入后重读：按路径找到 lastPage=7 total=24；按文件名兜底找到 lastPage=7 → OK
2) 页码夹紧：写入 999/24 → 读回 24（期望 24）
3) 屏幕上的演示软件：None
4) COM 读取：返回 null，原因=「未找到 PowerPoint / WPS 演示窗口（GetActiveObject 拿不到实例）」
5) 续播不存在的课件：ok=False 提示=「演示软件没有在运行（GetActiveObject 拿不到实例）」
6) 坏台账恢复：留档文件 1 个
RESULT: 台账 / 夹紧 / 降级 全部符合预期
```

Release 编译 **0 警告 0 错误**。

## 五、必须如实说明

- 本机**没有装 Office / WPS**（`POWERPNT.EXE`、WPS 目录都不存在），所以「真机读到页码」这一段我**没法在这里验证**。
  已按作者源码照抄了路径、参数与等待时序；如果仍然读不到，日志里现在有 `ProgID / route / how / HRESULT` 四项，
  把「课件诊断」那几行发我，能直接定位是"没拿到实例"、"没拿到视图"还是"页码通道返回 0"。
- 希沃白板仍无公开页码接口（现在会明确显示进程名，不会误报「无课件」）。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.1.2/ClassIsland.QuickActions.cipx
```
