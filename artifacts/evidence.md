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

## 2.3 v0.3.0 白板/笔锋自检

`QuickActions.Harness.exe --selftest-ink <png>`（离屏渲染，不占用户屏幕）：

```
① 慢写(0.75px/ms) 与 快写(3.0px/ms) 已绘制
② 加速段已绘制（黑色 S 形，由粗渐细）
③ 细/中/粗三档已绘制
④ 点擦 (200,500) → 擦掉 1 条（原有 6 条，现 5 条）
⑤ 整帧重绘 40 次：平均 0.83 ms/帧（≈1204 fps 上限）
RESULT: 整帧重绘满足 60fps（增量绘制只会更快）
```

说明：
- 第 ⑤ 项测的是**整帧全量重绘**（比实际增量绘制更严苛），仍远低于 16.7ms；
- 第 ④ 项验证了橡皮命中（整条删除，符合白板惯例）；
- 成品图见 `artifacts/07-ink-selftest.png`（黑线由粗渐细、圆头、无锯齿）。
- 顺带确认：悬浮工具栏实图见 `artifacts/08-ink-toolbar.png`（5 色 + 彩虹自定义 + 三档粗细 + 橡皮/清空/退出）。

## 2.4 v0.3.1 白板端到端自检（真注入鼠标/键盘）

`QuickActions.Harness.exe --selftest-whiteboard`（注入真实指针事件与按键，走完整链路）：

```
A0 进入画笔：penMode=True 穿透=False（期望 False）
A1 乱画四笔后对象数=4（期望 4）
A2 撤销按钮屏幕坐标=(991,122)
A2 点击撤销后对象数=3（期望 3）
B1 荧光笔+粉笔后对象数=5（期望 5）
B2 撤销两次后=3（期望 3）
B3 重做一次后=4（期望 4）
A3 双 Esc 后：penMode=False（期望 False） 穿透=True（期望 True）
RESULT A: 画笔/乱画/工具栏/双Esc 全部通过
```

要点：
- **A2 是真实鼠标点击工具栏的「撤销」按钮**（坐标由控件位置换算成屏幕像素后注入），
  对象数 4→3 —— v0.3.0 会卡死的那一步现在被证明可用；
- **A3 双 Esc 后 `WS_EX_TRANSPARENT` 已恢复**，鼠标重新穿透到下层程序；
- 成品图 `artifacts/09-whiteboard-e2e.png`（工具栏居中、右下角红叉、三条真实笔迹）。

## 2.5 v0.4.0 回归自检（TFM 升级后全部重跑）

静音（启动前系统已处于静音，连跑 3 次结果一致）：

```
1) 读静音状态 = 已静音（合成=False 设备诊断=eMultimedia:OK）
2) 翻转 → 返回=未静音（已取消静音（音量未变，100%）） 回读=未静音
3) 再翻转还原 → 返回=已静音（已静音（记录音量 100%）） 回读=已静音
   音量标量：初始=100% 静音后=100% 还原后=100%
RESULT: 静音读写链路 OK
```

锁屏（注入快捷键）：

```
注入 Ctrl+Shift+Alt+U ...
unlocked: 快捷键 Ctrl+Shift+Alt+U（用时 2.5s）
RESULT: 快捷键解锁 OK
```

白板（真注入鼠标）：

```
A1 乱画四笔后对象数=4 → A2 点击撤销后对象数=3
B1 荧光笔+粉笔后=5 → B2 撤销两次后=3 → B3 重做一次后=4
A3 双 Esc 后：penMode=False 穿透=True
RESULT A: 全部通过
```

媒体：

```
1) 接口可用=True 有会话=False 状态=未在播放
RESULT: SMTC 可用
```

## 2.6 v0.4.0 静音音量守卫专项验收（启动前已静音）

```
0) 启动读取：muted=已静音 音量=68% 设备=eMultimedia:OK
1) 静音中基准：muted=已静音 音量=68%
2) 点击解除静音：返回=未静音（已取消静音（音量未变，68%））
   回读：muted=未静音 音量=68%
3) 断言：状态已解除=True 音量未被改动=True
RESULT: PASS —— 静音状态下启动 → 点击 → 成功取消静音且音量保持不变
```

另有「未静音启动」一轮（预置静音后解除）同样 PASS；两轮结束都把机器还原到起始状态。

## 2.7 v0.5.0 课件续页自检

```
1) 台账写入后重读：按路径找到 lastPage=7 total=24；按文件名兜底找到 lastPage=7
   台账往返 OK
2) 页码夹紧：写入 999/24 → 读回 24（期望 24）
3) 屏幕上的演示软件：None（ 进程=）
4) COM 读取：返回 null，原因=「没有正在运行的演示软件」
5) 续播不存在的课件：ok=False 提示=「演示软件没有在运行」
6) 坏台账恢复：留档文件 1 个，新台账条目 0 条
RESULT: 台账 / 夹紧 / 降级 全部符合预期
```

回归（四模块）：静音 PASS（92%→92%）、锁屏 2.6s 解锁、白板 A/B 全过、SMTC 可用（事件回调 4 次）。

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
