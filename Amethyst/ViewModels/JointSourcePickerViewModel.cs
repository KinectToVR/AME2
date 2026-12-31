
using System.Globalization;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary> Which channels a picker assignment applies to </summary>
public enum SourceChannel
{
    Both,
    Position,
    Orientation
}

/// <summary>
///     One configured device of the picker's device panel: the wrapper,
///     its unique instance display name, and the same visual state the
///     Devices page sidebar shows (disabled badge, error marker).
/// </summary>
public sealed record JointSourceDeviceRow(
    TrackingDevice Device,
    string DisplayName,
    bool IsSelected,
    string BadgeText,
    bool HasBadge,
    bool IsError,
    bool IsEnabled);

/// <summary> One joint of the selected device's sliding panel </summary>
public sealed record JointSourceJointRow(
    TrackedJoint Joint,
    int JointIndex,
    string DisplayName,
    bool IsCurrent);

/// <summary> One selectable tracker-role anchor target, with cycle safety </summary>
public sealed record AnchorRoleOption(TrackerType Role, string Name, bool IsAllowed);

/// <summary> One selectable device target for AnchorTargetKind.DeviceJoint </summary>
public sealed record AnchorDeviceOption(
    string DeviceKey,
    string DisplayName,
    IReadOnlyList<AnchorJointOption> Joints);

/// <summary> One selectable joint of an AnchorDeviceOption </summary>
public sealed record AnchorJointOption(TrackedJointType Role, string Name);

/// <summary>
///     View model of the joint source picker flyout: the configured-device
///     panel (the Devices page's instance list), the sliding joint panel of
///     the selected device, per-channel assignment, the live joint preview,
///     and the cycle-safe relative anchor options. Assignments apply the
///     moment a joint is chosen: single-joint devices (e.g. OwoTrack) apply
///     on the device click without opening the joint panel at all.
///     Headless-testable without any flyout or window: everything but the
///     polling timer lives here.
/// </summary>
public sealed partial class JointSourcePickerViewModel : ObservableObject
{
    private readonly AppTracker _tracker;
    private readonly Action<JointSourceRef> _singleJointCallback;

    // The device whose joints the sliding panel shows; null until picked
    private TrackingDevice _selectedDevice;
    private bool _isInitializing;

