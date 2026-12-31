using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using NiTEWrapper;
using OpenNIWrapper;
using SkiaSharp;
using Quaternion = System.Numerics.Quaternion;

namespace plugin_KinectOneNiTE;

[Export(typeof(ITrackingDeviceProvider))]
[ExportMetadata("Name", "Xbox One Kinect (NiTE)")]
[ExportMetadata("Guid", "K2VRTEAM-AME2-APII-DVCE-NITEKINECTV2")]
[ExportMetadata("Publisher", "K2VR Team")]
[ExportMetadata("Version", "2.0.0.0")]
[ExportMetadata("Website", "https://github.com/KinectToVR/AME2")]
[ExportMetadata("DependencyLink", "https://docs.k2vr.tech/{0}/one/setup/")]
[ExportMetadata("DependencyInstaller", typeof(UdevInstaller))]
[ExportMetadata("CoreSetupData", typeof(SetupData))]
public class KinectOneProvider : SingleDeviceProvider<KinectOneNiTE>
{
    // The app host, imported from the app's composition container
    [Import(typeof(IAmethystHost))] private IAmethystHost Host { get; set; }

    protected override KinectOneNiTE CreateInstance() => new(Host);
}

public class KinectOneNiTE : ITrackingDevice
{
    // The app host, injected by this plugin's device provider
    private IAmethystHost Host { get; set; }

    public KinectOneNiTE(IAmethystHost host = null)
    {
        // Save the app host, injected by this plugin's device provider
        Host = host;
    }

    // Device identity: stable serial and display name of this single device
    public string Serial => "kinectone";
    public string HardwareSerial { get; private set; }
    public string DisplayName => "Xbox One Kinect";

    // Full-body skeleton tracking supports the seven-point preset
    public TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.FivePoint;

    // This device is a full FBT source, not a diagnostic tap
    public bool IsReadOnlySource => false;

    private bool PluginLoaded { get; set; }
    public bool IsCameraEnabled { get; set; }

    private static readonly object NativeInitLock = new();
    private static bool _nativeResolverConfigured;
    private static string _nativeBaseDir;

    private const int RTLD_NOW = 0x0002;
    private const int RTLD_GLOBAL = 0x0100;

    [DllImport("libdl.so.2", EntryPoint = "dlopen")]
    private static extern IntPtr DlOpenLinux2(string filename, int flags);

    [DllImport("libc.so.6", EntryPoint = "dlopen")]
    private static extern IntPtr DlOpenLinuxC(string filename, int flags);

