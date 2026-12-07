# QuickActions v2.1.1 —— 全插件通查，6 处真 Bug 修复

> 这版不加功能，只做体检。逐文件过了一遍（约 9k 行），修掉的都是会在长时间使用或窗口重建后暴露的隐患。

## 修掉的 6 处

### 1. 窗口重建后事件泄漏（`SidebarWindow`）

原来 7 个服务事件（课件、媒体、白板、上课、歌词、AI 寄语、联动）**全是匿名 lambda 订阅**，`OnClosed` 里根本没法反订阅。后果：窗口销毁重建后，旧窗口实例仍挂在长生命周期服务上 —— 重复刷新、甚至访问已销毁控件。两个定时器（自动提示、系统状态轮询）也没停。

改法：全部换成**具名方法**订阅，关闭时逐个 `-=`，并停表。

### 2. 续播提示会被翻页反复唤起（`TryAutoPrompt`）

课件翻页同样触发 `SlideMonitor.Changed`，于是每一页都可能再弹一次「检测到上次进度」。加 `_autoPromptedFile`：同一份课件只主动提示一次。

### 3. 提示卡永不消失（`OnAutoPromptTick`）

面板本来就是展开的时候，命中条件只显示卡片、不启动倒计时 —— 卡片就一直挂着挡内容。现在倒计时照走，超时**只收卡片**；只有「这次是提示把面板拉出来的」才连面板一起收。

### 4. 专辑封面内存泄漏（`MediaSessionService`）

换歌时只换了 `_thumbnail` 引用，**没有 Dispose 旧 Bitmap**。一晚连播几十首，解码图全堆在内存里。现在换图即释放旧图。

### 5. async void 没兜底，会崩宿主（`MediaSessionService`）

`async void OnMediaPropertiesChanged` 里漏出的异常会直接打到 Dispatcher，宿主 ClassIsland 会崩。外面补一层 try/catch（内部已有 try，这里是第二道保险）。

### 6. 两处小雷

- `AiService` 清理翻译缓存时**边遍历 `Keys` 边 `Remove`** —— 会抛 `InvalidOperationException`；改成先取 key 再删。
- 截图文件名只精确到秒，**连点两次会互相覆盖**；加到毫秒。顺带复位 `PreviewNoLyrics` 遗留的「视觉行数」状态。

## 回归自检

```
ECO-2 改生日后 663ms：name=李四 days=1 events=1 → PASS
ECO-3 改调课后 652ms：lesson=5 events=2 → PASS
ECO-RESULT ALL_PASS

[auto prompt triggered: expanded=True]      ← 面板收起态被自动拉出
[timeout frame saved: expanded=False]       ← 5 秒无操作后自动收回
```

Release 编译 **0 警告 0 错误**。

## 静态审查未覆盖的部分（如实说明）

- 白板 `InkCanvas` 的笔迹几何、`LockOverlayWindow` 的钩子时序逻辑密度高，必须真机交互验证；本轮只做静态审查，未发现新问题。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.1.1/ClassIsland.QuickActions.cipx
```
