using System;
using System.IO;

namespace QuickActions.Harness;

internal static class HarnessLog
{
    private static readonly object Gate = new();
    private static string _path = Path.Combine(AppContext.BaseDirectory, "harness.log");

    public static void Init(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _path = path;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, $"[{DateTime.Now:HH:mm:ss.fff}] harness start{Environment.NewLine}");
        }
        catch
        {
            // 日志写不了就算了。
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(_path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }

    public static string Path_ => _path;
}
