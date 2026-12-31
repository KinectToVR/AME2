using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Hosting;
using Amethyst.Contract;
using Amethyst.Models;
using Xunit;

namespace Amethyst.Tests.Core;

public class PluginDiscoveryTests
{
    [Fact]
    public void CatalogWithOnlyV3DeviceProviderExportIsAccepted()
    {
        using var catalog = new AssemblyCatalog(typeof(ProviderOnlyExport).Assembly);

        Assert.True(Amethyst.Models.CollectionExtensions.IsSupportedPluginCatalog(catalog));
    }
}

[Export(typeof(ITrackingDeviceProvider))]
public sealed class ProviderOnlyExport : ITrackingDeviceProvider
{
    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;
    public ObservableCollection<ITrackingDevice> Devices { get; } = [];
    public object ProviderSettingsRoot => null;
    public bool SupportsMultipleDevices => false;
    public Task OnLoad() => Task.CompletedTask;
    public Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default) =>
        Task.FromResult<ITrackingDevice>(null);
    public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default) =>
        Task.CompletedTask;
    public Task Shutdown() => Task.CompletedTask;
}
