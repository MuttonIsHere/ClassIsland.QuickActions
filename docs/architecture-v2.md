# 四模块架构评估与排期（v0.2 起）

> 结论先放前面：四个模块都能做，但**风险不对称**。模块一、二在现有工程里是"加代码"，
> 模块三要动目标框架，模块四要跟 Office/WPS 的 COM 打交道（最容易出玄学问题）。
> 建议顺序：一 → 二 → 三 → 四，每块独立可关。

---

## 模块一：基础系统控制（已完成，v0.2.0）

| 能力 | 实现路线 | 风险 |
|---|---|---|
| 一键静音 | Core Audio `IMMDeviceEnumerator` → `IAudioEndpointVolume.SetMute/GetMute`，每次操作重新取接口（防设备热插拔后死引用） | 低。已实测读→静音→回读→还原四步一致 |
| 防呆锁屏 | 全屏置顶遮罩窗口 + `WH_KEYBOARD_LL` 吞键 + `Ctrl+Alt+L` / 口令解锁 + 自动解锁超时 | 中。见下 |
| 清理内存 | `GC.Collect(2, Forced)` ×2 + `EmptyWorkingSet(当前进程)` | 低。只动自己（也就是 ClassIsland 宿主进程） |

**锁屏的四条边界，必须让使用者知道：**

1. `Ctrl+Alt+Del` 是 SAS，用户态拦不住，按下后任务管理器可能盖住遮罩 —— 这是 Windows 设计，不是缺陷；
2. 所以加了**自动解锁超时**（默认 30 分钟）当安全网；
3. 键盘钩子装不上时**直接放弃锁屏**，宁可没锁也不能锁死；
4. 遮罩关闭时无条件卸钩子（`OnClosed` 兜底），异常路径也不漏。

**待真机确认**：触摸屏上"滑动解锁"没有做（本期只有快捷键与口令），一体机上是否需要手势解锁，等你试过再定。

---

## 模块二：白板 / 画笔（下一步）

**形态**：第二个全屏窗口，与侧边栏并列，互不依赖。

| 子问题 | 方案 | 难点 |
|---|---|---|
| 穿透 / 拦截切换 | 关闭时 `WS_EX_TRANSPARENT｜WS_EX_LAYERED` 让点击穿到 PPT；开启画笔时去掉 `WS_EX_TRANSPARENT` | 运行时改扩展样式（`SetWindowLongPtr`）后要 `SetWindowPos(SWP_FRAMECHANGED)` 才生效 |
| 笔锋 | 采样点带时间戳 → 速度 `v = Δs/Δt` → 目标宽度 `w = clamp(k/v, wMin, wMax)`，再对 `w` 做一阶低通防抖；相邻点之间用**变宽度四边形带**（不是等宽 Polyline），两端加圆头 | Avalonia 没有现成的变宽度笔刷，要自己拼 `StreamGeometry` 或按段画多边形 |
| 橡皮擦 | 单击 = 命中点所在笔画删除；双击 = 进入"滑动清除"，指针轨迹扫过的笔画批量删 | 命中测试用"点到线段距离 < (笔画宽度/2 + 橡皮半径)"，对每笔的包围盒先粗筛 |
| 性能 | 单笔画一个 `Control`，`OnRender` 里一次性画完；只在 pointer move 时 `InvalidateVisual()`；空闲不重绘 | 大量笔画时要分层缓存（已完成笔画 → `RenderTargetBitmap` 静帧） |

**工期估计**：2–3 个工作日（含触摸手感调参）。**风险**：中等，主要在输入穿透切换与触摸事件。

---

## 模块三：媒体控制（SMTC）

**关键约束**：`GlobalSystemMediaTransportControlsSessionManager` 是 **WinRT API**，
当前插件是 `net8.0`（无 Windows SDK 投影），直接引用会拿不到类型。

三条路线：

| 路线 | 说明 | 评价 |
|---|---|---|
| A. 改 TFM 为 `net8.0-windows10.0.19041.0` | 直接 `using Windows.Media.Control` | 最干净；但会动到整个工程（也顺带解决 `CA1416` 类警告）。宿主是 Windows，风险可控 |
| B. 单独建一个 `net8.0-windows10.0.19041.0` 子程序集，反射加载 | 插件主体保持 net8.0 | 多一个 DLL，打包与 ALC 加载要额外验证 |
| C. 走 MediaIsland 的 IPC | 你维护的 MediaIsland 若暴露了状态通道可直接用 | 依赖外部插件，别人没装就不可用，只适合做增强而非主路径 |

