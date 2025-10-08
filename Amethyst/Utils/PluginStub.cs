using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Amethyst.Contract;
using Amethyst.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Utils;

public class DeviceStub : ITrackingDevice
{
    public static TrackingDevice Get(string guid) =>
        new(guid, guid.Replace(" ", "-").ToUpper(), "", new Version(), new DeviceStub());

    public bool IsInitialized { get; private set; }
    public bool IsSkeletonTracked => IsInitialized;
    public bool IsPositionFilterBlockingEnabled => false;
    public bool IsPhysicsOverrideEnabled => false;
    public bool IsSelfUpdateEnabled => false;
    public bool IsFlipSupported => true;
    public bool IsAppOrientationSupported => true;
    public object SettingsInterfaceRoot { get; private set; }
    public int DeviceStatus => IsInitialized ? 0 : 1;
    public string DeviceStatusString => IsInitialized ? "S_OK\nINITIALIZED\nIt's alive!" : "E_FAIL\nNOT INITIALIZED\nNeeds some love";
    public Uri ErrorDocsUri => new("https://raw.githubusercontent.com/KinectToVR/Amethyst/8494f846a6d7f1204c893e03fdbed5a2c38e7927/Amethyst/Assets/Visuals/crab.gif");

    public ObservableCollection<TrackedJoint> TrackedJoints { get; } =
    [
        new() { Name = "Default", Role = TrackedJointType.JointManual }
    ];

    public Task OnLoad()
    {
        Debug.WriteLine("Loaded");

        SettingsInterfaceRoot = new Grid()
        {
            Children =
            {
                new TextBlock()
                {
                    Text = "This is a stub device for testing purposes.\n\n" +
                           "It doesn't do anything useful, but it can be initialized and shut down.\n\n" +
                           "If you see this, it means the plugin system is working correctly.",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(10)
                }
            }
        };
        
        return Task.CompletedTask;
    }

    public Task Initialize()
    {
        Debug.WriteLine("Initializing");
        IsInitialized = true;
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        Debug.WriteLine("Shutting down");
        IsInitialized = false;
        return Task.CompletedTask;
    }

    public void Update()
    {
    }

    public void SignalJoint(int jointId)
    {
        Debug.WriteLine($"Signaled joint {jointId}");
    }
}

public class ServiceStub : IServiceEndpoint
{
    public static ServiceEndpoint Get(string guid) =>
        new(guid, guid.Replace(" ", "-").ToUpper(), "", new Version(), new ServiceStub());

    private bool IsInitialized { get; set; }
    public bool IsRestartOnChangesNeeded => false;
    public InputActions ControllerInputActions { get; set; } = new();
    public bool CanAutoStartAmethyst => false;
    public bool AutoStartAmethyst { get; set; } = false;
    public bool AutoCloseAmethyst { get; set; } = false;
    public bool IsAmethystVisible => true;
    public string TrackingSystemName => "Amethyst";
    public (Vector3 Position, Quaternion Orientation)? HeadsetPose => (Vector3.Zero, Quaternion.Identity);
    public object SettingsInterfaceRoot { get; private set; }
    public int ServiceStatus => IsInitialized ? 0 : 1;
    public string ServiceStatusString => IsInitialized ? "S_OK\nINITIALIZED\nIt's alive!" : "E_FAIL\nNOT INITIALIZED\nNeeds some love";
    public Uri ErrorDocsUri => new("https://raw.githubusercontent.com/KinectToVR/Amethyst/8494f846a6d7f1204c893e03fdbed5a2c38e7927/Amethyst/Assets/Visuals/crab.gif");

    public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; } = new()
    {
        { TrackerType.TrackerHead, [new KeyInputAction<bool>() { Name = "Stub Action" }] }
    };

    public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } =
    [
        TrackerType.TrackerCamera,
        TrackerType.TrackerHead,
        TrackerType.TrackerLeftHand,
        TrackerType.TrackerRightHand
    ];

    public Task OnLoad()
    {
        Debug.WriteLine("Loaded");

        SettingsInterfaceRoot = new Grid()
        {
            Children =
            {
                new TextBlock()
                {
                    Text = "This is a stub device for testing purposes.\n\n" +
                           "It doesn't do anything useful, but it can be initialized and shut down.\n\n" +
                           "If you see this, it means the plugin system is working correctly.",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(10)
                }
            }
        };
        
        return Task.CompletedTask;
    }

    public Task Initialize()
    {
        Debug.WriteLine("Initializing");
        IsInitialized = true;

        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        Debug.WriteLine("Shutting down");
        IsInitialized = false;
        return Task.CompletedTask;
    }

    public void Heartbeat()
    {
    }

    public void DisplayToast((string Title, string Text) message)
    {
        Debug.WriteLine($"Toast: {message.Title} - {message.Text}");
    }

    public bool? RequestServiceRestart(string reason, bool wantReply = false)
    {
        Debug.WriteLine($"Requesting service restart: {reason}");
        return true;
    }

    public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
    {
        return new TrackerBase { Serial = "Stub Tracker", Role = TrackerType.TrackerHead, Position = Vector3.Zero, Orientation = Quaternion.Identity };
    }

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(IEnumerable<TrackerBase> trackerBases, bool wantReply = true)
    {
        return Task.FromResult(wantReply ? trackerBases.Select(tracker => (tracker, true)) : null);
    }

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(IEnumerable<TrackerBase> trackerBases, bool wantReply = true,
        CancellationToken? token = null)
    {
        return Task.FromResult(wantReply ? trackerBases.Select(tracker => (tracker, true)) : null);
    }

    public Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
    {
        return Task.FromResult<(int Status, string StatusMessage, long PingTime)>((0, "OK", 0));
    }

    public async Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver, CancellationToken? token = null)
    {
        Debug.WriteLine($"Processing key input: {action.Name} with data {data} for receiver {receiver}");
        await Task.CompletedTask;
    }
}
