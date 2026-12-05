# v0.5.0-beta.1 · 模块四 课件续页（融合 ClassSlideSync）

> 测试版（pre-release）。四模块已全部到齐，这一版请重点试"打开课件 → 讲到一半 → 关掉 → 再打开 → 一键续播"。

## 一、依赖：没有装 Microsoft.WindowsAPICodePack

那个库跟 Office 自动化无关，且已停更。真正需要的两条通道是：

1. `oleaut32!GetActiveObject` —— 拿到**正在运行**的 PowerPoint / WPS 实例（不会偷偷拉起新的 Office）；
2. 晚绑定（`Type.InvokeMember`）—— 不引 PIA、不挑 32/64 位、WPS 也能走。

**有意放弃 ROT 遍历**：ClassSlideSync 的历史崩溃（访问冲突、fastfail）几乎全出在自定义
`IMoniker` / `IRunningObjectTable` 的 vtable 槽位上。你刚经历两次致命 Bug，这里再赌一次不值。

## 二、它能做什么

| 能力 | 说明 |
|---|---|
| 监听 | 每 2 秒扫一次窗口（进程名判据，微秒级）；**只有** PowerPoint/WPS 在跑才碰 COM |
| 记页码 | 放映中页码一变就写台账（同一份课件同一页只写一次，不刷盘） |
| 显示 | 侧边栏卡片：「上次停在第 X 页」/「第 X / N 页 · 正在放映」/「没有检测到课件」 |
| 续播 | 点一下按钮：没放映就先 `Run` 再 `GotoSlide`；已在放映直接 `GotoSlide` |
| 台账 | `Plugins\ClassIsland.QuickActions\slide-ledger.json`，原子写；坏文件留档不覆盖 |

台账键：完整路径优先，文件名兜底（课件挪目录后还能认回来）。

## 三、防崩溃兜底（这是本次的重点）

- COM 全部走 `try/catch`，异常翻译成中文（`0x800401E3` → "演示软件没有在运行" 等）；
- 读不到就显示「暂不支持当前课件」，**绝不让异常冒到大屏**；
- 希沃白板没有公开页码接口 → 明确显示「希沃白板：暂不支持页码续播」，不假装成功；
- 页码夹紧：`CurrentPage > TotalPages` 时夹到末页（PowerPoint 末页再按"下一页"会返回 N+1）；
- 台账坏文件：改名留档 `slide-ledger.json.corrupt-时间戳`，绝不用空台账覆盖老师一学期的进度；
- 轮询有重入锁，上一轮 COM 卡住时下一轮直接跳过，不会堆线程。

## 四、自检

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

回归（四模块一起）：

```
静音：PASS —— 92% → 92%，音量未被改动
锁屏：注入 Ctrl+Shift+Alt+U → 2.6s 解锁
白板：4 笔 → 点撤销 3 笔 → 荧光笔/粉笔 → 撤销重做 → 双 Esc 恢复穿透
媒体：SMTC 可用，事件回调 4 次
```

## 五、界面

面板高度 560 → **620**，并给按钮区套了 `ScrollViewer`：加课件卡片后 4 个按钮放不下，
以后再加模块只会滚动、不会像刚才那样把"白板批注"裁掉一半。

## 六、已知限制

- **希沃白板只识别、不续页**（需要它自家的 MCP 桥，留待后续）；
- 多实例 PowerPoint/WPS 时只认"当前活动"的那一份，不保证选到指定实例；
- 台账按路径/文件名匹配，**改过内容的同一份课件不识别页偏移**（ClassSlideSync 有指纹比对，本版没做）；
- 跨权限读不到：ClassIsland 若以管理员运行、Office 是普通权限，Windows 禁止跨完整性级别 COM，
  表现是"没有检测到课件"；
- 触摸屏手感仍需一体机实测。

## 装法

解压 `ClassIsland.QuickActions.cipx` 覆盖 `ClassIsland/Plugins/ClassIsland.QuickActions/`。
