# ClassIsland.QuickActions

> 教室大屏的「全能控制中枢」——一条 **10px** 的屏幕边缘把手，点开就是一个**不抢焦点、随时待命**的控制中心。

为 [ClassIsland](https://github.com/ClassIsland/ClassIsland)（桌面课程表）打造的侧边栏插件。老师上课时，PPT / 课件在前台放映，侧边栏安静地贴在屏幕边缘，需要时随手一点，静音、锁屏、批注、切歌、续播课件，全在一处。

**核心承诺**：它永远不抢你的焦点，也永远不把你的电脑锁死。

---

## 功能总览（四大模块）

| 模块 | 能力 | 亮点 |
|---|---|---|
| ① 系统控制 | 一键静音 · 防呆锁屏 · 清理内存 | 静音带「音量守卫」，解除静音绝不炸到 100% |
| ② 白板批注 | 笔锋画笔 · 荧光笔/粉笔 · 三档粗细 · 撤销重做 · 几何图形 · 拖动橡皮 | 速度→线宽的真实笔锋，橡皮按住拖动擦除（20px 圆），**退出画笔即彻底隐藏，绝无幽灵画布** |
| ③ 媒体控制 | 上一首 / 播放暂停 / 下一首 · 歌名歌手实时同步 | SMTC 事件驱动零轮询；**收起时把手旁竖排显示歌名** |
| ④ 课件续页 | 自动记录每份课件讲到的页码 · 一键从上次那页续播 | `GetActiveObject` 晚绑定，不引 PIA、不挑 Office 位数 |

**教学神器（v1.1）**：聚光灯（全屏遮罩 + 羽化高亮圆）· 快捷倒计时（5/10/15 分钟）· 一键截屏（保存 + 剪贴板）。

每个模块都有独立开关（设置页可整体关掉），关掉后对应的按钮消失、常驻监听同步停止——**禁止后台空转**。

收起态也不瞎：把手底部一个 6px 状态点（静音=红 / 播放中=蓝 / 暂停=灰），正在放歌时把手旁会**竖排显示歌名**（最多 7 字 + 省略号）。

---

## 效果预览

**完整控制面板**（课件卡片 · 媒体卡片 · 四个功能按钮）：

![完整控制面板](artifacts/13-module4-ui.png)

**收起态歌名条**（正在播放时，把手旁竖排歌名）：

![收起态歌名条](artifacts/14-handle-marquee.png)

**笔锋自检图**（慢写粗、快写细、加速渐细、三档粗细、点擦命中）：

![笔锋自检](artifacts/07-ink-selftest.png)

**防呆锁屏遮罩**（四路解锁 + 强制倒计时）：

![防呆锁屏](artifacts/06-lock-overlay.png)

---

## 安装

1. 到 [Releases](https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases) 下载最新的 `.cipx`；
2. 在 ClassIsland 的「插件」页导入，或直接把 `.cipx` 解压进 `ClassIsland/Plugins/ClassIsland.QuickActions/`；
3. **务必整目录替换**——包里带 `Microsoft.Windows.SDK.NET.dll` / `WinRT.Runtime.dll`（SMTC 需要），只覆盖主 DLL 会加载失败。

> 从 v0.4.0 起包体从 ~130 KB 涨到 ~6.5 MB，这是因为 WinRT 投影程序集必须随包走，不是打包坏了。

---

## 构建与测试

```bash
# 编译插件
dotnet build src/ClassIsland.QuickActions -c Release

# 打 cipx（产物在 src/ClassIsland.QuickActions/cipx/）
dotnet build src/ClassIsland.QuickActions -c Release -p:CreateCipx=true

# 不装宿主也能跑起来看效果（Harness 复用同一份窗口代码）
dotnet run --project tests/QuickActions.Harness -- --expanded

# 纯函数断言（几何 / 缓动 / 和弦解析 / 修饰键记账 / 笔锋，73 项）
dotnet run --project tools/GeometryTests
```

**为什么有 Harness**：插件只有在 ClassIsland 里才能跑，但开发期不可能每改一行就重启宿主。Harness 直接 `ProjectReference` 插件工程、复用**同一份** `SidebarWindow`，所以「截图好看但插件里跑不起来」这种事不会发生。

---

## 工程结构

```
QuickActions/
├─ ClassIsland.QuickActions.sln
├─ src/ClassIsland.QuickActions/            ← 插件本体（打包成 cipx）
│   ├─ QuickActionsPlugin.cs                插件入口 [PluginEntrance]
│   ├─ Services/                            门面层：系统控制 / 白板 / 媒体 / 侧边栏宿主
│   ├─ UI/                                  侧边栏、锁屏遮罩、白板画布、几何换算、缓动曲线
│   ├─ Platform/                            P/Invoke：窗口样式 / Core Audio / 鼠标键盘钩子
│   ├─ Slides/                              模块四：台账 / 演示软件探测 / COM 桥 / 监听
│   ├─ Ink/                                 模块二：笔锋宽度 / 笔迹几何
│   └─ Settings/                            配置模型 + 原子写 + 设置页
├─ tests/QuickActions.Harness/              独立 Avalonia 程序（开发 + 自检）
├─ tools/ScreenShot/                        Win32 抓屏 + 手写 PNG 编码（截图取证）
├─ tools/GeometryTests/                     零依赖纯函数断言（73 项）
└─ tools/ApiDump/                           反射 dump 宿主 API（写代码前核对签名）
```

---

## 关键设计

### 几何：用一个固定尺寸的窗口伪装成抽屉

| 状态 | 窗口宽 | 面板 |
|---|---|---|
| 收起 | 把手宽 10（正在放歌时 32） | `TranslateTransform.X = ∓(面板宽+26)`，推到窗外 |
| 展开 | 面板宽 264 + 投影余量 26 | `TranslateTransform.X = 0` |

窗口宽度只在**动画首尾各改一次**（那一刻内容在窗外，肉眼无感），滑动全程只改 `TranslateTransform.X`——纯合成层变换，不触发每帧重布局。

**没选的两条路**（都验证过会翻车）：窗口宽度动画会撕裂发白；窗口位置动画会被任务栏/DWM 抖动甚至拉回。换算逻辑全在 `UI/SidebarGeometry.cs`（纯函数），DPI 物理像素 vs DIP 的边界被 73 条断言钉死。

### 动画：欠阻尼弹簧，按「动画进度」标定

```
x(t) = 1 - e^(-αt)·[cos(ωd·t) + (α/ωd)·sin(ωd·t)]    α = 5.94, ωd = 5.24
```

峰值落在进度 60%、超调 2.8%，端点归一化——整段行程铺满，而不是「前 160ms 走完、剩下 300ms 干等」。

### 不抢焦点：三道保险

1. `ShowActivated=False` + `Topmost=True`（XAML）
2. **`WS_EX_NOACTIVATE`**（拿 HWND 后改 ex-style）——这才是关键：`ShowActivated` 只管 Show() 那一下，点按钮时窗口照样会被激活。加了它，点击只送指针消息、不产生激活。
3. `WS_EX_TOOLWINDOW`——不进 Alt+Tab。

### 白板进出画笔（模块二）

画笔模式：画布窗口显示，`AddHandler(handledEventsToo: true)` 挂在**画布自身**上强制接管指针；工具栏/调色板是画布的兄弟控件，点击不会进画布事件链。退出画笔（点按钮 / 双 Esc / 侧边栏切换）走 `try-finally`，`finally` 中**直接 `Hide()` 画布**并清空笔画，另有**秒级守卫**兜底——绝不依赖 `WS_EX_TRANSPARENT`（它只影响绘制顺序、拦不住鼠标，正是「幽灵画布」的元凶）。

### 性能红线

- 媒体：SMTC **事件驱动**，零轮询；
- 课件：每 2 秒只扫一次窗口类名（微秒级），确认有 PowerPoint 才碰 COM；
- 白板：笔迹按 64 点分块缓存几何，落笔只重建尾块，整帧重绘实测 0.83 ms/帧。

---

## 踩坑实录（教科书级）

这三个 Bug 都真实发生、都逼得用户「重启电脑」，都值得被写下来防止重演。

### 坑一：锁屏死锁 —— 全局钩子吞掉的键，绝不能用 GetAsyncKeyState 反查

**现象**：点了「防呆锁屏」，`Ctrl+Alt+L` 解不开，键盘毫无反应，只能强制重启。

**根因**：解锁判定用 `GetAsyncKeyState(VK_CONTROL)` 读修饰键是否按住；但同一个 `WH_KEYBOARD_LL` 钩子把 `Ctrl`/`Alt` 的 keydown **吞掉了**（`return 1`），系统的异步键状态因此不再更新，`GetAsyncKeyState` 永远返回 0 → 组合键永不匹配 → 所有键继续被吞。

**修复**：
- 钩子内部**自己记账**修饰键（`ModifierTracker`，左右两侧 down/up 各自记），彻底不用 `GetAsyncKeyState`；
- 补齐四路解锁：快捷键（默认 `Ctrl+Shift+Alt+U`）／口令／滑动解锁／右下角连点 5 下；
- **120 秒强制自动解锁**：UI 倒计时 + 独立后台看门狗（不依赖 UI 线程，到点先卸钩子再关窗）；
- 判定连续抛异常 5 次即自动解锁（判定不可信时不能继续拦）。

**教训**：低层键盘钩子吞掉的键，系统级键状态查询必然失效——要么别吞修饰键，要么自己维护状态。

### 坑二：音量爆炸 —— 别用 SetMute，直接发系统静音键

**现象**：点一下解除静音，音量被驱动拨到 100%，炸耳朵。

**根因**：用 CoreAudio 的 `SetMute` 直接改设备，某些驱动把「解除静音」实现成恢复到硬件默认音量（常是 100%）。即便做过「快照-比对-恢复」，不同驱动行为不一，实机仍会炸。

**修复（v1.1.1 彻底换路）**：**不再碰 CoreAudio 的任何写接口**。一键静音 = `keybd_event` 发 `VK_VOLUME_MUTE`，切换完全交给系统——和手按键盘静音键等价，音量天然不会动。读状态仍用 `GetMute`（只读），不再有任何缓存/本地记账。

**教训**：改音量的底层 API 跨驱动副作用不可控时，与其硬扛，不如退到「模拟用户按键」——系统自己维护的音频策略最可靠。

### 坑三：光标吞噬 —— 两个 Topmost 窗口抢 z-order，等于把逃生门焊死

**现象**：画笔模式把鼠标卡死，点不到任何东西，只能重启。

**根因**（结构性）：画布是全屏置顶窗口，工具栏是**另一个** Topmost 窗口，谁在上层取决于显示顺序和 `SetWindowPos` 时机。工具栏一旦被画布压住（或算出 0 尺寸没显示），屏幕上就没有任何可点的退出通道，而当时**连 Esc 后门都没做**。

**修复**：
- 工具栏**并入画布窗口**（同一 Grid 的兄弟控件），跨窗口 z-order 竞争从根上消失；
- 双 Esc（全局观察钩子，不依赖窗口焦点）+ 右下角常驻红叉两道物理后门；
- 退出画笔**即隐藏画布并清空笔画**（v1.1.0-beta.2 起：早前「保留批注 + 穿透」方案因 `WS_EX_TRANSPARENT` 拦不住鼠标而废弃，改为退出即隐藏 + 秒级守卫）。

**教训**：一个「接管全部输入」的界面，逃生通道必须是**不经过同一套输入路径**的物理后门，否则一次层级事故就是一次死锁。

### 其它值得记住的坑（简表）

| 坑 | 一句话教训 |
|---|---|
| 窗口尺寸被 XAML 顶回去 | `Window.Width/Height` 是布局属性，会顶掉 `ClientSize`，两者必须一起设 |
| DPI 混算 | 工作区/`Position` 是物理像素，`Width/ClientSize` 是 DIP，必须乘 `RenderScaling` |
| 缓动曲线时间尺度错位 | 弹簧参数作用在 0..1 进度上，进度 33% 就收敛 = 后 2/3 干等 |
| `RenderTargetBitmap` 尺寸 | 像素尺寸要和被渲染视觉的 **DIP** 一致，否则内容只占左上角 |
| `System.Text.Json` 传递依赖 | 宿主自带 9.0.2（插件 `ExcludeAssets=runtime`），Harness 独立进程必须自己引包 |
| WinRT 投影打包 | 升 TFM 后 `Microsoft.Windows.SDK.NET.dll`(24.8MB) 随包，包体 130KB→6.5MB |

---

## 已知限制

- **希沃白板 / WPS 演示只识别、不续页**：希沃没有公开页码接口；WPS 的 COM 放映接口（`SlideShowWindows` / `CurrentShowPosition`）不完整，参考实现 ClassSlideSync 在 WPS 上同样读不到页数。两者都明确提示「暂不支持页码续播」，绝不误报「第 1 页」。
- **多显示器**：目前停靠在窗口所在屏幕，没有「指定屏幕」配置项。
- **橡皮是整条删除**，不是像素级擦除；批注不持久化（ClassIsland 重启即丢）。
- 改过内容的同一份课件不识别页偏移（没有内容指纹比对）。
- 同时装其它也用 WinRT 的插件，理论上有同名程序集版本冲突风险。
- `Ctrl+Alt+Del` 拦不住（Windows SAS，用户态无法拦截）——锁屏有 120 秒兜底兜着。

---

## 版本历史

| 版本 | 里程碑 |
|---|---|
| `v0.1.0-beta.1` | 第一阶段：侧边栏形态 / 动画 / 停靠 / 不抢焦点 |
| `v0.2.0-beta.1` | 模块一：系统控制三件套 |
| `v0.2.1` | 紧急补丁：锁屏死锁 + 静音设备解析 |
| `v0.3.0-beta.1` | 模块二：笔锋白板 |
| `v0.3.1` | 紧急补丁：画笔卡死（单窗口 + 双 Esc + 红叉） |
| `v0.4.0` | 模块三：媒体控制 + 静音音量守卫（正式版） |
| `v0.5.0-beta.1` | 模块四：课件续页 |
| `v1.0.0` | 四模块合一的正式版（收起态歌名条 + WPS 明确降级） |
| `v1.1.0-beta.1` | 教学神器三件套（聚光灯 / 倒计时 / 一键截屏）+ 赛博控制台新图标 |
| `v1.1.0-beta.2` | 白板三连修复：幽灵画布（退出即隐藏 + 秒级守卫）/ 颜色吞噬 / 透明区落笔失灵 |
| `v1.1.1-beta.1` | 静音改系统虚拟按键（音量绝不炸）+ 橡皮擦 20px 拖动擦除 + 荧光笔不透明度修复 + 工具栏下移 |
| `v1.2.0-beta.1` | 七项重构 + 媒体卡精装修（专辑封面 / 跑马灯 / 触摸拖拽进度 / 音量± / 循环）+ 滑动清除修复（双击后立即可划擦） |
| `v1.2.1` | 媒体卡抢救：删音量键腾空间（封面 56 / 进度条 16）+ 修拖拽回弹（标志保持到 Seek 完成）+ 歌词按钮置顶 MediaIsland |
| `v1.2.2` | 砍掉单曲循环按钮（控制行只剩 ⏮⏸⏭）+ 歌词置顶修正（「实时歌词」是 ClassIsland 主窗口组件，找不到窗口就置顶主窗口） |
