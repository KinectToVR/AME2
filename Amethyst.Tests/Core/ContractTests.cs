using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Contract;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Amethyst.Tests.Core;

/// <summary>
///     Contract surface tests: identity keys, provider defaults, enum ABI
///     values, and the serialized TrackerBase member names shared with
///     recordings and the OpenVR driver.
/// </summary>
public class ContractTests
{
    [Fact]
    public void DeviceIdentityKeyUsesStablePluginSerialFormat()
    {
        var identity = new DeviceIdentity(
            "K2VR.KINECT360", "kinect-0", "A00366A12945150A", "k2vr.kinect360", "sdk");

        Assert.Equal("K2VR.KINECT360::kinect-0", identity.DeviceKey);
        Assert.Equal("K2VR.KINECT360", identity.PluginId);
        Assert.Equal("kinect-0", identity.Serial);
        Assert.Equal("A00366A12945150A", identity.HardwareSerial);
        Assert.Equal("k2vr.kinect360", identity.DeviceFamilyId);
        Assert.Equal("sdk", identity.VariantId);

        // Optional identity members may stay null
        Assert.Null(new DeviceIdentity("P", "S", null, null, null).DeviceFamilyId);
    }

    [Fact]
    public async Task SingleDeviceProviderExposesItsInstance()
    {
        var device = new FakeDevice();
        var provider = new FakeSingleDeviceProvider(device);

        await provider.OnLoad();

        Assert.Equal(DeviceDiscoveryMode.StaticOrManual, provider.DiscoveryMode);
        Assert.False(provider.SupportsMultipleDevices);
        Assert.Null(provider.ProviderSettingsRoot);
        Assert.Same(device, Assert.Single(provider.Devices));

        var created = await provider.CreateDeviceAsync("any-saved-serial");
        Assert.Same(device, created);
        Assert.True(device.OnLoadCalled);

        await provider.Shutdown();
        Assert.True(device.ShutdownCalled);
    }

    [Fact]
    public void TrackedJointUsesMonotonicMicrosecondTimestamps()
    {
        var joint = new TrackedJoint { Name = "head", Role = TrackedJointType.JointHead };

        joint.Position = new Vector3(1, 2, 3);
        var firstTimestamp = joint.PoseTimestampUs;

        Assert.True(firstTimestamp > 0);
        // Monotonic microseconds since boot: even a decade of uptime stays
        // below 1e15; wall-clock ticks would be ~6.4e17 in 2026
        Assert.True(firstTimestamp < 1_000_000_000_000_000,
            $"PoseTimestampUs looks like wall-clock ticks: {firstTimestamp}");

        joint.Position = new Vector3(4, 5, 6);

        Assert.Equal(firstTimestamp, joint.PreviousPoseTimestampUs);
        Assert.True(joint.PoseTimestampUs > joint.PreviousPoseTimestampUs);
    }

    [Fact]
    public void TrackedJointConfidenceIsClampedToUnitRange()
    {
        var joint = new TrackedJoint { Name = "head", Role = TrackedJointType.JointHead };

        Assert.Equal(1.0f, joint.PositionConfidence);
        Assert.Equal(1.0f, joint.OrientationConfidence);

        joint.PositionConfidence = 1.5f;
        Assert.Equal(1.0f, joint.PositionConfidence);

        joint.PositionConfidence = -0.25f;
        Assert.Equal(0.0f, joint.PositionConfidence);

        joint.OrientationConfidence = 0.42f;
        Assert.Equal(0.42f, joint.OrientationConfidence);

        joint.OrientationConfidence = 7.0f;
        Assert.Equal(1.0f, joint.OrientationConfidence);
    }

    [Fact]
    public void TrackerBaseSerializesWithStableAbiMemberNames()
    {
        // The driver ABI and the in-memory recording frames depend on these
        // exact serialized member names; they must not silently change.
        var tracker = new TrackerBase
        {
            Serial = "AME-WAIST-01",
            Role = TrackerType.TrackerWaist,
            ConnectionState = true,
            TrackingState = TrackedJointState.StateTracked,
            Position = new Vector3(1, 2, 3),
            Orientation = Quaternion.Identity,
            Velocity = new Vector3(0.1f, 0, 0)
        };

        var json = JObject.FromObject(tracker);

        Assert.Equal("AME-WAIST-01", json["TrackerSerial"]!.Value<string>());
        Assert.Equal((int)TrackerType.TrackerWaist, json["TrackerRole"]!.Value<int>());
        Assert.True(json["ConnectionState"]!.Value<bool>());
        Assert.Equal((int)TrackedJointState.StateTracked, json["TrackingState"]!.Value<int>());
        Assert.NotNull(json["Position"]);
        Assert.NotNull(json["Orientation"]);
        Assert.NotNull(json["VelocityNullable"]);
        Assert.NotNull(json["AccelerationNullable"]);
        Assert.NotNull(json["AngularVelocityNullable"]);
        Assert.NotNull(json["AngularAccelerationNullable"]);

        // Round-trip must restore every value
        var restored = json.ToObject<TrackerBase>()!;
        Assert.Equal(tracker.Serial, restored.Serial);
        Assert.Equal(tracker.Role, restored.Role);
        Assert.True(restored.ConnectionState);
        Assert.Equal(tracker.TrackingState, restored.TrackingState);
        Assert.Equal(tracker.Position, restored.Position);
        Assert.Equal(tracker.Orientation, restored.Orientation);
        Assert.Equal(tracker.Velocity, restored.Velocity);
    }

