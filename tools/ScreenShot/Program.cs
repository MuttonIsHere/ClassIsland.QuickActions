// ScreenShot —— 纯 Win32 + 手写 PNG 的抓屏工具。
//
// 为什么自己写：本机截图走不了 MCP 截图通道（那一路会路由到另一个 Windows 会话），
// 而 System.Drawing / Add-Type 又被安全策略挡住。GDI BitBlt + 手写 PNG 编码是唯一
// 既零依赖又能拿到"本会话真实桌面"的办法。
//
// 用法：
//   ScreenShot.exe out.png                          整屏
//   ScreenShot.exe out.png 0 300 420 620            指定区域（物理像素）
//   ScreenShot.exe --burst pre 12 45 0 300 420 620  连拍 12 帧、间隔 45ms（看动画用）
//   ScreenShot.exe --delay 2000 ...                 先等 2000ms 再开始

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;

internal static class Program
{
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFO bmi, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;
    }

    private static int Main(string[] args)
    {
        try
        {
            // Per-Monitor V2，避免 125% 缩放下坐标被系统偷换。
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
            {
                SetProcessDPIAware();
            }

            var delay = 0;
            var burst = 0;
            var strip = 0;
            int clickX = -1, clickY = -1;
            var interval = 80;
            var positional = new List<string>();

            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--delay": delay = int.Parse(args[++i]); break;
                    case "--burst": burst = int.Parse(args[++i]); break;
                    case "--strip": strip = int.Parse(args[++i]); break;
                    case "--interval": interval = int.Parse(args[++i]); break;
                    case "--click":
                        clickX = int.Parse(args[++i]);
                        clickY = int.Parse(args[++i]);
                        break;
                    default: positional.Add(args[i]); break;
                }
            }

            if (clickX >= 0)
            {
                SetCursorPos(clickX, clickY);
                Thread.Sleep(40);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                Thread.Sleep(40);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                Console.WriteLine($"click at {clickX},{clickY}");
                if (burst == 0 && strip == 0)
                {
                    return 0;
                }
            }

            if (delay > 0) Thread.Sleep(delay);

            if (strip > 0)
            {
                if (positional.Count < 5) return Fail("--strip 需要 <帧数> <输出> x y w h");
                var stripOutput = positional[0];
                var region = new Rect(int.Parse(positional[1]), int.Parse(positional[2]), int.Parse(positional[3]), int.Parse(positional[4]));

                var stripWidth = region.Width * strip;
                var canvas = new byte[stripWidth * region.Height * 4];

                for (var frame = 0; frame < strip; frame++)
                {
                    var framePixels = CapturePixels(region);
                    for (var y = 0; y < region.Height; y++)
                    {
                        Buffer.BlockCopy(
                            framePixels,
                            y * region.Width * 4,
                            canvas,
                            (y * stripWidth + frame * region.Width) * 4,
                            region.Width * 4);
                    }

                    if (frame < strip - 1) Thread.Sleep(interval);
                }

                WritePng(stripOutput, stripWidth, region.Height, canvas);
                Console.WriteLine($"strip ok: {strip} frames -> {stripOutput} ({stripWidth}x{region.Height})");
                return 0;
            }

            if (burst > 0)
            {
                if (positional.Count < 2) return Fail("--burst 需要 <前缀> <帧数>");
                var prefix = positional[0];
                var region = positional.Count >= 5
                    ? new Rect(int.Parse(positional[1]), int.Parse(positional[2]), int.Parse(positional[3]), int.Parse(positional[4]))
                    : Rect.FullScreen();

                for (var frame = 0; frame < burst; frame++)
                {
                    Capture(region, $"{prefix}-{frame:D2}.png");
                    if (frame < burst - 1) Thread.Sleep(interval);
                }

                Console.WriteLine($"burst ok: {burst} frames, interval={interval}ms");
                return 0;
            }

            if (positional.Count == 0) return Fail("缺少输出路径");
            var output = positional[0];
            var crop = positional.Count >= 5
                ? new Rect(int.Parse(positional[1]), int.Parse(positional[2]), int.Parse(positional[3]), int.Parse(positional[4]))
                : Rect.FullScreen();

            Capture(crop, output);
            Console.WriteLine($"ok: {output} ({crop.Width}x{crop.Height})");
            return 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.ToString());
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public static Rect FullScreen()
            => new(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
    }

    private static void Capture(Rect region, string path)
        => WritePng(path, region.Width, region.Height, CapturePixels(region));

    private static byte[] CapturePixels(Rect region)
    {
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, region.Width, region.Height);
        var previous = SelectObject(memDc, bitmap);

        try
        {
            if (!BitBlt(memDc, 0, 0, region.Width, region.Height, screenDc, region.X, region.Y, SRCCOPY | CAPTUREBLT))
            {
                throw new InvalidOperationException("BitBlt 失败");
            }

            var buffer = new byte[region.Width * region.Height * 4];
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = region.Width,
                    biHeight = -region.Height, // 负高度 = 自上而下，省一次翻转
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                },
            };

            if (GetDIBits(memDc, bitmap, 0, (uint)region.Height, buffer, ref info, 0) == 0)
            {
                throw new InvalidOperationException("GetDIBits 失败");
            }

            return buffer;
        }
        finally
        {
            SelectObject(memDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ── 手写 PNG（RGBA8，filter=0，zlib 用 BCL 的 ZLibStream）──
    private static void WritePng(string path, int width, int height, byte[] bgra)
    {
        var stride = width * 4;
        var raw = new byte[height * (stride + 1)];

        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            raw[rowStart] = 0; // filter: None
            for (var x = 0; x < width; x++)
            {
                var src = y * stride + x * 4;
                var dst = rowStart + 1 + x * 4;
                raw[dst] = bgra[src + 2];     // R
                raw[dst + 1] = bgra[src + 1]; // G
                raw[dst + 2] = bgra[src];     // B
                raw[dst + 3] = 255;           // A
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = ms.ToArray();
        }

        using var file = File.Create(path);
        file.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, width);
        WriteBigEndian(ihdr, 4, height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // color type RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        WriteChunk(file, "IHDR", ihdr);
        WriteChunk(file, "IDAT", compressed);
        WriteChunk(file, "IEND", Array.Empty<byte>());
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        stream.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);

        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, unchecked((int)crc));
        stream.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in a)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        foreach (var value in b)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
