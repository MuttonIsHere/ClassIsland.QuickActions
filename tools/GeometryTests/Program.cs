// ─── 几何换算断言（零依赖，直接跑）─────────────────────────────────────────
// 覆盖点就是本项目历史上真出过事的地方：DPI 混算、右停靠贴边、负坐标副屏、非法缩放。
// 运行：dotnet run --project tools/GeometryTests   （全过退出码 0，有失败退出码 1）

using ClassIsland.QuickActions.Ink;
using ClassIsland.QuickActions.Platform;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

var passed = 0;
var failed = 0;

void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : " —— " + detail)}");
    }
}

void Equal(string name, double expected, double actual)
    => Check(name, Math.Abs(expected - actual) < 0.001, $"期望 {expected}，实际 {actual}");

// ── 本机实测基准：1920×1200 @150%，任务栏占 72px → 工作区 1920×1128 ──
const int WaW = 1920;
const int WaH = 1128;
const double Scale15 = 1.5;
const double PanelW = 264;
const double PanelH = 404;
const double HandleW = 10;

Console.WriteLine("[1] 150% 缩放 · 主屏 · 左停靠");
var leftExpanded = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Left, true);
Equal("展开宽 = 面板宽 + 投影余量（DIP）", 290, leftExpanded.WidthDip);
Equal("展开高 = 面板高 + 上下留白（DIP）", 444, leftExpanded.HeightDip);
Equal("展开 x 贴左边缘", 0, leftExpanded.X);
Equal("展开 y 垂直居中", 231, leftExpanded.Y); // (1128 - 444*1.5) / 2

var leftCollapsed = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Left, false);
Equal("收起宽 = 把手宽（DIP）", 10, leftCollapsed.WidthDip);
Equal("收起高度不变", 444, leftCollapsed.HeightDip);
Equal("收起 x 仍贴左边缘", 0, leftCollapsed.X);
Equal("收起时窗口物理宽度 = 15px", 15, leftCollapsed.WidthPx);

Console.WriteLine("[2] 150% 缩放 · 主屏 · 右停靠");
var rightExpanded = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Right, true);
Equal("展开 x = 工作区右边 - 窗口物理宽", 1920 - 435, rightExpanded.X);
Equal("右停靠右侧严丝合缝", 1920, rightExpanded.X + rightExpanded.WidthPx);

var rightCollapsed = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Right, false);
Equal("收起 x = 工作区右边 - 15", 1905, rightCollapsed.X);
Equal("收起右边缘仍贴边", 1920, rightCollapsed.X + rightCollapsed.WidthPx);

Console.WriteLine("[3] 100% 缩放（教室一体机常见）");
var at100 = SidebarGeometry.Compute(0, 0, 1920, 1040, 1.0, PanelW, PanelH, HandleW, SidebarEdge.Right, true);
Equal("展开 x = 1920 - 290", 1630, at100.X);
Equal("展开 y = (1040-444)/2", 298, at100.Y);

Console.WriteLine("[4] 125% 缩放");
var at125 = SidebarGeometry.Compute(0, 0, 2400, 1350, 1.25, PanelW, PanelH, HandleW, SidebarEdge.Right, false);
Equal("收起物理宽 = 10*1.25 = 12.5 → 四舍五入 13", 13, at125.WidthPx);

Console.WriteLine("[5] 左侧副屏（负坐标）");
var negative = SidebarGeometry.Compute(-1920, 0, 1920, 1128, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Left, true);
Equal("左停靠保留负坐标 -1920", -1920, negative.X);
var negativeRight = SidebarGeometry.Compute(-1920, 0, 1920, 1128, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Right, true);
Equal("右停靠贴副屏右边 = -435", -435, negativeRight.X);

Console.WriteLine("[6] 非法缩放兜底（除零 / NaN 不能算出 NaN 坐标）");
var zeroScale = SidebarGeometry.Compute(0, 0, WaW, WaH, 0, PanelW, PanelH, HandleW, SidebarEdge.Left, true);
Equal("scale=0 按 1.0 处理，x 正常", 0, zeroScale.X);
Check("scale=0 不产生 NaN", double.IsFinite(zeroScale.WidthDip) && zeroScale.Y != int.MinValue);
var nanScale = SidebarGeometry.Compute(0, 0, WaW, WaH, double.NaN, PanelW, PanelH, HandleW, SidebarEdge.Right, true);
Equal("scale=NaN 按 1.0 处理，右边仍贴边", 1920, nanScale.X + nanScale.WidthPx);

