using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Xunit;

namespace Amethyst.Tests.Core;

public class BackendWiringTests
{
    private static void EnsureLogger() => TestLogging.EnsureInitialized("Amethyst.Tests.BackendWiring");

    [Fact]
    public void RealDtOneEuroFilter_SmoothsDerivativeAcrossFrames()
    {
        // With beta > 0 and low dCutoffHz, a single-frame spike should produce
        // a much smaller adaptive cutoff than an unsmoothed derivative would.
        var slowDerivative = new RealDtOneEuroFilter(minCutoffHz: 1.0f, beta: 2.0f, dCutoffHz: 0.5f);
        var fastDerivative = new RealDtOneEuroFilter(minCutoffHz: 1.0f, beta: 2.0f, dCutoffHz: 500.0f);

        slowDerivative.Filter(0f, 1f / 60f);
        fastDerivative.Filter(0f, 1f / 60f);

        // Apply an identical jump after settling at 0
        var outSlow = slowDerivative.Filter(1.0f, 1f / 60f);
        var outFast = fastDerivative.Filter(1.0f, 1f / 60f);

        // If derivative low-pass state is working, dCutoffHz=0.5 must dampen the
        // derivative spike and yield a noticeably smaller step than dCutoffHz=500.
        Assert.True(outSlow < outFast,
            $"Expected lower dCutoffHz to dampen derivative response (slow={outSlow}, fast={outFast})");
    }

    [Fact]
    public void TrackingHandoffManager_DualLossRecoveryHoldsLastPoseInsteadOfJumpingToOrigin()
    {
        var manager = new TrackingHandoffManager();
        var timing = new TrackingHandoffConfig
        {
            CrossfadeInSeconds = 0.05f,
            CrossfadeOutSeconds = 0.20f,
            OpticalLossGraceSeconds = 0.05f,
            RecoveryHoldSeconds = 0.15f
        };

        manager.ApplyRules([new HandoffTargetRule(
            "openvr::role::LeftController",
            PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity,
            timing)]);

        var auxPos = new Vector3(1.5f, 1.2f, -0.8f);
        var rawFallback = new JointSample
        {
            Position = new Vector3(1.4f, 1.1f, -0.7f),
            Orientation = Quaternion.Identity,
            PositionConfidence = 0f,
            OrientationConfidence = 1f,
            TrackingState = TrackedJointState.StateInferred
        };
        var auxSample = new JointSample
        {
            Position = auxPos,
            Orientation = Quaternion.Identity,
            PositionConfidence = 1f,
            OrientationConfidence = 1f,
            TrackingState = TrackedJointState.StateTracked
        };

        // Enter ActiveHandoff and ramp up
        PoseOverrideCommand? cmd = null;
        for (var i = 0; i < 4; i++)
        {
            cmd = manager.Evaluate("openvr::role::LeftController", 1, new HandoffFrameInput
            {
                RawSample = rawFallback,
                RawTrackingResult = RawTrackingResult.FallbackRotationOnly,
                RawPoseValid = false,
                AuxiliarySample = auxSample,
                DeltaTimeSeconds = 0.02f
            });
        }

        Assert.NotNull(cmd);
        Assert.True(Vector3.Distance(cmd.Value.PositionRawWorld, auxPos) < 0.01f);

        // Now optical auxiliary drops completely (null) past OpticalLossGraceSeconds -> Recovering
        for (var i = 0; i < 5; i++)
        {
            cmd = manager.Evaluate("openvr::role::LeftController", 1, new HandoffFrameInput
            {
                RawSample = rawFallback,
                RawTrackingResult = RawTrackingResult.FallbackRotationOnly,
                RawPoseValid = false,
                AuxiliarySample = null,
                DeltaTimeSeconds = 0.02f
            });
        }

        Assert.NotNull(cmd);
        // Must hold last valid handoff pose rather than snapping to Vector3.Zero
        Assert.True(Vector3.Distance(cmd.Value.PositionRawWorld, auxPos) < 0.01f,
            $"Expected held pose near {auxPos}, got {cmd.Value.PositionRawWorld}");
    }