**建议 A**：一次改到位，模块四的 COM 也能少踩一点坑。

**注意点**：
- 会话切换要订阅 `MediaPropertiesChanged` / `PlaybackInfoChanged`，而不是轮询（满足"禁止空转"）；
- 专辑封面是 `IRandomAccessStreamReference`，要读流再解码成 `Bitmap`，**必须异步 + 缓存**，否则切歌时 UI 会卡；
- 外部播放器切歌 → 事件驱动刷新，不做定时器。

**工期估计**：2–3 个工作日。**风险**：中（WinRT 异步封送 + TFM 变更回归）。

---

## 模块四：课件续页（融合 ClassSlideSync）

已经读过 ClassSlideSync 的 `Core/PptBridge.cs`，它的核心结论可以直接复用：

| 环节 | 做法 |
|---|---|
| 发现实例 | 遍历 **ROT**（`GetRunningObjectTable` → `EnumRunning` → `GetDisplayName` 匹配 `PowerPoint.Application` / `Kwpp.Application` / `WPP.Application`），失败退回 `GetActiveObject`；再按"有没有打开真实文件 / 有没有放映窗口"打分择优 |
| 读页码 | `SlideShowWindows.Count > 0` 判定在放映；`View.CurrentShowPosition` 读页码，失败依次退 `View.Slide.SlideIndex` → `Presentation.SlideShowWindow.View.CurrentShowPosition`；总页数 `Presentation.Slides.Count` |
| 跳页 | `view.GotoSlide(n, -1)`；**不要设 `StartingSlide`**（设了 `Run()` 就起不来）；没放映时先 `SlideShowSettings.Run()`，等放映窗口出现再 `GotoSlide` |
| 台账 | 每份课件一条记录：路径 + 内容指纹 + 页码 + 时间；原子写；过期清理 |

**必须提前避开的坑**（都是从它的 changelog 里抄来的血泪）：

1. `IMoniker` / `IRunningObjectTable` 的 vtable 槽位**必须**照 `objidl.idl` 排，`Hash` 不在末尾；
2. `object` 形参会被按 VARIANT 封送，跨 net10 直接 fastfail —— 一律用强类型接口参数；
3. `ReleaseComObject`（减一）而不是 `FinalReleaseComObject`，ROT 里两个 moniker 可能指向同一实例；
4. `OpenDeck` 必须 `WithWindow = -1`，否则无窗口打开的文稿不进 `Presentations` 集合；
5. "等对象模型就绪"的判据不能写 `Count >= 0`（恒真），要判 `Count 能否读出来`；
6. 末页再按"下一页"，PowerPoint 会返回 `SlideCount + 1`，三处都要夹紧；
7. 管理员权限的 ClassIsland 读不到普通权限 Office 的 COM（跨完整性级别），要如实提示而不是假装在识别。

**希沃白板**：ClassSlideSync 走的是本机 MCP 桥，属于"能接就接"的增强项；本期先做 PowerPoint / WPS，希沃留到四个模块跑通之后。

**工期估计**：4–5 个工作日。**风险**：高（COM 生命周期、权限分裂、WPS 死引用）。

---

## 排期

| 顺序 | 模块 | 状态 | 依赖 |
|---|---|---|---|
| 1 | 系统控制 | **已完成（v0.2.0）** | — |
| 2 | 白板画笔 | 待开工 | — |
| 3 | 媒体控制 | 待开工 | 需要先改 TFM（会连带回归前两个模块） |
| 4 | 课件续页 | 待开工 | — |

每个模块单独可关（设置页 →「启用的模块」），关掉后连监听一起停，
侧边栏也不会显示对应按钮 —— 这条在模块一已经是这么实现的。

## 关于"禁止后台空转"

- 静音状态：**只在面板展开时**每 1.5s 问一次 Core Audio，收起立即停表；
- 媒体：事件驱动（SMTC 的 `PlaybackInfoChanged`），不轮询；
- 课件：先用**窗口类名扫描**（`EnumWindows`，微秒级、不碰 COM）判断"有没有演示软件在跑"，
  只有存在时才去问 COM 页码，且 250ms 一次的引擎循环在无课件时自动降频。

这三条会在实现时写进代码注释，避免以后被人"优化"成常驻轮询。