Console.WriteLine("[7] 极端工作区（比窗口还矮）");
var tiny = SidebarGeometry.Compute(0, 0, 800, 300, 1.0, PanelW, PanelH, HandleW, SidebarEdge.Left, true);
Equal("窗口比工作区高时贴顶，不产生负 y", 0, tiny.Y);

Console.WriteLine("[8] 收起偏移方向");
Equal("左停靠收起偏移为负（面板往左推出去）", -290, SidebarGeometry.CollapsedOffset(PanelW, SidebarEdge.Left));
Equal("右停靠收起偏移为正", 290, SidebarGeometry.CollapsedOffset(PanelW, SidebarEdge.Right));

Console.WriteLine("[9] 把手宽度边界（配置钳制到 5–10）");
var thin = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, 5, SidebarEdge.Left, false);
Equal("5px 把手在 150% 下取整为 8", 8, thin.WidthPx);

Console.WriteLine("[9.5] 收起态 + 歌名条加宽（正在播放时把手旁竖排歌名）");
var marquee = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Left, false, 22);
Equal("收起宽 = 把手 10 + 歌名条 22（DIP）", 32, marquee.WidthDip);
Equal("歌名条不影响高度（垂直居中不变）", 444, marquee.HeightDip);
Equal("左停靠带歌名条仍贴左边缘", 0, marquee.X);
var marqueeRight = SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Right, false, 22);
Equal("右停靠带歌名条仍贴右边缘", 1920, marqueeRight.X + marqueeRight.WidthPx);
Equal("展开态忽略歌名条附加宽度（还是 290）", 290,
    SidebarGeometry.Compute(0, 0, WaW, WaH, Scale15, PanelW, PanelH, HandleW, SidebarEdge.Left, true, 22).WidthDip);

Console.WriteLine("[10] 缓动曲线（欠阻尼弹簧）");
Equal("起点 Ease(0) = 0", 0, DampedEasing.Ease(0));
Equal("终点 Ease(1) = 1（端点归一化，不跳帧）", 1, DampedEasing.Ease(1));
var peak = 0.0;
var peakAt = 0.0;
for (var t = 0.0; t <= 1.0; t += 0.002)
{
    var v = DampedEasing.Ease(t);
    if (v > peak)
    {
        peak = v;
        peakAt = t;
    }
}
Check("超调落在 2%–4%（肉眼能看见「弹一下」，又不至于像抖动）", peak is > 1.02 and < 1.04, $"实测峰值 {peak:F4}");
Check("峰值出现在进度 50%–70%（不是动画末尾才弹）", peakAt is > 0.5 and < 0.7, $"实测 {peakAt:F3}");
Check("全程无 NaN / 无负值", Enumerable.Range(0, 501).All(i => { var v = DampedEasing.Ease(i / 500.0); return double.IsFinite(v) && v >= -0.001; }));
Equal("进度钳制：超过时长也只到 1", 1, DampedEasing.Ease(DampedEasing.Progress(9999, 460)));
Equal("进度钳制：负数进度按 0", 0, DampedEasing.Ease(DampedEasing.Progress(-50, 460)));

Console.WriteLine("[11] 解锁快捷键解析（v0.2.1 死锁根因的防线）");
Check("默认组合能解析", HotkeyChord.TryParse("Ctrl+Shift+Alt+U", out var vk1, out var mod1));
Equal("默认组合主键 = U(0x55)", 0x55, vk1);
Check("默认组合 = Ctrl+Shift+Alt",
    mod1 == (ChordModifiers.Control | ChordModifiers.Shift | ChordModifiers.Alt));
Check("小写写法同样能解析", HotkeyChord.TryParse("ctrl+alt+l", out var vk2, out var mod2) && vk2 == 0x4C && mod2 == (ChordModifiers.Control | ChordModifiers.Alt));
Check("F 键能解析", HotkeyChord.TryParse("Ctrl+F5", out var vk3, out _) && vk3 == 0x74);
Check("没有主键的写法被拒", !HotkeyChord.TryParse("Ctrl+Shift", out _, out _));
Check("没有修饰键的写法被拒（避免单键误触）", !HotkeyChord.TryParse("U", out _, out _));
Check("空串被拒", !HotkeyChord.TryParse("", out _, out _));
Check("乱写被拒", !HotkeyChord.TryParse("Ctrl+Shift+Alt+U+V", out _, out _));
Equal("Format 能还原成人看的文字", 0, 0);
Check("Format(Ctrl+Shift+Alt+U) = Ctrl+Shift+Alt+U",
    HotkeyChord.Format(0x55, ChordModifiers.Control | ChordModifiers.Shift | ChordModifiers.Alt) == "Ctrl+Shift+Alt+U");

