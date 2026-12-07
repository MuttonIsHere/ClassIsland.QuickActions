# QuickActions v2.0.1 —— 修「课件续页完全失效」与「生日联动不刷新」

> 老板抓的两个底层 Bug。这版不是打补丁糊过去，而是把两条通路都重写了，并留了可诊断的日志。

## 一、课件续页：为什么之前永远显示「无课件」

**查到的三个真因**：

1. **WPS 被硬编码降级**：`SlideMonitor` 里对 `SuiteKind.Wps` 直接 `return`「暂不支持页码续播」——**连 COM 都没试**。中国教室大量用 wpp.exe 讲课，等于整条链路废掉。
2. **希沃认不出来**：进程名白名单里只有 `seewo / eesld / hiwhiteboard`，而希沃白板的真实进程是 **`EasiNote.exe` / `EasiNote5.exe`**。
3. **COM 异常被静默吞掉**：`TryGetProp / TryCall` 里是空 `catch { return null; }`，哪一步读不到根本查不到，日志里只有一句「暂不支持」。

**这版的修法**：

- **WPS 不再降级**，照常走 COM；并新增兜底：WPS 放映时 `SlideShowWindows` 常为空，改为再读 `ActivePresentation.SlideShowWindow.View.CurrentShowPosition`。
- **进程名 + 窗口类名双判据**：进程名补 `easinote / easiclass / wpp / kwpp / pptview`；类名补 `screenClass / PP12FrameClass / KWPP* / EasiNote*`（有些精简包会改进程名，靠类名还能救回来）。
- **COM 失败落日志（且只记一次，不刷屏）**：哪个属性/方法失败、错误码翻译成中文，全部写到插件日志。
- **30 秒一条链路诊断**：`suite / proc / class / title → 结果`，实机出问题直接把日志给本鱼就能定位。
- 读不到页码时，界面文案也带上套件名（例如「WPS 演示：演示软件已启动但没有打开课件」），不再笼统说「无课件」。

## 二、生日联动：为什么改了生日还是旧倒计时

**两个真因**：

1. **路径是靠猜的**：原来只取「自己配置目录的父目录」拼 `mutton.birthdayplus/birthday.json`，而且**没读 BirthdayPlus 自己的 `settings.json`**——它的文件名其实由 `DataFileName` 字段决定（可能是 `birthday.csv` 或用户改过的名字）。
2. **只有展开时才刷新一次**：面板一直开着的话，数据永远不会再读，改成天荒地老也不变。

**这版的修法**：

- **多候选根探测**：向上找 `Plugins` 目录（最多 4 级），逐个试 `mutton.birthdayplus`、`qq.classsync`，命中第一个存在的文件；**把绝对路径写进日志**（`联动：生日数据文件 = …`）。
- **尊重 `DataFileName`**：先读 BirthdayPlus 的 `settings.json`，拿真实文件名，找不到再退回 `birthday.json`；顺带支持 CSV 名单。
- **热更新**：`FileSystemWatcher`（递归监听 `Plugins` 下所有 `*.json`，600ms 防抖）+ **10 秒兜底轮询**；数据一变，侧边栏立刻刷新生日条 / 调课提示。
- 读文件加了 3 次重试（兄弟插件「写临时文件再替换」时会短暂锁文件）。

## 三、三个联动通路核对结果

| 联动 | 真实路径（源码核实） | 热更新 |
|---|---|---|
| BirthdayPlus | `<Plugins>/mutton.birthdayplus/<DataFileName>` | ✅ 监听 + 轮询 |
| QqClassSync | `<Plugins>/qq.classsync/TempPatches.json` | ✅ 监听 + 轮询 |
| XiaoChengLink | 插件 id `xiaocheng.link`，只写 `settings.json`；**考试状态在 inArtBoard 的 `Data.idb`（SQLite，需 32 位 PowerShell 桥）**，不是 JSON | 不适用 → 考试模块继续隐藏，并在日志里写明 `Data.idb` 是否找到 |

## 四、自检（注入 JSON 实测）

Harness 新增 `--selftest-ecosystem`：在临时目录搭出 `Plugins/` 结构，先读一遍，再**改写 birthday.json（临时文件替换，与真实插件一致）**、再改 TempPatches.json，看服务是否自己刷新。

```
ECO-1 初始读取：name=张三 days=3 patchLesson=3 → PASS
ECO-2 改生日后 640ms：name=李四 days=1 events=1 → PASS
ECO-3 改调课后 627ms：lesson=5 events=2 → PASS
ECO-RESULT ALL_PASS
```

Release 编译 **0 警告 0 错误**。

## 已知限制（如实）

- 希沃白板仍**读不到页码**（没有公开 COM 接口），现在会明确显示「希沃白板（EasiNote.exe）：没有公开的页码接口」，不再误报「无课件」。
- WPS 页码依赖它注册的 COM 自动化接口；若某些精简版把自动化关了，日志会给出具体失败成员。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.0.1/ClassIsland.QuickActions.cipx
```
