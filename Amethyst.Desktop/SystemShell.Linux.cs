using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Amethyst.Desktop;

public class SystemShellLinux : ISystemShell
{
    public uint TimeBeginPeriod(uint uMilliseconds)
    {
        return 0; // No-op
    }

    public uint TimeEndPeriod(uint uMilliseconds)
    {
        return 0; // No-op
    }

    public void OpenFolderAndSelectItem(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        path = Path.GetFullPath(path);
        string folder = File.Exists(path) ? Path.GetDirectoryName(path)! : path;

        // Try Nautilus
        if (CommandExists("nautilus"))
        {
            TryStartProcess("nautilus", $"--select \"{path}\"");
            return;
        }

        // Try Dolphin
        if (CommandExists("dolphin"))
        {
            TryStartProcess("dolphin", $"--select \"{path}\"");
            return;
        }

        // Fallback: open the folder only
        TryStartProcess("xdg-open", $"\"{folder}\"");
    }

    public void OpenFolderAndSelectItem(Uri path)
    {
        if (path == null) return;
        OpenFolderAndSelectItem(path.LocalPath);
    }

    public Bitmap GetFileIcon(string path)
    {
        const int size = 32;

        if (string.IsNullOrEmpty(path))
            return null;

        path = Path.GetFullPath(path);

        // If it's an image file, load it directly
        if (IsImage(path))
        {
            try
            {
                using var stream = File.OpenRead(path);
                return new Bitmap(stream);
            }
            catch
            {
                // fallback to placeholder
            }
        }

        // Otherwise, generate a simple placeholder icon
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var ctx = bitmap.CreateDrawingContext();
        
        // Draw background
        ctx.FillRectangle(Brushes.LightGray, new Rect(0, 0, size, size));

        // Draw border
        ctx.DrawRectangle(new Pen(Brushes.Black), new Rect(0, 0, size, size));

        // Draw X
        ctx.DrawLine(new Pen(Brushes.Black), new Point(0, 0), new Point(size, size));
        ctx.DrawLine(new Pen(Brushes.Black), new Point(size, 0), new Point(0, size));

        return bitmap;
    }

    /// <summary>
    /// Returns a list of processes that currently have <paramref name="path"/> open.
    /// Uses the 'lsof' command which is standard on most Linux distributions.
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

            return results.GroupBy(p => p.Id).Select(g => g.First()).ToList();
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "lsof",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-F");
            psi.ArgumentList.Add("p");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(path);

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
            // lsof missing or other failure – return what we have
        }

        return results;
    }

    /// <summary>
    /// Checks whether the current process is running as root (effective UID 0).
    /// </summary>
    public bool IsCurrentProcessElevated()
    {
        return GetEuid() == 0;
    }

    /// <summary>
    /// Checks whether a specific process is running as root.
    /// </summary>
    public bool IsProcessElevated(Process process)
    {
        try
        {
            // Use /proc/<pid>/status to read Uid line
            var statusFile = $"/proc/{process.Id}/status";
            if (!File.Exists(statusFile)) return false;

            foreach (var line in File.ReadLines(statusFile))
            {
                if (line.StartsWith("Uid:"))
                {
                    // Format: Uid:    real   effective   saved   fs
                    var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && int.TryParse(parts[2], out var effectiveUid))
                        return effectiveUid == 0;
                }
            }
        }
        catch
        {
            // Fall through
        }

        return false;
    }

    /// <summary>
    /// Returns the executable path of the given process, if permitted.
    /// </summary>
    public string GetProcessFilename(Process p)
    {
        try
        {
            // /proc/<pid>/exe is a symlink to the executable
            return File.ResolveLinkTarget($"/proc/{p.Id}/exe", returnFinalTarget: true)?.FullName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the default Steam installation directory on Linux.
    /// Checks ~/.local/share/Steam and the common flatpak path.
    /// </summary>
    public string GetSteamInstallDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        string[] candidates =
        {
            Path.Combine(home, ".local/share/Steam"), Path.Combine(home, ".steam/steam"),
            Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam") // Flatpak
        };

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
    
    private static void TryStartProcess(string fileName, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false
            });
        }
        catch
        {
            // Ignore failures (command not found, etc.)
        }
    }

    private static bool CommandExists(string command)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "which",
                Arguments = command,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit();
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsImage(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tiff" or ".webp";
    }
}