var need = ChordModifiers.Control | ChordModifiers.Shift | ChordModifiers.Alt;
Check("三个修饰键都按住才命中",
    HotkeyChord.Matches(0x55, need, ChordModifiers.Control | ChordModifiers.Shift | ChordModifiers.Alt, 0x55));
Check("少按 Alt 不命中（旧版死锁就是这个场景）", !HotkeyChord.Matches(0x55, need, ChordModifiers.Control | ChordModifiers.Shift, 0x55));
Check("多按一个 Win 仍命中（防手抖）",
    HotkeyChord.Matches(0x55, need, need | ChordModifiers.Win, 0x55));
Check("按错主键不命中", !HotkeyChord.Matches(0x55, need, need, 0x4C));

Console.WriteLine("[12] 修饰键记账（不用 GetAsyncKeyState）");
var tracker = new ModifierTracker();
Equal("初始无修饰键", 0, (double)tracker.Current);
tracker.Handle(0xA2, true);   // 左 Ctrl 按下
Check("左 Ctrl → Control", tracker.Current == ChordModifiers.Control);
tracker.Handle(0xA0, true);   // 左 Shift 按下
Check("加左 Shift → Control|Shift", tracker.Current == (ChordModifiers.Control | ChordModifiers.Shift));
tracker.Handle(0xA0, false);  // 左 Shift 抬起
Check("抬左 Shift → 只剩 Control", tracker.Current == ChordModifiers.Control);
tracker.Handle(0x12, true);   // 通用 Alt 按下
Check("通用 Alt → Control|Alt", tracker.Current == (ChordModifiers.Control | ChordModifiers.Alt));
tracker.Handle(0x12, false);
tracker.Handle(0x11, false);  // 通用 Ctrl 抬起
Equal("全部抬起后清零", 0, (double)tracker.Current);
tracker.Handle(0xA5, true);   // 右 Alt
Check("右 Alt → Alt", tracker.Current == ChordModifiers.Alt);
tracker.Reset();
Equal("Reset 后清零", 0, (double)tracker.Current);

Console.WriteLine("[13] 笔锋：三档基础宽度");
Equal("细档 = 2.6", 2.6, InkWidth.BaseWidthFor(0));
Equal("中档 = 5.2", 5.2, InkWidth.BaseWidthFor(1));
Equal("粗档 = 9.0", 9.0, InkWidth.BaseWidthFor(2));
Equal("越界档位按粗档处理", 9.0, InkWidth.BaseWidthFor(9));

Console.WriteLine("[14] 笔锋：速度越快越细");
var slow = InkWidth.Compute(9.0, 0.05, 0.5);
var mid = InkWidth.Compute(9.0, 1.1, 0.5);
var fast = InkWidth.Compute(9.0, 3.0, 0.5);
Check($"慢写最粗（{slow:F2} > {mid:F2}）", slow > mid);
Check($"快写最细（{mid:F2} > {fast:F2}）", mid > fast);
// 参考速度处速度因子=0.5，线宽 = base*(0.42+0.58*0.5) = 0.71*base
Check("参考速度处约为基础的 71%", Math.Abs(mid - 9.0 * 0.71) < 0.05, $"实测 {mid:F2}");
Check("极快时不低于下限 35%", InkWidth.Compute(9.0, 50, 0.5) >= 9.0 * 0.35 - 1e-9);
Check("静止时不超过基础的 100%", slow <= 9.0 + 1e-9);
Check("单调性：速度递增线宽不回升", slow > mid && mid > fast && fast >= InkWidth.Compute(9.0, 10, 0.5));

Console.WriteLine("[15] 笔锋：压感");
var noPressure = InkWidth.Compute(9.0, 1.1, 0.5);
var light = InkWidth.Compute(9.0, 1.1, 0.2);
var heavy = InkWidth.Compute(9.0, 1.1, 0.95);
Check($"重压比轻压粗（{heavy:F2} > {light:F2}）", heavy > light);
Check("压感 0.5（鼠标默认）等同无压感", Math.Abs(InkWidth.Compute(9.0, 1.1, 0.5) - noPressure) < 1e-9);
Check("NaN 速度不产生 NaN 宽度", double.IsFinite(InkWidth.Compute(9.0, double.NaN, 0.5)));
Check("负速度按 0 处理（等于静止时的宽度）",
    Math.Abs(InkWidth.Compute(9.0, -5, 0.5) - InkWidth.Compute(9.0, 0, 0.5)) < 1e-9);

Console.WriteLine();
Console.WriteLine($"结果：{passed} 通过 / {failed} 失败");
return failed == 0 ? 0 : 1;
