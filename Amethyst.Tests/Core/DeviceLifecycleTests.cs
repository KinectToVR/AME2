using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Xunit;

namespace Amethyst.Tests.Core;

// Task 1.4 gate: the reference-counted device lifecycle and calibration
// inheritance, fully driven by a manual scheduler and fake devices - no
// real timers, no USB hardware, no Avalonia dispatcher (nothing here
// constructs an AppTracker).
public class DeviceLifecycleTests
{
    private sealed class FakeTrackingDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; set; }
        public bool IsSkeletonTracked { get; set; }
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => true;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => new();
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");

        public string Serial => "fake";
        public string HardwareSerial { get; init; }

        public int InitializeCalls { get; private set; }
        public int ShutdownCalls { get; private set; }

        public Task OnLoad() => Task.CompletedTask;

        public Task Initialize()
        {
            InitializeCalls++;
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Shutdown()
        {
            ShutdownCalls++;
            IsInitialized = false;
            return Task.CompletedTask;
        }

        public void Update()
        {
        }

        public void SignalJoint(int jointId)
        {
        }
    }

    /// <summary>
    ///     Test scheduler: queued initializations and scheduled debounces are
    ///     recorded and run only when the test says so; disposal cancels debounces.
    /// </summary>
    private sealed class ManualLifecycleScheduler : ILifecycleScheduler
    {
        public List<(string DeviceKey, Func<Task> Run)> QueuedInitializations { get; } = new();

        public List<(string DeviceKey, TimeSpan Delay, Action Elapsed)> ScheduledDebounces { get; } = new();

        public void QueueInitialization(string deviceKey, Func<Task> initialization)
            => QueuedInitializations.Add((deviceKey, initialization));

        public IDisposable ScheduleShutdownDebounce(string deviceKey, TimeSpan delay, Action elapsed)
        {
            var entry = (deviceKey, delay, elapsed);
            ScheduledDebounces.Add(entry);
            return new CancellationHandle(() => ScheduledDebounces.Remove(entry));
        }

        public void RunInitializations()
        {
            var pending = QueuedInitializations.ToList();
            QueuedInitializations.Clear();
            foreach (var (_, run) in pending)
                run().GetAwaiter().GetResult();
        }

        public void FireDebounce(string deviceKey)
        {
            var index = ScheduledDebounces.FindIndex(entry => entry.DeviceKey == deviceKey);
            Assert.True(index >= 0, $"No shutdown debounce scheduled for \"{deviceKey}\"");

            var (_, _, elapsed) = ScheduledDebounces[index];
            ScheduledDebounces.RemoveAt(index);
            elapsed();
        }

        private sealed class CancellationHandle(Action cancel) : IDisposable
        {
            public void Dispose() => cancel();
        }
    }

    private static LifecycleDeviceInfo Info(
        string deviceKey, FakeTrackingDevice device,
        string family = null, string variant = null,
        string exclusiveFamily = null, string serial = null) => new()
    {
        DeviceKey = deviceKey,
        Device = device,
        DeviceFamilyId = family,
        VariantId = variant,
        ExclusiveHardwareFamily = exclusiveFamily,
        HardwareSerialOverride = serial
    };

    [Fact]
    public void FirstConsumerInitializesDevice_LastReleaseDebouncesShutdown()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var device = new FakeTrackingDevice();

        manager.RegisterDevice(Info("plugin::unit", device));
        Assert.Equal(0, device.InitializeCalls);

        // 0 -> 1: the initialization is queued, not run yet
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        Assert.Equal(0, device.InitializeCalls);
        Assert.Single(scheduler.QueuedInitializations, entry => entry.DeviceKey == "plugin::unit");

        scheduler.RunInitializations();
        Assert.Equal(1, device.InitializeCalls);
        Assert.Equal(1, manager.RefCount("plugin::unit"));
        Assert.True(manager.IsDeviceActive("plugin::unit"));

        // 1 -> 0: the device stays up during the debounce window
        manager.RemoveConsumer("plugin::unit", "tracker:waist");
        Assert.Equal(0, manager.RefCount("plugin::unit"));
        Assert.True(manager.IsDeviceActive("plugin::unit"));
        Assert.Equal(0, device.ShutdownCalls);
        Assert.Single(scheduler.ScheduledDebounces, entry => entry.DeviceKey == "plugin::unit");

        // Debounce expiry: the device powers down
        scheduler.FireDebounce("plugin::unit");
        Assert.Equal(1, device.ShutdownCalls);
        Assert.False(manager.IsDeviceActive("plugin::unit"));
    }

    [Fact]
    public void ConsumerReattachWithinDebounceCancelsShutdown()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var device = new FakeTrackingDevice();

        manager.RegisterDevice(Info("plugin::unit", device));
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        Assert.Equal(1, device.InitializeCalls);

        // Last consumer released: the debounce window starts
        manager.RemoveConsumer("plugin::unit", "tracker:waist");
        Assert.Single(scheduler.ScheduledDebounces, entry => entry.DeviceKey == "plugin::unit");

        // The user switches to the Devices page within the window: no shutdown
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.DevicesInspection, "devices-page");
        Assert.Empty(scheduler.ScheduledDebounces);
        Assert.Empty(scheduler.QueuedInitializations); // never re-initializes: it never went down
        Assert.True(manager.IsDeviceActive("plugin::unit"));
        Assert.Equal(0, device.ShutdownCalls);

        // The inspection closes: the debounce restarts, then fires
        manager.RemoveConsumer("plugin::unit", "devices-page");
        Assert.Single(scheduler.ScheduledDebounces, entry => entry.DeviceKey == "plugin::unit");
        scheduler.FireDebounce("plugin::unit");
        Assert.Equal(1, device.ShutdownCalls);
    }

    [Fact]
    public void DeviceStaysActiveUntilAllConsumersRelease()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var device = new FakeTrackingDevice();

        manager.RegisterDevice(Info("plugin::unit", device));
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.SkeletonPreview, "skeleton-view");
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.DevicesInspection, "devices-page");
        scheduler.RunInitializations();
        Assert.Equal(1, device.InitializeCalls);
        Assert.Equal(3, manager.RefCount("plugin::unit"));

        // Partial releases never schedule a shutdown
        manager.RemoveConsumer("plugin::unit", "tracker:waist");
        Assert.Equal(2, manager.RefCount("plugin::unit"));
        Assert.Empty(scheduler.ScheduledDebounces);

        manager.RemoveConsumer("plugin::unit", "devices-page");
        Assert.Equal(1, manager.RefCount("plugin::unit"));
        Assert.Empty(scheduler.ScheduledDebounces);
        Assert.Equal(0, device.ShutdownCalls);

        // The last one releases: only now the debounce starts
        manager.RemoveConsumer("plugin::unit", "skeleton-view");
        Assert.Single(scheduler.ScheduledDebounces, entry => entry.DeviceKey == "plugin::unit");
        scheduler.FireDebounce("plugin::unit");
        Assert.Equal(1, device.ShutdownCalls);
    }

    [Fact]
    public void SoftBinding_InitializesWhenDeviceRegistersLater()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var device = new FakeTrackingDevice();

        // A consumer binds a device that is not connected / discovered yet
        manager.AddConsumer("plugin::late", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        Assert.Empty(scheduler.QueuedInitializations);
        Assert.Equal(1, manager.RefCount("plugin::late"));

        // The provider registers it: the pending 0 -> 1 transition fires
        manager.RegisterDevice(Info("plugin::late", device));
        Assert.Single(scheduler.QueuedInitializations, entry => entry.DeviceKey == "plugin::late");
        scheduler.RunInitializations();
        Assert.Equal(1, device.InitializeCalls);
        Assert.True(manager.IsDeviceActive("plugin::late"));

        // Soft resolution: present when registered, absent without deletion
        Assert.True(manager.TryResolveDevice("plugin::late", out var info));
        Assert.Same(device, info!.Device);
        Assert.False(manager.TryResolveDevice("plugin::absent", out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void SoftBinding_SurvivesDeviceDepartureAndReturn()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var device = new FakeTrackingDevice();

        manager.RegisterDevice(Info("plugin::unit", device));
        manager.AddConsumer("plugin::unit", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        Assert.Equal(1, device.InitializeCalls);

        // The device departs: it shuts down, but the binding stays soft
        manager.UnregisterDevice("plugin::unit");
        Assert.Equal(1, device.ShutdownCalls);
        Assert.False(manager.IsDeviceActive("plugin::unit"));
        Assert.Equal(1, manager.RefCount("plugin::unit")); // the tracker binding survives

        // It returns: the soft consumer re-activates it
        manager.RegisterDevice(Info("plugin::unit", device));
        Assert.Single(scheduler.QueuedInitializations, entry => entry.DeviceKey == "plugin::unit");
        scheduler.RunInitializations();
        Assert.Equal(2, device.InitializeCalls);
        Assert.True(manager.IsDeviceActive("plugin::unit"));

        // The consumer releases normally afterwards
        manager.RemoveConsumer("plugin::unit", "tracker:waist");
        Assert.Single(scheduler.ScheduledDebounces, entry => entry.DeviceKey == "plugin::unit");
        scheduler.FireDebounce("plugin::unit");
        Assert.Equal(2, device.ShutdownCalls);
    }

    [Fact]
    public void Contention_BlocksInitialization_WhenSameSerialDifferentVariant()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var sdk = new FakeTrackingDevice { HardwareSerial = "USB-1" };
        var nite = new FakeTrackingDevice { HardwareSerial = "USB-1" };

        manager.RegisterDevice(Info("k360::sdk", sdk,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360"));
        manager.RegisterDevice(Info("k360::nite", nite,
            family: "k2vr.kinect360", variant: "nite", exclusiveFamily: "usb.kinect360"));

        manager.AddConsumer("k360::sdk", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        Assert.Equal(1, sdk.InitializeCalls);

        // The same physical unit, claimed by the other variant: blocked
        DeviceContentionInfo contention = null;
        manager.ContentionDetected += (_, info) => contention = info;

        manager.AddConsumer("k360::nite", DeviceConsumerKind.TrackerBinding, "tracker:chest");
        Assert.NotNull(contention);
        Assert.Equal("k360::nite", contention!.TargetDeviceKey);
        Assert.Equal("k360::sdk", contention.ConflictingDeviceKey);
        Assert.Equal("usb.kinect360", contention.ExclusiveHardwareFamily);
        Assert.Equal(0, nite.InitializeCalls);
        Assert.False(manager.IsDeviceActive("k360::nite"));

        // The blocked consumer is still tracked (soft): SwitchVariant can act on it
        Assert.Equal(1, manager.RefCount("k360::nite"));
    }

    [Fact]
    public void SameVariantOrDifferentFamily_DoesNotContend()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        DeviceContentionInfo contention = null;
        manager.ContentionDetected += (_, info) => contention = info;

        // Same family and SAME variant (e.g. two providers of one variant):
        // not a conflict, regardless of serials
        var sdkA = new FakeTrackingDevice();
        var sdkB = new FakeTrackingDevice();
        manager.RegisterDevice(Info("k360::sdk-a", sdkA,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360", serial: "USB-1"));
        manager.RegisterDevice(Info("k360::sdk-b", sdkB,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360", serial: "USB-2"));

        manager.AddConsumer("k360::sdk-a", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        manager.AddConsumer("k360::sdk-b", DeviceConsumerKind.TrackerBinding, "tracker:chest");
        Assert.Null(contention);
        scheduler.RunInitializations();
        Assert.Equal(1, sdkB.InitializeCalls);
        Assert.True(manager.IsDeviceActive("k360::sdk-b"));

        // Different exclusive families: never contend
        var otherKinect = new FakeTrackingDevice();
        manager.RegisterDevice(Info("k1::sdk", otherKinect,
            family: "k2vr.kinectone", variant: "sdk", exclusiveFamily: "usb.kinectone", serial: "USB-1"));
        manager.AddConsumer("k1::sdk", DeviceConsumerKind.TrackerBinding, "tracker:lknee");
        Assert.Null(contention);
        scheduler.RunInitializations();
        Assert.Equal(1, otherKinect.InitializeCalls);
    }

    [Fact]
    public void UnknownSerials_StillContend()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);

        // Neither variant knows its serial: assume the same physical unit
        var sdk = new FakeTrackingDevice();
        var nite = new FakeTrackingDevice();
        manager.RegisterDevice(Info("k360::sdk", sdk,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360"));
        manager.RegisterDevice(Info("k360::nite", nite,
            family: "k2vr.kinect360", variant: "nite", exclusiveFamily: "usb.kinect360"));

        manager.AddConsumer("k360::sdk", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();

        DeviceContentionInfo contention = null;
        manager.ContentionDetected += (_, info) => contention = info;
        manager.AddConsumer("k360::nite", DeviceConsumerKind.TrackerBinding, "tracker:chest");

        Assert.NotNull(contention);
        Assert.Equal(0, nite.InitializeCalls);
    }

    [Fact]
    public void SwitchVariant_ShutsDownConflicting_ThenInitializesTarget()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var sdk = new FakeTrackingDevice { HardwareSerial = "USB-1" };
        var nite = new FakeTrackingDevice { HardwareSerial = "USB-1" };

        manager.RegisterDevice(Info("k360::sdk", sdk,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360"));
        manager.RegisterDevice(Info("k360::nite", nite,
            family: "k2vr.kinect360", variant: "nite", exclusiveFamily: "usb.kinect360"));

        manager.AddConsumer("k360::sdk", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        manager.AddConsumer("k360::nite", DeviceConsumerKind.TrackerBinding, "tracker:chest"); // blocked
        Assert.Equal(0, nite.InitializeCalls);

        manager.SwitchVariant("k360::nite");
        Assert.Single(scheduler.QueuedInitializations, entry => entry.DeviceKey == "k360::nite");
        scheduler.RunInitializations();

        Assert.Equal(1, sdk.ShutdownCalls);
        Assert.Equal(1, nite.InitializeCalls);
        Assert.True(manager.IsDeviceActive("k360::nite"));
        Assert.False(manager.IsDeviceActive("k360::sdk"));

        // Both bindings survive the switch; the sdk device is simply inactive
        Assert.Equal(1, manager.RefCount("k360::sdk"));
        Assert.Equal(1, manager.RefCount("k360::nite"));
    }

    [Fact]
    public void SwitchVariant_WithoutConflict_InitializesTarget()
    {
        var scheduler = new ManualLifecycleScheduler();
        var manager = new DeviceLifecycleManager(scheduler);
        var sdk = new FakeTrackingDevice { HardwareSerial = "USB-1" };
        var nite = new FakeTrackingDevice { HardwareSerial = "USB-1" };

        manager.RegisterDevice(Info("k360::sdk", sdk,
            family: "k2vr.kinect360", variant: "sdk", exclusiveFamily: "usb.kinect360"));
        manager.RegisterDevice(Info("k360::nite", nite,
            family: "k2vr.kinect360", variant: "nite", exclusiveFamily: "usb.kinect360"));

        manager.AddConsumer("k360::sdk", DeviceConsumerKind.TrackerBinding, "tracker:waist");
        scheduler.RunInitializations();
        manager.AddConsumer("k360::nite", DeviceConsumerKind.TrackerBinding, "tracker:chest"); // blocked

        // The conflicting variant disappears (e.g. its plugin got disabled)
        manager.UnregisterDevice("k360::sdk");
        Assert.Equal(1, sdk.ShutdownCalls);

        // Switching now is a plain initialization, no shutdown of anyone
        manager.SwitchVariant("k360::nite");
        Assert.Single(scheduler.QueuedInitializations, entry => entry.DeviceKey == "k360::nite");
        scheduler.RunInitializations();
        Assert.Equal(0, nite.ShutdownCalls);
        Assert.Equal(1, nite.InitializeCalls);
        Assert.True(manager.IsDeviceActive("k360::nite"));
    }

    [Fact]
    public void CalibrationInherits_FromSameFamilyAndHardwareSerial()
    {
        var settings = new AppSettings();
        var source = new CalibrationRecord
        {
            Translation = new Vector3(0.11f, 0.22f, 0.33f),
            Rotation = Quaternion.CreateFromYawPitchRoll(0.1f, 0.2f, 0.3f),
            Origin = new Vector3(1f, 2f, 3f),
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-1",
            LastCalibratedUtc = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)
        };
        settings.Calibrations["k360::sdk"] = source;

        var knownDevices = new Dictionary<string, LifecycleDeviceInfo>
        {
            ["k360::sdk"] = Info("k360::sdk", new FakeTrackingDevice(),
                family: "k2vr.kinect360", variant: "sdk")
        };

        var result = CalibrationInheritanceManager.TryInheritCalibration(
            settings, "k360::nite", "k2vr.kinect360", "USB-1", knownDevices);

        Assert.NotNull(result);
        Assert.Equal("k360::sdk", result!.SourceDeviceKey);
        Assert.Equal("sdk", result.SourceVariantId);

        var inherited = settings.Calibrations["k360::nite"];
        Assert.Equal(source.Translation, inherited.Translation);
        Assert.Equal(source.Rotation, inherited.Rotation);
        Assert.Equal(source.Origin, inherited.Origin);
        Assert.Equal(source.LastCalibratedUtc, inherited.LastCalibratedUtc);
        Assert.Equal("k2vr.kinect360", inherited.DeviceFamilyId);
        Assert.Equal("USB-1", inherited.HardwareSerial);
        Assert.Equal("sdk", inherited.InheritedFromVariantId);

        // The source record is never mutated, and the target got a new record
        Assert.Null(source.InheritedFromVariantId);
        Assert.False(ReferenceEquals(source, inherited));
    }

    [Fact]
    public void CalibrationInherits_ByFamilyFallback_WhenSerialDiffers()
    {
        var settings = new AppSettings();
        var source = new CalibrationRecord
        {
            Translation = new Vector3(0.5f, 0f, 0f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-1"
        };
        settings.Calibrations["k360::sdk"] = source;

        // The physical serial differs (e.g. unknown from the new variant):
        // the family fallback still carries the transform over. The source
        // variant is unknown here, so the marker is the source device key.
        var result = CalibrationInheritanceManager.TryInheritCalibration(
            settings, "k360::nite", "k2vr.kinect360", "USB-2");

        Assert.NotNull(result);
        Assert.Equal("k360::sdk", result!.SourceDeviceKey);
        Assert.Equal("k360::sdk", result.SourceVariantId);

        var inherited = settings.Calibrations["k360::nite"];
        Assert.Equal(source.Translation, inherited.Translation);
        Assert.Equal("k360::sdk", inherited.InheritedFromVariantId);
        Assert.Equal("USB-2", inherited.HardwareSerial);
    }

    [Fact]
    public void CalibrationInheritance_PrefersExactSerialOverFamilyFallback()
    {
        var settings = new AppSettings();
        settings.Calibrations["k360::sdk"] = new CalibrationRecord
        {
            Translation = new Vector3(1f, 0f, 0f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-1"
        };
        settings.Calibrations["k360::other"] = new CalibrationRecord
        {
            Translation = new Vector3(9f, 9f, 9f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-9"
        };

        // Both entries match the family; only the second matches the serial
        var result = CalibrationInheritanceManager.TryInheritCalibration(
            settings, "k360::nite", "k2vr.kinect360", "USB-9");

        Assert.NotNull(result);
        Assert.Equal("k360::other", result!.SourceDeviceKey);
        Assert.Equal(new Vector3(9f, 9f, 9f), settings.Calibrations["k360::nite"].Translation);
    }

    [Fact]
    public void CalibrationInheritance_SkipsWhenTargetHasOwnCalibration()
    {
        var settings = new AppSettings();
        settings.Calibrations["k360::sdk"] = new CalibrationRecord
        {
            Translation = new Vector3(1f, 0f, 0f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-1"
        };

        var own = new CalibrationRecord
        {
            Translation = new Vector3(7f, 7f, 7f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            HardwareSerial = "USB-1"
        };
        settings.Calibrations["k360::nite"] = own;

        var result = CalibrationInheritanceManager.TryInheritCalibration(
            settings, "k360::nite", "k2vr.kinect360", "USB-1");

        // An explicitly calibrated variant is never overwritten
        Assert.Null(result);
        Assert.Same(own, settings.Calibrations["k360::nite"]);
        Assert.Equal(new Vector3(7f, 7f, 7f), own.Translation);
    }

    [Fact]
    public void CalibrationInheritance_WithoutFamilyMatch_ReturnsNull()
    {
        var settings = new AppSettings();
        settings.Calibrations["k1::sdk"] = new CalibrationRecord
        {
            Translation = new Vector3(1f, 0f, 0f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinectone",
            HardwareSerial = "USB-1"
        };

        var result = CalibrationInheritanceManager.TryInheritCalibration(
            settings, "k360::nite", "k2vr.kinect360", "USB-1");

        Assert.Null(result);
        Assert.False(settings.Calibrations.ContainsKey("k360::nite"));
    }

    [Fact]
    public void ExplicitCalibration_ClearsInheritedMarker()
    {
        var settings = new AppSettings();
        var record = new CalibrationRecord
        {
            Translation = new Vector3(1f, 0f, 0f),
            Origin = Vector3.Zero,
            DeviceFamilyId = "k2vr.kinect360",
            InheritedFromVariantId = "sdk",
            LastCalibratedUtc = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)
        };
        settings.Calibrations["k360::nite"] = record;

        CalibrationInheritanceManager.MarkExplicitlyCalibrated(settings, "k360::nite");

        Assert.Null(record.InheritedFromVariantId);
        Assert.True(record.LastCalibratedUtc > DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
    }
}
