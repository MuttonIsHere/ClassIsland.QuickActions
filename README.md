# ClassIsland.QuickActions · 快捷操作控制中心

桌面边缘侧边栏插件（ClassIsland 2.1.0.1 / net8.0）。平时只在屏幕边缘露出一条 10px 把手，
点一下才拉出控制面板；窗口常驻置顶但**永不抢焦点**，点面板外任意位置自动收回。

> 当前进度：**v0.4.0 正式版 · 系统控制 + 白板 + 媒体三模块合一**；静音、锁屏、白板三个补丁已并入。
> 工程 TFM 已升到 `net8.0-windows10.0.19041.0`（SMTC 需要 WinRT）。
> 侧边栏形态 / 动画 / 停靠在第一阶段完成；模块一的静音、锁屏、清内存已接真实系统 API。
> 模块三（媒体控制）、模块四（课件续页）待开工，见 `docs/architecture-v2.md`。

## 0. 修复记录

### v0.4.0（正式版）

- 静音「音量爆炸」修复完成并通过专项验收：启动前已静音 → 点击解除 → 68% 仍是 68%。
- 新增**收起态状态点**：把手上 6px 圆点，静音=红 / 播放中=蓝 / 暂停=灰 / 无会话=隐藏。

### v0.4.0-beta.1

- **静音 Bug**：启动未读真实状态（UI 猜成"未静音"）、解除静音无音量守卫（驱动把音量拨到 100%）。
  修复：启动即读 `GetMute`、只调 `SetMute`、静音前存 `VolumeScalar`（启动即静音也存一份基线）、
  解除后比对并恢复、读不到就不动。
- **模块三**：TFM → `net8.0-windows10.0.19041.0`，接入 SMTC；媒体卡片 + 三个触摸大按钮；
  `CurrentSessionChanged` / `MediaPropertiesChanged` / `PlaybackInfoChanged` 三个事件驱动，无轮询。
- 面板高度 404 → 560（放得下媒体卡片 + 4 个功能按钮）。

### v0.3.1（紧急补丁）

- **画笔模式卡死**：根因是「画布窗口 + 工具栏窗口」两个 Topmost 窗口抢 z-order，
  工具栏一旦被压住就没有任何可点的出口，且当时没有 Esc 后门。
  修复：工具栏并入画布窗口（同一 Grid，永不遮挡）、可折叠、画布强制接管事件（`handledEventsToo`）、
  双 Esc（全局观察钩子，不依赖焦点）+ 右下角红叉两道物理后门。
- 新增荧光笔 / 粉笔 / 撤销重做（含擦除、清空）/ 直线、矩形、椭圆（Shift 约束）。

### v0.2.1（紧急补丁）

- **锁屏死锁**：根因是解锁判定用 `GetAsyncKeyState` 读修饰键，而钩子把 `Ctrl/Alt` 的 keydown 吞了，
  异步键状态不再更新 → 组合键永不匹配。改为钩子自己记账修饰键（`ModifierTracker`），
  并补齐四路解锁：快捷键（默认 `Ctrl+Shift+Alt+U`）／口令／滑动解锁／右下角连点 5 下，
  外加 120 秒强制自动解锁（UI 倒计时 + 不依赖 UI 线程的后台看门狗）。
- **静音找不到输出设备**：角色顺序改为 `eMultimedia → eConsole → eCommunications`，
  再失败则枚举全部激活渲染设备，最终降级 `VK_VOLUME_MUTE` 虚拟按键；每次点击重新枚举、设置后回读确认。

---

## 1. 工程结构

