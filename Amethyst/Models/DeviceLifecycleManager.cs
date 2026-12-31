
using System.Diagnostics.CodeAnalysis;
using Amethyst.Contract;
using Amethyst.Utils;

namespace Amethyst.Models;

/// <summary>
///     Device registration info as consumed by the lifecycle manager. Family, variant,
///     and contention data come from the provider's IDeviceVariantMetadata; the hardware
///     serial falls back to the device's own when no override is supplied.
/// </summary>
public sealed record LifecycleDeviceInfo
{
    public required string DeviceKey { get; init; }

    public required ITrackingDevice Device { get; init; }

    /// <summary> Device family id, e.g. "k2vr.kinect360" </summary>
    public string DeviceFamilyId { get; init; }

    /// <summary> Variant id within the family, e.g. "sdk", "nite" </summary>
    public string VariantId { get; init; }

    /// <summary> Explicit serial override; null => use <see cref="ITrackingDevice.HardwareSerial" /> </summary>
    public string HardwareSerialOverride { get; init; }

    /// <summary> Contention group, e.g. "usb.kinect360"; null => no contention checks </summary>
    public string ExclusiveHardwareFamily { get; init; }

    /// <summary>
    ///     Shell hook replacing the raw <see cref="ITrackingDevice.Initialize" /> call
    ///     (e.g. the TrackingDevice wrapper's TrackedJoints.CollectionChanged wiring).
    ///     Null => the raw device call.
    /// </summary>
    public Func<Task> InitializeOverride { get; init; }

    /// <summary>
    ///     Shell hook replacing the raw <see cref="ITrackingDevice.Shutdown" /> call
    ///     (e.g. the TrackingDevice wrapper's event unwiring + managed heap cleanup).
    ///     Null => the raw device call.
    /// </summary>
    public Func<Task> ShutdownOverride { get; init; }

    /// <summary> Physical (USB) serial: the explicit override, else the device's own </summary>
    public string HardwareSerial => HardwareSerialOverride ?? Device.HardwareSerial;
}

/// <summary>
///     The four kinds of consumers that can hold a device active.
///     A concrete device is active iff RefCount &gt; 0.
/// </summary>
public enum DeviceConsumerKind
{
    /// <summary> Any enabled AppTracker or enabled HandoffRule referencing the device </summary>
    TrackerBinding,

    /// <summary> Any active DeviceFusionRecord referencing the device as target or attached source </summary>
    DeviceFusion,

    /// <summary> The SkeletonView preview selection </summary>
    SkeletonPreview,

    /// <summary> The currently inspected device on the Devices page </summary>
    DevicesInspection
}

/// <summary> A blocked initialization: two variants claim the same exclusive hardware </summary>
/// <param name="TargetDeviceKey"> The device whose initialization was blocked </param>
/// <param name="ConflictingDeviceKey"> The already-initialized conflicting variant </param>
/// <param name="ExclusiveHardwareFamily"> The contention group both devices belong to </param>
public sealed record DeviceContentionInfo(
    string TargetDeviceKey,
    string ConflictingDeviceKey,
    string ExclusiveHardwareFamily);

/// <summary>
///     Scheduling surface of the lifecycle manager: initialization work runs off the
///     tracking loop, and shutdown debounces on a cancellable timer. Tests provide a
///     manual implementation; the app uses <see cref="TaskQueueLifecycleScheduler" />.
/// </summary>
public interface ILifecycleScheduler
{
    /// <summary> Queue an async device initialization </summary>
    void QueueInitialization(string deviceKey, Func<Task> initialization);

    /// <summary>
    ///     Schedule the shutdown debounce expiry; disposing the returned handle cancels it.
    /// </summary>
    IDisposable ScheduleShutdownDebounce(string deviceKey, TimeSpan delay, Action elapsed);
}

/// <summary>
///     Production scheduler: initializations run on the thread pool, shutdown debounces
///     on a cancellable system timer.
/// </summary>
public sealed class TaskQueueLifecycleScheduler : ILifecycleScheduler
{
    public void QueueInitialization(string deviceKey, Func<Task> initialization)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await initialization();
            }
            catch (Exception e)
            {
                Logger.Error($"Lifecycle initialization of \"{deviceKey}\" failed: {e.Message}");
            }
        });
    }

    public IDisposable ScheduleShutdownDebounce(string deviceKey, TimeSpan delay, Action elapsed)
    {
        var timer = new System.Threading.Timer(_ => elapsed(), null, delay, Timeout.InfiniteTimeSpan);
        return new TimerHandle(timer);
    }

    private sealed class TimerHandle(System.Threading.Timer timer) : IDisposable
    {
        public void Dispose() => timer.Dispose();
    }
}

