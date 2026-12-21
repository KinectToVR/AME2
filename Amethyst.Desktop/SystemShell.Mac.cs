using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Amethyst.Utils;
using Avalonia.Media.Imaging;

namespace Amethyst.Desktop;

public class SystemShellMac : ISystemShell
{
    public uint TimeBeginPeriod(uint uMilliseconds)
    {
        // No-op on macOS; returning 0 indicates success for compatibility
        return 0;
    }

    public uint TimeEndPeriod(uint uMilliseconds)
    {
        // No-op on macOS
        return 0;
    }

    public void OpenFolderAndSelectItem(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        path = Path.GetFullPath(path);
        var psi = new ProcessStartInfo { FileName = "open", Arguments = $"-R \"{path}\"", UseShellExecute = false };
        Process.Start(psi);
    }

    public void OpenFolderAndSelectItem(Uri path)
    {
        if (path == null)
            return;
        OpenFolderAndSelectItem(path.LocalPath);
    }

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern IntPtr objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_string(IntPtr receiver, IntPtr selector, string arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_ptr(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_u64_ptr(IntPtr receiver, IntPtr selector, ulong arg1, IntPtr arg2);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nuint objc_msgSend_nuint(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern IntPtr sel_registerName(string selectorName);

    // Helper to call AppKit's NSWorkspace.sharedWorkspace.iconForFile:
    public Bitmap GetFileIcon(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;

        try
        {
            // NSString* nsPath = [NSString stringWithUTF8String:path];
            var nsStringClass = objc_getClass("NSString");
            var strWithUtf8Sel = sel_registerName("stringWithUTF8String:");
            var nsPath = objc_msgSend_string(nsStringClass, strWithUtf8Sel, path);
            if (nsPath == IntPtr.Zero) return null;

            // NSImage* image = [[NSWorkspace sharedWorkspace] iconForFile:nsPath];
            var nsWorkspaceClass = objc_getClass("NSWorkspace");
            var sharedSel = sel_registerName("sharedWorkspace");
            var iconForFileSel = sel_registerName("iconForFile:");
            var tiffSel = sel_registerName("TIFFRepresentation");

            var sharedWorkspace = objc_msgSend(nsWorkspaceClass, sharedSel);
            var nsImage = objc_msgSend_ptr(sharedWorkspace, iconForFileSel, nsPath);
            if (nsImage == IntPtr.Zero) return null;

            var tiffData = objc_msgSend(nsImage, tiffSel);
            if (tiffData == IntPtr.Zero) return null;

            // Convert TIFF NSData -> PNG NSData via NSBitmapImageRep (SkiaSharp cannot decode TIFF)
            // NSBitmapImageFileTypePNG = 4
            var bitmapRepClass = objc_getClass("NSBitmapImageRep");
            var imageRepWithDataSel = sel_registerName("imageRepWithData:");
            var repUsingTypeSel = sel_registerName("representationUsingType:properties:");

            var bitmapRep = objc_msgSend_ptr(bitmapRepClass, imageRepWithDataSel, tiffData);
            if (bitmapRep == IntPtr.Zero) return null;

            var pngData = objc_msgSend_u64_ptr(bitmapRep, repUsingTypeSel, 4UL, IntPtr.Zero);
            if (pngData == IntPtr.Zero) return null;

            var pngBytes = NSDataToBytes(pngData);
            if (pngBytes.Length == 0) return null;

            using var ms = new MemoryStream(pngBytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] NSDataToBytes(IntPtr nsData)
    {
        var bytesSel = sel_registerName("bytes");
        var lengthSel = sel_registerName("length");
        var len = (long)objc_msgSend_nuint(nsData, lengthSel);
        if (len <= 0) return [];
        var bytes = objc_msgSend(nsData, bytesSel);
        if (bytes == IntPtr.Zero) return [];
        var buffer = new byte[len];
        Marshal.Copy(bytes, buffer, 0, (int)len);
        return buffer;
    }

    /// <summary>
    /// Returns the list of processes that currently have <paramref name="path"/> open.
    /// Uses the 'lsof' command which is the standard way on macOS.
    /// </summary>
    public List<Process> WhoIsLocking(string path)
    {
        var results = new List<Process>();

        if (!File.Exists(path))
        {
            if (!Directory.Exists(path))
                return results;

            // Recursively check all files in a directory
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                results.AddRange(WhoIsLocking(file));

            // Deduplicate by PID
            return results.GroupBy(p => p.Id).Select(g => g.First()).ToList();
        }

        try
        {
            // 'lsof -F p -- <path>' outputs lines like "p1234"
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/sbin/lsof",
                Arguments = $"-F p -- \"{path}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return results;

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith('p') && int.TryParse(line.AsSpan(1), out var pid))
                {
                    try
                    {
                        results.Add(Process.GetProcessById(pid));
                    }
                    catch
                    {
                        // Process may have exited in the meantime
                    }
                }
            }
        }
        catch
        {
            // lsof not found or other failure – return what we have
        }

        return results;
    }

    /// <summary>
    /// Checks whether the current process is running as root (UID 0).
    /// </summary>
    public bool IsCurrentProcessElevated()
    {
        return GetEuid() == 0;
    }

    /// <summary>
    /// Checks whether another process is running as root by inspecting its UID.
    /// </summary>
    public bool IsProcessElevated(Process process)
    {
        try
        {
            // Use POSIX getpwuid / kinfo_proc via sysctl if you need more detail.
            // Here we use 'ps -o euid=' to inspect effective UID.
            var psi = new ProcessStartInfo { FileName = "ps", Arguments = $"-o euid= -p {process.Id}", RedirectStandardOutput = true, UseShellExecute = false };
            using var ps = Process.Start(psi);
            if (ps == null) return false;
            var uidStr = ps.StandardOutput.ReadToEnd().Trim();
            return int.TryParse(uidStr, out var uid) && uid == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the executable path for the given process ID.
    /// </summary>
    public string GetProcessFilename(Process p)
    {
        try
        {
            return p.MainModule?.FileName; // Works for our own user-owned processes.
        }
        catch
        {
            // For processes owned by other users, fallback to 'ps -o comm'
            try
            {
                var psi = new ProcessStartInfo { FileName = "ps", Arguments = $"-o comm= -p {p.Id}", RedirectStandardOutput = true, UseShellExecute = false };
                using var ps = Process.Start(psi);
                return ps?.StandardOutput.ReadToEnd().Trim();
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Tries common macOS Steam install locations.
    /// </summary>
    public string GetSteamInstallDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        string[] candidates = [Path.Combine(home, "Library/Application Support/Steam"), "/Applications/Steam.app/Contents/MacOS"];

        foreach (var c in candidates)
        {
            if (Directory.Exists(c))
                return c;
        }

        throw new DirectoryNotFoundException("Steam installation directory not found!");
    }

    // POSIX getuid/euid
    [DllImport("libc")]
    private static extern uint geteuid();

    private static uint GetEuid() => geteuid();
}
