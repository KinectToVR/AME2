
using System.ComponentModel;
using System.Numerics;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia.Threading;
using Newtonsoft.Json;

namespace Amethyst.Classes;

public class AppTracker : INotifyPropertyChanged
{
    [JsonIgnore] private readonly OneEuroFilter<Vector3> _euroFilter = new(120.0f);

    [JsonIgnore] private readonly LowPassFilter _lowPassFilter = new(6.9f, .005f);

    [JsonIgnore] private readonly Vector3 _predictedPosition = new(0);

    // Internal filters' data
    private Vector3 _euroPosition = new(0);

    // Is this tracker enabled?
    private bool _isActive;
    private bool _isTrackerExpanderOpen;
    private Vector3 _lastLerpPosition = new(0);
    private Quaternion _lastSlerpOrientation = new(0, 0, 0, 1);
    private Quaternion _lastSlerpSlowOrientation = new(0, 0, 0, 1);
    private Vector3 _lerpPosition = new(0);
    private Vector3 _lowPassPosition = new(0);

    // Does the managing device request no pos filtering?

    // Position filter update option
    private RotationTrackingFilterOption _orientationTrackingFilterOption =
        RotationTrackingFilterOption.OrientationTrackingFilterSlerpSlow;

    // Orientation tracking option
    private JointRotationTrackingOption _orientationTrackingOption =
        JointRotationTrackingOption.DeviceInferredRotation;

    // Position filter option
    private JointPositionTrackingOption _positionTrackingFilterOption =
        JointPositionTrackingOption.PositionTrackingFilterLerp;

    private Quaternion _slerpOrientation = new(0, 0, 0, 1);
    private Quaternion _slerpSlowOrientation = new(0, 0, 0, 1);

    // Input actions: < SERVICE : < SERVICE ACTION DATA : DEVICE ACTION DATA > >
    // For "disabled" actions InputActionSource is null, for "hidden" - nothing
    // Use InputActionsMap for faster and easier data access, along with bindings
    public SortedDictionary<string, JsonDictionary<InputActionEndpoint, InputActionSource>> InputActions = [];
    public Vector3 OrientationOffset = new(0, 0, 0);

    // Internal data offset
    public Vector3 PositionOffset = new(0, 0, 0);

    // OnPropertyChanged listener for containers
    [JsonIgnore] public EventHandler PropertyChangedEvent;

    [JsonIgnore] public Vector3 PoseVelocity { get; set; } = new(0, 0, 0);
    [JsonIgnore] public Vector3 PoseAcceleration { get; set; } = new(0, 0, 0);
    [JsonIgnore] public Vector3 PoseAngularAcceleration { get; set; } = new(0, 0, 0);
    [JsonIgnore] public Vector3 PoseAngularVelocity { get; set; } = new(0, 0, 0);

    // Tracker pose (inherited)
    [JsonIgnore] public Vector3 Position { get; set; } = new(0, 0, 0);
    [JsonIgnore] public Quaternion Orientation { get; set; } = new(1, 0, 0, 0);

    [JsonIgnore] public Vector3 PreviousPosition { get; set; } = new(0, 0, 0);
    [JsonIgnore] public Quaternion PreviousOrientation { get; set; } = new(1, 0, 0, 0);

    // Monotonic microseconds, copied from the source joint's PoseTimestampUs
    [JsonIgnore] public long PoseTimestamp { get; set; } = 0;
    [JsonIgnore] public long PreviousPoseTimestamp { get; set; } = 0;
    [JsonIgnore] public TrackedJointState TrackingState { get; set; } = TrackedJointState.StateNotTracked;

    [JsonIgnore] public bool NoPositionFilteringRequested { get; set; }

    // Explicit joint sources; null channels fall back to the base
    // device's role-mapped joint (the engine's own fallback binding)
    private JointSourceRef _positionSource;
    private JointSourceRef _orientationSource;
    private RelativeAnchorConfig _anchor;
    private JointFusionConfig _fusion;

    public TrackerType Role { get; set; } = TrackerType.TrackerHanded;

    /// <summary> When true, this instance is a detached staging copy (edits don't persist until committed) </summary>
    [JsonIgnore] public bool IsDetached { get; set; }

