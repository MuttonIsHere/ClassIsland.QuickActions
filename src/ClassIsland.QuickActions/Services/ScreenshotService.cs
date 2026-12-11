// ─── 一键截屏服务（教学神器之三）──────────────────────────────────────
// 截取当前主屏 → 存 PNG 到指定目录 → 以 CF_DIB 位图格式复制到剪贴板。
// 截屏用 GDI BitBlt + GetDIBits（零依赖，能拿到本会话真实桌面）；
// PNG 是手写编码（BGRA→RGBA + ZLibStream + CRC32），不引 System.Drawing / ImageSharp。

using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Settings;

namespace ClassIsland.QuickActions.Services;

public sealed class ScreenshotService
{
    private readonly QuickActionsSettings _settings;

    public ScreenshotService(QuickActionsSettings settings)
    {
        _settings = settings;
    }

    /// <summary>截屏 + 保存 + 复制剪贴板，返回给用户看的一句话。</summary>
    public string Capture()
    {
        var (bgra, width, height) = CapturePixels();

        var path = SavePng(bgra, width, height);
        CopyToClipboard(bgra, width, height);

        PluginLog.Info($"截屏：{width}x{height} → {path}（已复制到剪贴板）");
        return $"已截屏（{width}×{height}），已保存并复制到剪贴板";
    }

    /// <summary>剪贴板当前是否持有位图（自检用）。</summary>
    public static bool ClipboardHasImage()
    {
        try
        {
            return IsClipboardFormatAvailable(CF_DIB);
        }
        catch
        {
            return false;
        }
    }

    // ── 截屏 ─────────────────────────────────────────────────────────────

    private static (byte[] Pixels, int Width, int Height) CapturePixels()
    {
        var width = GetSystemMetrics(0);   // SM_CXSCREEN
        var height = GetSystemMetrics(1);  // SM_CYSCREEN

        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        var previous = SelectObject(memDc, bitmap);

        try
        {
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, 0, 0, SRCCOPY | CAPTUREBLT))
            {
                throw new InvalidOperationException("BitBlt 失败");
            }

            var buffer = new byte[width * height * 4];
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // 负高度 = 自上而下，省一次翻转
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                },
            };

            if (GetDIBits(memDc, bitmap, 0, (uint)height, buffer, ref info, 0) == 0)
            {
                throw new InvalidOperationException("GetDIBits 失败");
            }

            return (buffer, width, height);
        }
        finally
        {
            SelectObject(memDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ── 保存 PNG ─────────────────────────────────────────────────────────

    private string SavePng(byte[] bgra, int width, int height)
    {
        var folder = ResolveFolder();
        Directory.CreateDirectory(folder);
        // 精确到毫秒：连点两下截图不会互相覆盖（原来只到秒，第二张直接把第一张顶掉）
        var path = Path.Combine(folder, $"截图_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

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
        ihdr[9] = 6;  // RGBA
        WriteChunk(file, "IHDR", ihdr);
        WriteChunk(file, "IDAT", compressed);
        WriteChunk(file, "IEND", Array.Empty<byte>());

        return path;
    }

    private string ResolveFolder()
    {
        var folder = _settings.ScreenshotFolder;
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "Screenshots");
        }

        return folder;
    }

    // ── 复制到剪贴板（CF_DIB）────────────────────────────────────────────

    private static void CopyToClipboard(byte[] bgra, int width, int height)
    {
        // 翻成自下而上（标准 DIB 用正高度），避免某些程序不认负高度。
        var stride = width * 4;
        var flipped = new byte[bgra.Length];
        for (var y = 0; y < height; y++)
        {
            Buffer.BlockCopy(bgra, y * stride, flipped, (height - 1 - y) * stride, stride);
        }

        const int headerSize = 40; // BITMAPINFOHEADER
        var total = headerSize + flipped.Length;
        var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)total);
        if (hGlobal == IntPtr.Zero)
        {
            throw new InvalidOperationException("GlobalAlloc 失败");
        }

        var ptr = GlobalLock(hGlobal);
        try
        {
            Marshal.WriteInt32(ptr, 0, headerSize);      // biSize
            Marshal.WriteInt32(ptr, 4, width);           // biWidth
            Marshal.WriteInt32(ptr, 8, height);          // biHeight（正 = 自下而上）
            Marshal.WriteInt16(ptr, 12, 1);              // biPlanes
            Marshal.WriteInt16(ptr, 14, 32);             // biBitCount
            Marshal.WriteInt32(ptr, 16, 0);              // biCompression BI_RGB
            Marshal.WriteInt32(ptr, 20, flipped.Length); // biSizeImage
            Marshal.Copy(flipped, 0, ptr + headerSize, flipped.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        var owned = false;
        try
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new InvalidOperationException("OpenClipboard 失败");
            }

            try
            {
                EmptyClipboard();
                if (SetClipboardData(CF_DIB, hGlobal) == IntPtr.Zero)
                {
                    throw new InvalidOperationException("SetClipboardData 失败");
                }

                owned = true; // 剪贴板接管内存所有权
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            if (!owned)
            {
                GlobalFree(hGlobal);
            }
        }
    }

    // ── PNG 辅助 ─────────────────────────────────────────────────────────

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

    // ── P/Invoke ─────────────────────────────────────────────────────────

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint CF_DIB = 8;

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

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFO bmi, uint usage);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);
}
