# 第一阶段实跑证据（Release 构建，本机 1920×1200 @150% 缩放）

对应代码版本：`ClassIsland.QuickActions` 0.1.0.0，`QuickActions.Harness` Release。

## 1. 几何自检

```
scale=1.50 client=290x444 pos=(0,231)  panel=264x404 shift=0.0     expanded=True  edge=Left
scale=1.50 client=10x444  pos=(0,231)  panel=264x404 shift=-290.0  expanded=False edge=Left
scale=1.50 client=290x444 pos=(1485,231) panel=264x404 shift=0.0   expanded=True  edge=Right
```

- 展开：窗口 290×444 DIP（=435×666 物理），面板 264×404 DIP（=396×606 物理）。
- 收起：窗口宽度收到 10 DIP（=15 物理），面板被 `TranslateTransform.X = -290` 推到窗外。
- 右停靠：窗口 x = 1920 − 435 = 1485，面板镜像到右边缘。

## 2. 不抢焦点 + 点外部收回（同一次运行）

```
[22:54:11.464] 已应用 WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW（hwnd=0x5306E2）
[22:54:11.469] 窗口打开：前台=0x8028C「ClassIsland插件 - DeepSeek 和另外 3 个页面 - 个人 - Microsoft Edge」 本窗口=0x5306E2 抢焦点=否
[22:54:11.472] 全局鼠标钩子已安装（hhk=0x44F09B7）
[22:54:11.474] 面板展开
[22:54:12.497] 显示 1 秒后：前台=0x8028C「...Microsoft Edge」 本窗口=0x5306E2 抢焦点=否
[22:54:26.784] 面板外点击 (1200,1180) → 自动收起
[22:54:26.786] 面板收起
```

要点：
- 窗口弹出前后，**前台窗口始终是浏览器**（hwnd 0x8028C），本窗口 hwnd 0x5306E2 从未成为前台；
- 外部点击坐标 (1200,1180) 落在任务栏空白处，钩子读到后立刻收回面板，并且事件被 `CallNextHookEx` 原样放行。

## 2.1 v0.2.1 锁屏自检（两条路径都验）

注入快捷键（`--selftest-lock 15`，2 秒后注入 Ctrl+Shift+Alt+U）：

```
注入 Ctrl+Shift+Alt+U ...
unlocked: 快捷键 Ctrl+Shift+Alt+U（用时 2.5s）
overlay closed，总用时 2.6s，reason=快捷键 Ctrl+Shift+Alt+U
RESULT: 快捷键解锁 OK
```

不注入、只等兜底（`--selftest-lock 20 --no-inject`）：

```
unlocked: 强制倒计时结束（用时 20.6s）
overlay closed，总用时 20.6s，reason=强制倒计时结束
RESULT: 强制超时兜底 OK
```

## 2.2 v0.2.1 静音设备解析

```
1) 读静音状态 = 已静音（合成=False 设备诊断=eMultimedia:OK）
2) 翻转 → 返回=未静音 回读=未静音（合成=False）
3) 再翻转还原 → 返回=已静音 回读=已静音
RESULT: 静音读写链路 OK
```

设备诊断显示走的是 `eMultimedia`（v0.2.0 用的 `eConsole` 已不再是首选），且测试结束已还原为初始状态。

## 3. 几何与缓动断言

`dotnet run --project tools/GeometryTests` → **31 通过 / 0 失败**。
覆盖 150%/125%/100% 三档缩放、左右停靠贴边、左侧副屏负坐标、`scale=0|NaN` 兜底、
工作区比窗口还矮、把手宽度边界。

## 4. 交互覆盖

| 行为 | 验证方式 | 结果 |
|---|---|---|
| 点把手展开 | 合成左键点击 (7,564) | 日志 `面板展开`，动画 460ms |
| 点标题栏收起按钮 | 合成左键点击 (355,305) | 日志 `面板收起` |
| 点面板外收回 | 合成左键点击 (1200,1180) | 日志 `面板外点击 → 自动收起` |
| 拖到右侧停靠 | 启动参数 `--edge right` + 配置文件 | 面板镜像到右边缘，箭头方向翻转 |
| 不抢焦点 | `GetForegroundWindow()` 比对 | 三次采样均未抢焦点 |

## 4. 模块一自检（Core Audio + 内存）

`QuickActions.Harness.exe --selftest-system`：

```
1) 读静音状态 = 未静音
2) 切换为 静音 → applied=True 回读=已静音
3) 还原为 未静音 → applied=True 回读=未静音
RESULT: 静音读写链路 OK
4) 内存清理：工作集 90MB → 1MB，托管堆 0MB → 0MB（已释放 89.5 MB）
```

- 静音走 `IMMDeviceEnumerator` → `IAudioEndpointVolume.SetMute/GetMute`，四步状态一致；
- 结束后已还原为「未静音」（日志 `mute-hold restored: False`），没有把机器留在静音状态；
- 内存清理只动当前进程（ClassIsland 宿主），不遍历别人的工作集。

## 5. 打包

```
dotnet build src/ClassIsland.QuickActions -c Release -p:CreateCipx=true
→ cipx/ClassIsland.QuickActions.cipx   81,261 B
→ cipx/checksums.md                     MD5 A33912BF0AB61CADC0156B1FE40CC9D7
包内：ClassIsland.QuickActions.dll(65,536B) / deps.json / runtimeconfig.json / pdb / manifest.yml / icon.png
（不含 Avalonia、ClassIsland.Core —— 由宿主 Default ALC 提供）
```
