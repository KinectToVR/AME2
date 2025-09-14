using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Amethyst.Desktop;

public static class SystemShellImpl
{
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", SetLastError = true)]
    public static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", SetLastError = true)]
    public static extern uint TimeEndPeriod(uint uMilliseconds);

    public static void OpenFolderAndSelectItem(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            Process.Start("open", $"-R \"{path}\"");
        }
        else if (OperatingSystem.IsLinux())
        {
            Process.Start("xdg-open", $"\"{path}\"");
            // or "nautilus --select" if available
        }
    }

    public static void OpenFolderAndSelectItem(Uri path)
    {
        OpenFolderAndSelectItem(path.AbsolutePath);
    }
}

public class SystemShell : ISystemShell
{
    public uint TimeBeginPeriod(uint uMilliseconds)
    {
        return SystemShellImpl.TimeBeginPeriod(uMilliseconds);
    }

    public uint TimeEndPeriod(uint uMilliseconds)
    {
        return SystemShellImpl.TimeEndPeriod(uMilliseconds);
    }

    public void OpenFolderAndSelectItem(string path)
    {
        SystemShellImpl.OpenFolderAndSelectItem(path);
    }

    public void OpenFolderAndSelectItem(Uri path)
    {
        SystemShellImpl.OpenFolderAndSelectItem(path);
    }

    public Bitmap GetFileIcon(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;

        SHFILEINFO shinfo = new SHFILEINFO();
        IntPtr result = SHGetFileInfoW(
            path,
            0,
            ref shinfo,
            (uint)Marshal.SizeOf(shinfo),
            SHGFI_ICON | SHGFI_LARGEICON
        );

        if (shinfo.hIcon == IntPtr.Zero)
            return null;

        try
        {
            return HIconToAvaloniaBitmap(shinfo.hIcon);
        }
        finally
        {
            DestroyIcon(shinfo.hIcon);
        }
    }

    private static Bitmap HIconToAvaloniaBitmap(IntPtr hIcon)
    {
        ICONINFO iconInfo;
        if (!GetIconInfo(hIcon, out iconInfo))
            throw new InvalidOperationException("Failed to get icon info.");

        try
        {
            BITMAP bmp;
            if (GetObject(iconInfo.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out bmp) == 0)
                throw new InvalidOperationException("Failed to get bitmap.");

            int width = bmp.bmWidth;
            int height = Math.Abs(bmp.bmHeight);
            int stride = width * 4;

            byte[] pixels = new byte[height * stride];

            BITMAPINFOHEADER bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            };

            IntPtr hdc = GetDC(IntPtr.Zero);
            try
            {
                if (GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)height, pixels, ref bi, DIB_RGB_COLORS) == 0)
                    throw new InvalidOperationException("Failed to copy bitmap pixels.");
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }

            // Pin the array and create an Avalonia Bitmap from unmanaged memory
            unsafe
            {
                fixed (byte* ptr = pixels)
                {
                    return new Bitmap(
                        PixelFormat.Bgra8888,
                        AlphaFormat.Premul,
                        (IntPtr)ptr,
                        new Avalonia.PixelSize(width, height),
                        new Avalonia.Vector(96, 96), // DPI
                        stride
                    );
                }
            }
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
        }
    }

    #region Win32 interop

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const int BI_RGB = 0;
    private const int DIB_RGB_COLORS = 0;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFOHEADER lpbi,
        uint uUsage);

    #endregion
}