    private static void TryDlOpenGlobal(string fullPath)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(fullPath)) return;
        try
        {
            if (DlOpenLinuxC(fullPath, RTLD_NOW | RTLD_GLOBAL) != IntPtr.Zero) return;
        }
        catch
        {
            // Fallback to libdl.so.2 on older glibc
        }

        try
        {
            DlOpenLinux2(fullPath, RTLD_NOW | RTLD_GLOBAL);
        }
        catch
        {
            // Ignored
        }
    }

    private static string ResolveNativeDirectory()
    {
        var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        var wrapperFile = OperatingSystem.IsWindows() ? "NiWrapper.dll"
            : OperatingSystem.IsMacOS() ? "libNiWrapper.dylib"
            : "libNiWrapper.so";

        var candidates = new[]
        {
            pluginDir,
            Path.Combine(pluginDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"),
            Path.Combine(pluginDir, "runtimes", OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS() ? "osx-x64" : "linux-x64", "native"),
            Path.Combine(pluginDir, "runtimes", "any", "native")
        };

        return candidates.FirstOrDefault(dir => File.Exists(Path.Combine(dir, wrapperFile))) ?? pluginDir;
    }

    private static void EnsureOpenNiIniConfigured(string nativeDir)
    {
        try
        {
            var driversDir = Path.Combine(nativeDir, "OpenNI2", "Drivers");
            if (!Directory.Exists(driversDir)) return;

            var iniPath = Path.Combine(nativeDir, "OpenNI.ini");
            // OpenNI2 appends Drivers/Repository to m_pathToOpenNI (its own directory), so keep it relative.
            const string content = "[Log]\nVerbosity=3\nLogToConsole=0\nLogToFile=0\n\n[Device]\n\n[Drivers]\nRepository=OpenNI2/Drivers\n";
            if (!File.Exists(iniPath) || File.ReadAllText(iniPath) != content)
                File.WriteAllText(iniPath, content);
        }
        catch
        {
            // Non-fatal: OpenNI2 falls back to OpenNI2/Drivers relative to its own library path
        }
    }

    private static void EnsureNiTeIniConfigured(string nativeDir)
    {
        try
        {
            var localDataDir = Path.Combine(nativeDir, "NiTE2");
            var sharedDataDir = Path.GetFullPath(Path.Combine(nativeDir, "..", "..", "NiTE2"));
            var desiredDataDir = Directory.Exists(localDataDir) ? "DataDir=./NiTE2"
                : Directory.Exists(sharedDataDir) ? "DataDir=../../NiTE2"
                : null;
            if (desiredDataDir is null) return;

            var iniPath = Path.Combine(nativeDir, "NiTE.ini");
            var content = $"[General]\n{desiredDataDir}\n\n[Log]\nVerbosity=3\nLogToConsole=0\nLogToFile=0\n";
            if (!File.Exists(iniPath) || File.ReadAllText(iniPath) != content)
                File.WriteAllText(iniPath, content);
        }
        catch
        {
            // Non-fatal: NiTE2 falls back to ./NiTE2 when cwd is nativeDir
        }
    }

    private static void ConfigureNativeLibraries()
    {
        lock (NativeInitLock)
        {
            if (_nativeResolverConfigured) return;
            _nativeBaseDir = ResolveNativeDirectory();
            EnsureOpenNiIniConfigured(_nativeBaseDir);
            EnsureNiTeIniConfigured(_nativeBaseDir);

            IntPtr ResolveNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
            {
                if (libraryName is not ("NiWrapper" or "NiWrapper_NiTE" or "OpenNI2" or "NiTE2"))
                    return IntPtr.Zero;

                var fileName = OperatingSystem.IsWindows() ? $"{libraryName}.dll"
                    : OperatingSystem.IsMacOS() ? $"lib{libraryName}.dylib"
                    : $"lib{libraryName}.so";

                var fullPath = Path.Combine(_nativeBaseDir, fileName);
                if (!File.Exists(fullPath))
                    return IntPtr.Zero;

                // Try local load first (works when DT_RPATH=$ORIGIN is set and avoids cross-plugin global symbol conflicts)
                if (NativeLibrary.TryLoad(fullPath, out var handle))
                    return handle;

                if (OperatingSystem.IsLinux())
                {
                    foreach (var f2 in Directory.EnumerateFiles(_nativeBaseDir, "libfreenect2.so*").OrderBy(x => x.Length))
                        TryDlOpenGlobal(f2);

                    TryDlOpenGlobal(Path.Combine(_nativeBaseDir, "libOpenNI2.so"));
                    if (libraryName is "NiWrapper_NiTE" or "NiTE2")
                        TryDlOpenGlobal(Path.Combine(_nativeBaseDir, "libNiTE2.so"));

                    if (NativeLibrary.TryLoad(fullPath, out handle))
                        return handle;
                }

                return IntPtr.Zero;
            }

            try { NativeLibrary.SetDllImportResolver(typeof(OpenNI).Assembly, ResolveNative); }
            catch (InvalidOperationException) { /* Already registered */ }

            try { NativeLibrary.SetDllImportResolver(typeof(NiTE).Assembly, ResolveNative); }
            catch (InvalidOperationException) { /* Already registered */ }

            _nativeResolverConfigured = true;
        }
    }

    public bool IsPositionFilterBlockingEnabled => false;
    public bool IsPhysicsOverrideEnabled => false;
    public bool IsSelfUpdateEnabled => true;
    public bool IsFlipSupported => true;
    public bool IsAppOrientationSupported => false;
    public object SettingsInterfaceRoot => null;

    public int DeviceStatus => IsInitialized ? 0 : 1;
    public bool IsInitialized { get; set; }
    public bool IsSkeletonTracked { get; set; }
    public Exception InitException { get; set; }
    public UserTracker BodyTracker { get; set; }
    public Device CurrentDevice { get; set; }
    public VideoStream CurrentSensor { get; set; }
    public VideoStream DepthStream { get; set; }
    public SKBitmap CameraImage { get; set; }
    public static IAmethystHost HostStatic { get; set; }

    private readonly GestureDetector
        _pauseDetectorLeft = new(),
        _pauseDetectorRight = new(),
        _pointDetectorLeft = new(),
        _pointDetectorRight = new();

    public ObservableCollection<TrackedJoint> TrackedJoints { get; } =
        new(Enum.GetValues<TrackedJointType>()
            .Where(x => x is not TrackedJointType.JointManual)
            .Select(x => new TrackedJoint
            {
                Name = HostStatic?.RequestLocalizedString($"/JointsEnum/{x.ToString()}") ?? x.ToString(),
                Role = x,
                SupportedInputActions = x switch
                {
                    TrackedJointType.JointHandLeft =>
                    [
                        new KeyInputAction<bool>
                        {
                            Name = "Left Pause", Description = "Left hand pause gesture", Guid = "PauseLeft_OneNiTE", GetHost = () => HostStatic
                        },
                        new KeyInputAction<bool>
                        {
                            Name = "Left Point", Description = "Left hand point gesture", Guid = "PointLeft_OneNiTE", GetHost = () => HostStatic
                        }
                    ],
                    TrackedJointType.JointHandRight =>
                    [
                        new KeyInputAction<bool>
                        {
                            Name = "Right Pause", Description = "Right hand pause gesture", Guid = "PauseRight_OneNiTE", GetHost = () => HostStatic
                        },
                        new KeyInputAction<bool>
                        {
                            Name = "Right Point", Description = "Right hand point gesture", Guid = "PointRight_OneNiTE", GetHost = () => HostStatic
                        }
                    ],
                    _ => []
                }
            }));

    public string DeviceStatusString => PluginLoaded
        ? DeviceStatus switch
        {
            0 => Host.RequestLocalizedString("/Plugins/KinectOne/Statuses/Success"),
            1 when InitException is null => Host.RequestLocalizedString("/Plugins/KinectOne/Statuses/NotAvailable"),
            1 when InitException is not null => Host.RequestLocalizedString("/Plugins/KinectOne/Statuses/NotAvailable")
                                                + $"{InitException?.Message ?? "E_UNKNOWN"}",
            _ => $"Undefined: {DeviceStatus}\nE_UNDEFINED\nSomething weird has happened, although we can't tell what."
        }
        : $"Undefined: {DeviceStatus}\nE_UNDEFINED\nSomething weird has happened, although we can't tell what.";

    public Uri ErrorDocsUri => new($"https://docs.k2vr.tech/{Host?.DocsLanguageCode ?? "en"}/one/troubleshooting/");

    public Task OnLoad()
    {
        HostStatic = Host;
        PluginLoaded = true;

        try
        {
            lock (Host.UpdateThreadLock)
            {
                for (var i = 0; i < TrackedJoints.Count; i++)
                {
                    TrackedJoints[i] = TrackedJoints[i].WithName(Host?.RequestLocalizedString(
                        $"/JointsEnum/{TrackedJoints[i].Role.ToString()}") ?? TrackedJoints[i].Role.ToString());

                    foreach (var action in TrackedJoints[i].SupportedInputActions)
                    {
                        var shortKey = action.Guid.Replace("_OneNiTE", "");
                        action.Name = Host!.RequestLocalizedString($"/InputActions/Names/{shortKey}");
                        action.Description = Host.RequestLocalizedString($"/InputActions/Descriptions/{shortKey}");

                        using var iconStream = File.OpenRead(Path.Join(
                            Directory.GetParent(Assembly.GetExecutingAssembly().Location)!.FullName,
                            "Assets", "Resources", "Icons", $"{(((dynamic)Host).IsDarkMode as bool? ?? false ? "D" : "W")}_{shortKey}.png"));
                        action.Image = new Image
                        {
                            Source = Bitmap.DecodeToHeight(iconStream, 500)
                        };
                    }
                }
            }
        }
        catch (Exception e)
        {
            Host?.Log($"Error setting joint names! Message: {e.Message}", LogSeverity.Error);
        }

        return Task.CompletedTask;
    }

    public async Task Initialize()
    {
        await Task.Run(() =>
        {
            OpenNI.Status result;

            try
            {
                InitException = null;
                ConfigureNativeLibraries();

                lock (NativeInitLock)
                {
                    var prevDir = Environment.CurrentDirectory;
                    try
                    {
                        if (!string.IsNullOrEmpty(_nativeBaseDir) && Directory.Exists(_nativeBaseDir))
                            Environment.CurrentDirectory = _nativeBaseDir;

                        result = OpenNI.Initialize();
                    }
                    finally
                    {
                        Environment.CurrentDirectory = prevDir;
                    }
                }

                OpenNI.OnDeviceConnected -= OnDeviceConnected;
                OpenNI.OnDeviceDisconnected -= OnDeviceDisconnected;
                OpenNI.OnDeviceConnected += OnDeviceConnected;
                OpenNI.OnDeviceDisconnected += OnDeviceDisconnected;

                var devices = OpenNI.EnumerateDevices();
                OnDeviceConnected(devices.FirstOrDefault());
            }
            catch (Exception ex)
            {
                result = OpenNI.Status.Error;
                Host.Log(ex);

                InitException = ex;
                IsInitialized = false;
            }

            switch (result)
            {
                case OpenNI.Status.Ok:
                    Host.Log($"Tried to initialize the Kinect One (NiTE) sensor with status: {DeviceStatusString}");
                    break;
                default:
                    Host.Log($"Couldn't initialize the Kinect One (NiTE) sensor! Status: {DeviceStatusString} ({result})", LogSeverity.Warning);
                    break;
            }
        });
    }

    public void OnDeviceConnected(DeviceInfo device)
    {
        if (device is null) return;

        var newDevice = device.OpenDevice();

        if (!newDevice.HasSensor(Device.SensorType.Depth))
        {
            newDevice.Dispose();
            return;
        }

        if (CurrentSensor is not null)
        {
            try
            {
                IsInitialized = false;
                CurrentSensor.Stop();
                CurrentSensor.OnNewFrame -= CurrentSensorOnNewFrame;
                CurrentSensor.Dispose();
                CurrentSensor = null;
            }
            catch
            {
                // ignored
            }
        }

        if (DepthStream is not null)
        {
            try
            {
                IsInitialized = false;
                DepthStream.Stop();
                DepthStream.Dispose();
                DepthStream = null;
            }
            catch
            {
                // ignored
            }
        }

        if (BodyTracker is not null)
        {
            try
            {
                BodyTracker.OnNewData -= BodyTracker_OnNewData;
                BodyTracker.Dispose();
                BodyTracker = null;
            }
            catch
            {
                // ignored
            }
        }

        if (CurrentDevice is not null)
        {
            try
            {
                IsInitialized = false;
                CurrentDevice.Dispose();
                CurrentDevice = null;
            }
            catch
            {
                // ignored
            }
        }

        CurrentDevice = newDevice;
        HardwareSerial = string.IsNullOrWhiteSpace(device.Uri) ? null : device.Uri.Trim();

        // Color (optional on some Kinect v2 configurations, start if available)
        if (CurrentDevice.HasSensor(Device.SensorType.Color))
        {
            CurrentSensor = CurrentDevice.CreateVideoStream(Device.SensorType.Color);
            if (CurrentSensor?.Start() is OpenNI.Status.Ok)
                CurrentSensor.OnNewFrame += CurrentSensorOnNewFrame;
            else
                Host.Log("Failed to start color video stream.", LogSeverity.Warning);
        }

        // Depth
        DepthStream = CurrentDevice.CreateVideoStream(Device.SensorType.Depth);
        if (DepthStream?.Start() is not OpenNI.Status.Ok)
            Host.Log("Failed to start depth stream.", LogSeverity.Error);

        // Set up NiTE
        NiTE.Status result;

        try
        {
            ConfigureNativeLibraries();
            lock (NativeInitLock)
            {
                var prevDir = Environment.CurrentDirectory;
                try
                {
                    if (!string.IsNullOrEmpty(_nativeBaseDir) && Directory.Exists(_nativeBaseDir))
                        Environment.CurrentDirectory = _nativeBaseDir;

                    result = NiTE.Initialize();
                    if (result is NiTE.Status.Ok)
                        BodyTracker = UserTracker.Create(CurrentDevice);
                }
                finally
                {
                    Environment.CurrentDirectory = prevDir;
                }
            }

            if (result is NiTE.Status.Ok && BodyTracker is not null && BodyTracker.IsValid)
            {
                BodyTracker.OnNewData += BodyTracker_OnNewData;
                InitException = null;
                IsInitialized = true;
            }
            else
            {
                IsInitialized = false;
            }
        }
        catch (Exception ex)
        {
            result = NiTE.Status.Error;
            Host.Log(ex);

            InitException = ex;
            IsInitialized = false;
        }

        switch (result)
        {
            case NiTE.Status.Ok:
                Host.Log($"Tried to initialize the Kinect One (NiTE) sensor with status: {DeviceStatusString}");
                break;
            case NiTE.Status.Error or NiTE.Status.BadUserId:
                Host.Log($"Couldn't initialize the Kinect One (NiTE) sensor! Status: {DeviceStatusString}", LogSeverity.Warning);
                break;
            default:
                Host.Log("Tried to initialize the Kinect One (NiTE), but a native exception occurred!", LogSeverity.Error);
                break;
        }

        Host?.RefreshStatusInterface();
    }

    private void CurrentSensorOnNewFrame(VideoStream stream)
    {
        if (!stream.IsValid || !stream.IsFrameAvailable() || !IsCameraEnabled) return;

        using var frame = stream.ReadFrame();
        if (!frame.IsValid) return;

        try
        {
            var (buffer, width, height, format) = frame
                .GetFrame(VideoFrameRef.CopyBitmapOptions.Force24BitRgb | VideoFrameRef.CopyBitmapOptions.DepthFillShadow);

            if (buffer is null || buffer.Length == 0)
                return;

            var srcRowBytes = width * 3;
            var info32 = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);

            if (CameraImage == null || !CameraImage.Info.Equals(info32))
            {
                CameraImage?.Dispose();
                CameraImage = new SKBitmap(info32, SKBitmapAllocFlags.None);
            }

            unsafe
            {
                fixed (byte* srcBase = buffer)
                {
                    var dstBase = (byte*)CameraImage.GetPixels().ToPointer();
                    var dstRowBytes = CameraImage.RowBytes;

                    for (var y = 0; y < height; y++)
                    {
                        var src = srcBase + y * srcRowBytes;
                        var dst = dstBase + y * dstRowBytes;

                        for (var x = 0; x < width; x++)
                        {
                            var r = src[3 * x + 0];
                            var g = src[3 * x + 1];
                            var b = src[3 * x + 2];

                            dst[4 * x + 0] = b;
                            dst[4 * x + 1] = g;
                            dst[4 * x + 2] = r;
                            dst[4 * x + 3] = 0xFF;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Host.Log(ex);
        }
    }

    public void OnDeviceDisconnected(DeviceInfo device)
    {
        if (CurrentDevice is null || device != CurrentDevice.DeviceInfo) return;

        Shutdown();
        Host?.RefreshStatusInterface();
    }

    public Task Shutdown()
    {
        NiTE.Status result;

        try
        {
            Host.Log("Shutting down...");
            IsInitialized = false;
            IsSkeletonTracked = false;

            OpenNI.OnDeviceConnected -= OnDeviceConnected;
            OpenNI.OnDeviceDisconnected -= OnDeviceDisconnected;

            if (CurrentSensor is not null)
            {
                CurrentSensor.Stop();
                CurrentSensor.OnNewFrame -= CurrentSensorOnNewFrame;
                CurrentSensor.Dispose();
                CurrentSensor = null;
            }

            if (DepthStream is not null)
            {
                DepthStream.Stop();
                DepthStream.Dispose();
                DepthStream = null;
            }

            if (BodyTracker is not null)
            {
                BodyTracker.OnNewData -= BodyTracker_OnNewData;
                BodyTracker.Dispose();
                BodyTracker = null;
            }

            if (CurrentDevice is not null)
            {
                CurrentDevice.Dispose();
                CurrentDevice = null;
            }

            HardwareSerial = null;

            NiTE.Shutdown();
            OpenNI.Shutdown();

            result = NiTE.Status.Ok;
        }
        catch (Exception ex)
        {
            Host.Log(ex);
            result = NiTE.Status.Error;
        }

        switch (result)
        {
            case NiTE.Status.Ok:
                Host.Log($"Tried to shutdown the Kinect One (NiTE) sensor with status: {DeviceStatusString}");
                break;
            case NiTE.Status.Error:
                Host.Log($"Kinect One (NiTE) sensor is already shut down! Status: {DeviceStatusString}", LogSeverity.Warning);
                break;
            default:
                Host.Log("Tried to shutdown the Kinect One (NiTE) sensor, but a native exception occurred!", LogSeverity.Error);
                break;
        }

        return Task.CompletedTask;
    }

    public void Update()
    {
    }

    private void BodyTracker_OnNewData(UserTracker userTracker)
    {
        if (!userTracker.IsValid)
            return;

        using var frame = userTracker.ReadFrame();

        foreach (var frameUser in frame.Users)
        {
            if (frameUser.IsNew)
            {
                Host.Log($"New user {frameUser.UserId}");
                userTracker.StartSkeletonTracking(frameUser.UserId);
                IsSkeletonTracked = false;
            }
            else if (frameUser.IsLost)
            {
                Host.Log($"Lost user {frameUser.UserId}");
                IsSkeletonTracked = false;
            }
        }

        var user = frame.Users.FirstOrDefault(x => x.IsVisible);
        if (user is null)
        {
            IsSkeletonTracked = false;
            return;
        }

        if (user.Skeleton.State is not Skeleton.SkeletonState.None)
        {
            var head = user.Skeleton.GetJoint(SkeletonJoint.JointType.Head);
            IsSkeletonTracked = head.IsValid && head.Position.ToVector() != Vector3.Zero;

            if (!IsSkeletonTracked)
                return;

            foreach (var (x, index) in Enum.GetValues<TrackedJointType>()
                         .Where(x => x is not TrackedJointType.JointManual)
                         .Select((t, i) => (user.Skeleton.GetJoint(t.AsNui()), i)))
            {
                var joint = TrackedJoints[index];
                var isSkeletonTracked = user.Skeleton.State == Skeleton.SkeletonState.Tracked;
                var posConf = isSkeletonTracked && x.IsValid ? Math.Clamp(x.PositionConfidence, 0.0f, 1.0f) : 0.0f;
                var oriConf = isSkeletonTracked && x.IsValid ? Math.Clamp(x.OrientationConfidence, 0.0f, 1.0f) : 0.0f;

                joint.TrackingState = user.Skeleton.State switch
                {
                    Skeleton.SkeletonState.Tracked when posConf > 0.4f && x.IsValid => TrackedJointState.StateTracked,
                    Skeleton.SkeletonState.Tracked => TrackedJointState.StateInferred,
                    _ => TrackedJointState.StateNotTracked
                };

                joint.PositionConfidence = posConf;
                joint.OrientationConfidence = oriConf;
                joint.Position = x.Position.ToVector().Safe();
                joint.Orientation = x.Orientation.ToQuaternion().Safe();
            }

            UpdateActions(user.Skeleton);
        }
        else
        {
            IsSkeletonTracked = false;
        }
    }

    private void UpdateActions(Skeleton skeleton)
    {
        if (skeleton is null)
            return;

        try
        {
            var shoulderLeft = skeleton.GetJoint(SkeletonJoint.JointType.LeftShoulder).Position.ToVector();
            var shoulderRight = skeleton.GetJoint(SkeletonJoint.JointType.RightShoulder).Position.ToVector();
            var elbowLeft = skeleton.GetJoint(SkeletonJoint.JointType.LeftElbow).Position.ToVector();
            var elbowRight = skeleton.GetJoint(SkeletonJoint.JointType.RightElbow).Position.ToVector();
            var handLeft = skeleton.GetJoint(SkeletonJoint.JointType.LeftHand).Position.ToVector();
            var handRight = skeleton.GetJoint(SkeletonJoint.JointType.RightHand).Position.ToVector();

            var armDotLeft = Vector3.Dot(
                Vector3.Normalize(elbowLeft - shoulderLeft),
                Vector3.Normalize(handLeft - elbowLeft));

            var armDownDotLeft = Vector3.Dot(
                new Vector3(0.0f, -1.0f, 0.0f),
                Vector3.Normalize(handLeft - elbowLeft));

            var armTiltDotLeft = Vector3.Dot(
                Vector3.Normalize(shoulderLeft - shoulderRight),
                Vector3.Normalize(handLeft - elbowLeft));

            var armDotRight = Vector3.Dot(
                Vector3.Normalize(elbowRight - shoulderRight),
                Vector3.Normalize(handRight - elbowRight));

            var armDownDotRight = Vector3.Dot(
                new Vector3(0.0f, -1.0f, 0.0f),
                Vector3.Normalize(handRight - elbowRight));

            var armTiltDotRight = Vector3.Dot(
                Vector3.Normalize(shoulderRight - shoulderLeft),
                Vector3.Normalize(handRight - elbowRight));

            if (TrackedJoints[(int)TrackedJointType.JointHandLeft].SupportedInputActions.IsUsed(0, out var pauseActionLeft))
                Host.ReceiveKeyInput(pauseActionLeft, _pauseDetectorLeft.Update(armDotLeft > 0.9f && armTiltDotLeft is > 0.4f and < 0.7f));

            if (TrackedJoints[(int)TrackedJointType.JointHandRight].SupportedInputActions.IsUsed(0, out var pauseActionRight))
                Host.ReceiveKeyInput(pauseActionRight, _pauseDetectorRight.Update(armDotRight > 0.9f && armTiltDotRight is > 0.4f and < 0.7f));

            if (TrackedJoints[(int)TrackedJointType.JointHandLeft].SupportedInputActions.IsUsed(1, out var pointActionLeft))
            {
                Host.ReceiveKeyInput(pointActionLeft, _pointDetectorLeft
                    .Update(armDotLeft > 0.9f && armTiltDotLeft is > -0.5f and < 0.5f && armDownDotLeft is > -0.3f and < 0.7f));
            }

            if (TrackedJoints[(int)TrackedJointType.JointHandRight].SupportedInputActions.IsUsed(1, out var pointActionRight))
            {
                Host.ReceiveKeyInput(pointActionRight, _pointDetectorRight
                    .Update(armDotRight > 0.9f && armTiltDotRight is > -0.5f and < 0.5f && armDownDotRight is > -0.3f and < 0.7f));
            }
        }
        catch (Exception ex)
        {
            Host?.Log(ex);
        }
    }

    public void SignalJoint(int jointId)
    {
        // ignored
    }

    // The camera preview reflection contract was removed
    // from the app; no replacement members are needed here.

    private System.Drawing.Size MapCoordinate(Vector3 arg)
    {
        if (!IsInitialized || BodyTracker is null || DepthStream is null || !DepthStream.IsValid)
            return System.Drawing.Size.Empty;

        if (BodyTracker.ConvertJointCoordinatesToDepth(arg.X * 1000.0f, arg.Y * 1000.0f, arg.Z * 1000.0f, out var px, out var py)
            is not NiTE.Status.Ok) return System.Drawing.Size.Empty;

        var dx = (int)Math.Round(px);
        var dy = (int)Math.Round(py);

        if (CurrentSensor is not null && CurrentSensor.IsValid)
        {
            var dz = (ushort)Math.Clamp((int)Math.Round(arg.Z * 1000.0f), 0, ushort.MaxValue);
            if (CoordinateConverter.ConvertDepthToColor(DepthStream, CurrentSensor, dx, dy, dz, out var cx, out var cy)
                is OpenNI.Status.Ok)
                return new System.Drawing.Size(cx, cy);
        }

        return new System.Drawing.Size(dx, dy);
    }
}

internal static class Utils
{
    public static Quaternion Safe(this Quaternion q)
    {
        return (q.X is 0 && q.Y is 0 && q.Z is 0 && q.W is 0) ||
               float.IsNaN(q.X) || float.IsNaN(q.Y) || float.IsNaN(q.Z) || float.IsNaN(q.W)
            ? Quaternion.Identity
            : q;
    }

    public static Vector3 Safe(this Vector3 v)
    {
        return float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z)
            ? Vector3.Zero
            : v;
    }

    public static bool At<T>(this SortedSet<T> set, int at, out T result)
    {
        try
        {
            result = set.ElementAt(at);
        }
        catch
        {
            result = default;
            return false;
        }

        return true;
    }

    public static bool IsUsed(this SortedSet<IKeyInputAction> set, int at, out IKeyInputAction action)
    {
        return set.At(at, out action) && (KinectOneNiTE.HostStatic?.CheckInputActionIsUsed(action) ?? false);
    }

    public static TrackedJoint WithName(this TrackedJoint joint, string name)
    {
        return new TrackedJoint
        {
            Name = name,
            Role = joint.Role,
            Acceleration = joint.Acceleration,
            AngularAcceleration = joint.AngularAcceleration,
            AngularVelocity = joint.AngularVelocity,
            Orientation = joint.Orientation,
            Position = joint.Position,
            SupportedInputActions = joint.SupportedInputActions,
            TrackingState = joint.TrackingState,
            Velocity = joint.Velocity
        };
    }
}

public static class Extensions
{
    public static Vector3 ToVector(this Point3D point) => new Vector3(point.X, point.Y, point.Z) * 0.001f;

    public static Quaternion ToQuaternion(this NiTEWrapper.Quaternion quat) => new(quat.X, quat.Y, quat.Z, quat.W);

    public static SkeletonJoint.JointType AsNui(this TrackedJointType type)
    {
        return type switch
        {
            TrackedJointType.JointHead => SkeletonJoint.JointType.Head,
            TrackedJointType.JointNeck => SkeletonJoint.JointType.Neck,
            TrackedJointType.JointSpineShoulder => SkeletonJoint.JointType.Neck,
            TrackedJointType.JointShoulderLeft => SkeletonJoint.JointType.LeftShoulder,
            TrackedJointType.JointElbowLeft => SkeletonJoint.JointType.LeftElbow,
            TrackedJointType.JointWristLeft => SkeletonJoint.JointType.LeftHand,
            TrackedJointType.JointHandLeft => SkeletonJoint.JointType.LeftHand,
            TrackedJointType.JointHandTipLeft => SkeletonJoint.JointType.LeftHand,
            TrackedJointType.JointThumbLeft => SkeletonJoint.JointType.LeftHand,
            TrackedJointType.JointShoulderRight => SkeletonJoint.JointType.RightShoulder,
            TrackedJointType.JointElbowRight => SkeletonJoint.JointType.RightElbow,
            TrackedJointType.JointWristRight => SkeletonJoint.JointType.RightHand,
            TrackedJointType.JointHandRight => SkeletonJoint.JointType.RightHand,
            TrackedJointType.JointHandTipRight => SkeletonJoint.JointType.RightHand,
            TrackedJointType.JointThumbRight => SkeletonJoint.JointType.RightHand,
            TrackedJointType.JointSpineMiddle => SkeletonJoint.JointType.Torso,
            TrackedJointType.JointSpineWaist => SkeletonJoint.JointType.Torso,
            TrackedJointType.JointHipLeft => SkeletonJoint.JointType.LeftHip,
            TrackedJointType.JointKneeLeft => SkeletonJoint.JointType.LeftKnee,
            TrackedJointType.JointFootLeft => SkeletonJoint.JointType.LeftFoot,
            TrackedJointType.JointFootTipLeft => SkeletonJoint.JointType.LeftFoot,
            TrackedJointType.JointHipRight => SkeletonJoint.JointType.RightHip,
            TrackedJointType.JointKneeRight => SkeletonJoint.JointType.RightKnee,
            TrackedJointType.JointFootRight => SkeletonJoint.JointType.RightFoot,
            TrackedJointType.JointFootTipRight => SkeletonJoint.JointType.RightFoot,
            _ => SkeletonJoint.JointType.Head
        };
    }
}
