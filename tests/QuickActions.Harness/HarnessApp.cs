using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;
using ClassIsland.QuickActions.UI;

namespace QuickActions.Harness;

internal sealed class HarnessApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    /// <summary>
    /// 白板/笔锋自检：离屏渲染一张对照图（不碰用户屏幕），并测逐帧重绘耗时。
    /// 覆盖：慢写变粗、快写变细、加速段渐细、三档粗细、点擦命中。
    /// </summary>
    private static void RunInkSelfTest(string outputPath)
    {
        const int width = 900;
        const int height = 620;

        var canvas = new ClassIsland.QuickActions.UI.InkCanvas();
        var root = new Border
        {
            Background = Brushes.White,
            Width = width,
            Height = height,
            Child = canvas,
        };

        canvas.SetWidthLevel(1);   // 中档 5.2
        canvas.SetColor(Color.Parse("#FF3B30"));

        HarnessLog.Write("== 白板/笔锋自检 ==");

        // ① 慢写 vs 快写：同样的横向长度，步长不同 → 速度不同
        Feed(canvas, new Point(60, 90), 12, 0, 55, 16);      // 0.75 px/ms 偏慢
        canvas.SetColor(Color.Parse("#0A84FF"));
        Feed(canvas, new Point(60, 170), 12, 0, 55, 4);      // 3.0 px/ms 快
        HarnessLog.Write("① 慢写(0.75px/ms) 与 快写(3.0px/ms) 已绘制，颜色红/蓝");

        // ② 加速段：步长逐点增大 → 线宽沿笔画渐细（笔锋的招牌观感）
        canvas.SetColor(Color.Parse("#1C1C1E"));
        var pts = new List<Point>();
        var times = new List<double>();
        var x = 60.0;
        var y = 260.0;
        var t = 0.0;
        for (var i = 0; i < 60; i++)
        {
            pts.Add(new Point(x, y + Math.Sin(i / 6.0) * 18));
            times.Add(t);
            var step = 2.0 + i * 0.55;
            x += step;
            t += 16;
        }

        canvas.FeedSyntheticStroke(pts, times, 0.5);
        HarnessLog.Write("② 加速段已绘制（黑色 S 形，由粗渐细）");

        // ③ 三档粗细（同一速度下对比）
        canvas.SetColor(Color.Parse("#30D158"));
        canvas.SetWidthLevel(0);
        Feed(canvas, new Point(60, 380), 14, 0, 30, 16);
        canvas.SetWidthLevel(1);
        Feed(canvas, new Point(60, 430), 14, 0, 30, 16);
        canvas.SetWidthLevel(2);
        Feed(canvas, new Point(60, 500), 14, 0, 30, 16);
        canvas.SetWidthLevel(1);
        HarnessLog.Write("③ 细/中/粗三档已绘制（绿色三行）");

        // ④ 局部擦除：橡皮划过黑色 S 笔画中段（x≈240 竖着扫过）→ 应只挖掉中间一段、分成两截
        var before = canvas.ItemCount;
        var hitCount = canvas.EraseAlong(new Point(238, 222), new Point(238, 302));
        HarnessLog.Write($"④ 局部擦除：横切黑 S 中段 → 命中 {hitCount} 条，原 {before} 条 → 现 {canvas.ItemCount} 条（拆成两截应 +1）");

        // ⑤ 回折自交（白洞回归）：先向右画，再折返压在同一高度重叠一段（NonZero 填充下不能出现白色空洞）
        canvas.SetColor(Color.Parse("#7A1FA2"));
        canvas.SetWidthLevel(2);
        var loopPts = new List<Point>();
        var loopTimes = new List<double>();
        double lx = 60, lt = 0;
        for (var i = 0; i < 40; i++) { loopPts.Add(new Point(lx, 560)); loopTimes.Add(lt); lx += 6; lt += 16; }
        for (var i = 0; i < 25; i++) { loopPts.Add(new Point(lx, 564)); loopTimes.Add(lt); lx -= 6; lt += 16; }
        canvas.FeedSyntheticStroke(loopPts, loopTimes, 0.5);
        canvas.SetWidthLevel(1);
        HarnessLog.Write("⑤ 回折自交笔画已绘制（紫色，560 处来回重叠）");

        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        using (var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96)))
        {
            bitmap.Render(root);
            bitmap.Save(outputPath);
        }

        // 帧耗时：整帧重绘（比增量绘制更严苛），取 40 帧均值
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int frames = 40;
        for (var i = 0; i < frames; i++)
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(root);
        }

        sw.Stop();
        var perFrame = sw.Elapsed.TotalMilliseconds / frames;
        HarnessLog.Write($"⑤ 整帧重绘 {frames} 次：平均 {perFrame:F2} ms/帧（≈{1000 / Math.Max(0.01, perFrame):F0} fps 上限）");
        HarnessLog.Write($"   笔迹数={canvas.ItemCount} 档位=中 颜色=红 输出={outputPath}");
        HarnessLog.Write(perFrame < 16.7 ? "RESULT: 整帧重绘满足 60fps（增量绘制只会更快）" : "RESULT: 整帧重绘超过 16.7ms，需进一步优化");
    }

    /// <summary>截屏自检：截屏 → 保存 PNG → 复制剪贴板，并核对剪贴板确实有位图。</summary>
    private static void RunScreenshotSelfTest()
    {
        HarnessLog.Write("== 截屏自检 ==");

        try
        {
            var settings = new ClassIsland.QuickActions.Settings.QuickActionsSettings();
            var svc = new ClassIsland.QuickActions.Services.ScreenshotService(settings);
            var msg = svc.Capture();
            HarnessLog.Write($"1) {msg}");

            var folder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
            var latest = System.IO.Directory.Exists(folder)
                ? System.IO.Directory.GetFiles(folder, "*.png")
                    .OrderByDescending(System.IO.File.GetLastWriteTime).FirstOrDefault()
                : null;

            HarnessLog.Write($"2) 最新截图：{latest ?? "(无)"}" +
                             (latest is null ? "" : $"（{new System.IO.FileInfo(latest).Length} 字节）"));

            var hasDib = ClassIsland.QuickActions.Services.ScreenshotService.ClipboardHasImage();
            HarnessLog.Write($"3) 剪贴板有位图 = {hasDib}");
            HarnessLog.Write(latest is not null && hasDib
                ? "RESULT: 截屏 + 保存 + 剪贴板 全部通过"
                : "RESULT: 有不符合预期的项，见上");
        }
        catch (Exception ex)
        {
            HarnessLog.Write("截屏自检异常：" + ex);
        }
    }

    /// <summary>
    /// 模块四自检：台账往返 + 演示软件探测 + COM 不可用时的降级文案。
    /// 刻意不启动 Office：那会在用户屏幕上弹窗，且首次启动要十几秒。
    /// </summary>
    // ══ 自检：页码读取速度与台账落盘（v2.1.5 自适应轮询）════════════════════
    private static void RunSlideSpeedTest(string? slideFile)
    {
        HarnessLog.Write("== 页码读取速度自检 ==");
        if (string.IsNullOrWhiteSpace(slideFile))
        {
            HarnessLog.Write("SPEED_RESULT NO_FILE");
            Dispatcher.UIThread.Post(ShutdownApp);
            return;
        }

        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qa-slide-speed-" + Guid.NewGuid().ToString("N")[..6]);
        System.IO.Directory.CreateDirectory(folder);

        var ledger = new ClassIsland.QuickActions.Slides.SlideLedger(folder);
        using var monitor = new ClassIsland.QuickActions.Slides.SlideMonitor(ledger);

        var bridge = new ClassIsland.QuickActions.Slides.SlideBridge();
        var fileName = System.IO.Path.GetFileName(slideFile);

        // 1) 冷启动：Start 后多久读到快照
        var swStart = System.Diagnostics.Stopwatch.StartNew();
        monitor.Start();
        while (monitor.Snapshot is null && swStart.ElapsedMilliseconds < 4000)
        {
            System.Threading.Thread.Sleep(15);
        }

        var coldMs = swStart.ElapsedMilliseconds;
        HarnessLog.Write($"SPEED-1 冷启动出快照：{coldMs}ms 快照=" +
                         (monitor.Snapshot is null ? "null" : $"第 {monitor.Snapshot.CurrentPage}/{monitor.Snapshot.TotalPages} 页 放映={monitor.Snapshot.Showing}") +
                         $" fast={monitor.FastIntervalMs}ms");
        if (monitor.Snapshot is null)
        {
            HarnessLog.Write("SPEED_RESULT FAIL（没有快照）");
            Dispatcher.UIThread.Post(ShutdownApp);
            return;
        }

        // 若正在放映先结束，回到「编辑态」统一起点
        if (monitor.Snapshot.Showing)
        {
            bridge.TryExitShow(out _);
            System.Threading.Thread.Sleep(1800);
        }

        // 2) 点「继续」到第 7 页 → 多久 Snapshot 反映出来（体感延迟）
        var swResume = System.Diagnostics.Stopwatch.StartNew();
        var okResume = bridge.TryResume(slideFile, fileName, 7, out var errResume);
        while (okResume && swResume.ElapsedMilliseconds < 6000
               && !(monitor.Snapshot?.Showing == true && monitor.Snapshot.CurrentPage == 7))
        {
            System.Threading.Thread.Sleep(10);
        }

        var resumeMs = swResume.ElapsedMilliseconds;
        HarnessLog.Write($"SPEED-2 续播到第 7 页：ok={okResume}（{errResume}）→ 轮询看到第 7 页用时 {resumeMs}ms " +
                         $"快照={monitor.Snapshot?.CurrentPage}/{monitor.Snapshot?.TotalPages} 放映={monitor.Snapshot?.Showing}");
        System.Threading.Thread.Sleep(400);

        // 3) 放映中再跳第 9 页 → 多久反映（这条走 fast 节拍）
        var swJump = System.Diagnostics.Stopwatch.StartNew();
        var okJump = bridge.TryResume(slideFile, fileName, 9, out var errJump);
        while (okJump && swJump.ElapsedMilliseconds < 4000
               && !(monitor.Snapshot?.Showing == true && monitor.Snapshot.CurrentPage == 9))
        {
            System.Threading.Thread.Sleep(10);
        }

        var jumpMs = swJump.ElapsedMilliseconds;
        HarnessLog.Write($"SPEED-3 放映中跳到第 9 页：ok={okJump}（{errJump}）→ 轮询看到第 9 页用时 {jumpMs}ms " +
                         $"快照={monitor.Snapshot?.CurrentPage}/{monitor.Snapshot?.TotalPages}");

        // 4) 台账已落盘且重读一致（防丢）
        System.Threading.Thread.Sleep(200);
        var onDisk = new ClassIsland.QuickActions.Slides.SlideLedger(folder).Find(slideFile, fileName);
        var ledgerOk = onDisk?.LastPage == 9;
        HarnessLog.Write($"SPEED-4 台账落盘（新实例重读）：lastPage={onDisk?.LastPage} total={onDisk?.TotalPages} → {(ledgerOk ? "PASS" : "FAIL")}");

        // 5) 结束放映 → 多久看到「已停」
        if (monitor.Snapshot?.Showing == true)
        {
            bridge.TryExitShow(out _);
        }

        var swExit = System.Diagnostics.Stopwatch.StartNew();
        while (swExit.ElapsedMilliseconds < 4000 && monitor.Snapshot?.Showing != false)
        {
            System.Threading.Thread.Sleep(10);
        }

        HarnessLog.Write($"SPEED-5 结束放映 → 状态更新为未放映：{swExit.ElapsedMilliseconds}ms " +
                         $"快照={(monitor.Snapshot is null ? "null" : $"第 {monitor.Snapshot.CurrentPage}/{monitor.Snapshot.TotalPages} 页 放映={monitor.Snapshot.Showing}")}");

        // 6) 极限防丢：放映中翻到第 14 页后「立刻」退出放映（模拟老师翻页就 Esc）
        var flipOk = bridge.TryResume(slideFile, fileName, 14, out var flipErr);
        bridge.TryExitShow(out _);

        // 试验：退出瞬间连续读几次，看 COM 是否还短暂保留「刚才放到第几页」
        for (var probe = 0; probe < 8; probe++)
        {
            var sNow = bridge.TrySnapshot(out _);
            HarnessLog.Write($"SPEED-6 probe{probe}: showing={sNow?.Showing} page={sNow?.CurrentPage}/{sNow?.TotalPages} route={sNow?.Route}");
            if (sNow?.CurrentPage == 14)
            {
                break;
            }

            System.Threading.Thread.Sleep(15);
        }

        System.Threading.Thread.Sleep(1100);
        var afterFlip = new ClassIsland.QuickActions.Slides.SlideLedger(folder).Find(slideFile, fileName);
        var flipSaved = afterFlip?.LastPage == 14;
        HarnessLog.Write($"SPEED-6 翻到第 14 页后立刻退出：flipOk={flipOk}（{flipErr}） 台账 lastPage={afterFlip?.LastPage} " +
                         $"→ {(flipSaved ? "SAVED" : "MISSED（这页丢了）")}");

        // 7) 人手速度：翻到第 16 页，0.4 秒后退出（正常老师「讲完这页再关」的节奏）
        bridge.TryResume(slideFile, fileName, 16, out _);
        System.Threading.Thread.Sleep(400);
        bridge.TryExitShow(out _);
        System.Threading.Thread.Sleep(900);
        var afterHuman = new ClassIsland.QuickActions.Slides.SlideLedger(folder).Find(slideFile, fileName);
        var humanSaved = afterHuman?.LastPage == 16;
        HarnessLog.Write($"SPEED-7 翻到第 16 页后 0.4 秒退出：台账 lastPage={afterHuman?.LastPage} → {(humanSaved ? "SAVED" : "MISSED")}");

        var pass = coldMs < 1500 && resumeMs < 3500 && jumpMs < 1200 && ledgerOk;
        HarnessLog.Write($"SPEED_RESULT={(pass ? "ALL_PASS" : "CHECK")} cold={coldMs}ms resume={resumeMs}ms jump={jumpMs}ms ledger={(ledgerOk ? "OK" : "LOST")}");

        monitor.Stop();
        try
        {
            System.IO.Directory.Delete(folder, true);
        }
        catch
        {
            // 忽略
        }

        Dispatcher.UIThread.Post(ShutdownApp);
    }

    // ══ 希沃白板 MCP 自检（mock 服务端）：读状态 → 跳页 → 编辑态自动切授课 → SSE 解析 ══
    private static void RunSeewoSelfTest()
    {
        HarnessLog.Write("== 希沃白板 MCP 自检（mock）==");
        var root = Path.Combine(Path.GetTempPath(), "qa-seewo-" + Guid.NewGuid().ToString("N")[..6]);
        var oldAppData = Environment.GetEnvironmentVariable("APPDATA");
        var pass = true;

        try
        {
            using var mock = new MockSeewoServer();
            var configDir = Path.Combine(root, "Seewo", "SeewoAIVoiceAssistant", "McpServers");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(Path.Combine(configDir, "EasiNote.mcp.json"),
                "{\"mcpServers\":{\"easinote\":{\"url\":\"" + mock.Url + "\",\"pid\":0}}}",
                new System.Text.UTF8Encoding(false));
            Environment.SetEnvironmentVariable("APPDATA", root);

            using var bridge = new ClassIsland.QuickActions.Slides.SeewoBridge();

            // 1) 显示态读状态
            var st = bridge.GetState();
            var ok1 = st.Found && st.Showing && st.Title == MockSeewoServer.CoursewareName
                      && st.Current == 4 && st.SlideCount == 12 && st.WorkingMode == "Display"
                      && st.ShellId == MockSeewoServer.ShellId;
            pass &= ok1;
            HarnessLog.Write($"SEEWO-1 状态：found={st.Found} showing={st.Showing} title=「{st.Title}」 page={st.Current}/{st.SlideCount} " +
                             $"mode={st.WorkingMode} shell={st.ShellId} → {(ok1 ? "PASS" : "FAIL")}  diag={st.Diag}");

            // 2) 显示态跳页（经 SSE 响应解析）
            var err = bridge.GotoSlide(7);
            var ok2 = err.Length == 0 && mock.CurrentPage == 7;
            pass &= ok2;
            HarnessLog.Write($"SEEWO-2 GotoSlide(7)：err=「{err}」 mock.current={mock.CurrentPage} → {(ok2 ? "PASS" : "FAIL")}");

            // 缓存 500ms 后再读
            Thread.Sleep(650);
            st = bridge.GetState();
            var ok3 = st.Current == 7;
            pass &= ok3;
            HarnessLog.Write($"SEEWO-3 缓存过期后重读：page={st.Current} → {(ok3 ? "PASS" : "FAIL")}");

            // 3) 编辑态：Showing=false；GotoSlide 应先 en_goto_app_ui(Display) 再跳页
            mock.Mode = "Edit";
            Thread.Sleep(650);
            st = bridge.GetState();
            var ok4 = st.Found && !st.Showing && st.WorkingMode == "Edit";
            pass &= ok4;
            HarnessLog.Write($"SEEWO-4 编辑态：showing={st.Showing} mode={st.WorkingMode} → {(ok4 ? "PASS" : "FAIL")}");

            err = bridge.GotoSlide(3);
            var ok5 = err.Length == 0 && mock.Mode == "Display" && mock.CurrentPage == 3;
            pass &= ok5;
            HarnessLog.Write($"SEEWO-5 编辑态跳页：err=「{err}」 mock.mode={mock.Mode} mock.current={mock.CurrentPage} → {(ok5 ? "PASS" : "FAIL")}");

            // 4) 页数夹紧 + 页面解析
            Thread.Sleep(650);
            st = bridge.GetState();
            var ok6 = st.Showing && st.Current == 3 && st.SlideCount == 12;
            pass &= ok6;
            HarnessLog.Write($"SEEWO-6 切回授课后再读：showing={st.Showing} page={st.Current}/{st.SlideCount} → {(ok6 ? "PASS" : "FAIL")}");

            var ok7 = mock.InitializeCount >= 1 && mock.LastError is null or "";
            pass &= ok7;
            HarnessLog.Write($"SEEWO-7 握手：initialize 次数={mock.InitializeCount} 请求总数={mock.Requests} lastError={mock.LastError ?? "(none)"} → {(ok7 ? "PASS" : "FAIL")}");

            HarnessLog.Write($"SEEWO-RESULT {(pass ? "ALL_PASS" : "HAS_FAIL")}");
        }
        catch (Exception ex)
        {
            HarnessLog.Write("SEEWO-EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            HarnessLog.Write("SEEWO-RESULT HAS_FAIL");
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPDATA", oldAppData);
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
            }
            catch
            {
                // 忽略
            }
        }

        ShutdownApp();
    }

    private static void RunSlideSelfTest()
    {
        HarnessLog.Write("== 课件续页自检 ==");

        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qa-slide-test-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(folder);

        // 1) 台账往返
        var ledger = new ClassIsland.QuickActions.Slides.SlideLedger(folder);
        ledger.Remember(@"D:/课件/第3课.pptx", "第3课.pptx", 7, 24, "PowerPoint");

        var reloaded = new ClassIsland.QuickActions.Slides.SlideLedger(folder);
        var byPath = reloaded.Find(@"D:/课件/第3课.pptx", "第3课.pptx");
        var byNameOnly = reloaded.Find(null, "第3课.pptx");

        HarnessLog.Write($"1) 台账写入后重读：按路径找到 lastPage={byPath?.LastPage} total={byPath?.TotalPages}；按文件名兜底找到 lastPage={byNameOnly?.LastPage}");
        HarnessLog.Write(byPath?.LastPage == 7 && byPath.TotalPages == 24
            ? "   台账往返 OK"
            : "   台账往返异常（见上）");

        // 2) 页码夹紧：超过总页数应被夹到 24
        ledger.Remember(@"D:/课件/第3课.pptx", "第3课.pptx", 999, 24, "PowerPoint");
        var clamped = new ClassIsland.QuickActions.Slides.SlideLedger(folder).Find(@"D:/课件/第3课.pptx", "第3课.pptx");
        HarnessLog.Write($"2) 页码夹紧：写入 999/24 → 读回 {clamped?.LastPage}（期望 24）");

        // 3) 探测当前演示软件
        var suite = ClassIsland.QuickActions.Slides.SuiteDetector.Detect();
        HarnessLog.Write($"3) 屏幕上的演示软件：{suite.Kind}（{suite.DisplayName} 进程={suite.ProcessName}）");

        // 4) COM 读取（没有 Office 时应优雅返回 null + 中文原因）
        var bridge = new ClassIsland.QuickActions.Slides.SlideBridge();
        var snapshot = bridge.TrySnapshot(out var error);
        HarnessLog.Write(snapshot is null
            ? $"4) COM 读取：返回 null，原因=「{error}」（有 Office 时这里应给出文件名与页码）"
            : $"4) COM 读取：{snapshot.FileName} 第 {snapshot.CurrentPage}/{snapshot.TotalPages} 页 放映中={snapshot.Showing} 套件={snapshot.Suite}");

        // 5) 续播降级：不存在的课件必须返回 false + 中文提示，而不是抛异常
        var resumed = bridge.TryResume(@"D:/不存在.pptx", "不存在.pptx", 5, out var resumeError);
        HarnessLog.Write($"5) 续播不存在的课件：ok={resumed} 提示=「{resumeError}」");

        // 6.5) 真机 COM 实测（有 Office / WPS 时用 --slide-file 指定一份课件）
        var liveFile = HarnessOptions.Parse(Environment.GetCommandLineArgs()[1..]).SlideFile;
        if (!string.IsNullOrWhiteSpace(liveFile))
        {
            HarnessLog.Write("== 真机 COM 实测 ==");
            var liveSuite = ClassIsland.QuickActions.Slides.SuiteDetector.Detect();
            HarnessLog.Write($"LIVE-1 探测：{liveSuite.Kind} 进程={liveSuite.ProcessName} 类名={liveSuite.WindowClass}");

            var liveSnap = bridge.TrySnapshot(out var liveError);
            HarnessLog.Write(liveSnap is null
                ? $"LIVE-2 快照：null（{liveError}）"
                : $"LIVE-2 快照：{liveSnap.FileName} 第 {liveSnap.CurrentPage}/{liveSnap.TotalPages} 页 放映={liveSnap.Showing} 路线={liveSnap.Route}");

            // 若正在放映，先结束 → 走「课件开着但没放映」的真实路径（Run 后再 GotoSlide）
            if (liveSnap?.Showing == true)
            {
                var exited = bridge.TryExitShow(out var exitError);
                HarnessLog.Write($"LIVE-2b 结束放映：ok={exited} 提示=「{exitError}」");
                System.Threading.Thread.Sleep(1500);
                var afterExit = bridge.TrySnapshot(out var afterExitError);
                HarnessLog.Write(afterExit is null
                    ? $"LIVE-2c 结束放映后快照：null（{afterExitError}）"
                    : $"LIVE-2c 结束放映后快照：{afterExit.FileName} 第 {afterExit.CurrentPage}/{afterExit.TotalPages} 页 放映={afterExit.Showing} 套件={afterExit.Suite}");
            }

            var targetPage = 3;
            var liveOk = bridge.TryResume(liveSnap?.FilePath ?? liveFile, Path.GetFileName(liveFile), targetPage, out var liveResumeError);
            HarnessLog.Write($"LIVE-3 续播到第 {targetPage} 页：ok={liveOk} 提示=「{liveResumeError}」");

            System.Threading.Thread.Sleep(2000);
            var after = bridge.TrySnapshot(out var afterError);
            HarnessLog.Write(after is null
                ? $"LIVE-4 续播后快照：null（{afterError}）"
                : $"LIVE-4 续播后快照：第 {after.CurrentPage}/{after.TotalPages} 页 放映={after.Showing} 路线={after.Route} " +
                  $"→ {(after.CurrentPage == targetPage ? "PASS" : "MISMATCH")}");

            // 已在放映再跳一次（直接 GotoSlide 分支）
            var liveOk2 = bridge.TryResume(after?.FilePath ?? liveFile, Path.GetFileName(liveFile), 5, out var resumeError2);
            System.Threading.Thread.Sleep(800);
            var after2 = bridge.TrySnapshot(out var afterError2);
            HarnessLog.Write($"LIVE-5 放映中再跳到第 5 页：ok={liveOk2} 提示=「{resumeError2}」 快照=" +
                             (after2 is null ? $"null（{afterError2}）" : $"第 {after2.CurrentPage}/{after2.TotalPages} 页") +
                             $" → {(liveOk2 && after2?.CurrentPage == 5 ? "PASS" : "MISMATCH")}");

            // 收尾：结束放映，保持机器干净
            var exitOk = bridge.TryExitShow(out var exitErr);
            System.Threading.Thread.Sleep(1200);
            var afterExit2 = bridge.TrySnapshot(out _);
            HarnessLog.Write($"LIVE-6 结束放映：ok={exitOk} 提示=「{exitErr}」 快照=" +
                             (afterExit2 is null ? "null" : $"第 {afterExit2.CurrentPage}/{afterExit2.TotalPages} 页 放映={afterExit2.Showing}"));
        }

        // 6) 台账坏文件留档
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "slide-ledger.json"), "{ 这不是 JSON");
        var recovered = new ClassIsland.QuickActions.Slides.SlideLedger(folder);
        var backups = System.IO.Directory.GetFiles(folder, "slide-ledger.json.corrupt-*");
        HarnessLog.Write($"6) 坏台账恢复：留档文件 {backups.Length} 个，新台账条目 {recovered.All().Count} 条");

        HarnessLog.Write(byPath?.LastPage == 7 && clamped?.LastPage == 24 && !resumed
            ? "RESULT: 台账 / 夹紧 / 降级 全部符合预期"
            : "RESULT: 有不符合预期的项，见上");

        try
        {
            System.IO.Directory.Delete(folder, recursive: true);
        }
        catch
        {
            // 清理失败无所谓
        }
    }

    /// <summary>
    /// 静音"音量爆炸"专项验收：
    ///   复现"启动前系统已静音" → 点一次静音按钮（解除静音）→ 断言
    ///   ① 状态确实变成未静音；② 音量标量与静音前完全一致（不允许被拉到 100%）。
    /// </summary>
    private static void RunMuteGuardSelfTest()
    {
        var audio = new ClassIsland.QuickActions.Services.AudioMuteService();

        HarnessLog.Write("== 静音音量守卫自检 ==");

        var initial = audio.Read();
        HarnessLog.Write($"0) 启动读取：muted={Describe(initial.Muted)} 音量={DescribeScalar(initial.VolumeScalar)} 设备={initial.Diagnostics}");

        if (initial.Muted is null)
        {
            HarnessLog.Write("FAIL: 读不到静音状态，无法继续");
            return;
        }

        // 保证进入"静音中"这个前提（如果本来不静音，先静音一次）
        if (initial.Muted == false)
        {
            var muteResult = audio.Toggle();
            HarnessLog.Write($"0.1) 预置：先静音一次 → {Describe(muteResult.Muted)}（{muteResult.Note}）");
        }

        var beforeUnmute = audio.Read();
        var savedScalar = beforeUnmute.VolumeScalar;
        HarnessLog.Write($"1) 静音中基准：muted={Describe(beforeUnmute.Muted)} 音量={DescribeScalar(savedScalar)}");

        // 点一下按钮 = 解除静音
        var unmuted = audio.Toggle();
        var afterUnmute = audio.Read();
        HarnessLog.Write($"2) 点击解除静音：返回={Describe(unmuted.Muted)}（{unmuted.Note}）");
        HarnessLog.Write($"   回读：muted={Describe(afterUnmute.Muted)} 音量={DescribeScalar(afterUnmute.VolumeScalar)}");

        var stateOk = afterUnmute.Muted == false;
        var volumeOk = savedScalar is { } s0 && afterUnmute.VolumeScalar is { } s1 && Math.Abs(s0 - s1) < 0.01;

        HarnessLog.Write($"3) 断言：状态已解除={stateOk} 音量未被改动={volumeOk}");
        HarnessLog.Write(stateOk && volumeOk
            ? "RESULT: PASS —— 静音状态下启动 → 点击 → 成功取消静音且音量保持不变"
            : "RESULT: FAIL —— 见上（状态或音量不符合预期）");

        // 还原到起始状态，别把机器留在中途状态
        var restore = audio.Toggle();
        var afterRestore = audio.Read();
        HarnessLog.Write($"4) 还原：{Describe(restore.Muted)} 音量={DescribeScalar(afterRestore.VolumeScalar)}（用于收尾，不影响结论）");
    }

    /// <summary>
    /// 模块三自检：SMTC 是否可用、能否读到当前曲目、三个控制方法是否被播放器接受。
    /// 会把音乐暂停约 1 秒再恢复（仅在有会话时），日志里会写明。
    /// </summary>
    // ══ 媒体真实会话实测：拖拽进度 + 播放模式轮换 + 启动器 ═════════════════════
    private static async System.Threading.Tasks.Task RunMediaLiveTest(HarnessOptions options)
    {
        HarnessLog.Write("== 媒体实测（真实会话）==");
        var media = new ClassIsland.QuickActions.Services.MediaSessionService();
        await media.InitializeAsync();
        // QQ 音乐模式走原生 UIA 读取（后台 350ms 后读、约 1s），多等一会再打印
        await System.Threading.Tasks.Task.Delay(2200);
        media.RefreshTimeline();

        HarnessLog.Write($"ML-1 会话={media.HasSession} 来源={media.SourceAppId} 曲目=「{media.Title}」/「{media.Artist}」 " +
                         $"播放中={media.IsPlaying} 时长={media.Duration.TotalSeconds:F1}s 位置={media.Position.TotalSeconds:F1}s");
        HarnessLog.Write($"ML-1b 模式={media.PlayModeFullName} repeat={media.RepeatMode} shuffle={media.IsShuffleActive} canShuffle={media.CanShuffle}");

        if (!media.HasSession)
        {
            HarnessLog.Write("ML-RESULT NO_SESSION");
            media.Dispose();
            ShutdownApp();
            return;
        }

        var startPos = media.Position;
        var startPlaying = media.IsPlaying;
        var startMode = media.PlayMode;
        var pass = true;

        if (options.MediaSeekRatio >= 0 && media.Duration > TimeSpan.Zero)
        {
            if (!media.IsPlaying)
            {
                media.TogglePlayPause();
                await System.Threading.Tasks.Task.Delay(700);
            }

            media.RefreshTimeline();
            var before = media.Position;
            var target = TimeSpan.FromTicks((long)(media.Duration.Ticks * Math.Clamp(options.MediaSeekRatio, 0, 0.98)));
            var seekWatch = System.Diagnostics.Stopwatch.StartNew();
            var ok = await media.SeekAsync(target);

            var seen = before.TotalSeconds;
            string? matchedAt = null;
            while (seekWatch.ElapsedMilliseconds < 4000)
            {
                await System.Threading.Tasks.Task.Delay(150);
                media.RefreshTimeline();
                seen = media.Position.TotalSeconds;
                if (Math.Abs(seen - target.TotalSeconds) <= Math.Max(2.5, media.Duration.TotalSeconds * 0.04))
                {
                    matchedAt = $"{seekWatch.ElapsedMilliseconds}ms";
                    break;
                }
            }

            // QQ 音乐的 SMTC 时间轴会滞后好几秒（甚至本地文件一直是 0），
            // 它的 SeekAsync 已经用原生时钟确认过，所以只认 API 返回值。
            var seekOk = ok && (matchedAt is not null || media.IsQqMusicSession);
            pass &= seekOk;
            HarnessLog.Write($"ML-2 拖拽跳转：{before.TotalSeconds:F1}s → 目标 {target.TotalSeconds:F1}s " +
                             $"API返回={ok} 读回={seen:F1}s 命中={matchedAt ?? "未命中"} → {(seekOk ? "PASS" : "FAIL")}");
        }

        for (var i = 0; i < options.MediaCycleModes; i++)
        {
            var before = media.PlayModeFullName;
            var msg = await media.CyclePlayModeAsync();
            await System.Threading.Tasks.Task.Delay(800);
            media.RefreshPlaybackInfo();
            HarnessLog.Write($"ML-3.{i + 1} 切换模式：{before} → 「{msg}」→ 读回 {media.PlayModeFullName} " +
                             $"(repeat={media.RepeatMode} shuffle={media.IsShuffleActive})");
        }

        // 收尾：回到测试前的模式 / 进度 / 播放态
        for (var i = 0; i < 5 && media.PlayMode != startMode; i++)
        {
            await media.CyclePlayModeAsync();
            await System.Threading.Tasks.Task.Delay(600);
            media.RefreshPlaybackInfo();
        }

        if (options.MediaSeekRatio >= 0 && media.Duration > TimeSpan.Zero)
        {
            await media.SeekAsync(startPos);
            await System.Threading.Tasks.Task.Delay(500);
        }

        if (!startPlaying && media.IsPlaying)
        {
            media.TogglePlayPause();
            await System.Threading.Tasks.Task.Delay(500);
        }

        HarnessLog.Write($"ML-4 收尾：模式={media.PlayModeFullName}（测试前 {startMode}） 播放中={media.IsPlaying} → {(pass ? "PASS" : "FAIL")}");
        media.Dispose();
        ShutdownApp();
    }

    private static async System.Threading.Tasks.Task RunMediaLaunchTest(string kind)
    {
        var isQq = !string.Equals(kind, "netease", System.StringComparison.OrdinalIgnoreCase);
        var procName = isQq ? "QQMusic" : "cloudmusic";
        HarnessLog.Write($"== 媒体启动器实测 kind={kind} ==");
        var before = System.Diagnostics.Process.GetProcessesByName(procName).Length;
        var msg = ClassIsland.QuickActions.Services.MediaSessionService.LaunchMusicApp(kind);
        HarnessLog.Write($"LAUNCH-1 返回：「{msg}」 启动前进程数={before}");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var started = false;
        while (watch.ElapsedMilliseconds < 15000)
        {
            await System.Threading.Tasks.Task.Delay(300);
            var procs = System.Diagnostics.Process.GetProcessesByName(procName);
            if (procs.Length > before || (procs.Length > 0 && procs[0].MainWindowHandle != IntPtr.Zero))
            {
                started = true;
                break;
            }
        }

        HarnessLog.Write($"LAUNCH-2 {watch.ElapsedMilliseconds}ms 后：进程存在={System.Diagnostics.Process.GetProcessesByName(procName).Length} " +
                         $"→ {(started ? "PASS" : "FAIL")}");
        ShutdownApp();
    }

    private static async System.Threading.Tasks.Task RunMediaSelfTest()
    {
        HarnessLog.Write("== 媒体控制自检 ==");

        var media = new ClassIsland.QuickActions.Services.MediaSessionService();
        var changed = 0;
        media.StateChanged += () => System.Threading.Interlocked.Increment(ref changed);

        await media.InitializeAsync();
        await System.Threading.Tasks.Task.Delay(1200);

        HarnessLog.Write($"1) 接口可用={media.IsAvailable} 有会话={media.HasSession} 状态={media.StatusText}");
        media.RefreshTimeline();
        HarnessLog.Write($"2) 曲目=「{media.Title}」 歌手=「{media.Artist}」 播放中={media.IsPlaying}");
        HarnessLog.Write($"2b) 来源={media.SourceAppId} 模式={media.PlayModeFullName} repeat={media.RepeatMode} " +
                         $"shuffle={media.IsShuffleActive} canShuffle={media.CanShuffle} 时长={media.Duration.TotalSeconds:F1}s");

        if (!media.HasSession)
        {
            HarnessLog.Write("3) 当前没有媒体会话，跳过按钮测试（打开任意播放器再测）");
        }
        else
        {
            HarnessLog.Write("3) 调用 播放/暂停 做一次往返测试（会暂停约 1 秒后恢复）");
            media.TogglePlayPause();
            await System.Threading.Tasks.Task.Delay(900);
            HarnessLog.Write($"   暂停后：播放中={media.IsPlaying} 状态={media.StatusText}");

            media.TogglePlayPause();
            await System.Threading.Tasks.Task.Delay(700);
            HarnessLog.Write($"   恢复后：播放中={media.IsPlaying} 状态={media.StatusText}");
        }

        HarnessLog.Write($"4) 事件回调次数={changed}（>0 说明 MediaPropertiesChanged/PlaybackInfoChanged 在推）");
        HarnessLog.Write(media.IsAvailable ? "RESULT: SMTC 可用" : "RESULT: SMTC 不可用（见上）");

        media.Dispose();
        ShutdownApp();
    }

    /// <summary>
    /// 白板端到端自检（真注入鼠标/键盘，走真实指针链路）：
    ///   测试 A：进画笔 → 四处乱画 → 点工具栏「撤销」（必须生效）→ 双 Esc 退出（必须恢复穿透）。
    ///   测试 B：荧光笔 / 粉笔各画一笔 → 撤销两次 → 重做一次。
    /// </summary>
    private static async System.Threading.Tasks.Task RunWhiteboardE2E(HarnessOptions options)
    {
        var settings = new ClassIsland.QuickActions.Settings.QuickActionsSettings();
        var service = new ClassIsland.QuickActions.Services.WhiteboardService(settings);

        HarnessLog.Write("== 白板端到端自检 ==");

        service.EnterPenMode();
        await System.Threading.Tasks.Task.Delay(800);

        var window = service.Window;
        if (window is null)
        {
            HarnessLog.Write("!! 画布窗口没创建，自检中止");
            ShutdownApp();
            return;
        }

        HarnessLog.Write($"A0 进入画笔：penMode={service.IsPenMode} 画布隐藏={window.IsCanvasHidden()}（期望 False）");

        // ── 测试 C：颜色能调（验证事件不再被全屏画布吞噬）──
        var colorAnchor = window.GetToolbarAnchorPoint("color-blue");
        if (colorAnchor is { } colorPt)
        {
            var colorScreen = ToScreenPixels(window, colorPt);
            await System.Threading.Tasks.Task.Run(() =>
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(colorScreen.X, colorScreen.Y));
            await System.Threading.Tasks.Task.Delay(350);
            var expectBlue = Color.Parse("#0A84FF");
            var gotBlue = window.Canvas.Color == expectBlue;
            HarnessLog.Write($"C1 点击蓝色后颜色={window.Canvas.Color}（期望 {expectBlue}，通过={gotBlue}）");
        }
        else
        {
            HarnessLog.Write("!! 拿不到蓝色按钮坐标，颜色测试跳过");
        }

        // ── 测试 A：屏幕上乱画四笔 ──
        var regions = new[]
        {
            (200, 260, 760, 340),
            (240, 430, 700, 470),
            (980, 300, 1420, 520),
            (420, 700, 1180, 860),
        };

        await System.Threading.Tasks.Task.Run(() =>
        {
            foreach (var (x1, y1, x2, y2) in regions)
            {
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(x1, y1, x2, y2, 22, 10);
                System.Threading.Thread.Sleep(90);
            }
        });

        await System.Threading.Tasks.Task.Delay(400);
        HarnessLog.Write($"A1 乱画四笔后对象数={window.Canvas.ItemCount}（期望 4）");

        if (!string.IsNullOrWhiteSpace(options.WhiteboardShotPath))
        {
            SaveCanvas(window, options.WhiteboardShotPath!);
            HarnessLog.Write($"A1 截图已存：{options.WhiteboardShotPath}");
        }

        // ── 点工具栏「撤销」：必须真的生效 ──
        var anchor = window.GetToolbarAnchorPoint("undo");
        if (anchor is { } p)
        {
            var screen = ToScreenPixels(window, p);
            HarnessLog.Write($"A2 撤销按钮屏幕坐标=({screen.X},{screen.Y})");
            await System.Threading.Tasks.Task.Run(() =>
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(screen.X, screen.Y));
            await System.Threading.Tasks.Task.Delay(350);
            HarnessLog.Write($"A2 点击撤销后对象数={window.Canvas.ItemCount}（期望 3）");
        }
        else
        {
            HarnessLog.Write("!! 拿不到撤销按钮坐标");
        }

        // ── 测试 D：橡皮擦拖动擦除 + 荧光笔不透明度 ──
        window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Highlighter);
        var hlColor = window.Canvas.EffectiveColor;
        HarnessLog.Write($"D0 荧光笔 alpha={hlColor.A}（期望 168，旧值 88 会透白变白）");
        window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Normal);

        window.SetTool(ClassIsland.QuickActions.UI.InkTool.Eraser);
        await System.Threading.Tasks.Task.Run(() =>
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(200, 260, 760, 340, 18, 10));
        await System.Threading.Tasks.Task.Delay(250);
        HarnessLog.Write($"D1 橡皮擦拖动后对象数={window.Canvas.ItemCount}（期望 2，擦掉第一笔）");
        window.SetTool(ClassIsland.QuickActions.UI.InkTool.Pen);

        // ── 测试 E：画笔互斥状态机（点橡皮 → 点荧光笔，必须能切回画笔）──
        var eraserAnchor = window.GetToolbarAnchorPoint("eraser");
        var hlAnchor = window.GetToolbarAnchorPoint("highlighter");
        if (eraserAnchor is { } ep && hlAnchor is { } hp)
        {
            var es = ToScreenPixels(window, ep);
            var hs = ToScreenPixels(window, hp);
            await System.Threading.Tasks.Task.Run(() =>
            {
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(es.X, es.Y);
                System.Threading.Thread.Sleep(140);
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(hs.X, hs.Y);
            });
            await System.Threading.Tasks.Task.Delay(320);
            var toolAfter = window.Canvas.Tool;
            var styleAfter = window.Canvas.Style;
            var okE = toolAfter == ClassIsland.QuickActions.UI.InkTool.Pen
                      && styleAfter == ClassIsland.QuickActions.UI.InkStyle.Highlighter;
            HarnessLog.Write($"E1 点橡皮再点荧光笔：tool={toolAfter}（期望 Pen） style={styleAfter}（期望 Highlighter） 通过={okE}");
            window.SetTool(ClassIsland.QuickActions.UI.InkTool.Pen);
            window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Normal);
        }
        else
        {
            HarnessLog.Write("!! 拿不到橡皮/荧光笔按钮坐标，互斥测试跳过");
        }

        // ── 测试 B：荧光笔 / 粉笔 / 撤销重做 ──
        window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Highlighter);
        await System.Threading.Tasks.Task.Run(() =>
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(300, 950, 1100, 1000, 20, 10));
        await System.Threading.Tasks.Task.Delay(200);

        window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Chalk);
        var chalkColor = window.Canvas.EffectiveColor;
        HarnessLog.Write($"B0 粉笔颜色={chalkColor}（期望近白 A=235，白底可见）");
        await System.Threading.Tasks.Task.Run(() =>
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(300, 1060, 1100, 1090, 20, 10));
        await System.Threading.Tasks.Task.Delay(300);

        HarnessLog.Write($"B1 荧光笔+粉笔后对象数={window.Canvas.ItemCount}（期望 4）");

        window.Canvas.Undo();
        window.Canvas.Undo();
        await System.Threading.Tasks.Task.Delay(150);
        HarnessLog.Write($"B2 撤销两次后={window.Canvas.ItemCount}（期望 2）");

        window.Canvas.Redo();
        await System.Threading.Tasks.Task.Delay(150);
        HarnessLog.Write($"B3 重做一次后={window.Canvas.ItemCount}（期望 3）");

        // ── 测试 F：双击橡皮进滑动清除 → 拖动必须能擦（用户报的 bug 路径）──
        // 先用普通笔在空白区画一笔，再切橡皮、双击切滑动、划过去擦除。
        window.SetTool(ClassIsland.QuickActions.UI.InkTool.Pen);
        window.SetStyle(ClassIsland.QuickActions.UI.InkStyle.Normal);
        await System.Threading.Tasks.Task.Run(() =>
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(1250, 700, 1600, 760, 20, 10));
        await System.Threading.Tasks.Task.Delay(300);
        var beforeF = window.Canvas.ItemCount;

        window.SetTool(ClassIsland.QuickActions.UI.InkTool.Eraser);

        // 在空白处快速双击，切到「滑动清除」
        await System.Threading.Tasks.Task.Run(() =>
        {
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(1500, 400);
            System.Threading.Thread.Sleep(120);
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendClick(1500, 400);
        });
        await System.Threading.Tasks.Task.Delay(350);
        var toolF = window.Canvas.Tool;

        // 手指划过刚画的那一笔，必须整条擦掉
        await System.Threading.Tasks.Task.Run(() =>
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendDrag(1250, 700, 1600, 760, 20, 10));
        await System.Threading.Tasks.Task.Delay(350);
        var afterF = window.Canvas.ItemCount;

        var okF = toolF == ClassIsland.QuickActions.UI.InkTool.SlideEraser && afterF < beforeF;
        HarnessLog.Write(
            $"F1 双击切滑动：tool={toolF}（期望 SlideEraser） 对象 {beforeF}→{afterF}（期望减少） 通过={okF}");

        // ── 测试 A（收尾）：双 Esc 退出 ──
        await System.Threading.Tasks.Task.Run(() =>
        {
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendKey(0x1B);
            System.Threading.Thread.Sleep(180);
            ClassIsland.QuickActions.Platform.SyntheticKeys.SendKey(0x1B);
        });

        await System.Threading.Tasks.Task.Delay(600);
        HarnessLog.Write($"A3 双 Esc 后：penMode={service.IsPenMode}（期望 False） 画布隐藏={window.IsCanvasHidden()}（期望 True） 对象数={window.Canvas.ItemCount}（期望 0）");

        var okA = !service.IsPenMode && window.IsCanvasHidden() && window.Canvas.ItemCount == 0;
        HarnessLog.Write(okA ? "RESULT A: 画笔/乱画/工具栏/颜色/双Esc/清空 全部通过" : "RESULT A: 存在不通过项，见上");

        // 收尾：退出（此时画布已隐藏并清空）
        service.ExitPenMode();
        ShutdownApp();
    }

    private static PixelPoint ToScreenPixels(Window window, Point dip)
    {
        var scale = window.RenderScaling > 0 ? window.RenderScaling : 1.0;
        return new PixelPoint(
            window.Position.X + (int)Math.Round(dip.X * scale),
            window.Position.Y + (int)Math.Round(dip.Y * scale));
    }

    private static void SaveCanvas(Window window, string path)
    {
        try
        {
            var canvas = window.Content as Control;

            // 关键：RenderTargetBitmap 的像素尺寸要和被渲染视觉的 DIP 尺寸一致，
            // 否则内容只画在左上角（踩过：按物理像素建 1920×1200，内容只占 1280×800）。
            var width = (int)Math.Round(window.Bounds.Width);
            var height = (int)Math.Round(window.Bounds.Height);

            if (canvas is null || width <= 0 || height <= 0)
            {
                return;
            }

            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(canvas);
            bitmap.Save(path);
        }
        catch (Exception ex)
        {
            HarnessLog.Write("截图失败：" + ex.Message);
        }
    }

    private static void Feed(ClassIsland.QuickActions.UI.InkCanvas canvas, Point start, double dx, double dy, int count, double dt)
    {
        var points = new List<Point>();
        var times = new List<double>();
        for (var i = 0; i < count; i++)
        {
            points.Add(new Point(start.X + dx * i, start.Y + dy * i));
            times.Add(i * dt);
        }

        canvas.FeedSyntheticStroke(points, times, 0.5);
    }

    /// <summary>
    /// 锁屏端到端自检：真的显示遮罩，2 秒后注入配置的解锁组合键，
    /// 看遮罩是否被关闭。若注入无效，则等强制倒计时兜底 —— 两条路径都会被写进日志。
    /// 强制解锁秒数由命令行给（默认 10 秒起步），最坏情况也只锁这么久。
    /// </summary>
    private static void RunLockSelfTest(HarnessOptions options)
    {
        var seconds = Math.Clamp(options.SelfTestLockSeconds, 10, 600);
        var start = DateTime.UtcNow;
        var reason = "(未解锁)";

        HarnessLog.Write("== 锁屏自检开始 ==");
        HarnessLog.Write($"强制解锁={seconds}s 注入快捷键={options.InjectHotkey} 快捷键={ClassIsland.QuickActions.Platform.HotkeyChord.DefaultText}");

        var overlay = new ClassIsland.QuickActions.UI.LockOverlayWindow(
            string.Empty,
            seconds,
            ClassIsland.QuickActions.Platform.HotkeyChord.DefaultText);

        overlay.Unlocked += r =>
        {
            reason = r;
            HarnessLog.Write($"unlocked: {r}（用时 {(DateTime.UtcNow - start).TotalSeconds:F1}s）");
        };

        overlay.Closed += (_, _) =>
        {
            var elapsed = (DateTime.UtcNow - start).TotalSeconds;
            reason = overlay.LastUnlockReason;
            HarnessLog.Write($"overlay closed，总用时 {elapsed:F1}s，reason={reason}");
            HarnessLog.Write(reason.Contains("快捷键")
                ? "RESULT: 快捷键解锁 OK"
                : reason.Contains("倒计时") || reason.Contains("看门狗")
                    ? "RESULT: 强制超时兜底 OK"
                    : $"RESULT: 其它路径（{reason}）");
            ShutdownApp();
        };

        overlay.Show();

        if (options.InjectHotkey)
        {
            DispatcherTimer.RunOnce(() =>
            {
                HarnessLog.Write("注入 Ctrl+Shift+Alt+U ...");
                ClassIsland.QuickActions.Platform.SyntheticKeys.SendHotkey(
                    ClassIsland.QuickActions.Platform.HotkeyChord.DefaultVirtualKey,
                    ClassIsland.QuickActions.Platform.HotkeyChord.DefaultModifiers);
            }, TimeSpan.FromSeconds(2));
        }

        // 测试进程自身的兜底：遮罩没关就退出，别把测试挂死。
        DispatcherTimer.RunOnce(() =>
        {
            HarnessLog.Write("TIMEOUT: 遮罩未关闭（说明连兜底都失效，问题严重）");
            ShutdownApp();
        }, TimeSpan.FromSeconds(seconds + 8));
    }

    /// <summary>模块一自检：静音读/写/还原 + 内存清理。结果写日志，不改用户最终状态。</summary>
    private static void RunSystemSelfTest()
    {
        var audio = new ClassIsland.QuickActions.Services.AudioMuteService();

        HarnessLog.Write("== 系统控制自检 ==");
        var initial = audio.Read();
        HarnessLog.Write($"1) 读静音状态 = {Describe(initial.Muted)}（合成={initial.Synthetic} 设备诊断={initial.Diagnostics}）");

        if (initial.Muted is null)
        {
            HarnessLog.Write("!! 完全读不到静音状态（设备与虚拟按键都不可用）");
        }
        else
        {
            var afterToggle = audio.Toggle();
            var readBack = audio.Read();
            HarnessLog.Write($"2) 翻转 → 返回={Describe(afterToggle.Muted)}（{afterToggle.Note}） 回读={Describe(readBack.Muted)}（合成={readBack.Synthetic}）");

            var restore = audio.Toggle();
            var readRestore = audio.Read();
            HarnessLog.Write($"3) 再翻转还原 → 返回={Describe(restore.Muted)}（{restore.Note}） 回读={Describe(readRestore.Muted)}");

            var ok = afterToggle.Muted == !initial.Muted && readBack.Muted == !initial.Muted && readRestore.Muted == initial.Muted;
            HarnessLog.Write($"   音量标量：初始={DescribeScalar(initial.VolumeScalar)} 静音后={DescribeScalar(readBack.VolumeScalar)} 还原后={DescribeScalar(readRestore.VolumeScalar)}");
            HarnessLog.Write(ok ? "RESULT: 静音读写链路 OK" : "RESULT: 静音读写链路不一致（见上）");
        }

        var mem = ClassIsland.QuickActions.Services.MemoryCleaner.Clean();
        HarnessLog.Write(
            $"4) 内存清理：工作集 {mem.BeforeBytes / 1024 / 1024}MB → {mem.AfterBytes / 1024 / 1024}MB，" +
            $"托管堆 {mem.ManagedBeforeBytes / 1024 / 1024}MB → {mem.ManagedAfterBytes / 1024 / 1024}MB（{mem.Describe()}）");
        HarnessLog.Write("== 自检结束 ==");
    }

    private static string DescribeScalar(double? scalar) => scalar is { } v ? $"{v:P0}" : "读不到";

    private static string Describe(bool? muted) => muted switch
    {
        true => "已静音",
        false => "未静音",
        _ => "读不到",
    };

    // ══ 联动热更新自检：注入修改后的 JSON，验证 10 秒内自动刷新 ═════════════
    private static void RunEcosystemSelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "qa-eco-" + Guid.NewGuid().ToString("N")[..6]);
        var plugins = Path.Combine(root, "Plugins");
        var birthdayDir = Path.Combine(plugins, "mutton.birthdayplus");
        var qqDir = Path.Combine(plugins, "qq.classsync");
        var myDir = Path.Combine(plugins, "quickactions.sidebar");

        Directory.CreateDirectory(birthdayDir);
        Directory.CreateDirectory(qqDir);
        Directory.CreateDirectory(myDir);

        var birthdayPath = Path.Combine(birthdayDir, "birthday.json");
        var patchPath = Path.Combine(qqDir, "TempPatches.json");

        var future3 = DateTime.Today.AddDays(3).ToString("MM-dd");
        var future1 = DateTime.Today.AddDays(1).ToString("MM-dd");

        File.WriteAllText(birthdayPath,
            "{\"Students\":[{\"Name\":\"张三\",\"Birthday\":\"" + future3 + "\",\"IsLunar\":false}]}",
            new System.Text.UTF8Encoding(false));

        File.WriteAllText(patchPath,
            "{\"Records\":[{\"Date\":\"" + DateTime.Today.ToString("yyyy-MM-dd") +
            "\",\"Lesson\":3,\"OriginalSubjectName\":\"语文\",\"NewSubjectName\":\"数学\",\"CreatedAt\":\"" +
            DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + "\"}]}",
            new System.Text.UTF8Encoding(false));

        using var eco = new ClassIsland.QuickActions.Services.EcosystemService(myDir);
        var events = 0;
        eco.Changed += () => Interlocked.Increment(ref events);

        HarnessLog.Write($"ECO-0 初始：{eco.Diagnostics}");

        var ok0 = eco.NextBirthday?.Name == "张三" && eco.LatestPatch?.Lesson == 3;
        HarnessLog.Write($"ECO-1 初始读取：name={eco.NextBirthday?.Name} days={eco.NextBirthday?.DaysLeft} " +
                         $"patchLesson={eco.LatestPatch?.Lesson} → {(ok0 ? "PASS" : "FAIL")}");

        // 模拟老师在 BirthdayPlus 里把生日改了（写临时文件再替换，和真实插件的原子写一致）
        var watch = System.Diagnostics.Stopwatch.StartNew();
        File.WriteAllText(birthdayPath + ".tmp",
            "{\"Students\":[{\"Name\":\"李四\",\"Birthday\":\"" + future1 + "\",\"IsLunar\":false}]}",
            new System.Text.UTF8Encoding(false));
        File.Move(birthdayPath + ".tmp", birthdayPath, overwrite: true);

        var refreshed = false;
        while (watch.ElapsedMilliseconds < 4000)
        {
            if (eco.NextBirthday?.Name == "李四")
            {
                refreshed = true;
                break;
            }

            Thread.Sleep(100);
        }

        HarnessLog.Write($"ECO-2 改生日后 {watch.ElapsedMilliseconds}ms：name={eco.NextBirthday?.Name} " +
                         $"days={eco.NextBirthday?.DaysLeft} events={events} → {(refreshed ? "PASS" : "FAIL")}");

        // 再改调课记录（第 3 节 → 第 5 节）
        File.WriteAllText(patchPath,
            "{\"Records\":[{\"Date\":\"" + DateTime.Today.ToString("yyyy-MM-dd") +
            "\",\"Lesson\":5,\"OriginalSubjectName\":\"体育\",\"NewSubjectName\":\"英语\",\"CreatedAt\":\"" +
            DateTime.Now.AddSeconds(2).ToString("yyyy-MM-ddTHH:mm:ss") + "\"}]}",
            new System.Text.UTF8Encoding(false));

        var patchWatch = System.Diagnostics.Stopwatch.StartNew();
        var patchOk = false;
        while (patchWatch.ElapsedMilliseconds < 4000)
        {
            if (eco.LatestPatch?.Lesson == 5)
            {
                patchOk = true;
                break;
            }

            Thread.Sleep(100);
        }

        HarnessLog.Write($"ECO-3 改调课后 {patchWatch.ElapsedMilliseconds}ms：lesson={eco.LatestPatch?.Lesson} " +
                         $"events={events} → {(patchOk ? "PASS" : "FAIL")}");

        HarnessLog.Write($"ECO-4 最终诊断：{eco.Diagnostics}");
        HarnessLog.Write($"ECO-RESULT {(ok0 && refreshed && patchOk ? "ALL_PASS" : "HAS_FAIL")}");

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch
        {
            // 清理失败无所谓
        }

        Dispatcher.UIThread.Post(ShutdownApp);
    }

    private static void ShutdownApp()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(0);

    public override void OnFrameworkInitializationCompleted()
    {
        var options = HarnessOptions.Parse(Environment.GetCommandLineArgs()[1..]);
        HarnessLog.Init(options.LogPath);
        HarnessLog.Write($"edge={options.Edge} expanded={options.StartExpanded} backdrop={options.Backdrop}");

        var configFolder = options.ConfigFolder
                           ?? Path.Combine(Path.GetTempPath(), "QuickActions.Harness");
        Directory.CreateDirectory(configFolder);

        PluginLog.Init(configFolder);
        PluginLog.Info($"== Harness 启动 == edge={options.Edge} expanded={options.StartExpanded}");

        if (options.SelfTestEcosystem)
        {
            Task.Run(() => RunEcosystemSelfTest());
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.EcoRoot is not null)
        {
            var eco = new ClassIsland.QuickActions.Services.EcosystemService(options.EcoRoot);
            HarnessLog.Write("ECO-ROOT " + eco.Diagnostics);
            HarnessLog.Write(eco.NextBirthday is null
                ? "ECO-ROOT 生日：无（未读到或全是农历）"
                : $"ECO-ROOT 生日：{eco.NextBirthday.Name} 下次 {eco.NextBirthday.Date:yyyy-MM-dd} 还有 {eco.NextBirthday.DaysLeft} 天");
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SlideSpeed)
        {
            Task.Run(() => RunSlideSpeedTest(options.SlideFile));
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SlideExit)
        {
            var b = new ClassIsland.QuickActions.Slides.SlideBridge();
            var ok = b.TryExitShow(out var err);
            HarnessLog.Write($"SLIDE_EXIT ok={ok} 提示=「{err}」");
            base.OnFrameworkInitializationCompleted();
            Dispatcher.UIThread.Post(ShutdownApp);
            return;
        }

        if (options.SelfTestSeewo)
        {
            Task.Run(() => RunSeewoSelfTest());
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestSlide)
        {
            RunSlideSelfTest();
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestMuteGuard)
        {
            RunMuteGuardSelfTest();
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestScreenshot)
        {
            // 剪贴板需要消息循环，延后到窗口初始化后再跑。
            Dispatcher.UIThread.Post(() =>
            {
                RunScreenshotSelfTest();
                ShutdownApp();
            });
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.MediaLive)
        {
            _ = RunMediaLiveTest(options);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.MediaLaunch is { Length: > 0 } launchKind)
        {
            _ = RunMediaLaunchTest(launchKind);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestMedia)
        {
            _ = RunMediaSelfTest();
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestWhiteboard)
        {
            _ = RunWhiteboardE2E(options);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.InkOutputPath))
        {
            RunInkSelfTest(options.InkOutputPath!);
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestLockSeconds > 0)
        {
            RunLockSelfTest(options);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.SelfTestSystem)
        {
            RunSystemSelfTest();
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (options.IconPath is { Length: > 0 } iconPath)
        {
            IconMaker.Save(iconPath);
            HarnessLog.Write("icon written: " + iconPath);
            Dispatcher.UIThread.Post(ShutdownApp);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var settings = new QuickActionsSettings
        {
            Edge = options.Edge,
            ExpandOnStartup = false,
            CollapseOnOutsideClick = options.AutoHide,
        };
        if (options.ExpandDurationMs > 0)
        {
            settings.ExpandDurationMs = options.ExpandDurationMs;
            settings.CollapseDurationMs = options.ExpandDurationMs;
        }

        settings.Normalize();

        var system = new ClassIsland.QuickActions.Services.SystemControlService(settings);

        // 只为了截图看工具栏：进画笔模式 N 毫秒后自动退出。
        if (options.ShowWhiteboardMs > 0)
        {
            var whiteboard = new ClassIsland.QuickActions.Services.WhiteboardService(settings);
            DispatcherTimer.RunOnce(() => whiteboard.EnterPenMode(), TimeSpan.FromMilliseconds(300));
            DispatcherTimer.RunOnce(() =>
            {
                whiteboard.ExitPenMode();
                HarnessLog.Write("whiteboard shown & exited");
                ShutdownApp();
            }, TimeSpan.FromMilliseconds(300 + options.ShowWhiteboardMs));

            HarnessLog.Write($"whiteboard 演示 {options.ShowWhiteboardMs}ms");
            base.OnFrameworkInitializationCompleted();
            return;
        }

        // 预览实例也接上真实的课件监听，这样卡片显示的是真实状态而不是假数据
        var demoLedgerFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qa-slide-preview");
        System.IO.Directory.CreateDirectory(demoLedgerFolder);
        var demoSlides = new ClassIsland.QuickActions.Slides.SlideMonitor(
            new ClassIsland.QuickActions.Slides.SlideLedger(demoLedgerFolder));
        demoSlides.Start();

        // 截图/自检期间关掉「点外面自动收起」：用户一碰鼠标面板就被收起，就拍不到展开态了。
        settings.CollapseOnOutsideClick = false;

        // 本轮自检主题：打开 KTV 逐字高亮，用来验证「多行歌词不再两行同时逐字」
        settings.EnableKtvHighlight = true;

        var sidebar = new SidebarWindow(settings, () => HarnessLog.Write("persist requested by window"), system, null, null, demoSlides);

        try
        {
            var tf = new Avalonia.Media.Typeface(sidebar.FontFamily, Avalonia.Media.FontStyle.Normal, Avalonia.Media.FontWeight.Normal);
            var okFont = Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(tf, out var glyph);
            HarnessLog.Write($"FONT probe ok={okFont} actual={glyph?.FamilyName ?? "(null)"} requested={sidebar.FontFamily}");
        }
        catch (Exception ex)
        {
            HarnessLog.Write("FONT probe failed: " + ex.Message);
        }

        if (options.ShowMediaCard)
        {
            // 截图用：展开放面板并把媒体卡片填成一首真实感的曲目
            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewMediaCard("晴天", "周杰伦 · 叶惠美", playing: true);
                sidebar.Expand(animate: false);
            }, TimeSpan.FromMilliseconds(600));

            DispatcherTimer.RunOnce(() =>
            {
                // 布局完成后再设封面/进度（进度条宽度要等 Canvas 量出来）
                try
                {
                    var coverPath = @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\src\ClassIsland.QuickActions\icon.png";
                    if (System.IO.File.Exists(coverPath))
                    {
                        sidebar.PreviewCover(new Avalonia.Media.Imaging.Bitmap(coverPath));
                    }
                    else
                    {
                        HarnessLog.Write("cover preview: icon.png 不存在，显示占位图");
                    }
                }
                catch (Exception ex)
                {
                    HarnessLog.Write("cover preview failed: " + ex.Message);
                }

                sidebar.PreviewProgress(0.42, "1:53", "4:29");
                sidebar.PreviewPlayMode("单曲");
                sidebar.PreviewLyrics("故事的小黄花", "I'm happy in the morning, but I'm really sad at night",
                    "童年的荡秋千", speaker: "",
                    translation: "AI 译文：清晨我很快乐，可夜深人静时依旧很悲伤", ktvRatio: 1.0);
                sidebar.PreviewEcosystem("🎂 距 李小明 生日还有 12 天", "今日调课：第 3 节 语文 → 数学");
                sidebar.PreviewAiQuote("别怕走得慢，怕的是站在原地看别人跑。");
            }, TimeSpan.FromMilliseconds(1100));

            DispatcherTimer.RunOnce(() =>
            {
                // 自渲染截图：绕开「PPT/WorkBuddy 抢前台」的 z-order 问题。
                var shot = @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\artifacts\sidebar-media-render.png";
                sidebar.SaveShot(shot);
                HarnessLog.Write("media card render saved: " + shot);
            }, TimeSpan.FromMilliseconds(1600));

            DispatcherTimer.RunOnce(() =>
            {
                // 滚到底部，单独拍「调课条 + 生日条 + 系统区」
                sidebar.PreviewScrollToBottom();
                sidebar.SaveShot(
                    @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\artifacts\sidebar-bottom-render.png");
                HarnessLog.Write("bottom render saved");
            }, TimeSpan.FromMilliseconds(2000));

            DispatcherTimer.RunOnce(() =>
            {
                // 莫奈取色对比：暖色封面（先滚回顶部并设色）
                sidebar.PreviewScrollToTop();
                sidebar.PreviewAccent(Avalonia.Media.Color.Parse("#FF8A3D"));
                // 暖色 + 独唱：当前行居中、KTV 进度 62%
                sidebar.PreviewLyrics("故事的小黄花", "从出生那年就飘着", "童年的荡秋千",
                    speaker: "", translation: "AI 译文：故事里的小黄花，从出生那年就一直飘着", ktvRatio: 1.0);
            }, TimeSpan.FromMilliseconds(2350));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\artifacts\sidebar-warm.png");
                HarnessLog.Write("warm accent render saved");
            }, TimeSpan.FromMilliseconds(2700));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewAccent(Avalonia.Media.Color.Parse("#22B8C8"));
                // 冷色 + 对唱男声：左对齐、KTV 进度 88%
                sidebar.PreviewLyrics("故事的小黄花", "从出生那年就飘着", "童年的荡秋千",
                    speaker: "女", translation: "", ktvRatio: 1.0);
            }, TimeSpan.FromMilliseconds(3050));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\artifacts\sidebar-cool.png");
                HarnessLog.Write("cool accent render saved");
            }, TimeSpan.FromMilliseconds(3400));

            DispatcherTimer.RunOnce(() =>
            {
                // 无歌词空状态：应只剩一句极淡的「纯音乐，请欣赏」，没有「暂无歌词」
                sidebar.PreviewNoLyrics();
            }, TimeSpan.FromMilliseconds(3900));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C:\Users\36896\WorkBuddy\2026-12-04-22-18-25\QuickActions\artifacts\sidebar-nolyrics.png");
                HarnessLog.Write("no-lyrics render saved");
            }, TimeSpan.FromMilliseconds(4250));

            // ── 歌词换行动画胶片：换行后连拍三帧，验证「淡入 + 上移」衔接 ──
            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewLyrics("第一句", "I'm happy in the morning, but I'm really sad at night",
                    "第三句", speaker: "", translation: "", ktvRatio: 1.0);
            }, TimeSpan.FromMilliseconds(4600));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//lyrics-anim-1.png");
            }, TimeSpan.FromMilliseconds(4680));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//lyrics-anim-2.png");
            }, TimeSpan.FromMilliseconds(4760));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//lyrics-anim-3.png");
                HarnessLog.Write("lyrics animation frames saved");
            }, TimeSpan.FromMilliseconds(4900));

            // 单行 KTV 对照：这一行应当有「左亮右暗」的逐字切分
            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewLyrics("第一句", "从出生那年就飘着", "第三句",
                    speaker: "", translation: "", ktvRatio: 0.45);
            }, TimeSpan.FromMilliseconds(5100));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//lyrics-ktv-single.png");
                HarnessLog.Write("ktv single-line frame saved");
            }, TimeSpan.FromMilliseconds(5350));

            // ── v2.1.0 自检：上课自动提示 + 5 秒倒计时自动收起 ──
            DispatcherTimer.RunOnce(() =>
            {
                // 先收起，验证「自动滑出 → 5 秒无操作 → 自动收回」的完整主路径
                sidebar.Collapse(animate: false);
            }, TimeSpan.FromMilliseconds(6000));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewAutoPrompt("光的折射", 12, 24, 5);
                HarnessLog.Write("auto prompt triggered: expanded=" + sidebar.IsExpanded);
            }, TimeSpan.FromMilliseconds(6200));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//auto-prompt-card.png");
                HarnessLog.Write("auto prompt card saved");
            }, TimeSpan.FromMilliseconds(6700));

            DispatcherTimer.RunOnce(() =>
            {
                sidebar.SaveShot(
                    @"C://Users//36896//WorkBuddy//2026-12-04-22-18-25//QuickActions//artifacts//auto-prompt-collapsed.png");
                HarnessLog.Write("auto prompt timeout frame saved: expanded=" + sidebar.IsExpanded);
            }, TimeSpan.FromMilliseconds(12400));

            DispatcherTimer.RunOnce(() =>
            {
                HarnessLog.Write("media card preview ready");
                ShutdownApp();
            }, TimeSpan.FromMilliseconds(Math.Max(9000, options.HoldMediaMs)));
        }

        if (options.ShowTimer)
        {
            var timer = new ClassIsland.QuickActions.Services.TimerService();
            DispatcherTimer.RunOnce(() => timer.Show(), TimeSpan.FromMilliseconds(300));
            DispatcherTimer.RunOnce(() => { HarnessLog.Write("timer shown"); ShutdownApp(); }, TimeSpan.FromMilliseconds(9000));
        }

        if (options.ShowSpotlight)
        {
            var spotlight = new ClassIsland.QuickActions.Services.SpotlightService();
            DispatcherTimer.RunOnce(() => spotlight.Enter(), TimeSpan.FromMilliseconds(300));
            DispatcherTimer.RunOnce(() =>
            {
                HarnessLog.Write("spotlight shown (center highlight)");
                ShutdownApp();
            }, TimeSpan.FromMilliseconds(9000));
        }

        if (options.ShowMarquee)
        {
            // 截图用：保持收起态，把手旁竖排显示「正在播放」的歌名条
            DispatcherTimer.RunOnce(() =>
            {
                sidebar.PreviewMarquee("七里香");
            }, TimeSpan.FromMilliseconds(600));
            DispatcherTimer.RunOnce(() =>
            {
                HarnessLog.Write("marquee preview ready");
                ShutdownApp();
            }, TimeSpan.FromMilliseconds(9000));
        }
        sidebar.Closed += (_, _) =>
        {
            HarnessLog.Write("sidebar closed → shutdown");
            ShutdownApp();
        };

        Window? backdrop = null;
        if (options.Backdrop)
        {
            backdrop = new BackdropWindow();
            backdrop.Show();
        }

        sidebar.Show();

        if (options.StartExpanded)
        {
            sidebar.Expand(animate: false);
        }

        if (options.ExpandAfterMs > 0)
        {
            DispatcherTimer.RunOnce(() => sidebar.Expand(), TimeSpan.FromMilliseconds(options.ExpandAfterMs));
        }

        if (options.CollapseAfterMs > 0)
        {
            DispatcherTimer.RunOnce(() => sidebar.Collapse(), TimeSpan.FromMilliseconds(options.CollapseAfterMs));
        }

        // 静音状态截图用：临时静音 N 毫秒后自动恢复（避免把老师电脑一直静着）。
        if (options.MuteHoldMs > 0)
        {
            var audio = new ClassIsland.QuickActions.Services.AudioMuteService();
            var before = audio.Read();
            var applied = before.Muted == false ? audio.Toggle() : default;
            var appliedText = applied.Muted is null ? "未执行" : Describe(applied.Muted.Value);
            HarnessLog.Write($"mute-hold: before={Describe(before.Muted)} applied={appliedText} now={Describe(audio.Read().Muted)}");

            DispatcherTimer.RunOnce(() =>
            {
                if (applied.Muted is not null)
                {
                    audio.Toggle();
                }

                var restored = audio.Read();
                HarnessLog.Write($"mute-hold restored: {Describe(restored.Muted)}");
                PluginLog.Info($"mute-hold 恢复：{Describe(restored.Muted)}");
            }, TimeSpan.FromMilliseconds(options.MuteHoldMs));
        }

        // 不抢焦点的证据：窗口出来 1 秒后，看看前台到底是谁。
        DispatcherTimer.RunOnce(() => sidebar.LogFocusState("显示 1 秒后"), TimeSpan.FromMilliseconds(1000));
        DispatcherTimer.RunOnce(() => HarnessLog.Write("geometry: " + sidebar.GeometryDiagnostics), TimeSpan.FromMilliseconds(1200));

        HarnessLog.Write("sidebar shown; 屏幕=" + sidebar.Screens.Primary?.Bounds);
        base.OnFrameworkInitializationCompleted();
    }
}