    [Fact]
    public void TrackingHandoffManager_OrientationChannelUsesAuxiliaryOrientation()
    {
        var manager = new TrackingHandoffManager();
        manager.ApplyRules([new HandoffTargetRule(
            "openvr::role::RightController",
            PoseOverrideChannels.Position | PoseOverrideChannels.Orientation | PoseOverrideChannels.Validity,
            new TrackingHandoffConfig { CrossfadeInSeconds = 0.01f })]);

        var auxRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.9f, 0.2f, -0.1f));
        var cmd = manager.Evaluate("openvr::role::RightController", 2, new HandoffFrameInput
        {
            RawSample = new JointSample
            {
                Position = Vector3.Zero,
                Orientation = Quaternion.Identity,
                PositionConfidence = 0f,
                OrientationConfidence = 1f,
                TrackingState = TrackedJointState.StateInferred
            },
            RawTrackingResult = RawTrackingResult.FallbackRotationOnly,
            RawPoseValid = false,
            AuxiliarySample = new JointSample
            {
                Position = new Vector3(0.5f, 1.0f, 0.2f),
                Orientation = auxRot,
                PositionConfidence = 1f,
                OrientationConfidence = 1f,
                TrackingState = TrackedJointState.StateTracked
            },
            DeltaTimeSeconds = 0.02f
        });

        Assert.NotNull(cmd);
        Assert.True(MathF.Abs(Quaternion.Dot(cmd.Value.OrientationRawWorld, auxRot)) > 0.999f);
    }

    [Fact]
    public async Task TrackingEngine_AttachesDetachesNativeFusionAndProvidesTearFreeSourceContext()
    {
        EnsureLogger();

        var sourceDevice = new TestDevice("src", new Vector3(0.5f, 1.0f, 0.0f));
        var handler = new RecordingFusionHandler("native-fuse", FusionScope.DeviceFullSkeleton);
        var targetDevice = new TestDevice("tgt", Vector3.Zero, handler);
        var endpoint = new DummyEndpoint();

        var engine = new TrackingEngine(endpoint);
        var calTranslation = new Vector3(1.0f, 0.0f, 2.0f);

        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices =
            [
                new EngineDeviceConfig
                {
                    DeviceKey = "plug.src::src",
                    Device = sourceDevice,
                    Identity = new DeviceIdentity("plug.src", "src", "USB-1", "fam.src", "v1")
                },
                new EngineDeviceConfig
                {
                    DeviceKey = "plug.tgt::tgt",
                    Device = targetDevice,
                    Identity = new DeviceIdentity("plug.tgt", "tgt", "USB-2", "fam.tgt", "v1"),
                    DeviceFusionHandler = handler,
                    FusionSourceDeviceKeys = ["plug.src::src"]
                }
            ],
            Calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["plug.src::src"] = new CalibrationRecord { Translation = calTranslation }
            }
        });

        Assert.Single(handler.AttachedSources);
        Assert.Same(sourceDevice, handler.AttachedSources[0].Device);
        Assert.Equal("plug.src::src", handler.AttachedSources[0].Context.Identity.DeviceKey);

        await engine.ProcessFrameAsync(deltaSecondsOverride: 1f / 60f);

        // Handler must have observed the calibrated Stage-2 playspace pose via CopyLatestJoints
        Assert.Equal(1, handler.UpdateCalls);
        Assert.Equal(1, handler.LastCopiedCount);
        Assert.True(Vector3.Distance(handler.LastCopiedPosition, new Vector3(1.5f, 1.0f, 2.0f)) < 1e-4f);
        Assert.True(handler.LastContextCalibration.IsCalibrated);

        // Removing the fusion must call DetachSource
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices =
            [
                new EngineDeviceConfig { DeviceKey = "plug.src::src", Device = sourceDevice },
                new EngineDeviceConfig { DeviceKey = "plug.tgt::tgt", Device = targetDevice }
            ]
        });

        Assert.Single(handler.DetachedSources);
        Assert.Same(sourceDevice, handler.DetachedSources[0]);
    }

    [Fact]
    public void TrackingRuntimeConfigBuilder_ResolvesFusionHandlerFromDeviceProperty()
    {
        EnsureLogger();

        var handler = new RecordingFusionHandler("prop-fusion", FusionScope.DeviceFullSkeleton);
        var targetDevice = new TestDevice("tgt-1", Vector3.Zero, handler);
        var sourceDevice = new TestDevice("src-1", Vector3.One);

        var targetWrapper = new TrackingDevice("Target", "PLUG-TGT", "", new Version(1, 0), targetDevice);
        var sourceWrapper = new TrackingDevice("Source", "PLUG-SRC", "", new Version(1, 0), sourceDevice);

        var settings = AppSettings.CreateDefaults();
        settings.DeviceFusions.Add(new DeviceFusionRecord
        {
            Id = "f1",
            TargetDeviceKey = targetWrapper.DeviceKey,
            Enabled = true,
            NativeFusionPluginId = "PLUG-TGT",
            NativeFusionId = "prop-fusion",
            AttachedSourceDeviceKeys = [sourceWrapper.DeviceKey]
        });

        var config = TrackingRuntimeConfigBuilder.Build(settings, targetWrapper, [sourceWrapper]);
        var targetConfig = config.Devices.Single(d => d.DeviceKey == targetWrapper.DeviceKey);

        Assert.Same(handler, targetConfig.DeviceFusionHandler);
    }

    [Fact]
    public void AppSettings_VariantSwitchPreservesOldCalibrationAndInheritsToNewVariant()
    {
        EnsureLogger();
        var prevSetup = AppPlugins.DeviceSetupDataList.ToDictionary(p => p.Key, p => p.Value);
        try
        {
            AppPlugins.DeviceSetupDataList["PLUG-V1"] = new FakeSetupData("k2vr.kinect360", "sdk", "usb.kinect360");
            AppPlugins.DeviceSetupDataList["PLUG-V2"] = new FakeSetupData("k2vr.kinect360", "nite", "usb.kinect360");

            var devV1 = new TrackingDevice("Kinect SDK", "PLUG-V1", "", new Version(1, 0),
                new TestDevice("k1", Vector3.Zero, hardwareSerial: "HW-123"));
            var devV2 = new TrackingDevice("Kinect NiTE", "PLUG-V2", "", new Version(1, 0),
                new TestDevice("k1", Vector3.Zero, hardwareSerial: "HW-123"));

            var settings = AppSettings.CreateDefaults();
            settings.ConfigureDevice(devV1);
            settings.Calibrations[devV1.DeviceKey] = new CalibrationRecord
            {
                Translation = new Vector3(0.3f, 0.4f, 0.5f),
                DeviceFamilyId = "k2vr.kinect360",
                HardwareSerial = "HW-123",
                LastCalibratedUtc = DateTimeOffset.UtcNow
            };

            settings.ReplaceConfiguredDevice(devV1, devV2);

            // Old variant calibration is preserved AND new variant inherited it
            Assert.True(settings.Calibrations.ContainsKey(devV1.DeviceKey));
            Assert.True(settings.Calibrations.ContainsKey(devV2.DeviceKey));
            Assert.Equal(new Vector3(0.3f, 0.4f, 0.5f), settings.Calibrations[devV2.DeviceKey].Translation);
            Assert.NotNull(settings.Calibrations[devV2.DeviceKey].InheritedFromVariantId);
        }
        finally
        {
            AppPlugins.DeviceSetupDataList.Clear();
            foreach (var (k, v) in prevSetup) AppPlugins.DeviceSetupDataList[k] = v;
        }
    }

    [Fact]
    public async Task AppPlugins_AttachDeviceProvider_RestoresStaticOrManualAndTracksDynamicHubHotPlug()
    {
        EnsureLogger();

        var prevSettings = AppData.Settings;
        var prevDoNotSave = AppSettings.DoNotSaveSettings;
        const string staticGuid = "TEST-STATIC-PROVIDER";
        const string hubGuid = "TEST-HUB-PROVIDER";

        try
        {
            AppSettings.DoNotSaveSettings = true;
            AppData.Settings = AppSettings.CreateDefaults();
            AppData.Settings.ConfiguredDevices.Add(new ConfiguredDeviceRecord
            {
                PluginId = staticGuid,
                Serial = "cam-2"
            });

            var staticProvider = new FakeMultiDeviceProvider(DeviceDiscoveryMode.StaticOrManual);
            await AppPlugins.AttachDeviceProviderAsync(
                staticGuid, "Static Multi", "", new Version(1, 0), "", staticProvider);

            Assert.Contains("cam-2", staticProvider.CreatedSerials);
            Assert.True(AppPlugins.TrackingDevicesByKeys.ContainsKey($"{staticGuid}::cam-2"));

            var hubProvider = new FakeMultiDeviceProvider(DeviceDiscoveryMode.DynamicHub);
            await AppPlugins.AttachDeviceProviderAsync(
                hubGuid, "Dynamic Hub", "", new Version(1, 0), "", hubProvider);

            var hotDev = new TestDevice("hot-9", Vector3.Zero);
            hubProvider.Devices.Add(hotDev);

            Assert.True(AppPlugins.TrackingDevicesByKeys.ContainsKey($"{hubGuid}::hot-9"));

            hubProvider.Devices.Remove(hotDev);
            Assert.False(AppPlugins.TrackingDevicesByKeys.ContainsKey($"{hubGuid}::hot-9"));
        }
        finally
        {
            AppPlugins.UnregisterDeviceWrappers(staticGuid);
            AppPlugins.UnregisterDeviceWrappers(hubGuid);
            AppData.Settings = prevSettings;
            AppSettings.DoNotSaveSettings = prevDoNotSave;
        }
    }

    // ------------------------------------------------------------------
    // Minimal test fakes
    // ------------------------------------------------------------------

    private sealed class TestDevice : ITrackingDevice
    {
        public TestDevice(string serial, Vector3 waistPos, IFusionHandler fusionHandler = null, string hardwareSerial = null)
        {
            Serial = serial;
            HardwareSerial = hardwareSerial;
            FusionHandler = fusionHandler;
            TrackedJoints.Add(new TrackedJoint
            {
                Name = "Waist",
                Role = TrackedJointType.JointSpineWaist,
                Position = waistPos,
                Orientation = Quaternion.Identity,
                PositionConfidence = 1f,
                OrientationConfidence = 1f,
                TrackingState = TrackedJointState.StateTracked
            });
        }

        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];
        public bool IsInitialized => true;
        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => null;
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK\nS_OK\nOK";
        public Uri ErrorDocsUri => null;
        public string Serial { get; }
        public string HardwareSerial { get; }
        public IFusionHandler FusionHandler { get; }

        public Task OnLoad() => Task.CompletedTask;
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;
        public void Update() { }
        public void SignalJoint(int jointId) { }
    }

    private sealed class RecordingFusionHandler(string fusionId, FusionScope scope) : IFusionHandler
    {
        public List<(ITrackingDevice Device, IFusionSourceContext Context)> AttachedSources { get; } = [];
        public List<ITrackingDevice> DetachedSources { get; } = [];
        public int UpdateCalls { get; private set; }
        public int LastCopiedCount { get; private set; }
        public Vector3 LastCopiedPosition { get; private set; }
        public DeviceCalibrationTransform LastContextCalibration { get; private set; }

        public string FusionId { get; } = fusionId;
        public string DisplayName => FusionId;
        public FusionScope Scope { get; } = scope;
        public object SettingsInterfaceRoot => null;

        public FusionCompatibility CheckCompatibility(ITrackingDevice candidate, DeviceIdentity candidateIdentity) =>
            new(FusionSupportLevel.Recommended);

        public void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext) =>
            AttachedSources.Add((sourceDevice, sourceContext));

        public void DetachSource(ITrackingDevice sourceDevice) =>
            DetachedSources.Add(sourceDevice);

        public void OnFusionUpdate(in FusionUpdateArgs args)
        {
            UpdateCalls++;
            if (AttachedSources.Count == 0) return;

            var ctx = AttachedSources[0].Context;
            LastContextCalibration = ctx.Calibration;
            Span<JointSample> buffer = stackalloc JointSample[8];
            LastCopiedCount = ctx.CopyLatestJoints(buffer);
            if (LastCopiedCount > 0)
                LastCopiedPosition = buffer[0].Position;
        }

        public bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample)
        {
            fusedSample = default;
            return false;
        }
    }

    private sealed class FakeSetupData(string familyId, string variantId, string exclusiveFamily) : ICoreSetupData
    {
        public object PluginIcon => null;
        public string GroupName => familyId;
        public Type PluginType => typeof(ITrackingDeviceProvider);
        public IDeviceVariantMetadata Variant { get; } = new FakeVariant(familyId, variantId, exclusiveFamily);
        public SetupInfoDialogData InfoDialog => null;
    }

    private sealed class FakeVariant(string familyId, string variantId, string exclusiveFamily) : IDeviceVariantMetadata
    {
        public string DeviceFamilyId => familyId;
        public string DeviceFamilyName => familyId;
        public string VariantId => variantId;
        public string VariantName => variantId;
        public string VariantSummary => variantId;
        public IReadOnlyList<string> VariantTags => [];
        public int VariantPriority => 1;
        public string ExclusiveHardwareFamily => exclusiveFamily;
    }

    private sealed class FakeMultiDeviceProvider(DeviceDiscoveryMode mode) : ITrackingDeviceProvider
    {
        public List<string> CreatedSerials { get; } = [];
        public DeviceDiscoveryMode DiscoveryMode => mode;
        public ObservableCollection<ITrackingDevice> Devices { get; } = [];
        public object ProviderSettingsRoot => null;
        public bool SupportsMultipleDevices => true;
        public Task OnLoad() => Task.CompletedTask;
        public Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
        {
            var serial = savedSerial ?? $"auto-{Devices.Count}";
            CreatedSerials.Add(serial);
            ITrackingDevice dev = new TestDevice(serial, Vector3.Zero);
            Devices.Add(dev);
            return Task.FromResult(dev);
        }
        public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
        {
            Devices.Remove(device);
            return Task.CompletedTask;
        }
        public Task Shutdown() => Task.CompletedTask;
    }

    private sealed class DummyEndpoint : IServiceEndpoint
    {
        public object SettingsInterfaceRoot => null;
        public int ServiceStatus => 0;
        public string ServiceStatusString => "OK\nS_OK\nOK";
        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = [];
        public bool IsRestartOnChangesNeeded => false;
        public InputActions ControllerInputActions { get; set; }
        public bool CanAutoStartAmethyst => false;
        public bool AutoStartAmethyst { get; set; }
        public bool AutoCloseAmethyst { get; set; }
        public bool IsAmethystVisible => true;
        public string TrackingSystemName => "Dummy";
        public Uri ErrorDocsUri => null;
        public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions => null;
        public (Vector3 Position, Quaternion Orientation)? HeadsetPose => (Vector3.Zero, Quaternion.Identity);
        public Task OnLoad() => Task.CompletedTask;
        public void Heartbeat() { }
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;
        public void DisplayToast((string Title, string Text) message) { }
        public bool? RequestServiceRestart(string reason, bool wantReply = false) => true;
        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true) => null;
        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(IEnumerable<TrackerBase> trackerBases, bool wantReply = true) =>
            Task.FromResult(trackerBases.Select(t => (t, true)));
        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null) =>
            Task.FromResult(trackerBases.Select(t => (t, true)));
        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection() =>
            Task.FromResult((0, "OK", 0L));
        public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver, CancellationToken? token = null) =>
            Task.CompletedTask;
    }
}