/// <summary>
///     Reference-counted device lifecycle. A concrete ITrackingDevice is
///     active iff RefCount(deviceKey) &gt; 0, where active consumers are: enabled trackers /
///     handoff rules (TrackerBinding), active device fusions (DeviceFusion), the skeleton
///     preview selection (SkeletonPreview), and the Devices page inspection
///     (DevicesInspection). 0 -&gt; 1 immediately queues device.Initialize(); 1 -&gt; 0 starts
///     a 4-second debounce, after which the device is shut down. This prevents USB
///     power-cycling when the user merely switches tabs.
///     Bindings are SOFT: adding a consumer for a not-yet-discovered device is allowed;
///     the device initializes when its provider registers it, and JointSourceRef-style
///     lookups return null while the source is absent, without deleting anything.
/// </summary>
public sealed class DeviceLifecycleManager
{
    private readonly ILifecycleScheduler _scheduler;
    private readonly object _gate = new();

    // Registered devices: DeviceKey -> info
    private readonly Dictionary<string, LifecycleDeviceInfo> _devices = new(StringComparer.OrdinalIgnoreCase);

    // Active consumer tokens: DeviceKey -> consumer ids
    private readonly Dictionary<string, HashSet<string>> _consumers = new(StringComparer.OrdinalIgnoreCase);

    // Devices that are initialized (or whose initialization was queued)
    private readonly HashSet<string> _initializedDevices = new(StringComparer.OrdinalIgnoreCase);

    // Pending shutdown debounces: DeviceKey -> cancellation handle
    private readonly Dictionary<string, IDisposable> _pendingShutdowns = new(StringComparer.OrdinalIgnoreCase);

    public DeviceLifecycleManager(ILifecycleScheduler scheduler)
    {
        _scheduler = scheduler;
    }

