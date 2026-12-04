// ─── 极简文件日志 ──────────────────────────────────────────────────────────
// 不引第三方日志库（红线：不引入臃肿依赖）。ClassIsland 有 IAppLogService，
// 但插件在 UI 线程里出问题时多一条独立落盘日志更好排查，所以自带一份。
// 写入策略：进程内锁 + 追加，按天分文件；任何异常都吞掉（日志失败绝不影响主流程）。

using System;
using System.IO;
using System.Text;

namespace ClassIsland.QuickActions.Logging;

public static class PluginLog
{
    private static readonly object Gate = new();
    private static string? _folder;

    public static void Init(string? configFolder)
    {
        try
        {
            _folder = Path.Combine(configFolder ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ClassIsland.QuickActions"), "logs");
            Directory.CreateDirectory(_folder);
            Info("================ QuickActions 日志启动 ================");
        }
        catch
        {
            _folder = null;
        }
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Warn(string message) => Write("WARN ", message);

    public static void Error(string message, Exception? ex = null)
        => Write("ERROR", ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    private static void Write(string level, string message)
    {
        try
        {
            if (_folder is null)
            {
                return;
            }

            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] [T{Environment.CurrentManagedThreadId:D2}] {message}{Environment.NewLine}";
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(_folder, $"{DateTime.Now:yyyyMMdd}.log"), line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不允许影响 UI。
        }
    }
}