    /// <summary> Explicit position joint source; null = base role-mapped joint </summary>
    public JointSourceRef PositionSource
    {
        get => _positionSource;
        set
        {
            // Sources are replaced whole (the picker builds fresh refs)
            if (_positionSource == value) return;

            _positionSource = value;
            OnPropertyChanged(); // All
            if (IsDetached) return;
            AppData.Settings.SaveSettings();
            Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary> Explicit orientation joint source; null = base role-mapped joint </summary>
    public JointSourceRef OrientationSource
    {
        get => _orientationSource;
        set
        {
            if (_orientationSource == value) return;

            _orientationSource = value;
            OnPropertyChanged(); // All
            if (IsDetached) return;
            AppData.Settings.SaveSettings();
            Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    ///     Optional relative anchor (e.g. waist to HMD). Null or
    ///     <see cref="AnchorTargetKind.None" /> means no anchor.
    /// </summary>
    public RelativeAnchorConfig Anchor
    {
        get => _anchor;
        set
        {
            if (_anchor == value) return;

            _anchor = value;
            OnPropertyChanged(); // All
            if (IsDetached) return;
            AppData.Settings.SaveSettings();
        }
    }

    /// <summary>
    ///     Optional multi-source fusion of this tracker's pose: host fusion
    ///     models (PriorityFallback / WeightedBlend / Complementary) or a
    ///     per-joint native handler. Null = the single-source binding built
    ///     from PositionSource / OrientationSource.
    /// </summary>
    public JointFusionConfig Fusion
    {
        get => _fusion;
        set
        {
            if (_fusion == value) return;

            _fusion = value;
            OnPropertyChanged(); // All
            AppData.Settings.SaveSettings();
        }
    }

    // Tracker data (inherited)
    public string Serial { get; set; } = string.Empty;

    public JointRotationTrackingOption OrientationTrackingOption
    {
        get => _orientationTrackingOption;
        set
        {
            // Guard: don't do anything on actual no changes
            if (_orientationTrackingOption == value) return;

            _orientationTrackingOption = value;
            OnPropertyChanged();
            AppData.Settings.SaveSettings();
        }
    }

    public JointPositionTrackingOption PositionTrackingFilterOption
    {
        get => _positionTrackingFilterOption;
        set
        {
            // Guard: don't do anything on actual no changes
            if (_positionTrackingFilterOption == value) return;

            _positionTrackingFilterOption = value;
            OnPropertyChanged();
            AppData.Settings.SaveSettings();
        }
    }

    public RotationTrackingFilterOption OrientationTrackingFilterOption
    {
        get => _orientationTrackingFilterOption;
        set
        {
            // Guard: don't do anything on actual no changes
            if (_orientationTrackingFilterOption == value) return;

            _orientationTrackingFilterOption = value;
            OnPropertyChanged();
            AppData.Settings.SaveSettings();
        }
    }

    public bool IsActive
    {
        get => _isActive && IsSupported;
        set
        {
            // Don't do anything on no changes
            if (_isActive == value) return;

            _isActive = value;
            OnPropertyChanged();
            AppData.Settings.SaveSettings();
        }
    }

    public bool IsActiveEnabled
    {
        get => _isActive;
        set
        {
            // Don't do anything on no changes
            if (_isActive == value) return;

            _isActive = value;
            OnPropertyChanged();
            AppData.Settings.SaveSettings();
        }
    }

    [JsonIgnore]
    public bool IsSupported =>
        Role is TrackerType.TrackerWaist or TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot ||
        (AppPlugins.CurrentServiceEndpoint?.AdditionalSupportedTrackerTypes.Contains(Role) ?? false);

    // Returns all input actions available from the currently selected service,
    // paired with their selected sources that will trigger the action if updated
    // Note: use InputActionSource.IsValid to check whether the source exists
    [JsonIgnore]
    public Dictionary<InputActionEndpoint, InputActionSource> InputActionsMap =>
        InputActions.TryGetValue(AppData.Settings.ServiceEndpointPluginId, out var map) ? map : [];

    // Returns all input actions available from the currently selected service,
    // paired with their current selection state: true for used, false for hidden
    // Note: "used" can also mean that the action is shown & disabled by the user
    [JsonIgnore]
    public Dictionary<InputActionEndpoint, bool> AvailableInputActions =>
        AppPlugins.CurrentServiceEndpoint?.SupportedInputActions?.TryGetValue(Role, out var actions) ?? false ?
            actions.ToDictionary(x => new InputActionEndpoint { Tracker = Role, Guid = x.Guid },
                x => InputActionsMap.Keys.Any(y => y.Tracker == Role && y.Guid == x.Guid && y.IsValid)) :
            [];

    [JsonIgnore]
    public IEnumerable<InputActionEntry> InputActionEntries =>
        AvailableInputActions.Select(x => new InputActionEntry { Action = x.Key, IsEnabled = x.Value }).OrderBy(x => x.Name);

    [JsonIgnore]
    public IEnumerable<InputActionBindingEntry> InputActionBindingEntries =>
        InputActionsMap.Select(x => new InputActionBindingEntry { Action = x.Key, Source = x.Value }).OrderBy(x => x.ActionName);

    [JsonIgnore] public bool OverridePhysics { get; set; }

    [JsonIgnore] public string TrackerName => Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)Role}");

    [JsonIgnore]
    public int PositionTrackingDisplayOption
    {
        get => NoPositionFilteringRequested ? -1 : (int)PositionTrackingFilterOption;
        set
        {
            PositionTrackingFilterOption = (JointPositionTrackingOption)value;
            OnPropertyChanged("PositionTrackingDisplayOption");
            AppData.Settings.SaveSettings(); // Save it!
        }
    }

    [JsonIgnore]
    public int OrientationTrackingDisplayOption
    {
        get => (int)OrientationTrackingOption;
        set
        {
            OrientationTrackingOption = (JointRotationTrackingOption)value;
            OnPropertyChanged("OrientationTrackingDisplayOption");
            AppData.Settings.SaveSettings(); // Save it!
        }
    }

    [JsonIgnore]
    public bool AppOrientationSupported =>
        Role is TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot &&
        AppPlugins.PrimaryDevice.IsAppOrientationSupported;

    [JsonIgnore]
    public string ManagingDeviceGuid => PositionManagingDeviceGuid;

    [JsonIgnore]
    public string PositionManagingDeviceGuid => SourceDeviceGuid(PositionSource);

    [JsonIgnore]
    public string OrientationManagingDeviceGuid => SourceDeviceGuid(OrientationSource);

    /// <summary> The joint role feeding this tracker's position channel </summary>
    [JsonIgnore]
    public TrackedJointType ManagingJointRole =>
        PositionSource?.JointRole ??
        TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(Role, TrackedJointType.JointManual);

    // The GUID of the device a channel's source points at; unresolved
    // sources (device not loaded) fall back to the primary device
    private static string SourceDeviceGuid(JointSourceRef source) => source is null
        ? AppPlugins.PrimaryDevice.Guid
        : AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey)?.Guid ?? AppPlugins.PrimaryDevice.Guid;

    // Is any channel explicitly sourced (vs. the automatic role-mapped binding)?
    [JsonIgnore] public bool HasExplicitSources => PositionSource is not null || OrientationSource is not null;

    // (Position, Orientation): which channels are explicitly sourced
    [JsonIgnore]
    public (bool Position, bool Orientation) ExplicitSourcePair =>
        (PositionSource is not null, OrientationSource is not null);

    // Resolve a source ref against the currently loaded devices: the
    // wrapper (by DeviceKey, falling back to the plugin GUID) and the
    // joint index (by role, or by position for manual joints).
    public static bool TryResolveSource(
        JointSourceRef source, out TrackingDevice wrapper, out int jointIndex)
    {
        wrapper = null;
        jointIndex = -1;
        if (source is null) return false;

        wrapper = AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey);
        if (wrapper is null) return false;

        var joints = wrapper.TrackedJoints;
        if (source.JointRole == TrackedJointType.JointManual &&
            source.ManualJointIndex is { } manualIndex)
        {
            if (manualIndex < 0 || manualIndex >= joints.Count) return false;
            jointIndex = manualIndex;
        }
        else
        {
            jointIndex = joints.FindIndex(joint => joint.Role == source.JointRole);
            if (jointIndex < 0) return false;
        }

        return true;
    }

