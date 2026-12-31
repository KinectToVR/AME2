using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Amethyst.Contract;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Timer = System.Timers.Timer;

namespace plugin_OwoTrack;

[Export(typeof(ITrackingDeviceProvider))]
[ExportMetadata("Name", "owoTrackVR")]
[ExportMetadata("Guid", "K2VRTEAM-AME2-APII-DVCE-DVCEOWOTRACK")]
[ExportMetadata("Publisher", "K2VR Team")]
[ExportMetadata("Version", "2.0.0.0")]
[ExportMetadata("Website", "https://github.com/KinectToVR/AME2")]
[ExportMetadata("DependencyLink", "https://docs.k2vr.tech/{0}/owo/about/")]
[ExportMetadata("CoreSetupData", typeof(SetupData))]
public class OwoTrackProvider : ITrackingDeviceProvider
{
    public const int DefaultBasePort = 6969;

    // The app host, imported from the app's composition container
    [Import(typeof(IAmethystHost))] private IAmethystHost Host { get; set; }

    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;
    public ObservableCollection<ITrackingDevice> Devices { get; } = [];
    public object ProviderSettingsRoot => null;
    public bool SupportsMultipleDevices => true;

    public Task OnLoad() => Task.CompletedTask;

    public async Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(savedSerial))
        {
            var existing = Devices.FirstOrDefault(d =>
                string.Equals(d.Serial, savedSerial, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                return existing;
        }

        var (serial, defaultPort) = ResolveIdentity(savedSerial);
        var persistedPort = Host?.PluginSettings.GetSetting($"{serial}.Port", defaultPort) ?? defaultPort;
        if (persistedPort is < 1024 or > 65535)
            persistedPort = defaultPort;

        var device = new OwoTrack(Host, serial, persistedPort);
        await device.OnLoad();
        Devices.Add(device);
        return device;
    }

    public async Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
    {
        if (device is null) return;
        await device.Shutdown();
        if (device is OwoTrack owo)
            owo.DisposeTimer();
        Devices.Remove(device);
    }

    public async Task Shutdown()
    {
        foreach (var device in Devices.ToList())
        {
            await device.Shutdown();
            if (device is OwoTrack owo)
                owo.DisposeTimer();
        }

        Devices.Clear();
        Discovery.Stop();
    }

    private (string Serial, int Port) ResolveIdentity(string savedSerial)
    {
        if (!string.IsNullOrWhiteSpace(savedSerial))
        {
            // Parse "owotrack-6970" style serials to recover the original port
            const string prefix = "owotrack-";
            if (savedSerial.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(savedSerial.AsSpan(prefix.Length), out var parsedPort) &&
                parsedPort is >= 1024 and <= 65535)
            {
                return (savedSerial, parsedPort);
            }

            return (savedSerial, PickNextUnusedPort());
        }

        var nextPort = PickNextUnusedPort();
        return ($"owotrack-{nextPort}", nextPort);
    }

    internal Func<int, bool> PortAvailabilityProbe { get; set; } = IsUdpPortAvailable;

    internal static bool IsUdpPortAvailable(int port)
    {
        if (port is < 1024 or > 65535) return false;

        try
        {
            var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners();
            if (activeListeners.Any(ep => ep.Port == port))
                return false;
        }
        catch
        {
            // Fall through to direct bind probe if IPGlobalProperties is restricted
        }

        try
        {
            using var probe = new UdpClient(port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    internal int PickNextUnusedPort()
    {
        var usedPorts = Devices
            .OfType<OwoTrack>()
            .Select(d => d.Port)
            .ToHashSet();

        var probe = PortAvailabilityProbe ?? IsUdpPortAvailable;
        for (var candidate = DefaultBasePort; candidate <= 65535; candidate++)
        {
            if (!usedPorts.Contains(candidate) && probe(candidate))
                return candidate;
        }

        // Fallback if all OS ports above DefaultBasePort appear busy
        var fallback = DefaultBasePort;
        while (usedPorts.Contains(fallback) && fallback < 65535)
            fallback++;
        return fallback;
    }
}

public class OwoTrack : ITrackingDevice
{
    private readonly Timer _updateTimer;
    private readonly OwoTrackCalibrationProvider _calibrationProvider;
    private Handler.ConnectionStatus _statusBackup = Handler.ConnectionStatus.NotStarted;

    public OwoTrack(IAmethystHost host = null, string serial = null, int port = OwoTrackProvider.DefaultBasePort)
    {
        Host = host;
        Serial = string.IsNullOrWhiteSpace(serial) ? $"owotrack-{port}" : serial;
        Handler = new Handler(host) { Port = port };
        _calibrationProvider = new OwoTrackCalibrationProvider(this);

        // Set up a server update timer for UDP polling
        _updateTimer = new Timer
        {
            Interval = 25,
            AutoReset = true,
            Enabled = true
        };
        _updateTimer.Elapsed += (_, _) =>
        {
            if (!PluginLoaded || !Handler.IsInitialized) return;
            Handler.Update();
        };
        _updateTimer.Start();
    }

    internal IAmethystHost Host { get; set; }
    internal Handler Handler { get; }

    public int Port => Handler.Port;

    // Device identity: stable per-instance serial and display name
    public string Serial { get; }
    public string HardwareSerial => null;
    public string DisplayName => $"owoTrackVR ({Port})";

    // IMU devices recommend the waist-only preset (HMD YawOnly anchor)
    public TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.WaistOnly;

    // This device is a full FBT source, not a diagnostic tap
    public bool IsReadOnlySource => false;

    // Custom Forward / Down orientation calibration sequence
    public ICalibrationProvider CalibrationProvider => _calibrationProvider;

    private bool CalibrationPending { get; set; }

    internal Quaternion GlobalRotation { get; set; } = Quaternion.Identity;
    internal Quaternion LocalRotation { get; set; } = Quaternion.Identity;

    private bool PluginLoaded { get; set; }
    private UserControl InterfaceRoot { get; set; }

    public bool IsSkeletonTracked => Handler.IsInitialized && Handler.Status == Handler.ConnectionStatus.Ok;
    public bool IsPositionFilterBlockingEnabled => false;
    public bool IsPhysicsOverrideEnabled => false;
    public bool IsSelfUpdateEnabled => false;
    public bool IsFlipSupported => false;
    public bool IsAppOrientationSupported => false;
    public bool IsSettingsDaemonSupported => true;
    public object SettingsInterfaceRoot => InterfaceRoot;

    public ObservableCollection<TrackedJoint> TrackedJoints { get; } =
    [
        new()
        {
            Name = nameof(TrackedJointType.JointSpineWaist),
            Role = TrackedJointType.JointSpineWaist,
            PositionConfidence = 0.0f,
            OrientationConfidence = 0.0f,
            TrackingState = TrackedJointState.StateNotTracked
        }
    ];

    public int DeviceStatus
    {
        get
        {
            UpdateSettingsInterface();
            return (int)Handler.Status;
        }
    }

    public Uri ErrorDocsUri => new($"https://docs.k2vr.tech/{Host?.DocsLanguageCode ?? "en"}/owo/setup/");

    public bool IsInitialized => Handler.IsInitialized;

    public string DeviceStatusString => PluginLoaded
        ? DeviceStatus switch
        {
            (int)Handler.ConnectionStatus.NotStarted => Host.RequestLocalizedString("/Plugins/OWO/Statuses/NotStarted"),
            (int)Handler.ConnectionStatus.Ok => Host.RequestLocalizedString("/Plugins/OWO/Statuses/Success"),
            (int)Handler.ConnectionStatus.ConnectionDead => Host.RequestLocalizedString("/Plugins/OWO/Statuses/ConnectionDead"),
            (int)Handler.ConnectionStatus.NoData => Host.RequestLocalizedString("/Plugins/OWO/Statuses/NoData"),
            (int)Handler.ConnectionStatus.InitFailed => Host.RequestLocalizedString("/Plugins/OWO/Statuses/InitFailure"),
            (int)Handler.ConnectionStatus.PortsTaken => Host.RequestLocalizedString("/Plugins/OWO/Statuses/NoPorts"),
            _ => $"Undefined: {DeviceStatus}\nE_UNDEFINED\nSomething weird has happened, though we can't tell what."
        }
        : $"Undefined: {DeviceStatus}\nE_UNDEFINED\nSomething weird has happened, though we can't tell what.";

    private string GlobalRotationKey => $"{Serial}.GlobalRotation";
    private string LocalRotationKey => $"{Serial}.LocalRotation";
    private string PortKey => $"{Serial}.Port";

    internal void PersistCalibration(Quaternion globalRotation, Quaternion localRotation)
    {
        if (globalRotation == Quaternion.Zero) globalRotation = Quaternion.Identity;
        if (localRotation == Quaternion.Zero) localRotation = Quaternion.Identity;

        GlobalRotation = Quaternion.Normalize(globalRotation);
        LocalRotation = Quaternion.Normalize(localRotation);

        Handler.GlobalRotation = GlobalRotation;
        Handler.LocalRotation = LocalRotation;

        Host?.PluginSettings.SetSetting(GlobalRotationKey, GlobalRotation);
        Host?.PluginSettings.SetSetting(LocalRotationKey, LocalRotation);
    }

    internal void DisposeTimer()
    {
        _updateTimer.Stop();
        _updateTimer.Dispose();
    }

    public Task OnLoad()
    {
        // Load per-serial calibration values from settings
        var savedPort = Host?.PluginSettings.GetSetting(PortKey, Handler.Port) ?? Handler.Port;
        if (savedPort is >= 1024 and <= 65535)
            Handler.Port = savedPort;

        GlobalRotation = Host?.PluginSettings.GetSetting(GlobalRotationKey, Quaternion.Identity) ?? Quaternion.Identity;
        LocalRotation = Host?.PluginSettings.GetSetting(LocalRotationKey, Quaternion.Identity) ?? Quaternion.Identity;

        // Guard against zero quaternions from corrupted settings
        if (GlobalRotation == Quaternion.Zero) GlobalRotation = Quaternion.Identity;
        if (LocalRotation == Quaternion.Zero) LocalRotation = Quaternion.Identity;

        // Re-register status handler
        Handler.StatusChanged -= StatusChangedEventHandler;
        Handler.StatusChanged += StatusChangedEventHandler;

        // Copy calibration values to the handler
        Handler.GlobalRotation = GlobalRotation;
        Handler.LocalRotation = LocalRotation;

        // Resolve local network addresses
        if (!PluginLoaded) Handler.OnLoad();

        // Settings UI setup
        IpTextBlock = new TextBlock
        {
            Text = Handler.Addresses.Count > 1
                ? $"[ {string.Join(", ", Handler.Addresses)} ]"
                : Handler.Addresses.ElementAtOrDefault(0) ?? "127.0.0.1",
            Margin = new Thickness(5, 3, 3, 3),
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap
        };
        IpLabelTextBlock = new TextBlock
        {
            Text = Host?.RequestLocalizedString(Handler.Addresses.Count > 1
                ? "/Plugins/OWO/Settings/Labels/LocalIP/Multiple"
                : "/Plugins/OWO/Settings/Labels/LocalIP/One") ?? "Local IP:",
            Margin = new Thickness(3),
            Opacity = 0.5,
            VerticalAlignment = VerticalAlignment.Top
        };

        PortLabelTextBlock = new TextBlock
        {
            Text = Host?.RequestLocalizedString("/Plugins/OWO/Settings/Labels/Port") ?? "Port:",
            Margin = new Thickness(3),
            Opacity = 0.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        PortNumberBox = new NumericUpDown
        {
            Value = Handler.Port,
            Minimum = 1024,
            Maximum = 65535,
            Increment = 1,
            FormatString = "0",
            Margin = new Thickness(5, 0, 5, 0),
            MinWidth = 110
        };
        ApplyPortButton = new Button
        {
            Content = Host?.RequestLocalizedString("/Plugins/OWO/Settings/Buttons/ApplyPort") is { Length: > 0 } lbl &&
                      lbl != "/Plugins/OWO/Settings/Buttons/ApplyPort"
                ? lbl
                : "Apply and rebind",
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        MessageTextBlock = new TextBlock
        {
            Text = Host?.RequestLocalizedString("/Plugins/OWO/Settings/Notices/NotStarted") ?? "Not started",
            Margin = new Thickness(3),
            Opacity = 0.5
        };
        CalibrationTextBlock = new TextBlock { IsVisible = false };

        CalibrateForwardButton = new Button
        {
            FontWeight = FontWeight.SemiBold,
            Content = Host?.RequestLocalizedString("/Plugins/OWO/Settings/Buttons/Calibration/Forward") ?? "Calibrate Forward",
            Margin = new Thickness(3),
            IsEnabled = false,
            IsVisible = false
        };
        CalibrateDownButton = new Button
        {
            FontWeight = FontWeight.SemiBold,
            Content = Host?.RequestLocalizedString("/Plugins/OWO/Settings/Buttons/Calibration/Down") ?? "Calibrate Down",
            Margin = new Thickness(3),
            IsEnabled = false,
            IsVisible = false
        };

        InterfaceRoot = new UserControl
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
                        VerticalAlignment = VerticalAlignment.Top,
                        Children = { IpLabelTextBlock, IpTextBlock }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children = { PortLabelTextBlock, PortNumberBox, ApplyPortButton },
                        Margin = new Thickness(0, 4, 0, 12)
                    },
                    MessageTextBlock,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children = { CalibrateForwardButton, CalibrateDownButton },
                        Margin = new Thickness(0, 0, 0, 15)
                    },
                    CalibrationTextBlock
                }
            }
        };

        Grid.SetColumn(IpTextBlock, 1);

        ApplyPortButton.Click += ApplyPortButton_Click;
        CalibrateForwardButton.Click += CalibrateForwardButton_Click;
        CalibrateDownButton.Click += CalibrateDownButton_Click;

        PluginLoaded = true;
        UpdateSettingsInterface(true);
        return Task.CompletedTask;
    }

    private async void ApplyPortButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (PortNumberBox is null) return;
            var requestedPort = (int)Math.Clamp(PortNumberBox.Value ?? Handler.Port, 1024m, 65535m);
            PortNumberBox.Value = requestedPort;

            if (requestedPort == Handler.Port && Handler.IsInitialized)
                return;

            var wasInitialized = Handler.IsInitialized;
            if (wasInitialized)
                await Shutdown();

            Handler.Port = requestedPort;
            Host?.PluginSettings.SetSetting(PortKey, requestedPort);
            Host?.PlayAppSound(SoundType.Invoke);

            if (wasInitialized)
                await Initialize();

            Host?.RefreshStatusInterface();
            UpdateSettingsInterface(true);
        }
        catch (Exception ex)
        {
            Host?.Log(ex);
        }
    }

    public Task Initialize()
    {
        switch (Handler.Initialize())
        {
            case Handler.ConnectionStatus.NotStarted:
                Host?.Log(
                    $"Couldn't initialize the owoTrackVR ({Port}) device handler! Status: {Handler.Status}",
                    LogSeverity.Warning);
                break;
            case Handler.ConnectionStatus.Ok:
                Host?.Log(
                    $"Successfully initialized the owoTrackVR ({Port}) device handler! Status: {Handler.Status}");
                break;
            case Handler.ConnectionStatus.ConnectionDead:
                Host?.Log($"Couldn't initialize the owoTrackVR ({Port}) device handler! Status: {Handler.Status}",
                    LogSeverity.Warning);
                break;
            case Handler.ConnectionStatus.NoData:
                Host?.Log($"Couldn't initialize the owoTrackVR ({Port}) device handler! Status: {Handler.Status}",
                    LogSeverity.Warning);
                break;
            case Handler.ConnectionStatus.InitFailed:
                Host?.Log($"Couldn't initialize the owoTrackVR ({Port}) device handler! Status: {Handler.Status}",
                    LogSeverity.Error);
                break;
            case Handler.ConnectionStatus.PortsTaken:
                Host?.Log($"Couldn't initialize the owoTrackVR ({Port}) device handler! Status: {Handler.Status}",
                    LogSeverity.Fatal);
                break;
        }

        UpdateSettingsInterface(true);
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        Handler.Shutdown();
        TrackedJoints[0].TrackingState = TrackedJointState.StateNotTracked;
        TrackedJoints[0].PositionConfidence = 0.0f;
        TrackedJoints[0].OrientationConfidence = 0.0f;
        Host?.Log($"Shut down owoTrackVR ({Port}) device handler with status: {Handler.Status}");
        UpdateSettingsInterface(true);
        return Task.CompletedTask;
    }

    public void Update()
    {
        var joint = TrackedJoints[0];
        if (!PluginLoaded || !Handler.IsInitialized ||
            Handler.Status is not Handler.ConnectionStatus.Ok)
        {
            joint.TrackingState = TrackedJointState.StateNotTracked;
            joint.PositionConfidence = 0.0f;
            joint.OrientationConfidence = 0.0f;
            return;
        }

        // Emit pure orientation around local origin (Position = Vector3.Zero);
        // Amethyst's RelativeAnchorConfig positions this waist tracker.
        var orientation = Handler.CalculateOrientation(
            Handler.CalibratingForward ? Host?.HmdPose.Orientation : null,
            Handler.CalibratingDown ? (float)(Host?.HmdOrientationYaw ?? 0.0) : null);

        joint.TrackingState = TrackedJointState.StateTracked;
        joint.Position = Vector3.Zero;
        joint.Orientation = orientation;
        joint.PositionConfidence = 0.0f;
        joint.OrientationConfidence = 1.0f;
    }

    public void SignalJoint(int jointId)
    {
        Handler.Signal();
    }

    // "Forward Calibration"
    private async void CalibrateForwardButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Handler.IsInitialized || CalibrationPending) return;

            CalibrateForwardButton.IsEnabled = false;
            CalibrateDownButton.IsEnabled = false;
            CalibrationPending = true;

            CalibrationTextBlock.IsVisible = true;
            CalibrationTextBlock.Text = Host.RequestLocalizedString("/Plugins/OWO/Settings/Instructions/Forward");
            Host.PlayAppSound(SoundType.CalibrationStart);

            await Task.Delay(7000);
            if (!Handler.IsInitialized)
            {
                Handler.CalibratingForward = false;
                CalibrationTextBlock.IsVisible = false;
                CalibrationPending = false;
                Host.PlayAppSound(SoundType.CalibrationAborted);
                return;
            }

            Handler.CalibratingForward = true;
            CalibrationTextBlock.Text = Host.RequestLocalizedString("/Plugins/OWO/Settings/Notices/Still");
            Host.PlayAppSound(SoundType.CalibrationPointCaptured);

            await Task.Delay(4000);
            Host.PlayAppSound(SoundType.CalibrationComplete);

            Handler.CalibratingForward = false;
            CalibrationTextBlock.IsVisible = false;

            CalibrateForwardButton.IsEnabled = true;
            CalibrateDownButton.IsEnabled = true;
            CalibrationPending = false;

            PersistCalibration(Handler.GlobalRotation, Handler.LocalRotation);
            UpdateSettingsInterface();
        }
        catch (Exception ex)
        {
            CalibrationPending = false;
            Handler.CalibratingForward = false;
            Host?.Log(ex);
        }
    }

    // "Down Calibration"
    private async void CalibrateDownButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Handler.IsInitialized || CalibrationPending) return;

            CalibrateForwardButton.IsEnabled = false;
            CalibrateDownButton.IsEnabled = false;
            CalibrationPending = true;

            CalibrationTextBlock.IsVisible = true;
            CalibrationTextBlock.Text = Host.RequestLocalizedString("/Plugins/OWO/Settings/Instructions/Down");
            Host.PlayAppSound(SoundType.CalibrationStart);

            await Task.Delay(7000);
            if (!Handler.IsInitialized)
            {
                Handler.CalibratingDown = false;
                CalibrationTextBlock.IsVisible = false;
                CalibrationPending = false;
                Host.PlayAppSound(SoundType.CalibrationAborted);
                return;
            }

            Handler.CalibratingDown = true;
            CalibrationTextBlock.Text = Host.RequestLocalizedString("/Plugins/OWO/Settings/Notices/Still");
            Host.PlayAppSound(SoundType.CalibrationPointCaptured);

            await Task.Delay(4000);
            Host.PlayAppSound(SoundType.CalibrationComplete);

            Handler.CalibratingDown = false;
            CalibrationTextBlock.IsVisible = false;

            CalibrateForwardButton.IsEnabled = true;
            CalibrateDownButton.IsEnabled = true;
            CalibrationPending = false;

            PersistCalibration(Handler.GlobalRotation, Handler.LocalRotation);
            UpdateSettingsInterface();
        }
        catch (Exception ex)
        {
            CalibrationPending = false;
            Handler.CalibratingDown = false;
            Host?.Log(ex);
        }
    }

    private void UpdateSettingsInterface(bool force = false)
    {
        if (!PluginLoaded || Handler.CalibratingForward || Handler.CalibratingDown) return;
        if (!force && Handler.Status == _statusBackup) return;

        _statusBackup = Handler.Status;

        void ApplyUi()
        {
            if (Handler.Status == Handler.ConnectionStatus.Ok)
            {
                MessageTextBlock.IsVisible = false;

                CalibrateForwardButton.IsVisible = true;
                CalibrateDownButton.IsVisible = true;

                if (!CalibrationPending)
                {
                    CalibrateForwardButton.IsEnabled = true;
                    CalibrateDownButton.IsEnabled = true;
                }
            }
            else
            {
                MessageTextBlock.IsVisible = true;
                MessageTextBlock.Text = Host?.RequestLocalizedString(
                    Handler.IsInitialized
                        ? "/Plugins/OWO/Settings/Notices/NotConnected"
                        : "/Plugins/OWO/Settings/Notices/NotStarted") ?? "Not started";

                CalibrateForwardButton.IsVisible = false;
                CalibrateDownButton.IsVisible = false;

                if (!CalibrationPending)
                {
                    CalibrateForwardButton.IsEnabled = false;
                    CalibrateDownButton.IsEnabled = false;
                }
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            ApplyUi();
        else
            Dispatcher.UIThread.Post(ApplyUi);
    }

    private void StatusChangedEventHandler(object sender, string message)
    {
        Host?.Log($"Status interface requested by {sender} ({Serial}) with message {message}");
        Host?.RefreshStatusInterface();
    }

    #region UI Elements

    private TextBlock IpTextBlock { get; set; }
    private TextBlock IpLabelTextBlock { get; set; }
    private TextBlock PortLabelTextBlock { get; set; }
    private NumericUpDown PortNumberBox { get; set; }
    private Button ApplyPortButton { get; set; }
    private TextBlock MessageTextBlock { get; set; }
    private TextBlock CalibrationTextBlock { get; set; }

    private Button CalibrateForwardButton { get; set; }
    private Button CalibrateDownButton { get; set; }

    #endregion
}

internal sealed class OwoTrackCalibrationProvider(OwoTrack device) : ICalibrationProvider
{
    private const string StepForward = "forward";
    private const string StepDown = "down";

    private Quaternion? _pendingGlobalRotation;
    private Quaternion? _pendingLocalRotation;

    public IReadOnlyList<CalibrationStepDescriptor> GetSteps(CalibrationContext context)
    {
        var forwardTitle = device.Host?.RequestLocalizedString("/Plugins/OWO/Settings/Buttons/Calibration/Forward");
        if (string.IsNullOrWhiteSpace(forwardTitle) || forwardTitle == "/Plugins/OWO/Settings/Buttons/Calibration/Forward")
            forwardTitle = "Calibrate Forward";

        var forwardInstruction = device.Host?.RequestLocalizedString("/Plugins/OWO/Settings/Instructions/Forward");
        if (string.IsNullOrWhiteSpace(forwardInstruction) || forwardInstruction == "/Plugins/OWO/Settings/Instructions/Forward")
            forwardInstruction = "Hold your phone in the same direction as your VR headset orientation, screen facing up.";

        var downTitle = device.Host?.RequestLocalizedString("/Plugins/OWO/Settings/Buttons/Calibration/Down");
        if (string.IsNullOrWhiteSpace(downTitle) || downTitle == "/Plugins/OWO/Settings/Buttons/Calibration/Down")
            downTitle = "Calibrate Down";

        var downInstruction = device.Host?.RequestLocalizedString("/Plugins/OWO/Settings/Instructions/Down");
        if (string.IsNullOrWhiteSpace(downInstruction) || downInstruction == "/Plugins/OWO/Settings/Instructions/Down")
            downInstruction = "Attach your phone to your waist and stand straight in your natural forward position.";

        return
        [
            new CalibrationStepDescriptor(
                StepId: StepForward,
                StatusText: forwardTitle,
                InstructionText: forwardInstruction,
                CaptureTarget: CalibrationCaptureTarget.OrientationOnly,
                CaptureMode: CalibrationCaptureMode.Timed,
                AllowUserModeOverride: true,
                TimedDurationSeconds: 5.0),
            new CalibrationStepDescriptor(
                StepId: StepDown,
                StatusText: downTitle,
                InstructionText: downInstruction,
                CaptureTarget: CalibrationCaptureTarget.OrientationOnly,
                CaptureMode: CalibrationCaptureMode.Timed,
                AllowUserModeOverride: true,
                TimedDurationSeconds: 5.0)
        ];
    }

    public Task<bool> OnStepCapturedAsync(CalibrationSample sample, CancellationToken ct = default)
    {
        if (!device.IsInitialized || device.Handler.Status != Handler.ConnectionStatus.Ok)
            return Task.FromResult(false);

        var rawOrientation = device.Handler.RawRemoteOrientation;
        var hmdOrientation = sample.HmdPose?.Orientation ?? Quaternion.Identity;

        switch (sample.StepId)
        {
            case StepForward:
                _pendingGlobalRotation = Handler.ComputeForwardCalibration(rawOrientation, hmdOrientation);
                return Task.FromResult(true);

            case StepDown:
            {
                var globalRot = _pendingGlobalRotation ?? device.GlobalRotation;
                var hmdYaw = sample.HmdPose.HasValue
                    ? new Basis(hmdOrientation).Quaternion.GetYaw(new Vector3(0, 0, -1))
                    : 0f;
                _pendingLocalRotation = Handler.ComputeDownCalibration(globalRot * rawOrientation, hmdYaw);
                return Task.FromResult(true);
            }

            default:
                return Task.FromResult(false);
        }
    }

    public Task<CalibrationResult> FinalizeAsync(CancellationToken ct = default)
    {
        if (!_pendingGlobalRotation.HasValue && !_pendingLocalRotation.HasValue)
            return Task.FromResult(new CalibrationResult(false, ErrorMessage: "No calibration steps were captured."));

        device.PersistCalibration(
            _pendingGlobalRotation ?? device.GlobalRotation,
            _pendingLocalRotation ?? device.LocalRotation);

        _pendingGlobalRotation = null;
        _pendingLocalRotation = null;

        return Task.FromResult(new CalibrationResult(true));
    }

    public Task CancelAsync()
    {
        _pendingGlobalRotation = null;
        _pendingLocalRotation = null;
        return Task.CompletedTask;
    }
}

internal class SetupData : ICoreSetupData
{
    public object PluginIcon => new PathIcon
    {
        Data = Geometry.Parse(
            "M34.86,0A34.76,34.76,0,1,0,69.51,34.9,34.74,34.74,0,0,0,34.86,0ZM14.33,18.66A25.12,25.12,0,0,1,29.22,9.31c1.81-.39,3.68-.53,5-.7a28.81,28.81,0,0,1,11,2.27,1.45,1.45,0,0,1,1,1.45q.3,4.06.75,8.11c.09.79-.21.82-.79.69-.36-.08-.72-.16-1.08-.26-2-.59-1.88-.22-1.82-2.46,0-1.38-.42-1.79-1.73-1.64s-2.87.17-4.3.34c-.28,0-.59.43-.76.72a1.43,1.43,0,0,0,0,.8c.12,1.07-.07,1.62-1.41,1.84a31.91,31.91,0,0,0-16.08,7.77c-.56.48-.86.48-1.18-.2-1.22-2.62-2.5-5.21-3.67-7.85A1.86,1.86,0,0,1,14.33,18.66ZM24.91,58.73l-.09-.14h-.05v0c-2.26-.16-3.92-1.62-5.56-2.89A25.59,25.59,0,0,1,8.92,38.08a27.88,27.88,0,0,1,.87-10.71c.39.68.71,1.18,1,1.71q7,14.51,14,29a1.27,1.27,0,0,1,.05.44h0l0,0,.09,0S24.91,58.7,24.91,58.73Zm21.17-.43a29.5,29.5,0,0,1-8.72,2.43c-.18,0-.66-.57-.65-.86,0-1.86.16-3.72.28-5.58s.28-3.82.43-5.73c.1-1.25.22-2.5.34-4a4.44,4.44,0,0,1,.75.64c2.65,3.87,5.27,7.76,8,11.6C47,57.61,47,57.89,46.08,58.3Zm2.79-9.88C45.58,43.62,42.25,38.85,39,34c-.8-1.2-1.55-1.74-3-1.06a13.43,13.43,0,0,1-2.29.67c-2.05.56-2.14.68-2.27,2.76Q31,44.77,30.45,53.13a5.59,5.59,0,0,1-.29.83l-4.82-10c-1.32-2.75-2.58-5.52-4-8.23a1.65,1.65,0,0,1,.45-2.32,27.53,27.53,0,0,1,14-7.25c.83-.16,1.23.05,1.14.95,0,.32,0,.64,0,1,0,1.08.12,1.69,1.54,1.34a18.06,18.06,0,0,1,4.29-.32c.94,0,1.06-.46,1-1.2-.18-1.24.42-1.31,1.42-1,2.29.66,2.45.86,2.67,4.06.25,3.62.48,7.23.77,10.84.18,2.2.46,4.4.69,6.59Zm7.59.79-.4-.09Q54.69,33,53.31,16.94c2.24,1,5.91,7.4,6.84,11.78A26.07,26.07,0,0,1,56.46,49.21Z")
    };

    public string GroupName => string.Empty;
    public Type PluginType => typeof(ITrackingDevice);
    public IDeviceVariantMetadata Variant => new OwoTrackVariantMetadata();
}

internal sealed class OwoTrackVariantMetadata : IDeviceVariantMetadata
{
    public string DeviceFamilyId => "k2vr.owotrack";
    public string DeviceFamilyName => "owoTrackVR";
    public string VariantId => "udp";
    public string VariantName => "owoTrackVR Phone IMU";
    public string VariantSummary => "Use your phone (or multiple phones) as wireless waist or limb rotation trackers over Wi-Fi. Great on its own for hip rotation or paired with a Kinect.";
    public IReadOnlyList<string> VariantTags => ["Windows", "Linux", "Multi-Device", "IMU"];
    public int VariantPriority => 100;
    public string ExclusiveHardwareFamily => null;
}
