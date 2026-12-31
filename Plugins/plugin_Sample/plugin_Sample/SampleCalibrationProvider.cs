using System.Numerics;
using Amethyst.Contract;

namespace plugin_Sample;

/// <summary>
///     Three-point rigid calibration for hosts that consume ITrackingDevice.CalibrationProvider.
/// </summary>
internal sealed class SampleCalibrationProvider : ICalibrationProvider
{
    private readonly IAmethystHost _host;
    private readonly object _sync = new();
    private readonly List<(string StepId, Vector3 Device, Vector3 Reference)> _samples = [];
    private IReadOnlyList<CalibrationStepDescriptor> _steps = [];

    internal SampleCalibrationProvider(IAmethystHost host)
    {
        _host = host;
    }

    public IReadOnlyList<CalibrationStepDescriptor> GetSteps(CalibrationContext context)
    {
        lock (_sync)
        {
            _samples.Clear();
            _steps =
            [
                CreateStep("station-left", "CalibrationStationLeft", "First station"),
                CreateStep("station-forward", "CalibrationStationForward", "Second station"),
                CreateStep("station-right", "CalibrationStationRight", "Third station")
            ];
            return _steps;
        }
    }

    public Task<bool> OnStepCapturedAsync(CalibrationSample sample, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || sample is null || sample.HmdPose is null) return Task.FromResult(false);
        var head = sample.RawDeviceJoints?.FirstOrDefault(joint => joint.JointRole == TrackedJointType.JointHead);
        if (head is null || head.Value.TrackingState == TrackedJointState.StateNotTracked ||
            !SampleSimulation.IsFinite(head.Value.Position) ||
            !SampleSimulation.IsFinite(sample.HmdPose.Value.Position)) return Task.FromResult(false);

        lock (_sync)
        {
            if (!_steps.Any(step => step.StepId == sample.StepId) ||
                _samples.Any(existing => existing.StepId == sample.StepId)) return Task.FromResult(false);
            _samples.Add((sample.StepId, head.Value.Position, sample.HmdPose.Value.Position));
        }

        return Task.FromResult(true);
    }

    public Task<CalibrationResult> FinalizeAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (ct.IsCancellationRequested || _samples.Count != 3)
                return Task.FromResult(Failure("CalibrationNeedSamples", "Three valid head/HMD samples are required."));

            var deviceEdges = new[] { _samples[1].Device - _samples[0].Device, _samples[2].Device - _samples[0].Device };
            var referenceEdges = new[] { _samples[1].Reference - _samples[0].Reference, _samples[2].Reference - _samples[0].Reference };
            if (Vector3.Cross(deviceEdges[0], deviceEdges[1]).LengthSquared() < 0.000001f ||
                Vector3.Cross(referenceEdges[0], referenceEdges[1]).LengthSquared() < 0.000001f)
                return Task.FromResult(Failure("CalibrationCollinear", "The three stations must not be collinear."));

            try
            {
                var rotation = RecoverRotation(_samples.Select(sample => sample.Device).ToArray(),
                    _samples.Select(sample => sample.Reference).ToArray());
                var deviceCentroid = (_samples[0].Device + _samples[1].Device + _samples[2].Device) / 3f;
                var referenceCentroid = (_samples[0].Reference + _samples[1].Reference + _samples[2].Reference) / 3f;
                var translation = referenceCentroid - Vector3.Transform(deviceCentroid, rotation);

                if (!SampleSimulation.IsValid(rotation) || !SampleSimulation.IsFinite(translation))
                    return Task.FromResult(Failure("CalibrationInvalid", "The recovered transform is invalid."));

                foreach (var sample in _samples)
                {
                    var error = Vector3.Distance(sample.Reference,
                        Vector3.Transform(sample.Device, rotation) + translation);
                    if (!float.IsFinite(error) || error > 0.05f)
                        return Task.FromResult(Failure("CalibrationMismatch",
                            "The samples do not describe one stable rigid transform. Keep both simulations synchronized and try again."));
                }

                return Task.FromResult(new CalibrationResult(true, new DeviceCalibrationTransform
                {
                    Rotation = Quaternion.Normalize(rotation),
                    Translation = translation,
                    Origin = Vector3.Zero,
                    IsFlipped = false,
                    IsCalibrated = true
                }));
            }
            catch (ArithmeticException)
            {
                return Task.FromResult(Failure("CalibrationInvalid", "The recovered transform is invalid."));
            }
        }
    }

    public Task CancelAsync()
    {
        lock (_sync) _samples.Clear();
        return Task.CompletedTask;
    }

    private CalibrationStepDescriptor CreateStep(string id, string key, string fallback)
    {
        return new CalibrationStepDescriptor(id,
            Text("CalibrationCaptureStatus", "Capture a stable head and headset pose"),
            Text(key, $"{fallback}: stand still, then capture. Use three non-collinear positions."),
            CalibrationCaptureTarget.PositionOnly, CalibrationCaptureMode.UserChoice, true,
            1.5, 0.015, 1.0);
    }

    private CalibrationResult Failure(string key, string fallback) =>
        new(false, null, Text(key, fallback));

    private string Text(string key, string fallback) => SampleText.Get(_host, key, fallback);

    private static Quaternion RecoverRotation(IReadOnlyList<Vector3> source, IReadOnlyList<Vector3> target)
    {
        var sourceBasis = CreateBasis(source[0], source[1], source[2]);
        var targetBasis = CreateBasis(target[0], target[1], target[2]);
        if (!Matrix4x4.Invert(sourceBasis, out var inverseSource))
            throw new ArithmeticException("Degenerate source basis.");

        // System.Numerics transforms row vectors, so each basis matrix stores its axes as rows.
        var rotationMatrix = inverseSource * targetBasis;
        var rotation = Quaternion.CreateFromRotationMatrix(rotationMatrix);
        return SampleSimulation.IsValid(rotation) ? Quaternion.Normalize(rotation) : Quaternion.Identity;
    }

    private static Matrix4x4 CreateBasis(Vector3 origin, Vector3 second, Vector3 third)
    {
        var x = Vector3.Normalize(second - origin);
        var orthogonal = third - origin - Vector3.Dot(third - origin, x) * x;
        if (orthogonal.LengthSquared() < 0.000001f) throw new ArithmeticException("Degenerate point basis.");
        var y = Vector3.Normalize(orthogonal);
        var z = Vector3.Cross(x, y);
        return new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }
}