    /// <summary>
    ///     Validate a saved source against the loaded devices: unresolvable
    ///     refs are dropped (null), and refs whose device re-enumerated under
    ///     a new serial are refreshed to the current one.
    /// </summary>
    public static JointSourceRef ValidateSource(JointSourceRef source)
    {
        if (source is null) return null;
        if (!TryResolveSource(source, out var wrapper, out var jointIndex)) return null;

        // Re-resolved: serial refreshed to the device's current one
        var joint = wrapper.TrackedJoints[jointIndex];
        if (wrapper.Serial == source.Serial && joint.Role == source.JointRole) return source;

        Logger.Info($"Refreshing joint source {source.DeviceKey} -> {wrapper.DeviceKey} " +
                    $"(device re-enumerated or joints changed)!");
        return new JointSourceRef
        {
            PluginId = wrapper.Guid,
            Serial = wrapper.Serial,
            JointRole = joint.Role,
            ManualJointIndex = joint.Role == TrackedJointType.JointManual ? jointIndex : null
        };
    }

    [JsonIgnore] public bool IsAutomaticSource => !HasExplicitSources;

    [JsonIgnore]
    public string PositionSourceSummary => PositionSource is null
        ? Interfacing.LocalizedJsonString("/SharedStrings/Source/Auto").Format(AppPlugins.PrimaryDevice.Name)
        : $"{AppPlugins.GetDeviceByKeyOrGuid(PositionSource.DeviceKey)?.Name ?? "INVALID"} / {PositionSource.JointName}";

