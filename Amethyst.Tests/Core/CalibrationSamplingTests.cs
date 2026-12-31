using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Xunit;

namespace Amethyst.Tests.Core;

// The pure sample-building core of the host-side ICalibrationProvider
// driver: raw device-space joint snapshots, playspace-transformed
// reference joints (through each reference's stored CalibrationRecord),
// and provider step-text resolution. The capture state machine itself
// lives in the calibration view and is not covered here.
public class CalibrationSamplingTests
{
    private static void EnsureLoggerInitialized()
    {
        // Localized-string lookups log, which throws unless a log
        // file was configured
        TestLogging.EnsureInitialized("Amethyst.Tests.CalibrationSampling");
    }

    // =====================================================================
    // Raw device-space snapshots
    // =====================================================================

    [Fact]
    public void RawJointSamplesMirrorEveryTrackedJointVerbatim()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;

        var stub = new StubDevice();
        stub.TrackedJoints.Add(new TrackedJoint
        {
            Name = "Head",
            Role = TrackedJointType.JointHead,
            Position = new Vector3(0.1f, 1.7f, -0.2f),
            Orientation = Quaternion.CreateFromYawPitchRoll(0.5f, 0.2f, 0.1f),
            PositionConfidence = 0.9f,
            OrientationConfidence = 0.8f,
            TrackingState = TrackedJointState.StateTracked
        });
        stub.TrackedJoints.Add(new TrackedJoint
        {
            Name = "Waist",
            Role = TrackedJointType.JointSpineWaist,
            Position = new Vector3(0f, 1f, 0f),
            Orientation = Quaternion.Identity,
            PositionConfidence = 0.4f,
            OrientationConfidence = 1f,
            TrackingState = TrackedJointState.StateInferred
        });

        var wrapper = new TrackingDevice("Camera", "SAMPLEDEV", "", new Version(1, 0), stub);

        // A dead wrapper resolves to no samples at all
        Assert.Empty(CalibrationSampling.RawJointSamplesOf(null));

        var samples = CalibrationSampling.RawJointSamplesOf(wrapper);
        Assert.Equal(2, samples.Count);
        Assert.Equal(TrackedJointType.JointHead, samples[0].JointRole);
        Assert.Equal(TrackedJointType.JointSpineWaist, samples[1].JointRole);

        // Every pose field is copied verbatim: no calibration may leak
        // into the raw device-space snapshot the provider receives
        for (var i = 0; i < samples.Count; i++)
        {
            var source = stub.TrackedJoints[i];
            Assert.Equal(source.Position, samples[i].Position);
            Assert.Equal(source.Orientation, samples[i].Orientation);
            Assert.Equal(source.PositionConfidence, samples[i].PositionConfidence);
            Assert.Equal(source.OrientationConfidence, samples[i].OrientationConfidence);
            Assert.Equal(source.TrackingState, samples[i].TrackingState);
            Assert.Equal(source.PoseTimestampUs, samples[i].TimestampUs);
        }

