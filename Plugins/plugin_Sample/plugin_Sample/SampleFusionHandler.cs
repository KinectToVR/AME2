using System.Numerics;
using Amethyst.Contract;

namespace plugin_Sample;

/// <summary>
///     Native DeviceFullSkeleton fusion handler that averages tracked joint
///     positions and hemisphere-aligned SLERP orientations from attached sources
///     with the owning <see cref="SampleDevice" />'s skeleton.
/// </summary>
internal sealed class SampleFusionHandler : IFusionHandler
{
    private readonly SampleDevice _owner;
    private readonly object _sync = new();
    private readonly Dictionary<ITrackingDevice, IFusionSourceContext> _sources =
        new(ReferenceEqualityComparer.Instance);

    internal SampleFusionHandler(SampleDevice owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public string FusionId => "sample.dual-average";
    public string DisplayName => "Sample DuoFusion";
    public FusionScope Scope => FusionScope.DeviceFullSkeleton;
    public object SettingsInterfaceRoot => null;

    public FusionCompatibility CheckCompatibility(ITrackingDevice candidate, DeviceIdentity candidateIdentity)
    {
        if (candidate is null || ReferenceEquals(candidate, _owner))
            return new FusionCompatibility(
                FusionSupportLevel.Unsupported,
                "Cannot fuse a device with itself or a null candidate.");

        return candidate is SampleDevice
            ? new FusionCompatibility(
                FusionSupportLevel.Recommended,
                "Same-plugin SampleDevice supports deterministic dual-sensor joint averaging.")
            : new FusionCompatibility(
                FusionSupportLevel.Supported,
                "Supports generic ITrackingDevice joint averaging.");
    }

    public void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext)
    {
        if (sourceDevice is null || sourceContext is null || ReferenceEquals(sourceDevice, _owner))
            return;

        lock (_sync)
            _sources[sourceDevice] = sourceContext;
    }

    public void DetachSource(ITrackingDevice sourceDevice)
    {
        if (sourceDevice is null)
            return;

        lock (_sync)
            _sources.Remove(sourceDevice);
    }

    public void OnFusionUpdate(in FusionUpdateArgs args)
    {
        if (!_owner.IsInitialized)
            return;

        IFusionSourceContext[] sources;
        lock (_sync)
        {
            if (_sources.Count == 0)
                return;

            sources = [.. _sources.Values];
        }

        var joints = _owner.TrackedJoints;
        if (joints.Count == 0)
            return;

        var sampleCount = joints.Count;
        var posSum = new Vector3[sampleCount];
        var orientation = new Quaternion[sampleCount];
        var posConfSum = new float[sampleCount];
        var oriConfSum = new float[sampleCount];
        var contributorCount = new int[sampleCount];
        var sourceContributorCount = new int[sampleCount];
        var anyTracked = new bool[sampleCount];
        var anyInferred = new bool[sampleCount];
        var roleToIndex = new Dictionary<TrackedJointType, int>(sampleCount);

        for (var i = 0; i < sampleCount; i++)
        {
            var joint = joints[i];
            roleToIndex[joint.Role] = i;

            if (joint.TrackingState == TrackedJointState.StateNotTracked ||
                !SampleSimulation.IsFinite(joint.Position))
                continue;

            var q = SampleSimulation.IsValid(joint.Orientation)
                ? Quaternion.Normalize(joint.Orientation)
                : Quaternion.Identity;

            posSum[i] = joint.Position;
            orientation[i] = q;
            posConfSum[i] = Math.Clamp(joint.PositionConfidence, 0f, 1f);
            oriConfSum[i] = Math.Clamp(joint.OrientationConfidence, 0f, 1f);
            contributorCount[i] = 1;
            anyTracked[i] = joint.TrackingState == TrackedJointState.StateTracked;
            anyInferred[i] = joint.TrackingState == TrackedJointState.StateInferred;
        }

        Span<JointSample> buffer = stackalloc JointSample[64];
        foreach (var source in sources)
        {
            var copied = source.CopyLatestJoints(buffer);
            for (var s = 0; s < copied; s++)
            {
                var sample = buffer[s];
                if (sample.TrackingState == TrackedJointState.StateNotTracked ||
                    !SampleSimulation.IsFinite(sample.Position) ||
                    !roleToIndex.TryGetValue(sample.JointRole, out var idx))
                    continue;

                var sampleOrientation = SampleSimulation.IsValid(sample.Orientation)
                    ? Quaternion.Normalize(sample.Orientation)
                    : Quaternion.Identity;

                var count = contributorCount[idx] + 1;
                posSum[idx] += sample.Position;
                posConfSum[idx] += Math.Clamp(sample.PositionConfidence, 0f, 1f);
                oriConfSum[idx] += Math.Clamp(sample.OrientationConfidence, 0f, 1f);

                if (contributorCount[idx] == 0)
                {
                    orientation[idx] = sampleOrientation;
                }
                else
                {
                    if (Quaternion.Dot(orientation[idx], sampleOrientation) < 0f)
                        sampleOrientation = -sampleOrientation;

                    orientation[idx] = Quaternion.Normalize(
                        Quaternion.Slerp(orientation[idx], sampleOrientation, 1f / count));
                }

                contributorCount[idx] = count;
                sourceContributorCount[idx]++;
                if (sample.TrackingState == TrackedJointState.StateTracked)
                    anyTracked[idx] = true;
                else if (sample.TrackingState == TrackedJointState.StateInferred)
                    anyInferred[idx] = true;
            }
        }

        for (var i = 0; i < sampleCount; i++)
        {
            if (sourceContributorCount[i] == 0 || contributorCount[i] == 0)
                continue;

            var joint = joints[i];
            var invCount = 1f / contributorCount[i];
            joint.Position = posSum[i] * invCount;
            joint.Orientation = orientation[i];
            joint.PositionConfidence = Math.Clamp(posConfSum[i] * invCount, 0f, 1f);
            joint.OrientationConfidence = Math.Clamp(oriConfSum[i] * invCount, 0f, 1f);
            joint.TrackingState = anyTracked[i]
                ? TrackedJointState.StateTracked
                : anyInferred[i]
                    ? TrackedJointState.StateInferred
                    : TrackedJointState.StateNotTracked;
        }
    }

    public bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample)
    {
        fusedSample = default;
        return false;
    }
}
