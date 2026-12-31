using System.Collections.ObjectModel;
using System.Diagnostics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary> One device row of the diagnostics drawer </summary>
public sealed class DeviceDiagnosticsRow
{
    public string DeviceKey { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string FpsText { get; init; } = string.Empty;
    public string JointsText { get; init; } = string.Empty;
    public bool IsFlipped { get; init; }

    /// <summary> Whether this device is the current skeleton preview source </summary>
    public bool IsPreviewSource { get; internal set; }
}

/// <summary> One tracker row of the diagnostics drawer </summary>
public sealed class TrackerDiagnosticsRow
{
    public string RoleName { get; init; } = string.Empty;
    public string Serial { get; init; } = string.Empty;
    public string StateText { get; init; } = string.Empty;
}

/// <summary> One handoff override row of the diagnostics drawer </summary>
public sealed class HandoffDiagnosticsRow
{
    public string TargetName { get; init; } = string.Empty;
    public string StateText { get; init; } = string.Empty;
    public string BlendText { get; init; } = string.Empty;
}

/// <summary>
///     Live, read-only diagnostics of the tracking pipeline, read from
///     <see cref="TrackingEngine.CurrentSnapshot" />: per-device rates,
///     per-tracker tracking states, and active handoff overrides. The view
///     refreshes this while the drawer is expanded; tests drive a stub
///     engine and call <see cref="Refresh" /> directly. The engine is
///     injectable so no app runtime is needed on the test side.
/// </summary>
public partial class DiagnosticsViewModel : ObservableObject
{
    private readonly TrackingEngine _engineOverride;

    // The last snapshot reference the UI saw. The frame age is measured
    // wall-clock UI-side: engine timestamps come from the engine's own
    // stopwatch, which is not comparable to the UI clock.
    private TrackingFrameSnapshot _lastSeenSnapshot;
    private readonly Stopwatch _snapshotAgeWatch = Stopwatch.StartNew();

    public DiagnosticsViewModel(TrackingEngine engine = null)
    {
        _engineOverride = engine;
    }

    private TrackingEngine Engine => _engineOverride ?? AppTrackingRuntime.App.Engine;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary> Auto-refresh while expanded; off freezes the last view </summary>
    [ObservableProperty]
    public partial bool AutoRefresh { get; set; } = true;

    public ObservableCollection<DeviceDiagnosticsRow> Devices { get; } = new();

    public ObservableCollection<TrackerDiagnosticsRow> Trackers { get; } = new();

    public ObservableCollection<HandoffDiagnosticsRow> Handoffs { get; } = new();

    public bool HasSnapshot => _lastSeenSnapshot is not null;

    public bool HasDevices => Devices.Count > 0;

    public bool HasTrackers => Trackers.Count > 0;

    public bool HasHandoffs => Handoffs.Count > 0;

    public string SnapshotAgeText { get; private set; } = "—";

    public string PipelineFpsText { get; private set; } = "—";

    /// <summary>
    ///     Re-read the current engine snapshot and rebuild all rows. Cheap
    ///     enough to run on a 500 ms UI timer; does nothing to the engine.
    /// </summary>
    [RelayCommand]
    public void Refresh()
    {
        var snapshot = Engine.CurrentSnapshot;

        // A new reference means a new frame: restart the age measurement
        if (!ReferenceEquals(snapshot, _lastSeenSnapshot))
        {
            _lastSeenSnapshot = snapshot;
            _snapshotAgeWatch.Restart();
        }

        SnapshotAgeText = snapshot is null
            ? "—"
            : $"{_snapshotAgeWatch.ElapsedMilliseconds:0} ms";

        PipelineFpsText = snapshot is { DeltaTimeSeconds: > 0 }
            ? $"{1f / snapshot.DeltaTimeSeconds:0.0} Hz"
            : "—";

        Devices.Clear();
        Trackers.Clear();
        Handoffs.Clear();

        if (snapshot is not null)
        {
            var previewKey = GeneralViewModel.GetPreviewDevice()?.DeviceKey;

            foreach (var device in snapshot.Devices)
            {
                var name = AppPlugins.TrackingDevicesByKeys.TryGetValue(device.DeviceKey, out var wrapper)
                    ? wrapper.Name
                    : device.DeviceKey;

                Devices.Add(new DeviceDiagnosticsRow
                {
                    DeviceKey = device.DeviceKey,
                    DisplayName = name,
                    FpsText = $"{device.EstimatedFps:0} Hz",
                    JointsText = device.JointCount.ToString(),
                    IsFlipped = device.IsFlipped,
                    IsPreviewSource = string.Equals(previewKey, device.DeviceKey, StringComparison.OrdinalIgnoreCase)
                });
            }

            foreach (var tracker in snapshot.Trackers)
            {
                Trackers.Add(new TrackerDiagnosticsRow
                {
                    RoleName = Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)tracker.Role}"),
                    Serial = tracker.Serial,
                    StateText = TrackingStateText(tracker.TrackingState)
                });
            }

            foreach (var handoff in snapshot.Handoffs)
            {
                var targetName = AppPlugins.TrackingDevicesByKeys.TryGetValue(handoff.TargetKey, out var wrapper)
                    ? wrapper.Name
                    : handoff.TargetKey;

                Handoffs.Add(new HandoffDiagnosticsRow
                {
                    TargetName = targetName,
                    StateText = HandoffStateText(handoff.State),
                    BlendText = handoff.BlendAlpha.ToString("P0")
                });
            }
        }

        OnPropertyChanged(nameof(SnapshotAgeText));
        OnPropertyChanged(nameof(PipelineFpsText));
        OnPropertyChanged(nameof(HasSnapshot));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasTrackers));
        OnPropertyChanged(nameof(HasHandoffs));
    }

    /// <summary>
    ///     Point the skeleton preview at the row's device. The skeleton draw
    ///     loop picks the new source up on its next tick.
    /// </summary>
    [RelayCommand]
    private void PreviewDevice(object parameter)
    {
        if (parameter is not DeviceDiagnosticsRow row) return;

        GeneralViewModel.SetPreviewDeviceKey(row.DeviceKey);
        Refresh();
    }

    private static string TrackingStateText(TrackedJointState state) => state switch
    {
        TrackedJointState.StateTracked => Interfacing.LocalizedJsonString("/Diagnostics/StateTracked"),
        TrackedJointState.StateInferred => Interfacing.LocalizedJsonString("/Diagnostics/StateInferred"),
        _ => Interfacing.LocalizedJsonString("/Diagnostics/StateNotTracked")
    };

    private static string HandoffStateText(HandoffState state) => state switch
    {
        HandoffState.Native => Interfacing.LocalizedJsonString("/Diagnostics/StateNative"),
        HandoffState.ActiveHandoff => Interfacing.LocalizedJsonString("/Diagnostics/StateActiveHandoff"),
        _ => Interfacing.LocalizedJsonString("/Diagnostics/StateRecovering")
    };
}
