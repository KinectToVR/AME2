using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Amethyst.Utils;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Amethyst.Desktop;

public class SystemShellWindows : ISystemShell
{
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", SetLastError = true)]
    public static extern uint TimeBeginPeriodNative(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", SetLastError = true)]
    public static extern uint TimeEndPeriodNative(uint uMilliseconds);

    public uint TimeBeginPeriod(uint uMilliseconds)
    {
        return TimeBeginPeriodNative(uMilliseconds);
    }

    public uint TimeEndPeriod(uint uMilliseconds)
    {
        return TimeEndPeriodNative(uMilliseconds);
    }

    public void OpenFolderAndSelectItem(string path)
    {
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
    }

    public void OpenFolderAndSelectItem(Uri path)
    {
        if (path is null) return;
        OpenFolderAndSelectItem(path.LocalPath);
    }

    public Bitmap GetFileIcon(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;

        SHFILEINFO shinfo = new SHFILEINFO();
        _ = SHGetFileInfoW(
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
            return null;

        try
        {
            if (iconInfo.hbmColor == IntPtr.Zero)
                return null;

            BITMAP bmp;
            if (GetObject(iconInfo.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out bmp) == 0)
                return null;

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

    /// <summary>
    ///     Find out what process(es) have a lock on the specified file.
    /// </summary>
    /// <param name="path">Path of the file.</param>
    /// <returns>Processes locking the file</returns>
    /// <remarks>
    ///     See also:
    ///     http://msdn.microsoft.com/en-us/library/windows/desktop/aa373661(v=vs.85).aspx
    ///     http://wyupdate.googlecode.com/svn-history/r401/trunk/frmFilesInUse.cs (no copyright in code at time of viewing)
    /// </remarks>
    public List<Process> WhoIsLocking(string path)
    {
        if (!File.Exists(path))
        {
            if (!Directory.Exists(path))
                return []; // Return an empty list, don't care

            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .SelectMany(WhoIsLocking).DistinctBy(x => x.Id).ToList(); // Check all files
        }

        var key = Guid.NewGuid().ToString();
        List<Process> processes = [];

        var res = RmStartSession(out var handle, 0, key);
        if (res != 0) throw new Exception("Could not begin restart session.  Unable to determine file locker.");

        try
        {
            uint pnProcInfo = 0, lpdwRebootReasons = RmRebootReasonNone;
            var resources = new[] { path }; // Just checking on one resource.

            res = RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null);
            if (res != 0) throw new Exception("Could not register resource.");

            //Note: there's a race condition here -- the first call to RmGetList() returns
            //      the total number of process. However, when we call RmGetList() again to get
            //      the actual processes this number may have increased.
            res = RmGetList(handle, out var pnProcInfoNeeded, ref pnProcInfo, null, ref lpdwRebootReasons);
            if (res == 234) // ERROR_MORE_DATA
            {
                // Create an array to store the process results
                var processInfo = new RM_PROCESS_INFO[pnProcInfoNeeded];
                pnProcInfo = pnProcInfoNeeded;

                // Get the list
                res = RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, processInfo, ref lpdwRebootReasons);
                if (res == 0)
                {
                    processes = new List<Process>((int)pnProcInfo);

                    // Enumerate all of the results and add them to the 
                    // list to be returned
                    for (var i = 0; i < pnProcInfo; i++)
                        try
                        {
                            processes.Add(Process.GetProcessById(processInfo[i].Process.dwProcessId));
                        }
                        // catch the error -- in case the process is no longer running
                        catch (Exception)
                        {
                            // ignored
                        }
                }
                else
                {
                    throw new Exception("Could not list processes locking resource.");
                }
            }
            else if (res != 0)
            {
                throw new Exception("Could not list processes locking resource. Failed to get size of result.");
            }
        }
        catch (Exception)
        {
            // ignored
        }
        finally
        {
            RmEndSession(handle);
        }

        return processes;
    }

    public bool IsProcessElevated(Process process)
    {
        var handle = IntPtr.Zero;
        var token = IntPtr.Zero;
        var elevation = IntPtr.Zero;
        try
        {
            handle = OpenProcess(process, ProcessAccessFlags.QueryLimitedInformation);
            if (handle == IntPtr.Zero || !OpenProcessToken(handle, TOKEN_QUERY, out token))
                return true;

            GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevation,
                IntPtr.Zero, 0, out var length);
            if (length == 0) return true;

            elevation = Marshal.AllocHGlobal((int)length);
            if (!GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevation,
                    elevation, length, out _)) return true;

            return Marshal.PtrToStructure<TOKEN_ELEVATION>(elevation).TokenIsElevated != 0;
        }
        catch (Exception)
        {
            return true;
        }
        finally
        {
            if (elevation != IntPtr.Zero) Marshal.FreeHGlobal(elevation);
            if (token != IntPtr.Zero) CloseHandle(token);
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCurrentProcessElevated()
    {
        // Equivalent to WindowsPrincipal.IsInRole(Administrator)
        return IsUserAnAdmin();
    }

    public string GetProcessFilename(Process p)
    {
        var ptr = IntPtr.Zero;
        try
        {
            var capacity = 2000;
            var builder = new StringBuilder(capacity);
            ptr = OpenProcess(ProcessAccessFlags.QueryLimitedInformation, false, p.Id);
            if (ptr == IntPtr.Zero) return null;
            return !QueryFullProcessImageName(ptr, 0, builder, ref capacity) ? null : builder.ToString();
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero) CloseHandle(ptr);
        }
    }

    public string GetSteamInstallDirectory()
    {
        // 64-bit Steam location
        var path = ReadRegistryString(@"SOFTWARE\Wow6432Node\Valve\Steam", "InstallPath");
        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            return path;

        // 32-bit Steam location
        path = ReadRegistryString(@"SOFTWARE\Valve\Steam", "InstallPath");
        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            return path;

        throw new FileNotFoundException("Steam installation directory not found!");
    }

    #region Win32 interop

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const int BI_RGB = 0;
    private const int DIB_RGB_COLORS = 0;
    private const int RmRebootReasonNone = 0;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint HKEY_LOCAL_MACHINE = 0x80000002;
    private const uint KEY_READ = 0x20019;
    private const int ERROR_SUCCESS = 0;

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern bool IsUserAnAdmin();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyEx(
        UIntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueEx(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        byte[] lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);

    private static string ReadRegistryString(string subKey, string valueName)
    {
        IntPtr hKey;
        int result = RegOpenKeyEx((UIntPtr)HKEY_LOCAL_MACHINE, subKey, 0, KEY_READ, out hKey);
        if (result != ERROR_SUCCESS)
            return null;

        try
        {
            uint type;
            uint dataSize = 0;

            // First call to get size
            result = RegQueryValueEx(hKey, valueName, IntPtr.Zero, out type, null!, ref dataSize);
            if (result != ERROR_SUCCESS || dataSize == 0)
                return null;

            var data = new byte[dataSize];
            result = RegQueryValueEx(hKey, valueName, IntPtr.Zero, out type, data, ref dataSize);
            if (result != ERROR_SUCCESS)
                return null;

            // REG_SZ is type 1
            string str = Encoding.Unicode.GetString(data);
            int nullTerm = str.IndexOf('\0');
            return nullTerm >= 0 ? str[..nullTerm] : str;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle,
        uint nFiles,
        string[] rgsFilenames,
        uint nApplications,
        [In] RM_UNIQUE_PROCESS[] rgApplications,
        uint nServices,
        string[] rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Auto)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In] [Out] RM_PROCESS_INFO[] rgAffectedApps,
        ref uint lpdwRebootReasons);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr TokenHandle, TOKEN_INFORMATION_CLASS TokenInformationClass,
        IntPtr TokenInformation, uint TokenInformationLength, out uint ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

    private static IntPtr OpenProcess(Process proc, ProcessAccessFlags flags)
    {
        return OpenProcess((uint)flags, false, (uint)proc.Id);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        [In] IntPtr hProcess,
        [In] int dwFlags,
        [Out] StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        ProcessAccessFlags processAccess,
        bool bInheritHandle,
        int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private struct TOKEN_ELEVATION
    {
#pragma warning disable CS0649
        public uint TokenIsElevated;
#pragma warning restore CS0649
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public readonly int dwProcessId;
        public readonly FILETIME ProcessStartTime;
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000
    }

    private enum TOKEN_INFORMATION_CLASS
    {
        TokenUser = 1,
        TokenGroups,
        TokenPrivileges,
        TokenOwner,
        TokenPrimaryGroup,
        TokenDefaultDacl,
        TokenSource,
        TokenType,
        TokenImpersonationLevel,
        TokenStatistics,
        TokenRestrictedSids,
        TokenSessionId,
        TokenGroupsAndPrivileges,
        TokenSessionReference,
        TokenSandBoxInert,
        TokenAuditPolicy,
        TokenOrigin,
        TokenElevationType,
        TokenLinkedToken,
        TokenElevation,
        TokenHasRestrictions,
        TokenAccessInformation,
        TokenVirtualizationAllowed,
        TokenVirtualizationEnabled,
        TokenIntegrityLevel,
        TokenUIAccess,
        TokenMandatoryPolicy,
        TokenLogonSid,
        MaxTokenInfoClass
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public readonly RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public readonly string strAppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public readonly string strServiceShortName;

        public readonly RM_APP_TYPE ApplicationType;
        public readonly uint AppStatus;
        public readonly uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public readonly bool bRestartable;
    }

    [Flags]
    private enum ProcessAccessFlags : uint
    {
        QueryLimitedInformation = 0x00001000
    }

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