    [JsonIgnore]
    public string OrientationSourceSummary => OrientationSource is null
        ? Interfacing.LocalizedJsonString("/SharedStrings/Source/Auto").Format(AppPlugins.PrimaryDevice.Name)
        : $"{AppPlugins.GetDeviceByKeyOrGuid(OrientationSource.DeviceKey)?.Name ?? "INVALID"} / {OrientationSource.JointName}";

    // Display summary for the source picker button, e.g.
    // "Automatic (Kinect V2)" or "Pos: Kinect V2 / Ori: PSMP"
    [JsonIgnore]
    public string SourceSummary
    {
        get
        {
            static string FormatSource(JointSourceRef source) =>
                $"{AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey)?.Name ?? "INVALID"} / {source.JointName}";

            if (PositionSource is null && OrientationSource is null)
                return Interfacing.LocalizedJsonString("/SharedStrings/Source/Auto")
                    .Format(AppPlugins.PrimaryDevice.Name);

            if (PositionSource is null)
                return Interfacing.LocalizedJsonString("/SharedStrings/Source/OrientationOnly")
                    .Format(FormatSource(OrientationSource));

            if (OrientationSource is null)
                return Interfacing.LocalizedJsonString("/SharedStrings/Source/PositionOnly")
                    .Format(FormatSource(PositionSource));

            if (PositionSource.DeviceKey == OrientationSource.DeviceKey &&
                PositionSource.SameJointAs(OrientationSource))
                return FormatSource(PositionSource);

            return Interfacing.LocalizedJsonString("/SharedStrings/Source/Both")
                .Format(FormatSource(PositionSource), FormatSource(OrientationSource));
        }
    }

    [JsonIgnore]
    public string ManagingDevicePlaceholder =>
        Interfacing.LocalizedJsonString("/SettingsPage/Filters/Managed")
            .Format(AppPlugins.GetDevice(ManagingDeviceGuid).Device?.Name ?? "INVALID");

