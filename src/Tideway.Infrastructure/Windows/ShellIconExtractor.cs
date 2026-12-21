using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Tideway.Core.Interfaces;

namespace Tideway.Infrastructure.Windows;

public sealed class ShellIconExtractor : IIconExtractor
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SYSICONINDEX = 0x000004000;
    private const int SHIL_EXTRALARGE = 0x2; // 48x48 高清图标
    private const int ILD_TRANSPARENT = 0x1;

    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, string?> _pathToHash = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        int SetOverlayImage(int iImage, int iOverlay);
        int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        int Draw(IntPtr pimldp);
        int Remove(int i);
        int GetIcon(int i, int flags, out IntPtr picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public ShellIconExtractor()
    {
        _cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Tideway",
            "icon-cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public string? EnsureCachedIcon(string? exePath, string? explicitIconPath = null)
    {
        var source = !string.IsNullOrWhiteSpace(explicitIconPath) && File.Exists(explicitIconPath)
            ? explicitIconPath
            : exePath;

        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            return null;
        }

        return _pathToHash.GetOrAdd(source, ExtractAndCacheCore);
    }

    public string? GetCachedIconPath(string? iconHash)
    {
        if (string.IsNullOrWhiteSpace(iconHash)) return null;
        var full = Path.Combine(_cacheDir, iconHash + ".png");
        return File.Exists(full) ? full : null;
    }

    private string? ExtractAndCacheCore(string sourcePath)
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(sourcePath).Ticks;
            var hash = ComputeHash($"{sourcePath.ToLowerInvariant()}|{mtime}");
            var targetPng = Path.Combine(_cacheDir, hash + ".png");
            if (File.Exists(targetPng)) return hash;

            // UWP / 独立 PNG 图标直接规范缩放缓存
            if (sourcePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                using var img = Image.FromFile(sourcePath);
                SaveResizedPng(img, targetPng, 64);
                return hash;
            }

            IntPtr hIcon = ExtractExtraLargeHIcon(sourcePath);
            if (hIcon == IntPtr.Zero)
            {
                hIcon = ExtractStandardHIcon(sourcePath);
            }

            if (hIcon == IntPtr.Zero) return null;

            try
            {
                using var icon = Icon.FromHandle(hIcon);
                using var bmp = icon.ToBitmap();
                SaveResizedPng(bmp, targetPng, 64);
                return hash;
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    private static IntPtr ExtractExtraLargeHIcon(string path)
    {
        try
        {
            var shfi = new SHFILEINFO();
            var res = SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX);
            if (res == IntPtr.Zero) return IntPtr.Zero;

            var iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            if (SHGetImageList(SHIL_EXTRALARGE, ref iid, out var imageList) == 0 && imageList is not null)
            {
                if (imageList.GetIcon(shfi.iIcon, ILD_TRANSPARENT, out var hIcon) == 0 && hIcon != IntPtr.Zero)
                {
                    return hIcon;
                }
            }
        }
        catch
        {
            // 降级到标准提取
        }
        return IntPtr.Zero;
    }

    private static IntPtr ExtractStandardHIcon(string path)
    {
        var shfi = new SHFILEINFO();
        var res = SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
        return res != IntPtr.Zero ? shfi.hIcon : IntPtr.Zero;
    }

    private static void SaveResizedPng(Image source, string outputPath, int size)
    {
        using var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(target))
        {
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(source, 0, 0, size, size);
        }
        target.Save(outputPath, ImageFormat.Png);
    }

    private static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }
}
