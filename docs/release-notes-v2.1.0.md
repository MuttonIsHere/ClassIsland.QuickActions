# QuickActions v2.1.0 —— 上课打开课件，侧边栏主动滑出提示续播

> 新增「主动弹出 + 倒计时收回」，并包含 v2.0.1 的底层修复（课件续页 / 联动热更新）。

## 一、触发条件（三者全满足才触发）

1. ClassIsland 当前状态为 **上课中**（`lessonHook.IsOnClass`）；
2. **检测到演示软件在屏**（PowerPoint / WPS 演示 / 希沃白板，进程名 + 窗口类名双判据）；
3. 该课件有 **「上次停在第 X 页」** 的记录。

额外防呆：不在画笔模式、且不是刚被手动收起（8 秒冷却）。

## 二、动作

- 侧边栏**自动平滑滑出**（走已有的弹簧/缓动动画，无需点边缘）；
- 顶部出现金色提示卡：

```
检测到上次进度：第 12 页
《光的折射》 / 共 24 页
[继续放映]  [忽略]
5 秒后自动收起（点任意处即保留）
```

- 点「继续放映」直接调 COM 跳到第 12 页开始放；点「忽略」只收起提示卡。

## 三、倒计时收回

- 用**单个 `DispatcherTimer`**（1 秒一跳）实现，`Start()` 前必 `Stop()`，从根本上杜绝「多定时器叠加把面板抽来抽去」。
- 停留秒数可配：设置 → 课堂工具 → **提示停留时间（秒）**，5–30，默认 10。
- 倒计时归零且老师没碰过面板 → 平滑收起。

## 四、打断与防呆（全部生效）

| 情况 | 行为 |
|---|---|
| 老师在面板里点任意位置 | 倒计时立即作废，面板保持展开 |
| 老师手动收起 | 立即取消倒计时，并进入 8 秒冷却（不再抢着弹） |
| 进入画笔模式 | 立即取消倒计时 + 隐藏提示卡（绝不在写字时抽走面板） |
| 已经展开时命中条件 | 只显示提示卡，不启动倒计时（不打扰正在看的老师） |

**不抢焦点**：侧边栏窗口本来就是 `ShowActivated=False` + `WS_EX_NOACTIVATE`，滑出时不会激活窗口，PPT 的前台状态与老师正在进行的鼠标/键盘操作都不受影响。

## 五、v2.0.1 的底层修复（同一版包含）

- **课件续页**：WPS 不再被硬编码降级（以前连 COM 都不试）；补 `EasiNote.exe / EasiNote5.exe` 等希沃真实进程名与窗口类名判据；COM 失败按「属性/方法」落日志（只记一次）；30 秒一条链路诊断（suite/proc/class/title → 结果）。
- **联动热更新**：生日与调课改为**真实路径探测**（尊重 BirthdayPlus `settings.json` 的 `DataFileName`，向上搜 `Plugins` 目录）+ **FileSystemWatcher（600ms 防抖）+ 10 秒兜底轮询**。绝对路径写进日志。
- 考试联动：核实 XiaoChengLink 的考试状态来自 inArtBoard `Data.idb`（SQLite），非 JSON → 继续隐藏，但日志会写明 `Data.idb` 是否找到。

## 六、自检证据

**联动热更新**（注入 JSON 实测，`--selftest-ecosystem`）：

```
ECO-1 初始读取：name=张三 days=3 patchLesson=3 → PASS
ECO-2 改生日后 640ms：name=李四 days=1 events=1 → PASS
ECO-3 改调课后 627ms：lesson=5 events=2 → PASS
ECO-RESULT ALL_PASS
```

**自动弹出 + 倒计时收回**（`--show-media-card --hold-media 14000`）：

```
[43:43.187] auto prompt card saved                         ← 提示卡已显示
[43:48.867] auto prompt timeout frame saved: expanded=False ← 5 秒后已自动收起
```

截图：`auto-prompt-card.png`（提示卡）、`auto-prompt-collapsed.png`（只剩把手）。

**顺带修掉一个自检暴露的隐患**：`SidebarWindow` 原来直接引用宿主枚举 `TimeState`，在无宿主环境会抛 `FileNotFoundException`；现改为字符串比较（`LessonHookService.IsOnClass`），插件对宿主程序集的运行期依赖又少一处。

Release 编译 **0 警告 0 错误**。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.1.0/ClassIsland.QuickActions.cipx
```

## 已知限制

- 希沃白板仍无页码接口（现在会明确提示进程名，不再误报「无课件」）。
- WPS 页码依赖其 COM 自动化；被精简/关闭自动化的版本会在日志里给出具体失败成员。