    [JsonIgnore]
    public bool IsTrackerExpanderOpen
    {
        get => _isTrackerExpanderOpen && IsActive;
        set
        {
            _isTrackerExpanderOpen = value;
            OnPropertyChanged("IsTrackerExpanderOpen");
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;

    // Get filtered data
    // By default, the saved filter is selected,
    // and to select it, the filter number must be < 0
    public Vector3 GetFilteredPosition(JointPositionTrackingOption? filter = null)
    {
        var computedFilter =
            NoPositionFilteringRequested // If filtering is force-disabled
                ?
                JointPositionTrackingOption.NoPositionTrackingFilter :
                filter ?? _positionTrackingFilterOption;

        return computedFilter switch
        {
            JointPositionTrackingOption.PositionTrackingFilterLerp => _lerpPosition,
            JointPositionTrackingOption.PositionTrackingFilterLowpass => _lowPassPosition,
            JointPositionTrackingOption.PositionTrackingFilterKalman => _euroPosition,
            JointPositionTrackingOption.PositionTrackingFilterPrediction => _predictedPosition,
            JointPositionTrackingOption.NoPositionTrackingFilter => Position,
            _ => Position
        };
    }

    // Get filtered data
    // By default, the saved filter is selected,
    // and to select it, the filter number must be < 0
    public Quaternion GetFilteredOrientation(RotationTrackingFilterOption? filter = null)
    {
        var computedFilter =
            NoPositionFilteringRequested // If filtering is force-disabled
                ?
                RotationTrackingFilterOption.NoOrientationTrackingFilter :
                filter ?? _orientationTrackingFilterOption;

        return computedFilter switch
        {
            RotationTrackingFilterOption.OrientationTrackingFilterSlerp => _slerpOrientation,
            RotationTrackingFilterOption.OrientationTrackingFilterSlerpSlow => _slerpSlowOrientation,
            RotationTrackingFilterOption.NoOrientationTrackingFilter => Orientation,
            _ => Orientation
        };
    }

    // Get filtered data
    // By default, the saved filter is selected,
    // and to select it, the filter number must be < 0
    // Additionally, this adds the offsets
    public Vector3 GetFullPosition(JointPositionTrackingOption? filter = null)
    {
        return GetFilteredPosition(filter) + PositionOffset;
    }

    // Get filtered data
    // By default, the saved filter is selected,
    // and to select it, the filter number must be < 0
    // Additionally, this adds the offsets
    public Quaternion GetFullOrientation(RotationTrackingFilterOption? filter = null)
    {
        return GetFilteredOrientation(filter) *
               Quaternion.CreateFromYawPitchRoll(
                   OrientationOffset.Y * MathF.PI / 180f,
                   OrientationOffset.X * MathF.PI / 180f,
                   OrientationOffset.Z * MathF.PI / 180f);
    }

    // Get calibrated position, w/ offsets & filters
    public Vector3 GetFullCalibratedPosition(Quaternion calibrationRotation,
        Vector3 calibrationTranslation, Vector3? calibrationOrigin = null,
        JointPositionTrackingOption? filter = null)
    {
        // Construct the calibrated pose
        return Vector3.Transform(GetFilteredPosition(filter) - (
                   calibrationOrigin ?? Vector3.Zero), calibrationRotation) +
               calibrationTranslation + (calibrationOrigin ?? Vector3.Zero) +
               PositionOffset; // Unwrap, rotate, transform, wrap, offset
    }

    // Get calibrated orientation, w/ offsets & filters
    public Quaternion GetFullCalibratedOrientation(Quaternion calibrationRotation,
        RotationTrackingFilterOption? filter = null)
    {
        // Construct the calibrated orientation
        var rawOrientation = GetFilteredOrientation(filter);

        // Construct the calibrated orientation in eigen
        // Note: Apply calibration only in some cases
        if (OrientationTrackingOption != JointRotationTrackingOption.DisableJointRotation &&
            OrientationTrackingOption != JointRotationTrackingOption.FollowHmdRotation)
            rawOrientation = calibrationRotation * rawOrientation;

        // Return the calibrated orientation with offset
        return Quaternion.CreateFromYawPitchRoll(
            OrientationOffset.Y * MathF.PI / 180f,
            OrientationOffset.X * MathF.PI / 180f,
            OrientationOffset.Z * MathF.PI / 180f) * rawOrientation;
    }

    // Get filtered data
    // By default, the saved filter is selected,
    // and to select it, the filter number must be < 0
    // Additionally, this adds the offsets
    // Offset will be added after translation
    public Vector3 GetCalibratedVector(Vector3 positionVector)
    {
        // Calibrations are stored per device key, resolved from the managing GUID
        var positionCalibration = AppData.Settings.GetCalibration(PositionManagingDeviceGuid);
        var orientationCalibration = AppData.Settings.GetCalibration(OrientationManagingDeviceGuid);

        // Construct the calibrated pose
        return Vector3.Transform(
                   // Input, position
                   positionVector - (positionCalibration?.Origin ?? Vector3.Zero),
                   // Rotation
                   orientationCalibration?.Rotation ?? Quaternion.Identity) +
               // Translation
               (positionCalibration?.Translation ?? Vector3.Zero) +
               // Origin
               (positionCalibration?.Origin ?? Vector3.Zero) + PositionOffset;
    }

    // Get tracker base
    // This is for updating the server with
    // exclusive filtered data from AppTracker
    // By default, the saved filter is selected
    // Offsets are added inside called methods
    public TrackerBase GetTrackerBase(
        JointPositionTrackingOption? posFilter = null,
        RotationTrackingFilterOption? oriFilter = null)
    {
        // Calibrations are stored per device key, resolved from the managing GUID
        var positionCalibration = AppData.Settings.GetCalibration(PositionManagingDeviceGuid);
        var orientationCalibration = AppData.Settings.GetCalibration(OrientationManagingDeviceGuid);

        // Get the calibrated ori, checking if matrices are empty
        var fullOrientation = GetFullCalibratedOrientation(
            orientationCalibration?.Rotation ?? Quaternion.Identity, oriFilter);

        // Get the calibrated pos, checking if matrices are empty
        var fullPosition = GetFullCalibratedPosition(
            orientationCalibration?.Rotation ?? Quaternion.Identity,
            positionCalibration?.Translation ?? Vector3.Zero,
            positionCalibration?.Origin ?? Vector3.Zero, posFilter);

        // Construct the return type
        var trackerBase = new TrackerBase
        {
            ConnectionState = IsActive,
            TrackingState = TrackingState,
            Role = Role,
            Serial = Serial,
            Position = new Vector3 { X = fullPosition.X, Y = fullPosition.Y, Z = fullPosition.Z },
            Orientation = new Quaternion { W = fullOrientation.W, X = fullOrientation.X, Y = fullOrientation.Y, Z = fullOrientation.Z }
        };

        if (!OverridePhysics) return trackerBase;

        var fullVelocity = GetCalibratedVector(PoseVelocity);
        var fullAcceleration = GetCalibratedVector(PoseAcceleration);
        var fullAngularVelocity = GetCalibratedVector(PoseAngularVelocity);
        var fullAngularAcceleration = GetCalibratedVector(PoseAngularAcceleration);

        trackerBase.Velocity = new Vector3 { X = fullVelocity.X, Y = fullVelocity.Y, Z = fullVelocity.Z };
        trackerBase.Acceleration = new Vector3 { X = fullAcceleration.X, Y = fullAcceleration.Y, Z = fullAcceleration.Z };
        trackerBase.AngularVelocity = new Vector3 { X = fullAngularVelocity.X, Y = fullAngularVelocity.Y, Z = fullAngularVelocity.Z };
        trackerBase.AngularAcceleration = new Vector3 { X = fullAngularAcceleration.X, Y = fullAngularAcceleration.Y, Z = fullAngularAcceleration.Z };

        return trackerBase;
    }

    public void UpdateFilters()
    {
        // Update LowPass and Kalman filters
        _lowPassPosition = _lowPassFilter.Update(Position);
        _euroPosition = _euroFilter.Filter(Position);

        // Update the LERP (mix) filter
        _lerpPosition = Vector3.Lerp(_lastLerpPosition, Position, 0.31f);
        _lastLerpPosition = _lerpPosition; // Backup the position

        // Update the standard SLERP filter
        _slerpOrientation = Quaternion.Slerp(
            Quaternion.Normalize(_lastSlerpOrientation),
            Quaternion.Normalize(Orientation), 0.25f);
        _lastSlerpOrientation = _slerpOrientation; // Backup

        // Update the 'slower' SLERP filter
        _slerpSlowOrientation = Quaternion.Slerp(
            Quaternion.Normalize(_lastSlerpSlowOrientation),
            Quaternion.Normalize(Orientation), 0.15f);
        _lastSlerpSlowOrientation = _slerpSlowOrientation; // Backup
    }

    public TrackedJoint GetTrackedJoint()
    {
        return new TrackedJoint
        {
            Name = Serial,
            Role = TypeUtils.TrackerTypeJointDictionary[Role],
            Acceleration = PoseAcceleration,
            AngularAcceleration = PoseAngularAcceleration,
            AngularVelocity = PoseAngularVelocity,
            Orientation = Orientation,
            Position = Position,
            Velocity = PoseVelocity,
            TrackingState = IsActive ? TrackedJointState.StateTracked : TrackedJointState.StateNotTracked
        };
    }

    public void OnPropertyChanged(string propName = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
            PropertyChangedEvent?.Invoke(this, new PropertyChangedEventArgs(propName));
        });
    }

    // For bindings
    public float OrientationOffsetZ { get => OrientationOffset.Z; set => OrientationOffset.Z = value; }
    public float OrientationOffsetY { get => OrientationOffset.Y; set => OrientationOffset.Y = value; }
    public float OrientationOffsetX { get => OrientationOffset.X; set => OrientationOffset.X = value; }

    public float PositionOffsetX { get => PositionOffset.X; set => PositionOffset.X = value; }
    public float PositionOffsetY { get => PositionOffset.Y; set => PositionOffset.Y = value; }
    public float PositionOffsetZ { get => PositionOffset.Z; set => PositionOffset.Z = value; }
}

[JsonArray]
public class JsonDictionary<T, TU> : Dictionary<T, TU>
{
}