    /// <summary> How long the last consumer's release waits before the device shuts down </summary>
    public TimeSpan ShutdownDebounce { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    ///     Raised when an initialization was blocked by an ExclusiveHardwareFamily
    ///     conflict. The UI offers "Switch variant", which calls <see cref="SwitchVariant" />.
    /// </summary>
    public event EventHandler<DeviceContentionInfo> ContentionDetected;

    /// <summary> Devices registered by their providers (connected or soft-pending) </summary>
    public IReadOnlyList<LifecycleDeviceInfo> RegisteredDevices
    {
        get
        {
            lock (_gate)
            {
                return _devices.Values.ToList();
            }
        }
    }

    /// <summary> Device keys that are currently initialized (or initializing) </summary>
    public IReadOnlyList<string> ActiveDeviceKeys
    {
        get
        {
            lock (_gate)
            {
                return _initializedDevices.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
    }

    /// <summary> Register a device (StaticOrManual instantiation or DynamicHub arrival) </summary>
    public void RegisterDevice(LifecycleDeviceInfo info)
    {
        DeviceContentionInfo contention = null;

        lock (_gate)
        {
            _devices[info.DeviceKey] = info;

            // Consumers may already be waiting for this device (soft bindings):
            // activating it now honors the 0 -> 1 transition that happened earlier
            if (_consumers.TryGetValue(info.DeviceKey, out var tokens) &&
                tokens.Count > 0 && !_initializedDevices.Contains(info.DeviceKey))
            {
                contention = BeginActivationLocked(info.DeviceKey);
            }
        }

        if (contention is not null)
            ContentionDetected?.Invoke(this, contention);
    }

    /// <summary>
    ///     Remove a device (DynamicHub departure / provider unload). A pending shutdown
    ///     debounce is cancelled; an initialized device is shut down best-effort. Consumer
    ///     bindings are NOT cleared: they are soft and re-activate when the provider
    ///     registers the device again; only <see cref="RemoveConsumer" /> releases them.
    /// </summary>
    public void UnregisterDevice(string deviceKey)
    {
        Func<Task> shutdown = null;

        lock (_gate)
        {
            if (!_devices.Remove(deviceKey, out var info)) return;

            if (_pendingShutdowns.Remove(deviceKey, out var cancellation))
                cancellation.Dispose();

            if (_initializedDevices.Remove(deviceKey))
                shutdown = info.ShutdownOverride ?? new Func<Task>(() => info.Device.Shutdown());
        }

        if (shutdown is not null)
            _ = RunDeviceActionAsync(deviceKey, shutdown);
    }

    /// <summary>
    ///     Soft binding resolution: the device for a key, or false when it is
    ///     disconnected or not yet discovered. Bindings are never deleted by resolution;
    ///     they reattach when the provider registers the device again.
    /// </summary>
    public bool TryResolveDevice(string deviceKey, [NotNullWhen(true)] out LifecycleDeviceInfo info)
    {
        lock (_gate)
        {
            return _devices.TryGetValue(deviceKey, out info);
        }
    }

    /// <summary> Number of active consumers holding the device active </summary>
    public int RefCount(string deviceKey)
    {
        lock (_gate)
        {
            return _consumers.TryGetValue(deviceKey, out var tokens) ? tokens.Count : 0;
        }
    }

    /// <summary> Whether the device is initialized (or its initialization was queued) </summary>
    public bool IsDeviceActive(string deviceKey)
    {
        lock (_gate)
        {
            return _initializedDevices.Contains(deviceKey);
        }
    }

    /// <summary>
    ///     Add an active consumer. The 0 -&gt; 1 transition immediately queues
    ///     <see cref="ITrackingDevice.Initialize" />, unless blocked by an
    ///     <see cref="ExclusiveHardwareFamily" /> contention (see ContentionDetected).
    /// </summary>
    public void AddConsumer(string deviceKey, DeviceConsumerKind kind, string consumerId)
    {
        DeviceContentionInfo contention = null;

        lock (_gate)
        {
            if (!_consumers.TryGetValue(deviceKey, out var tokens))
            {
                tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _consumers[deviceKey] = tokens;
            }

            var wasEmpty = tokens.Count == 0;
            tokens.Add(consumerId);

            if (wasEmpty)
                contention = BeginActivationLocked(deviceKey);
        }

        if (contention is not null)
            ContentionDetected?.Invoke(this, contention);
    }

    /// <summary>
    ///     Release a consumer. The 1 -&gt; 0 transition starts the shutdown debounce;
    ///     a consumer re-adding within the window cancels it.
    /// </summary>
    public void RemoveConsumer(string deviceKey, string consumerId)
    {
        lock (_gate)
        {
            if (!_consumers.TryGetValue(deviceKey, out var tokens)) return;

            tokens.Remove(consumerId);
            if (tokens.Count > 0) return;

            // Last consumer released: schedule the debounced shutdown
            _consumers.Remove(deviceKey);
            if (!_initializedDevices.Contains(deviceKey)) return;

            _pendingShutdowns[deviceKey] = _scheduler.ScheduleShutdownDebounce(
                deviceKey, ShutdownDebounce, () => ShutdownDevice(deviceKey));
        }
    }

    /// <summary>
    ///     The "Switch variant" action: shut the conflicting variant down and initialize
    ///     the target. Does nothing when the target has no consumers or is already active.
    /// </summary>
    public void SwitchVariant(string targetDeviceKey)
    {
        DeviceContentionInfo contention = null;

        lock (_gate)
        {
            if (!_devices.TryGetValue(targetDeviceKey, out var target)) return;
            if (_initializedDevices.Contains(targetDeviceKey)) return;

            // Only consumers can hold a device active: nothing to switch into
            if (!_consumers.TryGetValue(targetDeviceKey, out var tokens) || tokens.Count == 0) return;

            contention = FindContentionLocked(target);
            if (contention is null)
            {
                QueueInitializationLocked(target);
                return; // No conflict: just start the target
            }

            // Shut the conflicting variant down, then initialize the target
            if (!_devices.TryGetValue(contention.ConflictingDeviceKey, out var conflicting)) return;
            _initializedDevices.Remove(conflicting.DeviceKey);
            QueueVariantSwitchLocked(conflicting, target);
        }
    }

    /// <summary>
    ///     Scan the initialized devices for an ExclusiveHardwareFamily conflict with the
    ///     target: same family, different variant, and matching (or unknown) hardware serials.
    /// </summary>
    public DeviceContentionInfo FindContention(LifecycleDeviceInfo target)
    {
        lock (_gate)
        {
            return FindContentionLocked(target);
        }
    }

    private DeviceContentionInfo FindContentionLocked(LifecycleDeviceInfo target)
    {
        if (string.IsNullOrEmpty(target.ExclusiveHardwareFamily)) return null;

        foreach (var pair in _devices)
        {
            // The target itself is never its own conflict
            if (string.Equals(pair.Key, target.DeviceKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_initializedDevices.Contains(pair.Key)) continue;

            var other = pair.Value;
            if (other.ExclusiveHardwareFamily != target.ExclusiveHardwareFamily) continue;

            // Same family and same variant: not a conflict
            if (string.Equals(other.VariantId, target.VariantId, StringComparison.OrdinalIgnoreCase)) continue;

            // Same family, different variant: conflicting when the serials match
            // or when either serial is unknown (assume the same physical unit)
            var targetSerial = target.HardwareSerial;
            var otherSerial = other.HardwareSerial;
            if (string.IsNullOrEmpty(targetSerial) || string.IsNullOrEmpty(otherSerial) ||
                string.Equals(targetSerial, otherSerial, StringComparison.OrdinalIgnoreCase))
                return new DeviceContentionInfo(target.DeviceKey, other.DeviceKey, target.ExclusiveHardwareFamily);
        }

        return null;
    }

    /// <summary>
    ///     The 0 -&gt; 1 transition: cancel any pending shutdown, then queue the
    ///     initialization. Returns the contention info when the init was blocked.
    /// </summary>
    private DeviceContentionInfo BeginActivationLocked(string deviceKey)
    {
        // The device is wanted again: cancel the pending shutdown debounce
        if (_pendingShutdowns.Remove(deviceKey, out var cancellation))
            cancellation.Dispose();

        if (_initializedDevices.Contains(deviceKey)) return null;

        // Soft binding: no device yet (e.g. a DynamicHub arrival pending);
        // consumers are tracked and the init happens on registration
        if (!_devices.TryGetValue(deviceKey, out var info)) return null;

        var contention = FindContentionLocked(info);
        if (contention is not null) return contention; // Blocked; SwitchVariant re-tries

        QueueInitializationLocked(info);
        return null;
    }

    private void QueueInitializationLocked(LifecycleDeviceInfo info)
    {
        _initializedDevices.Add(info.DeviceKey);

        var device = info.Device;
        var initialize = info.InitializeOverride ?? new Func<Task>(() => device.Initialize());
        _scheduler.QueueInitialization(info.DeviceKey, async () =>
        {
            try
            {
                await initialize();
            }
            catch (Exception e)
            {
                Logger.Error($"Device \"{info.DeviceKey}\" failed to initialize: {e.Message}");
            }
        });
    }

    private void QueueVariantSwitchLocked(LifecycleDeviceInfo conflicting, LifecycleDeviceInfo target)
    {
        _initializedDevices.Add(target.DeviceKey);

        var conflictingShutdown =
            conflicting.ShutdownOverride ?? new Func<Task>(() => conflicting.Device.Shutdown());
        var targetInitialize =
            target.InitializeOverride ?? new Func<Task>(() => target.Device.Initialize());
        _scheduler.QueueInitialization(target.DeviceKey, async () =>
        {
            try
            {
                await conflictingShutdown();
                await targetInitialize();
            }
            catch (Exception e)
            {
                Logger.Error($"Variant switch to \"{target.DeviceKey}\" failed: {e.Message}");
            }
        });
    }

    /// <summary> Debounce expiry: shut the device down unless a consumer reattached meanwhile </summary>
    private void ShutdownDevice(string deviceKey)
    {
        Func<Task> shutdown = null;

        lock (_gate)
        {
            _pendingShutdowns.Remove(deviceKey);

            // A consumer re-attached during the debounce window: keep the device alive
            if (_consumers.TryGetValue(deviceKey, out var tokens) && tokens.Count > 0) return;

            _initializedDevices.Remove(deviceKey);
            if (!_devices.TryGetValue(deviceKey, out var info)) return;
            shutdown = info.ShutdownOverride ?? new Func<Task>(() => info.Device.Shutdown());
        }

        if (shutdown is not null)
            _ = RunDeviceActionAsync(deviceKey, shutdown);
    }

    private static async Task RunDeviceActionAsync(string deviceKey, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            Logger.Error($"Lifecycle action on \"{deviceKey}\" failed: {e.Message}");
        }
    }
}