    [Fact]
    public void AbiEnumsKeepStableExplicitValues()
    {
        // TrackerType values mirror the OpenVR driver ABI (driver.capnp, SHM slots)
        Assert.Equal(0, (int)TrackerType.TrackerHanded);
        Assert.Equal(1, (int)TrackerType.TrackerLeftFoot);
        Assert.Equal(2, (int)TrackerType.TrackerRightFoot);
        Assert.Equal(3, (int)TrackerType.TrackerLeftShoulder);
        Assert.Equal(4, (int)TrackerType.TrackerRightShoulder);
        Assert.Equal(5, (int)TrackerType.TrackerLeftElbow);
        Assert.Equal(6, (int)TrackerType.TrackerRightElbow);
        Assert.Equal(7, (int)TrackerType.TrackerLeftKnee);
        Assert.Equal(8, (int)TrackerType.TrackerRightKnee);
        Assert.Equal(9, (int)TrackerType.TrackerWaist);
        Assert.Equal(10, (int)TrackerType.TrackerChest);
        Assert.Equal(11, (int)TrackerType.TrackerCamera);
        Assert.Equal(12, (int)TrackerType.TrackerKeyboard);
        Assert.Equal(13, (int)TrackerType.TrackerHead);
        Assert.Equal(14, (int)TrackerType.TrackerLeftHand);
        Assert.Equal(15, (int)TrackerType.TrackerRightHand);

        Assert.Equal(0, (int)TrackedJointState.StateNotTracked);
        Assert.Equal(1, (int)TrackedJointState.StateInferred);
        Assert.Equal(2, (int)TrackedJointState.StateTracked);

        // PoseOverrideChannels bit layout, shared with the driver SHM ABI
        Assert.Equal(0u, (uint)PoseOverrideChannels.None);
        Assert.Equal(1u, (uint)PoseOverrideChannels.Position);
        Assert.Equal(2u, (uint)PoseOverrideChannels.Orientation);
        Assert.Equal(4u, (uint)PoseOverrideChannels.Velocity);
        Assert.Equal(8u, (uint)PoseOverrideChannels.Validity);

        Assert.Equal(0, (int)InterceptDeviceClass.Unknown);
        Assert.Equal(1, (int)InterceptDeviceClass.Hmd);
        Assert.Equal(2, (int)InterceptDeviceClass.LeftController);
        Assert.Equal(3, (int)InterceptDeviceClass.RightController);
        Assert.Equal(4, (int)InterceptDeviceClass.GenericTracker);

        Assert.Equal(0, (int)FusionSupportLevel.Unsupported);
        Assert.Equal(1, (int)FusionSupportLevel.Supported);
        Assert.Equal(2, (int)FusionSupportLevel.Recommended);
    }

    [Fact]
    public void NewContractRecordsExposeSpecDefaults()
    {
        var infoDialog = new SetupInfoDialogData("Title", "Body", new[] { "Bullet" });
        Assert.Null(infoDialog.WarningKey);
        Assert.False(infoDialog.RequireExplicitConfirm);

        var compatibility = new FusionCompatibility(FusionSupportLevel.Supported);
        Assert.Null(compatibility.ReasonKey);

        var step = new CalibrationStepDescriptor(
            "auto-rotation", "Status", "Instruction",
            CalibrationCaptureTarget.FullPose, CalibrationCaptureMode.Timed, false);
        Assert.Equal(5.0, step.TimedDurationSeconds);
        Assert.Equal(0.03, step.StabilityThresholdMeters);
        Assert.Equal(1.5, step.StabilityHoldSeconds);
        Assert.Null(step.PreviewMediaUri);
        Assert.Null(step.CustomContentView);

        var elevation = new ElevatedCommandResult(true);
        Assert.Equal(0, elevation.ExitCode);
        Assert.Null(elevation.FallbackShellCommand);
        Assert.Null(elevation.ErrorMessage);

        var jointSample = new JointSample
        {
            JointRole = TrackedJointType.JointHead,
            Position = new Vector3(1, 2, 3),
            PositionConfidence = 0.8f
        };
        Assert.Equal(TrackedJointType.JointHead, jointSample.JointRole);
        Assert.Equal(Quaternion.Identity, jointSample.Orientation);
        Assert.Equal(TrackedJointState.StateNotTracked, jointSample.TrackingState);
        Assert.Equal(0, jointSample.TimestampUs);
    }

    [Fact]
    public void LegacyCoreSetupDataReadsDefaultedVariantMembers()
    {
        // The variant additions on ICoreSetupData are default interface members:
        // every legacy plugin implementation keeps compiling and reads as
        // (no variant, no info dialog) through the interface.
        ICoreSetupData legacy = new LegacySetupData();
        Assert.Null(legacy.Variant);
        Assert.Null(legacy.InfoDialog);
    }

    private sealed class LegacySetupData : ICoreSetupData
    {
        public object PluginIcon => null!;
        public string GroupName => "Legacy";
        public Type PluginType => typeof(ITrackingDevice);
    }

    private sealed class FakeSingleDeviceProvider(FakeDevice instance)
        : SingleDeviceProvider<FakeDevice>
    {
        protected override FakeDevice CreateInstance() => instance;
    }

    private sealed class FakeDevice : ITrackingDevice
    {
        public bool OnLoadCalled { get; private set; }
        public bool ShutdownCalled { get; private set; }

        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; private set; }
        public bool IsSkeletonTracked => false;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => null!;
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => null!;

        public Task OnLoad()
        {
            OnLoadCalled = true;
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Initialize() => Task.CompletedTask;

        public Task Shutdown()
        {
            ShutdownCalled = true;
            return Task.CompletedTask;
        }

        public void Update()
        {
        }

        public void SignalJoint(int jointId)
        {
        }
    }
}
