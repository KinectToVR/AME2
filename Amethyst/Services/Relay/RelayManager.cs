using System.Runtime.InteropServices;
using System.Text;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Utils;

namespace Amethyst.Services.Relay;

public sealed class RelayManager
{
    public static RelayManager Instance { get; } = new();

    private readonly object _senderSync = new();
    private readonly Dictionary<string, ushort> _slotIdsByDeviceKey = new(StringComparer.OrdinalIgnoreCase);

    private ushort _nextSlotId = 1;
    private string _lastManifestFingerprint = string.Empty;
    private List<string> _lastAdvertisedDeviceNames = [];
    private int _activeSenderPort;
    private bool _activeSenderForceTcp;
    private string _activeSenderDisplayName = string.Empty;
    private bool _providerRegistered;

    private RelayManager()
    {
        Sender = new RelaySenderServer();
        ReceiverProvider = new RelayReceiverProvider();
        DiscoveryResponder = new RelayDiscoveryResponder(BuildDiscoveryBeacon);

        Sender.SignalJointRequested += (remoteDeviceKey, jointId) =>
        {
            if (OnSignalLocalDeviceJoint is not null)
            {
                OnSignalLocalDeviceJoint(remoteDeviceKey, jointId);
                return;
            }

            var dev = AppPlugins.GetDeviceByKeyOrGuid(remoteDeviceKey);
            dev?.SignalJoint(jointId);
        };

        Sender.ReconnectDeviceRequested += remoteDeviceKey =>
        {
            if (OnReconnectLocalDevice is not null)
            {
                OnReconnectLocalDevice(remoteDeviceKey);
                return;
            }

            var dev = AppPlugins.GetDeviceByKeyOrGuid(remoteDeviceKey);
            if (dev is not null)
                _ = dev.Initialize();
        };
    }

    public RelaySenderServer Sender { get; }
    public RelayReceiverProvider ReceiverProvider { get; }
    public RelayDiscoveryResponder DiscoveryResponder { get; }

    public Func<bool> IsSenderMode { get; set; } = () => false;
    public Func<RelaySenderSettings> GetSenderSettings { get; set; } = () => new RelaySenderSettings();
    public Func<List<RelayConnectionRecord>> GetConnections { get; set; } = () => [];
    public Action SaveSettings { get; set; } = () => { };

    public Action<string, int> OnSignalLocalDeviceJoint { get; set; }
    public Action<string> OnReconnectLocalDevice { get; set; }

