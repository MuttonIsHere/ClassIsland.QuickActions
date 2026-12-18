# QuickActions v2.1.4 —— PowerPoint 真机跑通 + BirthdayPlus 真实数据核对

> 上一版只在 WPS 12.1 上实测；这版在 **Microsoft 365 PowerPoint 16.0.20625** 上把整条链路跑了一遍，并拿本机真实的 BirthdayPlus 数据（49 人）核对了联动。

## 一、PowerPoint 真机实测（全部 PASS）

测试课件：`测试课件.pptx`（19 页，复制到临时目录，用 POWERPNT.EXE 打开）

```
3) 屏幕上的演示软件：PowerPoint（进程=POWERPNT 类名=PPTFrameClass）
4) COM 读取：测试课件.pptx 第 1/19 页 放映中=False 套件=PowerPoint
5) 续播不存在的课件：ok=False 提示=「课件没有打开」

LIVE-2 快照：第 1/19 页 放映=False 路线=ActivePresentation
LIVE-3 续播到第 3 页：ok=True
LIVE-4 续播后快照：第 3/19 页 放映=True 路线=SlideShowWindows.Item(1).View / View.CurrentShowPosition → PASS
LIVE-5 放映中再跳到第 5 页：ok=True 快照=第 5/19 页 → PASS
LIVE-6 结束放映：ok=True 快照=第 1/19 页 放映=False
```

覆盖：编辑态识别 → 未放映时点「继续」走 `Run()` + `GotoSlide` → 放映中再次直接 `GotoSlide` → 结束放映回到编辑态。**PowerPoint 与 WPS 两条通道现在都有真机证据。**

## 二、BirthdayPlus 联动核对（真实数据）

用本机真实的 ClassIsland 数据目录跑 `EcosystemService`：

```
roots=[...\data\Config\Plugins | ...\data\Config]
birthday=...\Config\Plugins\mutton.birthdayplus\birthday.json (周欣·0天)
patch=...\Config\Plugins\qq.classsync\TempPatches.json (无数据)
exam=不可直读

ECO-ROOT 生日：周欣 下次 2026-12-18 还有 0 天
```

- 今天是 12-18，JSON 里 `周欣 / birthday=12-18 / isLunar=false` → 读回 0 天，**与真实数据一致**；
- 真实落盘结构：顶层 `students`，字段 `name / birthday / isLunar / birthDate / tags…`（**全小写**）。
- 调课台账 `TempPatches.json` 存在，今日无调课记录（正常为空）。

### 本轮顺手修掉的联动隐患

- **`isLunar` 小写没认**：之前只判 `IsLunar`，真实的 `birthday.json` 是小写 `isLunar` → 农历生日的同学会被当成公历算错倒计时。已改为大小写都认（`IsLunar / isLunar / islunar`）。

## 三、探测层小修

- 忽略 PowerShell/Office 辅助浮层窗口（`Net UI Tool Window`、`tooltips_class32` 等），避免把辅助窗当成主窗口记进诊断日志；
- 评分：**类名命中（PPTFrameClass / PP12FrameClass / screenClass）优先于进程名兜底**，同类优先带标题的主窗口；
- 消除一个可空引用编译警告（`Classify` 参数）。

## 四、已知限制（未变）

- 希沃白板仍无公开页码接口（只识别 + 提示）。
- 农历生日不参与倒计时（需要离线农历表，旧行为；现在至少不会把农历当公历算错）。
- 多实例（同时开两份课件）仍只认当前活动的那个。

## 五、验证

- 编译 **0 警告 0 错误**；
- PowerPoint 真机矩阵：

```
LIVE-4 … 第 3/19 页 放映=True → PASS
LIVE-5 … 第 5/19 页 → PASS
LIVE-6 … 第 1/19 页 放映=False
RESULT: 台账 / 夹紧 / 降级 全部符合预期
```

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.1.4/ClassIsland.QuickActions.cipx
```
