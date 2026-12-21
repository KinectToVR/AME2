using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Amethyst.Contract;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Utils;

internal sealed class StubSetupData(Type pluginType, Symbol iconSymbol) : ICoreSetupData
{
    public object PluginIcon => new SymbolIcon { Symbol = iconSymbol };
    public string GroupName => string.Empty;
    public Type PluginType => pluginType;
}

public class DeviceStub : ITrackingDevice
{
    public const string StubGuid = "K2VRTEAM-AME2-APII-DVCE-STUBDEVICE";
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private static readonly (TrackedJointType Role, Vector3 BasePos)[] DefaultSkeleton =
    [
        (TrackedJointType.JointHead, new Vector3(0f, 0.55f, 2.4f)),
        (TrackedJointType.JointNeck, new Vector3(0f, 0.38f, 2.4f)),
        (TrackedJointType.JointSpineShoulder, new Vector3(0f, 0.32f, 2.4f)),
        (TrackedJointType.JointSpineMiddle, new Vector3(0f, 0.08f, 2.4f)),
        (TrackedJointType.JointSpineWaist, new Vector3(0f, -0.14f, 2.4f)),
        (TrackedJointType.JointShoulderLeft, new Vector3(-0.20f, 0.30f, 2.4f)),
        (TrackedJointType.JointElbowLeft, new Vector3(-0.34f, 0.04f, 2.4f)),
        (TrackedJointType.JointWristLeft, new Vector3(-0.42f, -0.20f, 2.35f)),
        (TrackedJointType.JointHandLeft, new Vector3(-0.45f, -0.26f, 2.34f)),
        (TrackedJointType.JointShoulderRight, new Vector3(0.20f, 0.30f, 2.4f)),
        (TrackedJointType.JointElbowRight, new Vector3(0.34f, 0.04f, 2.4f)),
        (TrackedJointType.JointWristRight, new Vector3(0.42f, -0.20f, 2.35f)),
        (TrackedJointType.JointHandRight, new Vector3(0.45f, -0.26f, 2.34f)),
        (TrackedJointType.JointHipLeft, new Vector3(-0.11f, -0.18f, 2.4f)),
        (TrackedJointType.JointKneeLeft, new Vector3(-0.12f, -0.60f, 2.4f)),
        (TrackedJointType.JointFootLeft, new Vector3(-0.13f, -1.02f, 2.4f)),
        (TrackedJointType.JointFootTipLeft, new Vector3(-0.13f, -1.06f, 2.28f)),
        (TrackedJointType.JointHipRight, new Vector3(0.11f, -0.18f, 2.4f)),
        (TrackedJointType.JointKneeRight, new Vector3(0.12f, -0.60f, 2.4f)),
        (TrackedJointType.JointFootRight, new Vector3(0.13f, -1.02f, 2.4f)),
        (TrackedJointType.JointFootTipRight, new Vector3(0.13f, -1.06f, 2.28f))
    ];

    public static TrackingDevice Get(string name = "Stub Device", string guid = null) =>
        new(name, guid ?? name.Replace(" ", "-").ToUpper(), "", new Version(2, 0, 0, 0), new DeviceStub());

    public static SetupPlugin CreateSetupPlugin() => new()
    {
        Name = "Stub Device",
        Guid = StubGuid,
        Publisher = "Amethyst Debug",
        CoreSetupData = new StubSetupData(typeof(ITrackingDevice), Symbol.Bug)
    };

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
        new(DefaultSkeleton.Select(j => new TrackedJoint
        {
            Name = j.Role.ToString(),
            Role = j.Role,
            Position = j.BasePos,
            Orientation = Quaternion.Identity,
            TrackingState = TrackedJointState.StateTracked
        }));

    public Task OnLoad()
    {
        Debug.WriteLine("Stub Device loaded");

        SettingsInterfaceRoot = new Grid()
        {
            Children =
            {
                new TextBlock()
                {
                    Text = "This is a stub device for testing purposes.\n\n" +
                           "It simulates a live tracked skeleton so you can test calibration, offsets, and tracker controls without hardware.",
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        return Task.CompletedTask;
    }

    public Task Initialize()
    {
        Debug.WriteLine("Stub Device initializing");
        IsInitialized = true;
        Update();
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        Debug.WriteLine("Stub Device shutting down");
        IsInitialized = false;
        return Task.CompletedTask;
    }

    public void Update()
    {
        if (!IsInitialized) return;

        var t = (float)_clock.Elapsed.TotalSeconds;
        var swayX = MathF.Sin(t * 1.2f) * 0.03f;
        var breathY = MathF.Sin(t * 2.0f) * 0.01f;

        for (var i = 0; i < DefaultSkeleton.Length && i < TrackedJoints.Count; i++)
        {
            var basePos = DefaultSkeleton[i].BasePos;
            var heightWeight = Math.Clamp((basePos.Y - (-1.06f)) / 1.61f, 0f, 1f);
            TrackedJoints[i].Position = new Vector3(
                basePos.X + swayX * heightWeight,
                basePos.Y + breathY * heightWeight,
                basePos.Z);
            TrackedJoints[i].Orientation = Quaternion.Identity;
            TrackedJoints[i].TrackingState = TrackedJointState.StateTracked;
        }
    }

    public void SignalJoint(int jointId)
    {
        Debug.WriteLine($"Signaled joint {jointId}");
    }
}

public class ServiceStub : IServiceEndpoint
{
    public const string StubGuid = "K2VRTEAM-AME2-APII-SNDP-STUBSERVICE";

    public static ServiceEndpoint Get(string name = "Stub Service", string guid = null) =>
        new(name, guid ?? name.Replace(" ", "-").ToUpper(), "", new Version(2, 0, 0, 0), new ServiceStub());

    public static SetupPlugin CreateSetupPlugin() => new()
    {
        Name = "Stub Service",
        Guid = StubGuid,
        Publisher = "Amethyst Debug",
        CoreSetupData = new StubSetupData(typeof(IServiceEndpoint), Symbol.DeveloperBoard)
    };

    private bool IsInitialized { get; set; }
    public bool IsRestartOnChangesNeeded => false;
    public InputActions ControllerInputActions { get; set; } = new();
    public bool CanAutoStartAmethyst => false;
    public bool AutoStartAmethyst { get; set; } = false;
    public bool AutoCloseAmethyst { get; set; } = false;
    public bool IsAmethystVisible => true;
    public string TrackingSystemName => "StubVR";
    public (Vector3 Position, Quaternion Orientation)? HeadsetPose => (new Vector3(0f, 1.65f, 0f), Quaternion.Identity);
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
        Debug.WriteLine("Stub Service loaded");

        SettingsInterfaceRoot = new Grid()
        {
            Children =
            {
                new TextBlock()
                {
                    Text = "This is a stub tracking service for testing purposes.\n\n" +
                           "It accepts tracker states and poses locally without requiring SteamVR or any external runtime.",
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        return Task.CompletedTask;
    }

    public Task Initialize()
    {
        Debug.WriteLine("Stub Service initializing");
        IsInitialized = true;
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        Debug.WriteLine("Stub Service shutting down");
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
        return new TrackerBase { Serial = "Stub Tracker", Role = TrackerType.TrackerHead, Position = new Vector3(0f, 1.65f, 0f), Orientation = Quaternion.Identity };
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