        Assert.Equal(new Vector3(0.1f, 1.7f, -0.2f), samples[0].Position);
        Assert.Equal(TrackedJointState.StateInferred, samples[1].TrackingState);
    }

    // =====================================================================
    // Playspace-transformed reference snapshots
    // =====================================================================

    [Fact]
    public void PlayspaceJointSamplesApplyEachStoredCalibrationTransform()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;

        var previousSettings = AppData.Settings;
        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        try
        {
            AppData.Settings = new AppSettings();

            // A calibrated reference device with a non-trivial transform
            var calibratedStub = new StubDevice();
            calibratedStub.TrackedJoints.Add(new TrackedJoint
            {
                Name = "Head",
                Role = TrackedJointType.JointHead,
                Position = new Vector3(1f, 2f, 3f),
                Orientation = Quaternion.CreateFromYawPitchRoll(0.3f, 0f, 0f),
                PositionConfidence = 0.9f,
                OrientationConfidence = 0.7f,
                TrackingState = TrackedJointState.StateTracked
            });
            var calibrated = new TrackingDevice(
                "Calibrated", "REFCAL", "", new Version(1, 0), calibratedStub);
            AppPlugins.RegisterDeviceWrapper(calibrated.Guid, calibrated);

            var rotation = Quaternion.CreateFromYawPitchRoll(0.8f, 0.4f, 0.2f);
            var translation = new Vector3(0.25f, -0.1f, 0.5f);
            var origin = new Vector3(0.5f, 1f, -0.5f);
            AppData.Settings.Calibrations[calibrated.DeviceKey] = new CalibrationRecord
            {
                Rotation = rotation,
                Translation = translation,
                Origin = origin
            };

            // An uncalibrated reference device: identity transform
            var uncalibratedStub = new StubDevice();
            uncalibratedStub.TrackedJoints.Add(new TrackedJoint
            {
                Name = "Waist",
                Role = TrackedJointType.JointSpineWaist,
                Position = new Vector3(-1f, 0.5f, 0.25f),
                Orientation = Quaternion.Identity,
                PositionConfidence = 0.5f,
                OrientationConfidence = 0.5f,
                TrackingState = TrackedJointState.StateTracked
            });
            var uncalibrated = new TrackingDevice(
                "Uncalibrated", "REFUNC", "", new Version(1, 0), uncalibratedStub);
            AppPlugins.RegisterDeviceWrapper(uncalibrated.Guid, uncalibrated);

            var result = CalibrationSampling.PlayspaceJointSamplesOf(
                new[] { calibrated, uncalibrated, null });

            // Keyed by DeviceKey, dead entries skipped
            Assert.Equal(2, result.Count);
            Assert.Contains(calibrated.DeviceKey, result.Keys);
            Assert.Contains(uncalibrated.DeviceKey, result.Keys);

            // Mirrors AppTracker.GetCalibratedVector: rotate around the
            // origin, translate, then re-add the origin
            var calibratedSource = calibratedStub.TrackedJoints[0];
            var expectedPosition = Vector3.Transform(
                calibratedSource.Position - origin, rotation) + translation + origin;
            var expectedOrientation = rotation * calibratedSource.Orientation;

            var sample = Assert.Single(result[calibrated.DeviceKey]);
            Assert.Equal(TrackedJointType.JointHead, sample.JointRole);
            AssertEqual(expectedPosition, sample.Position);
            AssertEqual(expectedOrientation, sample.Orientation);
            Assert.Equal(calibratedSource.PositionConfidence, sample.PositionConfidence);
            Assert.Equal(calibratedSource.OrientationConfidence, sample.OrientationConfidence);
            Assert.Equal(calibratedSource.TrackingState, sample.TrackingState);
            Assert.Equal(calibratedSource.PoseTimestampUs, sample.TimestampUs);

            // No stored calibration: the joints pass through untouched
            var uncalibratedSource = uncalibratedStub.TrackedJoints[0];
            var passthrough = Assert.Single(result[uncalibrated.DeviceKey]);
            Assert.Equal(uncalibratedSource.Position, passthrough.Position);
            Assert.Equal(uncalibratedSource.Orientation, passthrough.Orientation);
            Assert.Equal(uncalibratedSource.PoseTimestampUs, passthrough.TimestampUs);
        }
        finally
        {
            AppData.Settings = previousSettings;
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
        }
    }

    // =====================================================================
    // Provider step-text resolution
    // =====================================================================

    [Fact]
    public void StepTextResolutionTreatsSlashStringsAsKeysAndEverythingElseAsText()
    {
        EnsureLoggerInitialized();

        // Empty provider texts surface as empty display text
        Assert.Equal(string.Empty, CalibrationSampling.ResolveStepText(null));
        Assert.Equal(string.Empty, CalibrationSampling.ResolveStepText(""));

        // Plain (non-key) instructions pass through verbatim
        Assert.Equal("Stand still", CalibrationSampling.ResolveStepText("Stand still"));

        // Slash keys resolve through the translator: with no language
        // resources loaded (tests), a missing key surfaces as the key
        // itself and must never throw
        Assert.Equal("/Some/Missing/Key",
            CalibrationSampling.ResolveStepText("/Some/Missing/Key"));
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static void AssertEqual(Vector3 expected, Vector3 actual)
    {
        Assert.True((expected - actual).Length() < 1e-5f,
            $"Expected {expected}, got {actual}");
    }

    private static void AssertEqual(Quaternion expected, Quaternion actual)
    {
        Assert.True(MathF.Abs(expected.X - actual.X) < 1e-5f &&
                    MathF.Abs(expected.Y - actual.Y) < 1e-5f &&
                    MathF.Abs(expected.Z - actual.Z) < 1e-5f &&
                    MathF.Abs(expected.W - actual.W) < 1e-5f,
            $"Expected {expected}, got {actual}");
    }

    /// <summary> A device stub exposing the given instance serial </summary>
    private sealed class StubDevice : ITrackingDevice
    {
        public StubDevice(string serial = "TEST-SERIAL")
        {
            Serial = serial;
        }

        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; set; }

        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;

        public object SettingsInterfaceRoot => new();

        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public string Serial { get; }

        public Task OnLoad() => Task.CompletedTask;

        public Task Initialize()
        {
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Shutdown()
        {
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
}