```
QuickActions/
├─ ClassIsland.QuickActions.sln
├─ Directory.Build.props
├─ src/ClassIsland.QuickActions/          ← 插件本体（打包成 cipx 的就是这个）
│   ├─ QuickActionsPlugin.cs              插件入口 [PluginEntrance]
│   ├─ Services/
│   │   ├─ SidebarService.cs              单例宿主：在 UI 线程建窗口 / 热应用配置
│   │   ├─ SystemControlService.cs        模块一门面：静音 / 锁屏 / 清内存
│   │   ├─ AudioMuteService.cs            Core Audio 静音读写
│   │   └─ MemoryCleaner.cs               GC + EmptyWorkingSet
│   ├─ manifest.yml                       插件清单（id: quickactions.sidebar）
│   ├─ UI/
│   │   ├─ SidebarWindow.axaml(.cs)       侧边栏窗口：几何 / 动画 / 交互
│   │   ├─ LockOverlayWindow.axaml(.cs)   防呆锁屏全屏遮罩
│   │   ├─ SidebarAction.cs               面板按钮的数据模型
│   │   └─ DampedEasing.cs                欠阻尼弹簧缓动曲线
│   ├─ Settings/
│   │   ├─ QuickActionsSettings.cs        配置模型 + Normalize() 钳制
│   │   ├─ QuickActionsSettingsStore.cs   JSON 落盘（tmp + move 原子写）
│   │   └─ QuickActionsSettingsPage.cs    设置页（设置 → 插件 → 快捷操作控制中心）
│   ├─ Services/SidebarService.cs         单例宿主，负责在 UI 线程创建/热应用窗口
│   ├─ Platform/
│   │   ├─ NativeMethods.cs               WS_EX_NOACTIVATE、前台窗口查询等 P/Invoke
│   │   ├─ CoreAudio.cs                   IMMDeviceEnumerator / IAudioEndpointVolume COM
│   │   ├─ GlobalMouseHook.cs             WH_MOUSE_LL 只读钩子（点外部收回）
│   │   └─ KeyboardBlockerHook.cs         WH_KEYBOARD_LL 键盘拦截（锁屏用）
│   └─ Logging/PluginLog.cs               按天落盘日志
├─ tests/QuickActions.Harness/            ← 独立 Avalonia 程序，不装宿主也能跑起来看效果
├─ tools/ScreenShot/                      ← 抓屏 + 手写 PNG 编码（截图取证用）
├─ tools/GeometryTests/                   ← 几何/缓动断言（零依赖，31 项）
└─ tools/ApiDump/                         ← 反射 dump 宿主 API（写代码前核对签名用）
```

**为什么有 Harness**：插件只有在 ClassIsland 里才能跑，但开发期不可能每改一行就重启宿主。
Harness 直接 `ProjectReference` 插件工程、复用**同一份** `SidebarWindow`，
所以"截图好看但插件里跑不起来"这种事不会发生。

---

## 2. 编译与运行

```bash
# 只编译插件
dotnet build src/ClassIsland.QuickActions -c Release

# 打 cipx（插件包会生成到 src/ClassIsland.QuickActions/cipx/）
dotnet build src/ClassIsland.QuickActions -c Release -p:CreateCipx=true

# 本地跑起来看效果（不装 ClassIsland）
dotnet run --project tests/QuickActions.Harness -- --expanded

# 几何 + 缓动断言（DPI / 贴边 / 负坐标 / 非法缩放 / 曲线端点，共 31 项）
dotnet run --project tools/GeometryTests
```

Harness 参数：

| 参数 | 说明 |
|---|---|
| `--edge left\|right` | 停靠边 |
| `--expanded` | 启动即展开 |
| `--no-backdrop` | 不显示"模拟课件"背景窗 |
| `--no-auto-hide` | 演示时关闭「点外部收回」，避免截图被打断 |
| `--expand-duration <ms>` | 覆盖动画时长（录慢动作素材用） |
| `--log <file>` | 额外日志路径 |
| `--make-icon <file>` | 只渲染 256×256 插件图标后退出 |

---

## 3. 关键设计

### 3.1 几何：用一个固定尺寸的窗口伪装成抽屉

| 状态 | 窗口尺寸 | 面板位置 |
|---|---|---|
| 收起 | 宽 = 把手宽（10 DIP），高 = 面板高 + 上下留白 | `TranslateTransform.X = ∓(面板宽 + 26)`，完全在窗外被裁掉 |
| 展开 | 宽 = 面板宽（264）+ 投影余量（26） | `TranslateTransform.X = 0` |

窗口宽度只在**动画开始/结束**各改一次（那一刻内容还在窗外，肉眼无感），
滑动全程只改 `TranslateTransform.X` —— 纯合成层变换，不触发每帧重新布局。

**没选的两条路**（都试过，或者想清楚会翻车）：
- *窗口宽度动画*：Win32 分层窗口每帧 Resize 会撕裂、发白；
- *窗口位置动画*：窗口要移出屏幕，任务栏 / DWM 会跟着抖，多屏下还会被系统拉回。
- *纯 XAML 宽度动画*：`Window.Width` 是布局属性，`ClientSize` 会被它顶回去
  （踩过：期望客户区 444，实测 492），所以两者必须一起设。

DPI：工作区和 `Position` 是**物理像素**，`Width/ClientSize` 是 **DIP**，必须乘 `RenderScaling`。
在本机 150% 缩放下实测 `scale=1.50 / client=290x444 / pos=(0,231)`，面板物理尺寸 396×606。

换算逻辑全部集中在 `UI/SidebarGeometry.cs`（纯函数、无 Avalonia 依赖），
由 `tools/GeometryTests` 用 31 条断言覆盖：150%/125%/100% 三档缩放、左右停靠贴边、
左侧副屏负坐标、`scale=0` / `NaN` 兜底、工作区比窗口还矮、把手宽度边界。