    public async Task RegisterBuiltInProviderAsync()
    {
        if (_providerRegistered)
            return;
        _providerRegistered = true;

        ReceiverProvider.GetConnections = () => GetConnections();
        ReceiverProvider.SaveSettings = () => SaveSettings();

        AppPlugins.DeviceProvidersList[RelayReceiverProvider.PluginGuid] = ReceiverProvider;
        AppPlugins.DeviceSetupDataList[RelayReceiverProvider.PluginGuid] = new RelayCoreSetupData();

        var alreadyInList = AppPlugins.LoadAttemptedPluginsList.Any(p =>
            string.Equals(p.Guid, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase));
        if (!alreadyInList)
        {
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Name = "Tracking Relay",
                Guid = RelayReceiverProvider.PluginGuid,
                Publisher = "K2VR Team",
                Website = "https://k2vr.tech",
                Version = new Version(2, 0, 0, 0),
                PluginType = AppPlugins.PluginType.TrackingDevice,
                Status = AppPlugins.PluginLoadError.NoError
            });
        }

        await ReceiverProvider.OnLoad().ConfigureAwait(false);
        await AppPlugins.AttachDeviceProviderAsync(
            RelayReceiverProvider.PluginGuid,
            "Tracking Relay",
            string.Empty,
            new Version(2, 0, 0, 0),
            string.Empty,
            ReceiverProvider).ConfigureAwait(false);
    }

    public async Task SyncModeAsync()
    {
        var senderMode = IsSenderMode();
        var senderSettings = GetSenderSettings() ?? new RelaySenderSettings();

        if (senderMode)
        {
            var settingsDirty = false;
            if (string.IsNullOrWhiteSpace(senderSettings.InstanceId))
            {
                senderSettings.InstanceId = Guid.NewGuid().ToString("N");
                settingsDirty = true;
            }

            if (string.IsNullOrWhiteSpace(senderSettings.DisplayName))
            {
                senderSettings.DisplayName = Environment.MachineName;
                settingsDirty = true;
            }

            if (settingsDirty)
                SaveSettings();

            await ReceiverProvider.StopAllConnectionsAsync().ConfigureAwait(false);

            var needsRestart = !Sender.IsRunning ||
                               _activeSenderPort != senderSettings.Port ||
                               _activeSenderForceTcp != senderSettings.ForceTcpOnly ||
                               !string.Equals(_activeSenderDisplayName, senderSettings.DisplayName, StringComparison.Ordinal);

            if (needsRestart)
            {
                if (Sender.IsRunning)
                    await Sender.StopAsync().ConfigureAwait(false);

                Sender.Start(
                    senderSettings.InstanceId,
                    senderSettings.DisplayName,
                    senderSettings.Port,
                    senderSettings.ForceTcpOnly);

                _activeSenderPort = senderSettings.Port;
                _activeSenderForceTcp = senderSettings.ForceTcpOnly;
                _activeSenderDisplayName = senderSettings.DisplayName;
                _lastManifestFingerprint = string.Empty;
            }

            if (senderSettings.DiscoverableOnLan && Sender.IsRunning)
            {
                DiscoveryResponder.Start();
                DiscoveryResponder.SendAnnounce();
            }
            else
            {
                DiscoveryResponder.Stop();
            }
        }
        else
        {
            DiscoveryResponder.Stop();
            if (Sender.IsRunning)
                await Sender.StopAsync().ConfigureAwait(false);

            ReceiverProvider.StartAllConnections();
        }
    }

    public void PublishSenderFrame(IReadOnlyList<TrackingDevice> localDevices)
    {
        if (!Sender.IsRunning)
            return;

        var filtered = new List<TrackingDevice>();
        if (localDevices is not null)
        {
            foreach (var dev in localDevices)
            {
                if (dev is null || dev.Device is RelayRemoteDevice)
                    continue;
                filtered.Add(dev);
            }
        }

        var manifests = new List<RelayDeviceManifest>(filtered.Count);
        var snapshots = new List<RelayDeviceFrameSnapshot>(filtered.Count);
        var deviceNames = new List<string>(filtered.Count);
        var fpBuilder = new StringBuilder();

        lock (_senderSync)
        {
            foreach (var dev in filtered)
            {
                var slotId = GetOrAssignSlotIdLocked(dev.DeviceKey);
                var identity = dev.Identity;
                var variant = AppPlugins.DeviceSetupDataList.TryGetValue(dev.Guid, out var setupData)
                    ? setupData?.Variant
                    : null;

                var trackedJoints = dev.TrackedJoints;
                var jointDefs = new List<RelayJointDefinition>(trackedJoints.Count);
                var jointFrames = new RelayJointFrameData[trackedJoints.Count];
                var hasPhysics = dev.IsPhysicsOverrideEnabled;

                for (var i = 0; i < trackedJoints.Count; i++)
                {
                    var j = trackedJoints[i];
                    jointDefs.Add(new RelayJointDefinition(i, j.Name, (int)j.Role));
                    jointFrames[i] = new RelayJointFrameData(
                        role: (byte)j.Role,
                        trackingState: (byte)j.TrackingState,
                        confidence: j.PositionConfidence,
                        position: j.Position,
                        orientation: j.Orientation,
                        poseTimestampUs: j.PoseTimestampUs,
                        velocity: hasPhysics ? j.Velocity : default,
                        acceleration: hasPhysics ? j.Acceleration : default,
                        angularVelocity: hasPhysics ? j.AngularVelocity : default,
                        angularAcceleration: hasPhysics ? j.AngularAcceleration : default);
                }

                var displayName = dev.DisplayName;
                deviceNames.Add(displayName);

                manifests.Add(new RelayDeviceManifest(
                    SlotId: slotId,
                    RemoteDeviceKey: dev.DeviceKey,
                    DisplayName: displayName,
                    OriginPluginName: dev.Name ?? string.Empty,
                    VariantName: variant?.VariantName ?? string.Empty,
                    DeviceFamilyId: identity.DeviceFamilyId ?? string.Empty,
                    VariantId: identity.VariantId ?? string.Empty,
                    HardwareSerial: dev.Device.HardwareSerial ?? string.Empty,
                    IsFlipSupported: dev.IsFlipSupported,
                    IsAppOrientationSupported: dev.IsAppOrientationSupported,
                    IsPositionFilterBlockingEnabled: dev.IsPositionFilterBlockingEnabled,
                    IsPhysicsOverrideEnabled: dev.IsPhysicsOverrideEnabled,
                    DefaultRecommendedPreset: (int)dev.DefaultRecommendedPreset,
                    DeviceStatus: dev.DeviceStatus,
                    DeviceStatusString: dev.DeviceStatusString ?? string.Empty,
                    Joints: jointDefs));

                snapshots.Add(new RelayDeviceFrameSnapshot
                {
                    SlotId = slotId,
                    IsSkeletonTracked = dev.IsSkeletonTracked,
                    HasPhysics = hasPhysics,
                    Joints = jointFrames
                });

                fpBuilder.Append(slotId).Append('|')
                    .Append(dev.DeviceKey).Append('|')
                    .Append(displayName).Append('|')
                    .Append(dev.DeviceStatus).Append('|')
                    .Append(dev.DeviceStatusString).Append('|')
                    .Append(trackedJoints.Count).Append(';');
            }

            var fingerprint = fpBuilder.ToString();
            if (!string.Equals(fingerprint, _lastManifestFingerprint, StringComparison.Ordinal))
            {
                var namesChanged = !_lastAdvertisedDeviceNames.SequenceEqual(deviceNames, StringComparer.Ordinal);
                _lastManifestFingerprint = fingerprint;
                _lastAdvertisedDeviceNames = deviceNames;

                Sender.UpdateManifest(manifests);
                if (namesChanged && DiscoveryResponder.IsRunning)
                    DiscoveryResponder.SendAnnounce();
            }
        }

        if (snapshots.Count > 0)
            Sender.PublishFrame(snapshots);
    }

    public async Task ShutdownAsync()
    {
        try { DiscoveryResponder.Stop(); } catch (Exception ex) { Logger.Warn($"Relay discovery stop error: {ex.Message}"); }
        try { await Sender.StopAsync().ConfigureAwait(false); } catch (Exception ex) { Logger.Warn($"Relay sender stop error: {ex.Message}"); }
        try { await ReceiverProvider.StopAllConnectionsAsync().ConfigureAwait(false); } catch (Exception ex) { Logger.Warn($"Relay receiver stop error: {ex.Message}"); }
    }

    private ushort GetOrAssignSlotIdLocked(string deviceKey)
    {
        if (_slotIdsByDeviceKey.TryGetValue(deviceKey, out var existing))
            return existing;

        var assigned = _nextSlotId++;
        if (_nextSlotId == 0) _nextSlotId = 1;
        _slotIdsByDeviceKey[deviceKey] = assigned;
        return assigned;
    }

    private RelayDiscoveryBeacon BuildDiscoveryBeacon()
    {
        var settings = GetSenderSettings() ?? new RelaySenderSettings();
        List<string> devices;
        lock (_senderSync)
        {
            devices = [.. _lastAdvertisedDeviceNames];
        }

        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "Linux"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macOS"
            : RuntimeInformation.OSDescription;

        return new RelayDiscoveryBeacon(
            Op: RelayProtocol.DiscoveryBeaconOp,
            V: RelayProtocol.ProtocolVersion,
            Id: settings.InstanceId ?? string.Empty,
            Name: string.IsNullOrWhiteSpace(settings.DisplayName) ? Environment.MachineName : settings.DisplayName,
            Port: Sender.IsRunning ? Sender.BoundPort : settings.Port,
            Devices: devices,
            Os: os);
    }
}
