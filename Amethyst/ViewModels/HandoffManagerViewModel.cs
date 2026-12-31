
using System.Collections.ObjectModel;
using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary>
///     One external (SteamVR) device exposed by the endpoint for pose
///     interception: its identity, tracking system tag, live handoff state,
///     and the rule bound to it (if any).
/// </summary>
public sealed partial class HandoffDeviceItem : ObservableObject
{
    public required InterceptableDeviceInfo Info { get; init; }

    public string TargetKey => Info.TargetKey;

    public string DisplayName =>
        string.IsNullOrEmpty(Info.DisplayName) ? Info.Serial : Info.DisplayName;

    /// <summary> e.g. holographic / WMR, oculus, lighthouse </summary>
    public string TrackingSystemTag => Info.TrackingSystemName;

    /// <summary> The rule bound to this target key, if any </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHandoffActive))]
    public partial HandoffRuleItem Rule { get; set; }

    /// <summary> Localized live handoff state; empty before the first frame </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHandoffState))]
    public partial string HandoffStateText { get; set; } = string.Empty;

    /// <summary> Current override blend (0 = native passthrough) </summary>
    [ObservableProperty]
    public partial double BlendAlpha { get; set; }

    /// <summary> A live handoff state arrived for this device </summary>
    public bool ShowHandoffState => !string.IsNullOrEmpty(HandoffStateText);

    /// <summary> A handoff rule is active for this device </summary>
    public bool IsHandoffActive => Rule is { IsEnabled: true };

    internal void NotifyRuleStateChanged() => OnPropertyChanged(nameof(IsHandoffActive));
}

/// <summary>
///     UI wrapper of one persisted <see cref="HandoffRule" />: the enable
///     toggle, the override channel checkboxes, the auxiliary source, and
///     the timing sliders. Edits write through to the settings object and
///     are persisted + re-applied by the owning manager view model.
/// </summary>
public sealed partial class HandoffRuleItem : ObservableObject
{
    public required HandoffRule Rule { get; init; }

    public required HandoffManagerViewModel Owner { get; init; }

    public string TargetKey => Rule.TargetKey;

    /// <summary> The external device this rule targets, when discovered </summary>
    public string TargetDisplayName => Owner.DeviceDisplayNameFor(Rule.TargetKey);

    /// <summary> The target device's tracking system tag, when discovered </summary>
    public string TargetSystemTag => Owner.DeviceSystemTagFor(Rule.TargetKey);

    public bool IsBoundToExternalDevice => Owner.HasDeviceFor(Rule.TargetKey);

    // ------------------------------------------------------------------
    // Enable toggle
    // ------------------------------------------------------------------

    public bool IsEnabled
    {
        get => Rule.Enabled;
        set
        {
            if (Rule.Enabled == value) return;
            Rule.Enabled = value;
            OnPropertyChanged();
            Owner.OnRuleToggled(this);
        }
    }

    // ------------------------------------------------------------------
    // Override channels
    // ------------------------------------------------------------------

    public bool OverridePosition
    {
        get => Rule.OverrideChannels.HasFlag(PoseOverrideChannels.Position);
        set => SetChannel(PoseOverrideChannels.Position, value);
    }

    public bool OverrideOrientation
    {
        get => Rule.OverrideChannels.HasFlag(PoseOverrideChannels.Orientation);
        set => SetChannel(PoseOverrideChannels.Orientation, value);
    }

    public bool OverrideVelocity
    {
        get => Rule.OverrideChannels.HasFlag(PoseOverrideChannels.Velocity);
        set => SetChannel(PoseOverrideChannels.Velocity, value);
    }

    public bool OverrideValidity
    {
        get => Rule.OverrideChannels.HasFlag(PoseOverrideChannels.Validity);
        set => SetChannel(PoseOverrideChannels.Validity, value);
    }

