using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Contract;
using Amethyst.Models;
using Avalonia.Controls;
using Avalonia.Media;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Utils;

// App-side placeholder device and service, used whenever no real plugin can
// be provided: the XAML designer's fake plugin lists (AppPlugins' design-mode
// dictionaries), the fallback when the selected plugin GUID is not loaded,
// and the no-plugins fallback under a debugger. This is NOT a plugin and is
// never exported: the loadable, animated fake device and service live in the
// sample plugin project (Plugins/plugin_Sample), which the application loads
// only in debug builds (see AppPlugins.DebugOnlyPluginGuids).
internal static class PluginPlaceholders
{
    // Wrap a placeholder device into an app device wrapper
    public static TrackingDevice Device(string name, string guid) =>
        new(name, guid, "", new Version(1, 0, 0, 0), new PlaceholderDevice());

    // Wrap a placeholder service into an app service wrapper
    public static ServiceEndpoint Service(string name, string guid) =>
        new(name, guid, "", new Version(1, 0, 0, 0), new PlaceholderService());

    // A fresh standing-skeleton joint collection: the placeholder device
    // and design-time sample devices (Amethyst.Design.DesignData) reuse it,
    // so views (and the XAML designer) always have a full joint set.
    internal static ObservableCollection<TrackedJoint> StandingSkeletonJoints() =>
        new(StandingSkeleton.Select(joint => new TrackedJoint
        {
            Name = joint.Role.ToString(),
            Role = joint.Role,
            Position = joint.BasePos,
            Orientation = Quaternion.Identity,
            TrackingState = TrackedJointState.StateTracked
        }));

    // A static standing skeleton, shown by the placeholder device so views
    // (and the XAML designer) always have a full joint set to render.
    private static readonly (TrackedJointType Role, Vector3 BasePos)[] StandingSkeleton =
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

    private sealed class PlaceholderDevice : ITrackingDevice
    {
        // The joints shown by the placeholder: a static, standing skeleton
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = StandingSkeletonJoints();

        // Identity: a placeholder serial, never persisted as a real device
        public string Serial => "placeholder";
        public string HardwareSerial => null;
        public string DisplayName => "No device";
        public TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.FivePoint;
        public bool IsReadOnlySource => false;

        // The placeholder is never alive
        public bool IsInitialized => false;
        public bool IsSkeletonTracked => false;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;

        public object SettingsInterfaceRoot { get; private set; }

        public int DeviceStatus => 1;
        public string DeviceStatusString => "E_FAIL\nNOT FOUND\nThe selected tracking device plugin is not loaded";
        public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");

        public Task OnLoad()
        {
            SettingsInterfaceRoot = new TextBlock
            {
                Text = "The selected tracking device plugin is not loaded.\n\n" +
                       "Re-select a device on the tracking devices page.",
                TextWrapping = TextWrapping.Wrap
            };
            return Task.CompletedTask;
        }

        // The placeholder cannot connect: starting and stopping it is a no-op
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;

        // The pose table is static: nothing to update
        public void Update()
        {
        }

        public void SignalJoint(int jointId)
        {
        }
    }

    private sealed class PlaceholderService : IServiceEndpoint
    {
        public bool IsRestartOnChangesNeeded => false;
        public InputActions ControllerInputActions { get; set; } = new();

        // Amethyst lifecycle hooks the service may request; unused here
        public bool CanAutoStartAmethyst => false;
        public bool AutoStartAmethyst { get; set; } = false;
        public bool AutoCloseAmethyst { get; set; } = false;
        public bool IsAmethystVisible => true;

        public string TrackingSystemName => "No service";

        // No runtime behind the placeholder: no headset pose
        public (Vector3 Position, Quaternion Orientation)? HeadsetPose => null;

        public object SettingsInterfaceRoot { get; private set; }
        public int ServiceStatus => 1;
        public string ServiceStatusString => "E_FAIL\nNOT FOUND\nThe selected service endpoint plugin is not loaded";
        public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");

        // The placeholder supports no inputs and no extra tracker roles
        public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; } = new();
        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = [];

        public Task OnLoad()
        {
            SettingsInterfaceRoot = new TextBlock
            {
                Text = "The selected service endpoint plugin is not loaded.\n\n" +
                       "Re-select a service on the tracking service page.",
                TextWrapping = TextWrapping.Wrap
            };
            return Task.CompletedTask;
        }

        // The placeholder cannot connect: starting and stopping it is a no-op
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;

        public void Heartbeat()
        {
        }

        public void DisplayToast((string Title, string Text) message)
        {
        }

        // No runtime to manage: decline restarts
        public bool? RequestServiceRestart(string reason, bool wantReply = false) => false;

        // No pose source: answer with a neutral, untracked pose record
        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
        {
            return new TrackerBase { Serial = "NOT_LOADED", Role = TrackerType.TrackerHead };
        }

        // Tracker updates go nowhere: report every tracker as failed
        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true)
        {
            return Task.FromResult(wantReply ? trackerBases.Select(tracker => (tracker, false)) : null);
        }

        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true,
            CancellationToken? token = null)
        {
            return Task.FromResult(wantReply ? trackerBases.Select(tracker => (tracker, false)) : null);
        }

        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
        {
            return Task.FromResult<(int Status, string StatusMessage, long PingTime)>(
                (1, "The selected service endpoint plugin is not loaded", 0));
        }

        public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver,
            CancellationToken? token = null)
        {
            return Task.CompletedTask;
        }
    }
}