    public JointSourcePickerViewModel(AppTracker tracker, SourceChannel? initialChannel = null)
    {
        _tracker = tracker;
        SingleJointOnly = false;
        _isInitializing = true;
        try
        {
            // Seed the current assignment
            var positionSource = tracker.PositionSource;
            var orientationSource = tracker.OrientationSource;
            Channel = initialChannel ?? (positionSource is not null && orientationSource is null
                ? SourceChannel.Position
                : positionSource is null && orientationSource is not null
                    ? SourceChannel.Orientation
                    : SourceChannel.Both);

            var anchor = tracker.Anchor ?? new RelativeAnchorConfig();
            AnchorTarget = anchor.TargetKind;
            AnchorRole = anchor.TargetTrackerRole;
            AnchorDeviceKey = anchor.TargetDeviceKey;
            AnchorJointRole = anchor.TargetJointRole;
            AnchorFrameMode = anchor.FrameMode;
            AnchorPositionBehavior = anchor.PositionBehavior;

            RebuildAnchorDevices();
            RebuildDevices();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    /// <summary>
    ///     Single-joint picker mode (used by HandoffManagerView auxiliary source
    ///     selection): hides channel/anchor/fusion controls and invokes
    ///     <paramref name="onPicked" /> when the user confirms a joint.
    /// </summary>
    public JointSourcePickerViewModel(JointSourceRef initialSource, Action<JointSourceRef> onPicked)
    {
        _tracker = new AppTracker { PositionSource = initialSource, OrientationSource = initialSource };
        _singleJointCallback = onPicked;
        SingleJointOnly = true;
        Channel = SourceChannel.Both;

        _isInitializing = true;
        try
        {
            RebuildDevices();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    /// <summary> True when picking a single joint reference without channel/anchor controls </summary>
    public bool SingleJointOnly { get; }

    /// <summary> Whether channel, multi-source fusion, and relative anchor controls are shown </summary>
    public bool ShowChannelAndAnchor => !SingleJointOnly;

    /// <summary> Whether this tracker already has a multi-source fusion configured </summary>
    public bool HasMultiSourceFusion =>
        !SingleJointOnly && _tracker.Fusion is { Model: not FusionModelType.Single };

    /// <summary> Human-readable summary of the active fusion model, if any </summary>
    public string MultiSourceFusionSummary => _tracker.Fusion is { Model: not FusionModelType.Single } f
        ? $"{f.Model} ({Math.Max(f.PositionSources.Count, f.OrientationSources.Count)} sources)"
        : string.Empty;

    /// <summary> Raised when the user clicks '+ Add / Manage Devices...' </summary>
    public event EventHandler ManageDevicesRequested;

    /// <summary> Raised when the user clicks 'Combine / Fuse sources...' </summary>
    public event EventHandler<AppTracker> CombineSourcesRequested;

    /// <summary> The tracker whose sources are being edited </summary>
    public AppTracker Tracker => _tracker;

    // ------------------------------------------------------------------
    // Device panel
    // ------------------------------------------------------------------

    /// <summary>
    ///     The configured device instances, in configuration order: the
    ///     joint configurator assigns already-added devices, it never
    ///     sets up new ones.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<JointSourceDeviceRow> _devices = [];

    /// <summary> The selected device's joints; empty until a device is picked </summary>
    [ObservableProperty]
    private IReadOnlyList<JointSourceJointRow> _joints = [];

    /// <summary>
    ///     Whether the joint panel is slid out. Pushes the device panel
    ///     aside instead of covering it.
    /// </summary>
    [ObservableProperty]
    private bool _isJointPanelOpen;

    /// <summary> The joint the sliding panel highlights </summary>
    [ObservableProperty]
    private JointSourceJointRow _selectedJointRow;

    /// <summary>
    ///     Raised the moment an assignment was applied; the host closes
    ///     the flyout and plays the confirmation sound.
    /// </summary>
    public event EventHandler JointApplied;

    /// <summary>
    ///     Rebuild the device panel from the configured devices. The device
    ///     feeding the tracker's current explicit source is preselected,
    ///     and a multi-joint source also slides the joint panel out so
    ///     reopening shows where the data comes from.
    /// </summary>
    private void RebuildDevices()
    {
        var wrappers = DeviceNaming.ConfiguredWrappers();
        var names = DeviceNaming.BuildUniqueNames(wrappers);

        var currentSource = _tracker.PositionSource ?? _tracker.OrientationSource;
        var currentKey = ResolveDeviceKey(currentSource);

        Devices = wrappers.Select(device => new JointSourceDeviceRow(
            device,
            DeviceNaming.DisplayNameOf(device, names),
            device.DeviceKey == currentKey,
            BadgeTextOf(device),
            !IsActiveDevice(device),
            device.StatusError,
            device.TrackedJoints.Count > 0)).ToList();

        if (currentKey is null) return;

        // Reopening over an existing source: show it without re-applying
        var device = wrappers.FirstOrDefault(candidate => candidate.DeviceKey == currentKey);
        if (device is null) return;

        _selectedDevice = device;
        Joints = JointRowsOf(device);

        if (device.TrackedJoints.Count > 1)
        {
            // Multi-joint source: slide the panel out on the current joint
            SelectedJointRow = Joints.FirstOrDefault(row => row.IsCurrent) ?? Joints.FirstOrDefault();
            IsJointPanelOpen = true;
        }
        else
        {
            // Single-joint source: nothing to choose, keep the panel closed
            SelectedJointRow = Joints.FirstOrDefault();
        }
    }

    /// <summary> Pick a device: slide its joints out, or auto-select the sole joint </summary>
    [RelayCommand]
    private void SelectDevice(JointSourceDeviceRow row)
    {
        if (row?.Device is not { } device || !row.IsEnabled) return;

        // Guard against re-entrant ListBox.SelectionChanged loops when the
        // same device is already selected and its joints are already loaded.
        if (_selectedDevice?.DeviceKey == device.DeviceKey &&
            Devices.Any(candidate => candidate.Device.DeviceKey == device.DeviceKey && candidate.IsSelected) &&
            Joints.Count > 0)
            return;

        _selectedDevice = device;
        Devices = Devices.Select(candidate => candidate with
        {
            IsSelected = candidate.Device.DeviceKey == device.DeviceKey
        }).ToList();

        Joints = JointRowsOf(device);
        OnPropertyChanged(nameof(SelectedDeviceName));
        OnPropertyChanged(nameof(SelectedJointSubtitle));

        if (device.TrackedJoints.Count == 1)
        {
            // Single-joint devices (e.g. owoTrack): keep the second column closed
            // and select its sole joint immediately for preview & Use.
            IsJointPanelOpen = false;
            SelectedJointRow = Joints.FirstOrDefault();
            return;
        }

        SelectedJointRow = Joints.FirstOrDefault(row2 => row2.IsCurrent) ?? Joints.FirstOrDefault();
        IsJointPanelOpen = true;
    }

    /// <summary> Highlight a joint in the sliding panel for preview (or double-click to Use) </summary>
    [RelayCommand]
    private void SelectJoint(JointSourceJointRow row)
    {
        if (row?.Joint is not { } || _selectedDevice is null) return;
        SelectedJointRow = row;
    }

    /// <summary> Commit the currently selected joint, channel, and anchor ('Use' button) </summary>
    [RelayCommand]
    public void UseSelection()
    {
        if (SelectedJointRow?.Joint is not { } joint || _selectedDevice is null) return;
        ApplyJoint(joint, SelectedJointRow.JointIndex);
    }

    /// <summary> Trigger SignalJoint on the highlighted device/joint </summary>
    [RelayCommand]
    public void SignalSelectedJoint()
    {
        if (SelectedJointRow is not { } row || _selectedDevice is null) return;
        try
        {
            _selectedDevice.SignalJoint(row.JointIndex);
        }
        catch (Exception e)
        {
            Logger.Warn($"SignalJoint failed on {_selectedDevice.DeviceKey}: {e.Message}");
        }
    }

    [RelayCommand]
    public void RequestManageDevices() => ManageDevicesRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void RequestCombineSources() => CombineSourcesRequested?.Invoke(this, _tracker);

    private List<JointSourceJointRow> JointRowsOf(TrackingDevice device) =>
        device.TrackedJoints
            .Select((joint, index) => (joint, index))
            .Select(entry => new JointSourceJointRow(
                entry.joint, entry.index, JointNameOf(entry.joint),
                IsCurrentJoint(entry.joint, entry.index)))
            .ToList();

    private static string JointNameOf(TrackedJoint joint) =>
        string.IsNullOrWhiteSpace(joint.Name)
            ? Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)joint.Role}")
            : joint.Name;

    private bool IsCurrentJoint(TrackedJoint joint, int jointIndex)
    {
        var source = _tracker.PositionSource ?? _tracker.OrientationSource;
        if (source is null || _selectedDevice is null) return false;
        if (source.DeviceKey != _selectedDevice.DeviceKey) return false;
        if (source.JointRole != joint.Role) return false;

        // Manual joints are resolved by list position, not role
        return joint.Role != TrackedJointType.JointManual || source.ManualJointIndex == jointIndex;
    }

    private static string ResolveDeviceKey(JointSourceRef source)
    {
        if (source is null) return null;
        return AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey)?.DeviceKey ?? source.DeviceKey;
    }

    private static bool IsActiveDevice(TrackingDevice device) =>
        AppData.Settings.GetActiveDevices().Any(record => record.DeviceKey == device.DeviceKey);

    private static string BadgeTextOf(TrackingDevice device) =>
        IsActiveDevice(device)
            ? string.Empty
            : Translator.Get.String("/DevicesPage/Badges/Devices/Disabled");

    partial void OnSelectedJointRowChanged(JointSourceJointRow value)
    {
        OnPropertyChanged(nameof(HasPendingJoint));
        OnPropertyChanged(nameof(SelectedJointTitle));
        OnPropertyChanged(nameof(SelectedJointSubtitle));
        OnPropertyChanged(nameof(SelectedJointSummary));
        UpdateLivePose();
        TrySmartAutoAnchor(_selectedDevice, value?.Joint);
    }

    partial void OnJointsChanged(IReadOnlyList<JointSourceJointRow> value)
    {
        OnPropertyChanged(nameof(HasPendingJoint));
        OnPropertyChanged(nameof(SelectedJointTitle));
        OnPropertyChanged(nameof(SelectedJointSubtitle));
        OnPropertyChanged(nameof(SelectedJointSummary));
    }

    /// <summary> Header title for ManagerDialogShell (26px SemiBold): always the tracker being configured </summary>
    public string SelectedJointTitle =>
        Interfacing.LocalizedJsonString("/JointSourcePicker/TrackerTitle").Format(_tracker.TrackerName);

    /// <summary> Header subtitle: selected device and joint, or empty when nothing is selected </summary>
    public string SelectedJointSubtitle =>
        SelectedJointRow is { } row && _selectedDevice is not null
            ? $"{SelectedDeviceName} / {row.DisplayName}"
            : string.Empty;

    /// <summary> Whether a joint is highlighted and can be applied </summary>
    public bool HasPendingJoint => SelectedJointRow is not null;

    /// <summary> Whether any configured device exists to pick from </summary>
    public bool HasDevices => Devices.Count > 0;

    partial void OnDevicesChanged(IReadOnlyList<JointSourceDeviceRow> value)
    {
        OnPropertyChanged(nameof(HasDevices));
    }

    /// <summary> The unique display name of the selected device </summary>
    public string SelectedDeviceName
    {
        get
        {
            if (_selectedDevice is null) return string.Empty;

            return Devices
                .FirstOrDefault(candidate => candidate.Device.DeviceKey == _selectedDevice.DeviceKey)
                ?.DisplayName ?? _selectedDevice.DisplayName;
        }
    }

    // ------------------------------------------------------------------
    // Assignment
    // ------------------------------------------------------------------

    [ObservableProperty]
    private SourceChannel _channel;

    partial void OnChannelChanged(SourceChannel value) => OnPropertyChanged(nameof(ChannelIndex));

    /// <summary> ComboBox SelectedIndex binding for <see cref="Channel" /> </summary>
    public int ChannelIndex
    {
        get => (int)Channel;
        set => Channel = (SourceChannel)value;
    }

    /// <summary> Apply the anchor and the joint to the selected channels </summary>
    private void ApplyJoint(TrackedJoint joint, int jointIndex)
    {
        var source = new JointSourceRef
        {
            PluginId = _selectedDevice.Guid,
            Serial = _selectedDevice.Serial,
            JointRole = joint.Role,

            // Manual joints are resolved by list position, not role
            ManualJointIndex = joint.Role == TrackedJointType.JointManual ? jointIndex : null
        };

        if (SingleJointOnly)
        {
            _singleJointCallback?.Invoke(source);
            JointApplied?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Assigning an explicit source enables the tracker if it was off
        if (!_tracker.IsActiveEnabled)
            _tracker.IsActiveEnabled = true;

        if (Channel is SourceChannel.Both or SourceChannel.Position)
            _tracker.PositionSource = source;
        if (Channel is SourceChannel.Both or SourceChannel.Orientation)
            _tracker.OrientationSource = source;

        ApplyAnchor();
        JointApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary> Unassign the selected channels: back to the automatic base binding </summary>
    [RelayCommand]
    public void Clear()
    {
        if (SingleJointOnly)
        {
            _singleJointCallback?.Invoke(null);
            JointApplied?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (Channel is SourceChannel.Both or SourceChannel.Position)
            _tracker.PositionSource = null;
        if (Channel is SourceChannel.Both or SourceChannel.Orientation)
            _tracker.OrientationSource = null;

        // A full clear also drops the anchor: nothing would use it anymore
        if (Channel is SourceChannel.Both)
            _tracker.Anchor = null;

        JointApplied?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------
    // Relative anchor
    // ------------------------------------------------------------------

    [ObservableProperty]
    private AnchorTargetKind _anchorTarget;

    [ObservableProperty]
    private TrackerType? _anchorRole;

    partial void OnAnchorRoleChanged(TrackerType? value) => OnPropertyChanged(nameof(AnchorRoleIndex));

    /// <summary>
    ///     ComboBox SelectedIndex binding for the anchor role. Cycle-unsafe
    ///     targets are refused here as a second line of defense: the options
    ///     are only offered disabled, but a stale binding must not slip one in.
    /// </summary>
    public int AnchorRoleIndex
    {
        get
        {
            if (AnchorRole is not { } role) return -1;

            var options = AnchorRoleOptions;
            for (var i = 0; i < options.Count; i++)
                if (options[i].Role == role) return i;

            return -1;
        }
        set
        {
            if (value < 0)
            {
                AnchorRole = null;
                return;
            }

            var options = AnchorRoleOptions;
            if (value >= options.Count) return;

            if (!options[value].IsAllowed)
            {
                // Refuse and push the current value back to the ComboBox
                OnPropertyChanged(nameof(AnchorRoleIndex));
                return;
            }

            AnchorRole = options[value].Role;
        }
    }

    [ObservableProperty]
    private AnchorFrameMode _anchorFrameMode;

    partial void OnAnchorFrameModeChanged(AnchorFrameMode value) =>
        OnPropertyChanged(nameof(AnchorFrameModeIndex));

    /// <summary> ComboBox SelectedIndex binding for <see cref="AnchorFrameMode" /> </summary>
    public int AnchorFrameModeIndex
    {
        get => (int)AnchorFrameMode;
        set => AnchorFrameMode = (AnchorFrameMode)value;
    }

    [ObservableProperty]
    private AnchorPositionBehavior _anchorPositionBehavior;

    partial void OnAnchorPositionBehaviorChanged(AnchorPositionBehavior value) =>
        OnPropertyChanged(nameof(AnchorPositionBehaviorIndex));

    /// <summary> ComboBox SelectedIndex binding for <see cref="AnchorPositionBehavior" /> </summary>
    public int AnchorPositionBehaviorIndex
    {
        get => (int)AnchorPositionBehavior;
        set => AnchorPositionBehavior = (AnchorPositionBehavior)value;
    }

    public bool IsAnchorRoleSelected => AnchorTarget == AnchorTargetKind.TrackerRole;

    public bool IsAnchorDeviceJointSelected => AnchorTarget == AnchorTargetKind.DeviceJoint;

    /// <summary> Whether an anchor will be applied with the joint </summary>
    public bool AnchorConfigured => AnchorTarget != AnchorTargetKind.None;

    [ObservableProperty]
    private string _anchorDeviceKey;

    [ObservableProperty]
    private TrackedJointType? _anchorJointRole;

    [ObservableProperty]
    private IReadOnlyList<AnchorDeviceOption> _anchorDeviceOptions = [];

    public AnchorDeviceOption SelectedAnchorDevice =>
        AnchorDeviceOptions.FirstOrDefault(d =>
            string.Equals(d.DeviceKey, AnchorDeviceKey, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<AnchorJointOption> AnchorJointOptions =>
        SelectedAnchorDevice?.Joints ?? [];

    partial void OnAnchorDeviceKeyChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedAnchorDevice));
        OnPropertyChanged(nameof(AnchorJointOptions));
        OnPropertyChanged(nameof(AnchorDeviceIndex));
        OnPropertyChanged(nameof(AnchorJointIndex));
    }

    partial void OnAnchorJointRoleChanged(TrackedJointType? value)
    {
        OnPropertyChanged(nameof(AnchorJointIndex));
    }

    partial void OnAnchorDeviceOptionsChanged(IReadOnlyList<AnchorDeviceOption> value)
    {
        OnPropertyChanged(nameof(SelectedAnchorDevice));
        OnPropertyChanged(nameof(AnchorJointOptions));
        OnPropertyChanged(nameof(AnchorDeviceIndex));
        OnPropertyChanged(nameof(AnchorJointIndex));
    }

    /// <summary> ComboBox SelectedIndex binding for <see cref="AnchorDeviceKey" /> </summary>
    public int AnchorDeviceIndex
    {
        get
        {
            if (string.IsNullOrEmpty(AnchorDeviceKey)) return -1;
            for (var i = 0; i < AnchorDeviceOptions.Count; i++)
                if (string.Equals(AnchorDeviceOptions[i].DeviceKey, AnchorDeviceKey, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }
        set
        {
            if (value < 0 || value >= AnchorDeviceOptions.Count)
            {
                AnchorDeviceKey = null;
                AnchorJointRole = null;
                return;
            }

            var selected = AnchorDeviceOptions[value];
            AnchorDeviceKey = selected.DeviceKey;

            if (AnchorJointRole is null || selected.Joints.All(j => j.Role != AnchorJointRole.Value))
            {
                AnchorJointRole = selected.Joints.FirstOrDefault(j => j.Role == TrackedJointType.JointHead)?.Role
                                  ?? selected.Joints.FirstOrDefault()?.Role;
            }
        }
    }

    /// <summary> ComboBox SelectedIndex binding for <see cref="AnchorJointRole" /> </summary>
    public int AnchorJointIndex
    {
        get
        {
            if (AnchorJointRole is not { } role) return -1;
            var joints = AnchorJointOptions;
            for (var i = 0; i < joints.Count; i++)
                if (joints[i].Role == role)
                    return i;
            return -1;
        }
        set
        {
            var joints = AnchorJointOptions;
            if (value < 0 || value >= joints.Count)
            {
                AnchorJointRole = null;
                return;
            }

            AnchorJointRole = joints[value].Role;
        }
    }

    private void RebuildAnchorDevices()
    {
        var list = new List<AnchorDeviceOption>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var activeDevices = AppPlugins.ActiveDevices().ToList();
        var names = DeviceNaming.BuildUniqueNames(activeDevices);
        foreach (var wrapper in activeDevices)
        {
            if (wrapper.TrackedJoints.Count == 0) continue;
            if (!seenKeys.Add(wrapper.DeviceKey)) continue;

            var joints = wrapper.TrackedJoints
                .GroupBy(j => j.Role)
                .Select(g => new AnchorJointOption(g.Key, JointNameOf(g.First())))
                .ToList();

            list.Add(new AnchorDeviceOption(
                wrapper.DeviceKey,
                DeviceNaming.DisplayNameOf(wrapper, names),
                joints));
        }

        // Include RawDevicesTap external SteamVR devices (HMD, controllers, trackers)
        var rawTapDevices = AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink?.RawDevicesTap?.Devices;
        if (rawTapDevices is not null)
        {
            foreach (var rawDev in rawTapDevices)
            {
                if (rawDev.TrackedJoints.Count == 0) continue;

                var existingWrapper = AppPlugins.TrackingDevicesByKeys.Values
                    .FirstOrDefault(w => ReferenceEquals(w.Device, rawDev));
                var deviceKey = existingWrapper?.DeviceKey ?? rawDev.Serial;
                if (string.IsNullOrEmpty(deviceKey) || !seenKeys.Add(deviceKey)) continue;

                var displayName = string.IsNullOrWhiteSpace(rawDev.DisplayName)
                    ? rawDev.Serial
                    : rawDev.DisplayName;

                var joints = rawDev.TrackedJoints
                    .GroupBy(j => j.Role)
                    .Select(g => new AnchorJointOption(g.Key, JointNameOf(g.First())))
                    .ToList();

                list.Add(new AnchorDeviceOption(deviceKey, displayName, joints));
            }
        }

        AnchorDeviceOptions = list;
    }

    private void TrySmartAutoAnchor(TrackingDevice device, TrackedJoint joint)
    {
        if (SingleJointOnly || _isInitializing || device is null || joint is null) return;
        if (AnchorTarget != AnchorTargetKind.None) return;

        var isOrientationOnly =
            device.Device.DefaultRecommendedPreset == TrackerPresetId.WaistOnly ||
            (joint.PositionConfidence <= 0.01f && joint.OrientationConfidence > 0.5f);

        if (!isOrientationOnly) return;

        if (AppPlugins.CurrentServiceEndpoint?.HeadsetPose is not null)
        {
            AnchorTarget = AnchorTargetKind.Hmd;
            AnchorFrameMode = AnchorFrameMode.YawOnly;
            AnchorPositionBehavior = AnchorPositionBehavior.ReplacePosition;
            return;
        }

        // HeadsetPose == null (e.g. VRChat OSC or Null HMD):
        // auto-anchor to an active optical sensor's JointHead if available
        var opticalHeadDevice = AppPlugins.ActiveDevices()
            .FirstOrDefault(candidate =>
                !string.Equals(candidate.DeviceKey, device.DeviceKey, StringComparison.OrdinalIgnoreCase) &&
                !candidate.IsReadOnlySource &&
                candidate.TrackedJoints.Any(j => j.Role == TrackedJointType.JointHead));

        if (opticalHeadDevice is not null)
        {
            RebuildAnchorDevices();
            AnchorTarget = AnchorTargetKind.DeviceJoint;
            AnchorDeviceKey = opticalHeadDevice.DeviceKey;
            AnchorJointRole = TrackedJointType.JointHead;
            AnchorFrameMode = AnchorFrameMode.YawOnly;
            AnchorPositionBehavior = AnchorPositionBehavior.ReplacePosition;
        }
    }

    partial void OnAnchorTargetChanged(AnchorTargetKind value)
    {
        OnPropertyChanged(nameof(IsAnchorRoleSelected));
        OnPropertyChanged(nameof(IsAnchorDeviceJointSelected));
        OnPropertyChanged(nameof(AnchorTargetIndex));
        OnPropertyChanged(nameof(AnchorConfigured));
        if (value != AnchorTargetKind.TrackerRole) AnchorRole = null;
        if (value != AnchorTargetKind.DeviceJoint)
        {
            AnchorDeviceKey = null;
            AnchorJointRole = null;
        }
        else if (!_isInitializing)
        {
            RebuildAnchorDevices();
            if (string.IsNullOrEmpty(AnchorDeviceKey) && AnchorDeviceOptions.Count > 0)
                AnchorDeviceIndex = 0;
        }
    }

    /// <summary> ComboBox SelectedIndex binding for <see cref="AnchorTarget" /> </summary>
    public int AnchorTargetIndex
    {
        get => (int)AnchorTarget;
        set => AnchorTarget = (AnchorTargetKind)value;
    }

    /// <summary>
    ///     All assignable anchor role targets. Tracker roles anchoring back to
    ///     this tracker (directly or chained) are offered disabled: the anchor
    ///     graph must stay acyclic for the engine's tracker ordering.
    /// </summary>
    public IReadOnlyList<AnchorRoleOption> AnchorRoleOptions =>
        AppData.Settings.Trackers
            .Select(tracker => tracker.Role)
            .Distinct()
            .Select(role => new AnchorRoleOption(
                role, Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)role}"),
                IsRoleTargetAllowed(role)))
            .ToList();

    /// <summary> Would anchoring this tracker to [targetRole] close a cycle? </summary>
    public bool IsRoleTargetAllowed(TrackerType targetRole)
    {
        if (targetRole == _tracker.Role) return false;

        // Current anchor edges: (role -> parent role), without this tracker
        var edges = AppData.Settings.Trackers
            .Where(tracker => !ReferenceEquals(tracker, _tracker))
            .Where(tracker => tracker.Anchor is
                { TargetKind: AnchorTargetKind.TrackerRole, TargetTrackerRole: { } })
            .Select(tracker => (From: tracker.Role,
                To: tracker.Anchor!.TargetTrackerRole!.Value))
            .Append((From: _tracker.Role, To: targetRole)) // The candidate edge
            .ToList();

        // DFS from the candidate target: if it chains back to this tracker,
        // the candidate would close a cycle
        var visited = new HashSet<TrackerType>();
        var stack = new Stack<TrackerType>();
        stack.Push(targetRole);

        while (stack.Count > 0)
        {
            var role = stack.Pop();
            if (!visited.Add(role)) continue;
            if (role == _tracker.Role) return false; // Cycle!

            foreach (var edge in edges.Where(edge => edge.From == role))
                stack.Push(edge.To);
        }

        return true;
    }

    private void ApplyAnchor()
    {
        _tracker.Anchor = ComposeAnchor();
    }

    private RelativeAnchorConfig ComposeAnchor() => AnchorTarget switch
    {
        AnchorTargetKind.None => null,

        AnchorTargetKind.TrackerRole when AnchorRole is { } role =>
            new RelativeAnchorConfig
            {
                TargetKind = AnchorTargetKind.TrackerRole,
                TargetTrackerRole = role,
                FrameMode = AnchorFrameMode,
                PositionBehavior = AnchorPositionBehavior,

                // Offsets are user trims, preserved across picker sessions
                LocalOffset = _tracker.Anchor?.LocalOffset ?? Vector3.Zero,
                LocalRotationOffset = _tracker.Anchor?.LocalRotationOffset ?? Quaternion.Identity
            },

        AnchorTargetKind.DeviceJoint when !string.IsNullOrEmpty(AnchorDeviceKey) =>
            new RelativeAnchorConfig
            {
                TargetKind = AnchorTargetKind.DeviceJoint,
                TargetDeviceKey = AnchorDeviceKey,
                TargetJointRole = AnchorJointRole,
                FrameMode = AnchorFrameMode,
                PositionBehavior = AnchorPositionBehavior,
                LocalOffset = _tracker.Anchor?.LocalOffset ?? Vector3.Zero,
                LocalRotationOffset = _tracker.Anchor?.LocalRotationOffset ?? Quaternion.Identity
            },

        var kind => new RelativeAnchorConfig
        {
            TargetKind = kind,
            FrameMode = AnchorFrameMode,
            PositionBehavior = AnchorPositionBehavior,
            LocalOffset = _tracker.Anchor?.LocalOffset ?? Vector3.Zero,
            LocalRotationOffset = _tracker.Anchor?.LocalRotationOffset ?? Quaternion.Identity
        }
    };

    // ------------------------------------------------------------------
    // Live preview
    // ------------------------------------------------------------------

    [ObservableProperty]
    private string _livePosition = "-";

    [ObservableProperty]
    private string _livePosX = "-";

    [ObservableProperty]
    private string _livePosY = "-";

    [ObservableProperty]
    private string _livePosZ = "-";

    [ObservableProperty]
    private string _liveOrientation = "-";

    [ObservableProperty]
    private string _liveYaw = "-";

    [ObservableProperty]
    private string _livePitch = "-";

    [ObservableProperty]
    private string _liveRoll = "-";

    [ObservableProperty]
    private string _liveState = "-";

    /// <summary> One-line summary of the highlighted joint, for the footer </summary>
    public string SelectedJointSummary
    {
        get
        {
            if (SelectedJointRow is not { } row || _selectedDevice is null)
                return Interfacing.LocalizedJsonString("/JointSourcePicker/NoSelection");

            return $"{SelectedDeviceName} / {row.DisplayName}";
        }
    }

    /// <summary> Refresh the live pose readouts from the highlighted joint </summary>
    public void UpdateLivePose()
    {
        var joint = SelectedJointRow?.Joint;
        if (joint is null)
        {
            LivePosition = LiveOrientation = LiveState = "-";
            LivePosX = LivePosY = LivePosZ = "-";
            LiveYaw = LivePitch = LiveRoll = "-";
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        LivePosX = string.Format(culture, "X: {0:0.000}", joint.Position.X);
        LivePosY = string.Format(culture, "Y: {0:0.000}", joint.Position.Y);
        LivePosZ = string.Format(culture, "Z: {0:0.000}", joint.Position.Z);
        LivePosition = $"{LivePosX}  {LivePosY}  {LivePosZ}";

        var eulerDeg = QuaternionToEulerDegrees(joint.Orientation);
        // SteamVR Y-up convention (matches OffsetsView): Yaw = Y, Pitch = X, Roll = Z
        LiveYaw = string.Format(culture, "Yaw: {0:0.0}°", ZeroSnap(eulerDeg.Y));
        LivePitch = string.Format(culture, "Pitch: {0:0.0}°", ZeroSnap(eulerDeg.X));
        LiveRoll = string.Format(culture, "Roll: {0:0.0}°", ZeroSnap(eulerDeg.Z));
        LiveOrientation = $"{LiveYaw}  {LivePitch}  {LiveRoll}";

        var stateText = Interfacing.LocalizedJsonString(joint.TrackingState == TrackedJointState.StateTracked
            ? "/JointSourcePicker/StateTracked"
            : "/JointSourcePicker/StateNotTracked");
        var confidence = Channel switch
        {
            SourceChannel.Position => joint.PositionConfidence,
            SourceChannel.Orientation => joint.OrientationConfidence,
            _ => (joint.PositionConfidence + joint.OrientationConfidence) * 0.5f
        };
        LiveState = string.Format(culture, "{0} ({1:0.00})", stateText, confidence);
    }

    private static float ZeroSnap(float value) => MathF.Abs(value) < 0.05f ? 0f : value;

    /// <summary>
    ///     Convert a quaternion to intrinsic XYZ Euler angles in degrees
    ///     (X = Pitch, Y = Yaw, Z = Roll, matching Support.QuatToEuler).
    /// </summary>
    private static Vector3 QuaternionToEulerDegrees(Quaternion q)
    {
        if (q.LengthSquared() < 1e-12f)
            return Vector3.Zero;

        q = Quaternion.Normalize(q);

        var r00 = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        var r01 = 2f * (q.X * q.Y - q.W * q.Z);
        var r02 = 2f * (q.X * q.Z + q.W * q.Y);
        var r10 = 2f * (q.X * q.Y + q.W * q.Z);
        var r11 = 1f - 2f * (q.X * q.X + q.Z * q.Z);
        var r12 = 2f * (q.Y * q.Z - q.W * q.X);
        var r22 = 1f - 2f * (q.X * q.X + q.Y * q.Y);

        Vector3 radians;
        if (MathF.Abs(r02) < 0.999999f)
        {
            radians = new Vector3(
                MathF.Atan2(-r12, r22),
                MathF.Asin(Math.Clamp(r02, -1f, 1f)),
                MathF.Atan2(-r01, r00));
        }
        else
        {
            radians = new Vector3(0f, MathF.CopySign(MathF.PI / 2f, r02), MathF.Atan2(r10, r11));
        }

        return radians * (180f / MathF.PI);
    }
}