    private void SetChannel(PoseOverrideChannels channel, bool enabled)
    {
        var channels = Rule.OverrideChannels;
        var updated = enabled ? channels | channel : channels & ~channel;
        if (updated == channels) return;

        Rule.OverrideChannels = updated;
        OnPropertyChanged(nameof(OverridePosition));
        OnPropertyChanged(nameof(OverrideOrientation));
        OnPropertyChanged(nameof(OverrideVelocity));
        OnPropertyChanged(nameof(OverrideValidity));
        Owner.OnRuleEdited(this);
    }

    /// <summary> Assign or clear the auxiliary joint source feeding this handoff rule </summary>
    public void SetAuxiliarySource(JointSourceRef source)
    {
        Rule.AuxiliarySource = source;
        OnPropertyChanged(nameof(AuxiliarySourceText));
        Owner.OnRuleEdited(this);
    }

    // ------------------------------------------------------------------
    // Timing (two-way, bound to the sliders)
    // ------------------------------------------------------------------

    public double CrossfadeIn
    {
        get => Rule.Timing.CrossfadeInSeconds;
        set => SetTiming(value, seconds => Rule.Timing.CrossfadeInSeconds = seconds);
    }

    public double CrossfadeOut
    {
        get => Rule.Timing.CrossfadeOutSeconds;
        set => SetTiming(value, seconds => Rule.Timing.CrossfadeOutSeconds = seconds);
    }

    public double RecoveryHold
    {
        get => Rule.Timing.RecoveryHoldSeconds;
        set => SetTiming(value, seconds => Rule.Timing.RecoveryHoldSeconds = seconds);
    }

    public double OpticalLossGrace
    {
        get => Rule.Timing.OpticalLossGraceSeconds;
        set => SetTiming(value, seconds => Rule.Timing.OpticalLossGraceSeconds = seconds);
    }

    public double HandOffsetEmaTau
    {
        get => Rule.Timing.HandOffsetEmaTauSeconds;
        set => SetTiming(value, seconds => Rule.Timing.HandOffsetEmaTauSeconds = seconds);
    }

    private void SetTiming(double value, Action<float> assign)
    {
        var clamped = (float)Math.Clamp(value, 0f, 10f);
        if (Math.Abs(clamped - value) < 0.0001 && clamped < 0f) clamped = 0f;
        assign(clamped);
        Owner.OnRuleEdited(this);
    }

    // ------------------------------------------------------------------
    // Auxiliary source
    // ------------------------------------------------------------------

    public bool HasAuxiliarySource => Rule.AuxiliarySource is not null;

    public string AuxiliarySourceText
    {
        get
        {
            var source = Rule.AuxiliarySource;
            if (source is null)
                return Translator.Get.String("/HandoffManager/Rules/NoAuxiliarySource");

            var deviceName = AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey)?.DisplayName
                             ?? source.DeviceKey;
            return Translator.Get.String("/HandoffManager/Rules/AuxiliarySourceFormat")
                .Format(deviceName, source.JointName);
        }
    }
}

/// <summary>
///     View model of the Tracking Handoff Manager: the driver gate (the
///     00Amethyst hooked driver availability), the list of interceptable
///     external devices with their live handoff state, the persisted handoff
///     rules with per-rule controls, and the one-click WMR / controller
///     quick-bind. State binds to the runtime managers (the endpoint's
///     IPoseInterceptSink facet and the engine's handoff diagnostics); no
///     fusion or handoff math is duplicated here.
/// </summary>
public sealed partial class HandoffManagerViewModel : ObservableObject
{
    /// <summary> Target keys of the WMR / controller quick-bind pair </summary>
    private const string LeftControllerTargetKey = "openvr::role::LeftController";
    private const string RightControllerTargetKey = "openvr::role::RightController";

    /// <summary> Lifecycle consumer prefix of handoff rules </summary>
    private const string HandoffConsumerPrefix = "handoff:";

