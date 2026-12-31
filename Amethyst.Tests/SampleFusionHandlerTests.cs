using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Contract;
using plugin_Sample;
using Xunit;

namespace Amethyst.Tests;

public class SampleFusionHandlerTests
{
    [Fact]
    public void CheckCompatibilityReturnsRecommendedForSampleDeviceAndSupportedForOtherDevices()
    {
        var owner = new SampleDevice("sample-1");
        var peerSample = new SampleDevice("sample-2");
        var genericDevice = new StubTrackingDevice();

        var handler = owner.FusionHandler;
        Assert.NotNull(handler);
        Assert.Equal(FusionScope.DeviceFullSkeleton, handler.Scope);

        var selfCompat = handler.CheckCompatibility(owner, default);
        Assert.Equal(FusionSupportLevel.Unsupported, selfCompat.Level);

        var nullCompat = handler.CheckCompatibility(null, default);
        Assert.Equal(FusionSupportLevel.Unsupported, nullCompat.Level);

        var sampleCompat = handler.CheckCompatibility(peerSample, default);
        Assert.Equal(FusionSupportLevel.Recommended, sampleCompat.Level);

        var genericCompat = handler.CheckCompatibility(genericDevice, default);
        Assert.Equal(FusionSupportLevel.Supported, genericCompat.Level);
    }

    [Fact]
    public async Task OnFusionUpdateBlendsPosesCleanly()
    {
        var owner = new SampleDevice("sample-1");
        await owner.OnLoad();
        await owner.Initialize();

        var waist = owner.TrackedJoints.Single(j => j.Role == TrackedJointType.JointSpineWaist);
        waist.Position = new Vector3(1.0f, 1.0f, 0.0f);
        waist.Orientation = Quaternion.Identity;
        waist.PositionConfidence = 0.8f;
        waist.OrientationConfidence = 0.6f;
        waist.TrackingState = TrackedJointState.StateTracked;

        var sourceDevice = new StubTrackingDevice();
        // Use a hemisphere-flipped quaternion (-q) for 90 deg yaw to verify hemisphere-aligned SLERP
        var sourceYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var sourceContext = new StubFusionSourceContext(
        [
            new JointSample
            {
                JointRole = TrackedJointType.JointSpineWaist,
                Position = new Vector3(3.0f, 1.0f, 2.0f),
                Orientation = -sourceYaw,
                PositionConfidence = 1.0f,
                OrientationConfidence = 1.0f,
                TrackingState = TrackedJointState.StateTracked
            }
        ]);

        var handler = owner.FusionHandler;
        handler.AttachSource(sourceDevice, sourceContext);
        handler.OnFusionUpdate(default);

        // Position should be exact midpoint: (2.0, 1.0, 1.0)
        Assert.Equal(2.0f, waist.Position.X, precision: 4);
        Assert.Equal(1.0f, waist.Position.Y, precision: 4);
        Assert.Equal(1.0f, waist.Position.Z, precision: 4);

        // Orientation should be 45 deg yaw (SLERP midpoint of 0 and 90 deg, hemisphere-aligned)
        var expectedOrientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4f);
        Assert.True(MathF.Abs(Quaternion.Dot(waist.Orientation, expectedOrientation)) > 0.9999f);

        // Confidences should be averaged
        Assert.Equal(0.9f, waist.PositionConfidence, precision: 4);
        Assert.Equal(0.8f, waist.OrientationConfidence, precision: 4);
        Assert.Equal(TrackedJointState.StateTracked, waist.TrackingState);

        handler.DetachSource(sourceDevice);
    }

    private sealed class StubFusionSourceContext(JointSample[] samples) : IFusionSourceContext
    {
        public DeviceIdentity Identity => default;
        public DeviceCalibrationTransform Calibration => default;
        public long LastUpdateTimestampUs => 1000;

        public int CopyLatestJoints(Span<JointSample> destination)
        {
            var count = Math.Min(samples.Length, destination.Length);
            samples.AsSpan(0, count).CopyTo(destination);
            return count;
        }
    }

    private sealed class StubTrackingDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];
        public bool IsInitialized { get; set; } = true;
        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => null;
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => null;

        public Task OnLoad() => Task.CompletedTask;
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;
        public void Update() { }
        public void SignalJoint(int jointId) { }
    }
}