### 3.2 动画：欠阻尼弹簧，按"动画进度"标定

```
x(t) = 1 - e^(-α·t)·[cos(ωd·t) + (α/ωd)·sin(ωd·t)]     α = ζωn = 5.94, ωd = 5.24
```

- 峰值落在进度 **60%**，超调 **2.8%**（284px 行程上约 8px）；
- 端点归一化（`Ease(1) ≡ 1`），最后一帧不会"啪"地补一像素；
- 逐帧驱动，中途反向不跳变（展开到一半点收起，从当前位置继续算）。

> 第一版参数取 ζ=0.75/ωn=16，弹簧在进度 33% 就收敛完 —— 460ms 的动画前 160ms 走完、
> 剩下 300ms 干等，看起来像"闪一下"。压到 α=5.94 后整段行程才算铺满。

### 3.3 不抢焦点：三道保险

1. `ShowActivated="False"` + `ShowInTaskbar="False"` + `Topmost="True"`（XAML）
2. **`WS_EX_NOACTIVATE`**（拿到 HWND 后改 ex-style）—— 这条才是关键：
   `ShowActivated` 只管 Show() 那一下，用户点面板里的按钮时窗口照样会被激活，
   PPT/浏览器的前台焦点就丢了。加了 NOACTIVATE 后点击只送指针消息、不产生激活。
3. `WS_EX_TOOLWINDOW` —— 不进 Alt+Tab 列表。

**真机日志证据**（`%TEMP%\QuickActions.Harness\logs\`）：

```
已应用 WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW（hwnd=0x609BE）
窗口打开：前台=0x203DE「WorkBuddy」 本窗口=0x609BE 抢焦点=否
显示 1 秒后：前台=0x203DE「WorkBuddy」 本窗口=0x609BE 抢焦点=否
钩子收到按键 (1202,1187) → 面板外点击 → 自动收起
```

### 3.4 点外部收回

窗口不激活 = 收不到"别处被点"的消息，所以只能挂 `WH_MOUSE_LL` 只读钩子：
看到坐标落在窗口外就收回，然后 `CallNextHookEx` 原样放行，对被点程序的零影响。
钩子只在展开期间安装，收起立刻卸载。

触摸补充：系统通常会把轻点合成为鼠标消息、同样经过低级钩子；
真正的原生 `WM_POINTER` 触摸不会经过，所以窗口内另有一条 `PointerPressed` 兜底。

---

## 4. 已知限制（第二阶段处理）

- **多显示器**：目前始终停靠在主显示器 / 窗口当前所在屏幕，没有"指定屏幕"配置项。
- **停靠边切换是瞬移**：切换时窗口直接换到另一侧，没有做跨屏滑动动画。
- **把手可发现性**：10px 宽、112px 高的把手在深色壁纸 + 低亮度下不够显眼，考虑加呼吸光效或悬停加宽。
- **触摸端「点外部」**：一体机上优先依赖系统合成鼠标消息，极端情况可能需要窗口失焦兜底。
- **还没有进宿主实测**：本阶段只在 Harness（同一份窗口代码）里跑通；
  装进 ClassIsland 2.1.0.1 后的加载/卸载、多屏、设置页注入仍需真机回归。
- **三个按钮是占位**：`SidebarAction.Id`（mute / lock / cleanup）已经预留好分派点。

---

## 5. 模块一的动作分派

```csharp
// UI/SidebarWindow.axaml.cs → ExecuteAction(action)
switch (action.Id)
{
    case "mute":    OnMutePressed();    break;  // CoreAudio.SetMute
    case "lock":    OnLockPressed();    break;  // 遮罩 + 键盘钩子
    case "cleanup": OnCleanupPressed(); break;  // GC + EmptyWorkingSet
}
```

模块二/三/四按下述顺序接在这里（详见 `docs/architecture-v2.md`）。

## 6. 模块进度

| 模块 | 状态 | 说明 |
|---|---|---|
| 一 · 系统控制 | ✅ v0.2.0 | 静音 / 锁屏 / 清内存，开关在设置页 |
| 二 · 白板批注 | ✅ v0.3.1 | 笔锋、荧光笔/粉笔、三档粗细、撤销重做、几何图形、滑动橡皮、单窗口工具栏 + 双 Esc 逃生 |
| 三 · 媒体控制 | ✅ v0.4.0-beta.1 | SMTC 媒体卡片（歌名/歌手/状态）+ 上一首/播放暂停/下一首，事件驱动 |
| 四 · 课件续页 | ⬜ 待开工 | ROT 附着 + `CurrentShowPosition` + `GotoSlide` |