    public HandoffManagerViewModel()
    {
        Devices = new ObservableCollection<HandoffDeviceItem>();
        Rules = new ObservableCollection<HandoffRuleItem>();

        // The designer shows static sample rows instead (Amethyst.DesignTime);
        // Refresh would touch the live runtime engine, which the previewer
        // must never initialize
        if (!Avalonia.Controls.Design.IsDesignMode) Refresh();
    }

    /// <summary> The external devices the endpoint currently exposes </summary>
    public ObservableCollection<HandoffDeviceItem> Devices { get; }

    /// <summary> The persisted handoff rules, wrapped for the UI </summary>
    public ObservableCollection<HandoffRuleItem> Rules { get; }

    /// <summary> The endpoint's pose interception facet; null when unsupported </summary>
    public IPoseInterceptSink Sink => AppPlugins.CurrentServiceEndpoint.PoseInterceptSink;

    /// <summary> The endpoint can hook external devices at all </summary>
    public bool IsSinkAvailable => Sink is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsDriverGateVisible), nameof(ShowContent), nameof(CanQuickBindWmr))]
    public partial bool IsInterceptAvailable { get; set; }

    /// <summary>
    ///     The driver gate: the endpoint supports interception, but the
    ///     hookless Amethyst driver is active instead of 00Amethyst.
    /// </summary>
    public bool IsDriverGateVisible => IsSinkAvailable && !IsInterceptAvailable;

    /// <summary> The manager content, once the hooked driver is available </summary>
    public bool ShowContent => IsSinkAvailable && IsInterceptAvailable;

    /// <summary>
    ///     The 1-click quick-bind needs both controller roles discoverable
    ///     and a tracking device feeding the hand joints.
    /// </summary>
    public bool CanQuickBindWmr => ShowContent &&
                                    Devices.Any(device => device.Info.Class == InterceptDeviceClass.LeftController) &&
                                    Devices.Any(device => device.Info.Class == InterceptDeviceClass.RightController) &&
                                    HandJointSource(TrackedJointType.JointHandLeft) is not null &&
                                    HandJointSource(TrackedJointType.JointHandRight) is not null;

    public string QuickBindHint => Translator.Get.String("/HandoffManager/Devices/QuickBindHint");

    public bool HasRules => Rules.Count > 0;

    public bool HasDevices => Devices.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasSelection), nameof(SelectedRule), nameof(HasSelectedRule),
        nameof(SelectedDeviceTitle), nameof(SelectedDeviceSubtitle))]
    public partial HandoffDeviceItem SelectedDevice { get; set; }

    public bool HasSelection => SelectedDevice is not null;

    public HandoffRuleItem SelectedRule => SelectedDevice?.Rule;

    public bool HasSelectedRule => SelectedRule is not null;

    public string SelectedDeviceTitle =>
        SelectedDevice?.DisplayName ?? Translator.Get.String("/HandoffManager/Title");

    public string SelectedDeviceSubtitle
    {
        get
        {
            if (SelectedDevice is null) return string.Empty;
            return SelectedDevice.ShowHandoffState
                ? $"{SelectedDevice.TrackingSystemTag} · {SelectedDevice.HandoffStateText} ({SelectedDevice.BlendAlpha:P0})"
                : SelectedDevice.TrackingSystemTag;
        }
    }

    // ------------------------------------------------------------------
    // Refresh
    // ------------------------------------------------------------------

    /// <summary>
    ///     Re-read the endpoint state, the interceptable devices, the
    ///     persisted rules, and the live handoff diagnostics. Hosts call
    ///     this on page load; live per-frame status arrives with the
    ///     OpenVR intercept wiring (Phase 3).
    /// </summary>
    [RelayCommand]
    public void Refresh()
    {
        var previousTargetKey = SelectedDevice?.TargetKey;
        IsInterceptAvailable = Sink?.IsInterceptAvailable ?? false;

        RebuildDevices();
        RebuildRules();
        RefreshDiagnostics();

        SelectedDevice = Devices.FirstOrDefault(d =>
                             string.Equals(d.TargetKey, previousTargetKey, StringComparison.OrdinalIgnoreCase))
                         ?? Devices.FirstOrDefault();

        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(CanQuickBindWmr));
        OnPropertyChanged(nameof(SelectedRule));
        OnPropertyChanged(nameof(HasSelectedRule));
        OnPropertyChanged(nameof(SelectedDeviceTitle));
        OnPropertyChanged(nameof(SelectedDeviceSubtitle));
    }

    private void RebuildDevices()
    {
        Devices.Clear();

        var sink = Sink;
        if (sink is null || !sink.IsInterceptAvailable) return;

        foreach (var info in sink.GetInterceptableDevices())
            Devices.Add(new HandoffDeviceItem { Info = info });
    }

    private void RebuildRules()
    {
        Rules.Clear();

        foreach (var rule in AppData.Settings.HandoffRules)
            Rules.Add(new HandoffRuleItem { Rule = rule, Owner = this });

        // Link the rules and the device rows both ways
        foreach (var device in Devices)
            device.Rule = Rules.FirstOrDefault(rule =>
                string.Equals(rule.TargetKey, device.TargetKey, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> Merge the engine's live handoff state into the device rows </summary>
    private void RefreshDiagnostics()
    {
        var diagnostics = AppTrackingRuntime.App.Engine.Handoffs.GetDiagnostics()
            .Where(diagnostic => diagnostic.State is not HandoffState.Native)
            .ToDictionary(
                diagnostic => diagnostic.TargetKey,
                diagnostic => diagnostic,
                StringComparer.OrdinalIgnoreCase);

        foreach (var device in Devices)
        {
            if (!diagnostics.TryGetValue(device.TargetKey, out var diagnostic))
            {
                device.HandoffStateText = string.Empty;
                device.BlendAlpha = 0;
                continue;
            }

            device.HandoffStateText = Translator.Get.String(
                $"/HandoffManager/States/{diagnostic.State}");
            device.BlendAlpha = diagnostic.BlendAlpha;
        }
    }

    // ------------------------------------------------------------------
    // The WMR / controller quick-bind
    // ------------------------------------------------------------------

    /// <summary>
    ///     Create / enable the controller handoff pair: the left and right
    ///     controllers override from the tracking hands (position, velocity,
    ///     and validity channels), with default timing.
    /// </summary>
    [RelayCommand]
    public void EnableWmrHandoff()
    {
        if (!CanQuickBindWmr) return;

        var leftHand = HandJointSource(TrackedJointType.JointHandLeft);
        var rightHand = HandJointSource(TrackedJointType.JointHandRight);
        var leftTargetKey = Devices.FirstOrDefault(d => d.Info.Class == InterceptDeviceClass.LeftController)?.TargetKey
                            ?? LeftControllerTargetKey;
        var rightTargetKey = Devices.FirstOrDefault(d => d.Info.Class == InterceptDeviceClass.RightController)?.TargetKey
                             ?? RightControllerTargetKey;

        foreach (var (targetKey, jointRole, handSource) in new[]
                 {
                     (leftTargetKey, TrackedJointType.JointHandLeft, leftHand),
                     (rightTargetKey, TrackedJointType.JointHandRight, rightHand)
                 })
        {
            // Replace any existing rule for this target key
            RemoveRule(targetKey);

            var rule = new HandoffRule
            {
                TargetKey = targetKey,
                Enabled = true,
                OverrideChannels = PoseOverrideChannels.Position |
                                   PoseOverrideChannels.Velocity |
                                   PoseOverrideChannels.Validity,
                AuxiliarySource = new JointSourceRef
                {
                    PluginId = handSource!.Guid,
                    Serial = handSource.Serial,
                    JointRole = jointRole
                },
                Timing = new TrackingHandoffConfig()
            };

            AppData.Settings.HandoffRules.Add(rule);

            // Hold the hand source active and enable interception right away
            HoldLifecycleConsumer(rule, rule.AuxiliarySource!);
            _ = ApplyInterceptStateAsync(rule, true);
        }

        SaveAndRefresh();
    }

    /// <summary> Create a handoff rule for the currently selected device </summary>
    [RelayCommand]
    public void AddRuleForSelectedDevice()
    {
        if (SelectedDevice is null || SelectedDevice.Rule is not null) return;

        var defaultJoint = SelectedDevice.Info.Class switch
        {
            InterceptDeviceClass.LeftController => TrackedJointType.JointHandLeft,
            InterceptDeviceClass.RightController => TrackedJointType.JointHandRight,
            InterceptDeviceClass.Hmd => TrackedJointType.JointHead,
            _ => TrackedJointType.JointSpineWaist
        };

        var sourceDevice = HandJointSource(defaultJoint);
        var rule = new HandoffRule
        {
            TargetKey = SelectedDevice.TargetKey,
            Enabled = true,
            OverrideChannels = PoseOverrideChannels.Position |
                               PoseOverrideChannels.Velocity |
                               PoseOverrideChannels.Validity,
            AuxiliarySource = sourceDevice is not null
                ? new JointSourceRef
                {
                    PluginId = sourceDevice.Guid,
                    Serial = sourceDevice.Serial,
                    JointRole = defaultJoint
                }
                : null,
            Timing = new TrackingHandoffConfig()
        };

        AppData.Settings.HandoffRules.Add(rule);
        if (rule.AuxiliarySource is not null)
            HoldLifecycleConsumer(rule, rule.AuxiliarySource);
        _ = ApplyInterceptStateAsync(rule, true);

        SaveAndRefresh();
    }

    /// <summary> Remove the handoff rule for the currently selected device </summary>
    [RelayCommand]
    public void RemoveRuleForSelectedDevice()
    {
        if (SelectedDevice is null) return;
        RemoveRule(SelectedDevice.TargetKey);
        SaveAndRefresh();
    }

    /// <summary> Remove a rule (and its runtime hooks) by target key </summary>
    private void RemoveRule(string targetKey)
    {
        var existing = AppData.Settings.HandoffRules
            .Where(rule => string.Equals(rule.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var rule in existing)
        {
            ReleaseLifecycleConsumer(rule);
            if (rule.Enabled) _ = ApplyInterceptStateAsync(rule, false);
            AppData.Settings.HandoffRules.Remove(rule);
        }
    }

    // ------------------------------------------------------------------
    // Rule edits (from HandoffRuleItem)
    // ------------------------------------------------------------------

    /// <summary>
    ///     A rule's enable state changed: persist it, hold or release the
    ///     auxiliary source device in the lifecycle manager, and update the
    ///     sink's interception state for the target device.
    /// </summary>
    internal void OnRuleToggled(HandoffRuleItem item)
    {
        AppData.Settings.SaveSettings();

        if (item.Rule.AuxiliarySource is { } source)
        {
            if (item.Rule.Enabled) HoldLifecycleConsumer(item.Rule, source);
            else ReleaseLifecycleConsumer(item.Rule);
        }

        // Fire-and-forget from the UI toggle; tests call
        // ApplyInterceptStateAsync directly and await it
        _ = ApplyInterceptStateAsync(item.Rule, item.Rule.Enabled);

        foreach (var device in Devices.Where(d =>
                     string.Equals(d.TargetKey, item.TargetKey, StringComparison.OrdinalIgnoreCase)))
            device.NotifyRuleStateChanged();

        OnPropertyChanged(nameof(CanQuickBindWmr));
    }

    /// <summary> A rule's channels / timing changed: persist them </summary>
    internal void OnRuleEdited(HandoffRuleItem item)
    {
        AppData.Settings.SaveSettings();
    }

    /// <summary>
    ///     Push a rule's enable state to the endpoint: resolve the target
    ///     key's runtime device id and switch interception on or off.
    /// </summary>
    public async Task ApplyInterceptStateAsync(HandoffRule rule, bool enabled)
    {
        var sink = Sink;
        if (sink is null || !sink.IsInterceptAvailable) return;
        if (!sink.TryResolveRuntimeDeviceId(rule.TargetKey, out var runtimeDeviceId)) return;

        try
        {
            var applied = await sink.SetInterceptEnabledAsync(runtimeDeviceId, enabled);
            if (!applied)
                Logger.Warn($"The endpoint refused to {(enabled ? "enable" : "disable")} " +
                            $"interception for {rule.TargetKey}!");
        }
        catch (Exception e)
        {
            Logger.Error(e);
        }
    }

    // ------------------------------------------------------------------
    // The driver gate action
    // ------------------------------------------------------------------

    /// <summary>
    ///     The 1-click driver gate action: copies/registers the unified
    ///     00Amethyst driver via the intercept sink and requests a service
    ///     restart so the endpoint reloads with hooks active.
    /// </summary>
    [RelayCommand]
    public void EnableHookedDriver()
    {
        _ = EnableHookedDriverAsync();
    }

    private async Task EnableHookedDriverAsync()
    {
        Logger.Info("Requesting the hooked 00Amethyst driver + a service restart...");

        try
        {
            var registered = Sink is not null && await Sink.RegisterInterceptDriverAsync();
            if (!registered)
            {
                AppPlugins.CurrentServiceEndpoint.Service
                    .RequestServiceRestart("Enable the hooked 00Amethyst driver");
            }
        }
        catch (Exception e)
        {
            Logger.Error(e);
        }

        Refresh();
    }

    // ------------------------------------------------------------------
    // Device lookups (for HandoffRuleItem)
    // ------------------------------------------------------------------

    internal string DeviceDisplayNameFor(string targetKey)
    {
        var device = Devices.FirstOrDefault(candidate =>
            string.Equals(candidate.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));
        return device?.DisplayName ?? targetKey;
    }

    internal string DeviceSystemTagFor(string targetKey)
    {
        var device = Devices.FirstOrDefault(candidate =>
            string.Equals(candidate.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));
        return device?.TrackingSystemTag ?? string.Empty;
    }

    internal bool HasDeviceFor(string targetKey) =>
        Devices.Any(candidate => string.Equals(
            candidate.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    ///     The active device feeding a hand joint: the first active device
    ///     that provides the joint.
    /// </summary>
    private static TrackingDevice HandJointSource(TrackedJointType jointRole)
    {
        return AppPlugins.ActiveDevices()
            .FirstOrDefault(wrapper => wrapper.TrackedJoints.Any(joint => joint.Role == jointRole));
    }

    // The lifecycle consumers this manager currently holds: rule target key
    // -> the auxiliary source device key the consumer was added under (the
    // rule's source may have changed since)
    private readonly Dictionary<string, string> _heldConsumers =
        new(StringComparer.OrdinalIgnoreCase);

    private void HoldLifecycleConsumer(HandoffRule rule, JointSourceRef source)
    {
        if (AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey) is not { } wrapper) return;

        var consumerId = HandoffConsumerPrefix + rule.TargetKey;
        AppTrackingRuntime.App.Lifecycle.AddConsumer(
            wrapper.DeviceKey, DeviceConsumerKind.TrackerBinding, consumerId);

        _heldConsumers[rule.TargetKey] = wrapper.DeviceKey;
    }

    private void ReleaseLifecycleConsumer(HandoffRule rule)
    {
        if (!_heldConsumers.Remove(rule.TargetKey, out var deviceKey)) return;

        AppTrackingRuntime.App.Lifecycle.RemoveConsumer(
            deviceKey, HandoffConsumerPrefix + rule.TargetKey);
    }

    private void SaveAndRefresh()
    {
        AppData.Settings.SaveSettings();
        Refresh();
    }
}
