using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Amethyst.Pages;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentIcons.Common;
using plugin_OwoTrack;
using plugin_Sample;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the Devices page view model: the configured
///     device sidebar with its flat / grouped modes, the embedded device
///     configurator for 'Add device' and variant switching, and the
///     read-only binding summary with its quick unbind.
/// </summary>
public class DevicesPageTests
{
    private static int _loggerInitialized;

    static DevicesPageTests()
    {
        AppSettings.DoNotSaveSettings = true;
    }

    private static void EnsureLoggerInitialized()
    {
        // View constructors and localized-string lookups log, which throws
        // unless a log file was configured
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    /// <summary>
    ///     Swap in fresh settings and empty registries, and refresh the page
    ///     view model. Returns the previous state for the finally-restore.
    /// </summary>
    private static AppSettings Reset()
    {
        var previousSettings = AppData.Settings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.DeviceProvidersList.Clear();
        AppPlugins.DeviceSetupDataList.Clear();
        AppPlugins.DeviceWizardProviders.Clear();

        // Close any configurator a previous test left open: the view model
        // is shared and its transient state must not leak between tests
        DevicesPageViewModel.Instance.Configurator = null;
        DevicesPageViewModel.Instance.VariantSwitchTarget = null;

        AppData.Settings = new AppSettings();
        DevicesPageViewModel.Instance.Rebuild();
        return previousSettings;
    }

    private static void Restore(AppSettings previousSettings)
    {
        AppData.Settings = previousSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.DeviceProvidersList.Clear();
        AppPlugins.DeviceSetupDataList.Clear();
        AppPlugins.DeviceWizardProviders.Clear();

        DevicesPageViewModel.Instance.Configurator = null;
        DevicesPageViewModel.Instance.VariantSwitchTarget = null;

        DevicesPageViewModel.Instance.Rebuild();
    }

    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name = "Test device")
    {
        var stub = new StubDevice();
        stub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    private static TrackedJoint Joint(TrackedJointType role, Vector3 position) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = position,
        Orientation = Quaternion.Identity,
        TrackingState = TrackedJointState.StateTracked
    };

    // ------------------------------------------------------------------
    // Sidebar
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void SingleDeviceWithoutProviderSettingsRendersFlat()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTFLAT");
            AppData.Settings.ConfigureDevice(first);

            DevicesPageViewModel.Instance.Rebuild();
            var viewModel = DevicesPageViewModel.Instance;

            // A lone device of a provider without provider-level settings
            // needs no group chrome
            Assert.True(viewModel.IsSingleFlatMode);
            Assert.Single(viewModel.FlatRows);
            Assert.Single(viewModel.Groups);
            Assert.False(viewModel.Groups[0].HasProviderSettings);
            Assert.False(viewModel.ShowEmptyState);

            Assert.Same(first, viewModel.SelectedDevice);

            // The device is configured and active: it has its record in
            // settings, enabled in the active profile
            var record = Assert.Single(AppData.Settings.ConfiguredDevices);
            Assert.Equal("TESTFLAT", record.PluginId);
            Assert.Equal(record.DeviceKey, Assert.Single(AppData.Settings.ActiveProfile.ActiveDeviceKeys));

            // Active instances carry no badge: they are simply enabled
            Assert.False(viewModel.FlatRows[0].HasBadge);
            Assert.True(viewModel.FlatRows[0].IsSelected);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void MultipleDevicesGroupUnderProviderHeaders()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (firstWrapper, _) = RegisterDevice("TESTBASE1", "First device");
            var (secondWrapper, _) = RegisterDevice("TESTOVR1", "Second device");
            AppData.Settings.ConfigureDevice(firstWrapper);
            AppData.Settings.ConfigureDevice(secondWrapper);

            DevicesPageViewModel.Instance.Rebuild();
            var viewModel = DevicesPageViewModel.Instance;

            Assert.False(viewModel.IsSingleFlatMode);
            Assert.Equal(2, viewModel.Groups.Count);
            Assert.Equal(2, viewModel.FlatRows.Count);

            // The first configured device is selected first; both are
            // active instances of their providers
            Assert.Same(firstWrapper, viewModel.SelectedDevice);
            Assert.Same(secondWrapper, viewModel.FlatRows[1].Device);
            Assert.False(viewModel.FlatRows[0].HasBadge);
            Assert.False(viewModel.FlatRows[1].HasBadge);

            // Two configured devices unlock the fusion entry point
            Assert.True(viewModel.ShowFuseEntry);

            // Disabling an instance in the active profile hides it from the sidebar
            // instead of showing a Disabled badge
            AppData.Settings.SetDeviceActive(secondWrapper, false);
            viewModel.Rebuild();

            var remainingRow = Assert.Single(viewModel.FlatRows);
            Assert.Same(firstWrapper, remainingRow.Device);
            Assert.False(remainingRow.HasBadge);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void CollidingInstanceNamesGetExplorerStyleSuffixes()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // Three configured instances sharing their plugin name
            var (first, _) = RegisterDevice("TESTNAME-A", "OwoTrack");
            var (second, _) = RegisterDevice("TESTNAME-B", "OwoTrack");
            var (third, _) = RegisterDevice("TESTNAME-C", "OwoTrack");
            AppData.Settings.ConfigureDevice(first);
            AppData.Settings.ConfigureDevice(second);
            AppData.Settings.ConfigureDevice(third);

            DevicesPageViewModel.Instance.Rebuild();
            var viewModel = DevicesPageViewModel.Instance;

            // Explorer-style: the first keeps the name, the rest get "(n)"
            Assert.Equal(3, viewModel.FlatRows.Count);
            Assert.Equal("OwoTrack", viewModel.FlatRows[0].DisplayName);
            Assert.Equal("OwoTrack (1)", viewModel.FlatRows[1].DisplayName);
            Assert.Equal("OwoTrack (2)", viewModel.FlatRows[2].DisplayName);

            // Grouped mode shows the same names; the detail header follows
            // the selected instance
            Assert.Equal("OwoTrack (1)", viewModel.Groups[1].Rows[0].DisplayName);
            viewModel.SelectDevice(second);
            Assert.Equal("OwoTrack (1)", viewModel.SelectedDisplayName);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void EmptyStateShowsWhenNothingIsConfigured()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = DevicesPageViewModel.Instance;
            Assert.Empty(viewModel.FlatRows);
            Assert.True(viewModel.ShowEmptyState);
            Assert.Null(viewModel.SelectedDevice);

            // The page renders the empty state, hides the sidebar list,
            // and still offers the 'Add device' card
            var page = new Devices();
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            try
            {
                window.Show();

                Assert.True(page.EmptyStatePanel.IsVisible);
                Assert.False(page.FlatSidebarList.IsVisible);
                Assert.NotNull(page.AddDeviceCard);
                Assert.True(page.AddDeviceCard.IsVisible);

                // Constructing the page registers its tour tips
                Assert.Same(page.DevicesListTeachingTip, Shared.TeachingTips.DevicesPage.DevicesListTeachingTip);
                Assert.Same(page.DeviceControlsTeachingTip, Shared.TeachingTips.DevicesPage.DeviceControlsTeachingTip);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void PageRendersFlatSidebarAndDetailPaneForOneDevice()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTPAGE");
            AppData.Settings.ConfigureDevice(wrapper);

            var page = new Devices();
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            try
            {
                window.Show();

                Assert.True(page.FlatSidebarList.IsVisible);
                Assert.Single(page.FlatSidebarList.Items);
                Assert.True(page.DetailsPanel.IsVisible);
                Assert.False(page.EmptyStatePanel.IsVisible);
                Assert.False(page.ViewModel.ShowConfigurator);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Embedded configurator: add flow
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task AddDeviceFlowActivatesTheFirstConfiguredDevice()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTADD", "Addable device");
            AppPlugins.DeviceProvidersList["TESTADD"] = new StubProvider(wrapper.Device);

            var viewModel = DevicesPageViewModel.Instance;
            Assert.True(viewModel.ShowEmptyState);

            viewModel.AddDeviceCommand.Execute(null);
            Assert.NotNull(viewModel.Configurator);
            Assert.True(viewModel.ShowConfigurator);
            Assert.False(viewModel.ShowDeviceDetails);
            Assert.Single(viewModel.Configurator.Families);

            // Selecting the (single) family auto-selects its variant
            viewModel.Configurator.SelectFamily(viewModel.Configurator.Families[0]);
            Assert.NotNull(viewModel.Configurator.SelectedVariant);
            Assert.True(viewModel.Configurator.CanConfirm);
            Assert.True(viewModel.CanConfirmConfigurator);

            await viewModel.ConfirmConfiguratorCommand.ExecuteAsync(null);

            // The added device lands as a configured, active instance; the
            // configurator closes, and the sidebar selects the new device
            var record = Assert.Single(AppData.Settings.ConfiguredDevices);
            Assert.Equal("TESTADD", record.PluginId);
            Assert.Equal(record.DeviceKey, Assert.Single(AppData.Settings.ActiveProfile.ActiveDeviceKeys));
            Assert.Null(viewModel.Configurator);
            Assert.Single(viewModel.FlatRows);
            Assert.Same(wrapper, viewModel.SelectedDevice);
            Assert.True(viewModel.ShowDeviceDetails);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task AddDeviceFlowConfiguresFurtherDevicesAsActiveInstances()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTBASE2", "First device");
            var (second, _) = RegisterDevice("TESTOVR2", "Second device");
            AppData.Settings.ConfigureDevice(first);
            AppPlugins.DeviceProvidersList["TESTOVR2"] = new StubProvider(second.Device);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            viewModel.AddDeviceCommand.Execute(null);
            var configurator = viewModel.Configurator;
            Assert.NotNull(configurator);
            configurator.SelectFamily(configurator.Families[0]);
            await viewModel.ConfirmConfiguratorCommand.ExecuteAsync(null);

            // The second device is another active instance: the first one
            // keeps its leading (automatic-binding) position
            Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);
            Assert.Equal("TESTBASE2", AppData.Settings.ConfiguredDevices[0].PluginId);
            Assert.Equal(2, AppData.Settings.ActiveProfile.ActiveDeviceKeys.Count);
            Assert.Equal(2, viewModel.Groups.Count);
            Assert.Same(second, viewModel.SelectedDevice);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task UnregisteredStaticProviderCreatesAndPersistsItsFirstDevice()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var stub = new StubDevice();
            stub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, Vector3.Zero));
            AppPlugins.DeviceProvidersList["TESTMANUAL"] = new StubProvider(stub);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.AddDeviceCommand.Execute(null);
            viewModel.Configurator.SelectFamily(viewModel.Configurator.Families.Single());

            Assert.True(viewModel.Configurator.SelectedVariant.IsSupported);
            await viewModel.ConfirmConfiguratorCommand.ExecuteAsync(null);

            var record = Assert.Single(AppData.Settings.ConfiguredDevices);
            Assert.Equal("TESTMANUAL", record.PluginId);
            Assert.Equal(record.DeviceKey, Assert.Single(AppData.Settings.ActiveProfile.ActiveDeviceKeys));
            Assert.NotNull(AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey));
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void FlipIsStoredIndependentlyForEachConfiguredInstance()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTFLIP1");
            var (second, _) = RegisterDevice("TESTFLIP2");
            AppData.Settings.ConfigureDevice(first, flipEnabled: false);
            AppData.Settings.ConfigureDevice(second, flipEnabled: true);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();
            viewModel.SelectDevice(first);
            Assert.False(viewModel.IsFlipEnabled);
            viewModel.SelectDevice(second);
            Assert.True(viewModel.IsFlipEnabled);

            viewModel.IsFlipEnabled = false;
            Assert.False(AppData.Settings.GetConfiguredDevice(second.DeviceKey).FlipEnabled);
            Assert.False(AppData.Settings.GetConfiguredDevice(first.DeviceKey).FlipEnabled);

            viewModel.IsFlipEnabled = true;
            viewModel.SelectDevice(first);
            Assert.False(viewModel.IsFlipEnabled);
            Assert.True(AppData.Settings.GetConfiguredDevice(second.DeviceKey).FlipEnabled);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task ConfiguredSingleDeviceProviderIsNotAddableAgain()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // The provider is configured and cannot manage more than one
            // device: it must not be addable a second time
            var (wrapper, _) = RegisterDevice("TESTGATE", "Gated device");
            AppData.Settings.ConfigureDevice(wrapper);
            AppPlugins.DeviceProvidersList["TESTGATE"] = new StubProvider(wrapper.Device);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            viewModel.AddDeviceCommand.Execute(null);
            Assert.NotNull(viewModel.Configurator);

            viewModel.Configurator.SelectFamily(viewModel.Configurator.Families[0]);

            Assert.NotNull(viewModel.Configurator.SelectedVariant);
            Assert.False(viewModel.Configurator.SelectedVariant.IsSupported);
            Assert.False(viewModel.Configurator.CanConfirm);
            Assert.False(viewModel.CanConfirmConfigurator);

            // The blocker is concrete: the single instance is already spent
            Assert.Equal(DeviceUnsupportedReason.AlreadyConfigured,
                viewModel.Configurator.SelectedVariant.UnsupportedReason);
            Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/AlreadyConfigured"),
                viewModel.Configurator.SelectedVariantUnsupportedText);

            // Confirming an unsupported selection is a no-op: no extra record
            await viewModel.ConfirmConfiguratorCommand.ExecuteAsync(null);
            Assert.NotNull(viewModel.Configurator);
            Assert.Single(AppData.Settings.ConfiguredDevices);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void UndiscoveredDynamicHubProviderIsNotAddable()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // The hub provider reports no discovered instance: its Devices
            // collection is empty and no wrapper was ever registered
            AppPlugins.DeviceProvidersList["TESTHUB"] = new StubProvider(
                null, DeviceDiscoveryMode.DynamicHub);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            viewModel.AddDeviceCommand.Execute(null);
            Assert.NotNull(viewModel.Configurator);

            viewModel.Configurator.SelectFamily(viewModel.Configurator.Families[0]);

            Assert.NotNull(viewModel.Configurator.SelectedVariant);
            Assert.False(viewModel.Configurator.SelectedVariant.IsSupported);
            Assert.False(viewModel.Configurator.CanConfirm);

            // The blocker is concrete: nothing of this type was detected
            Assert.Equal(DeviceUnsupportedReason.NotDiscovered,
                viewModel.Configurator.SelectedVariant.UnsupportedReason);
            Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/NotDiscovered"),
                viewModel.Configurator.SelectedVariantUnsupportedText);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Embedded configurator: variant switching
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task VariantSwitchReplacesTheConfiguredDeviceInPlace()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (oldWrapper, _) = RegisterDevice("TESTV1", "Variant one");
            var (newWrapper, _) = RegisterDevice("TESTV2", "Variant two");
            AppData.Settings.ConfigureDevice(oldWrapper);

            AppPlugins.DeviceProvidersList["TESTV1"] = new StubProvider(oldWrapper.Device);
            AppPlugins.DeviceProvidersList["TESTV2"] = new StubProvider(newWrapper.Device);
            AppPlugins.DeviceSetupDataList["TESTV1"] = new StubSetupData(new StubVariantMetadata("fam.test"));
            AppPlugins.DeviceSetupDataList["TESTV2"] = new StubSetupData(new StubVariantMetadata("fam.test"));

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            // Two loaded variants of one family unlock variant switching
            Assert.True(viewModel.ShowVariantSwitch);

            viewModel.SwitchVariantCommand.Execute(null);

            // The configurator opens in variant-switch mode, with the family
            // preselected so a single remaining variant is ready at once
            Assert.NotNull(viewModel.Configurator);
            Assert.Same(oldWrapper, viewModel.VariantSwitchTarget);
            Assert.NotNull(viewModel.Configurator.SelectedFamily);
            Assert.True(viewModel.CanConfirmConfigurator);

            await viewModel.ConfirmConfiguratorCommand.ExecuteAsync(null);

            // The old device is replaced in its configured role, never
            // duplicated: one configured device, still active
            var record = Assert.Single(AppData.Settings.ConfiguredDevices);
            Assert.Equal("TESTV2", record.PluginId);
            Assert.Equal(record.DeviceKey, Assert.Single(AppData.Settings.ActiveProfile.ActiveDeviceKeys));
            Assert.Single(viewModel.FlatRows);
            Assert.Same(newWrapper, viewModel.SelectedDevice);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Binding summary
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void BindingSummaryListsExplicitTrackersAndUnbindClearsThem()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (firstWrapper, _) = RegisterDevice("TESTBASE3", "First device");
            var (secondWrapper, _) = RegisterDevice("TESTOVR3", "Second device");
            AppData.Settings.ConfigureDevice(firstWrapper);
            AppData.Settings.ConfigureDevice(secondWrapper);

            // One waist tracker explicitly bound to the second device's
            // joint, one left in the primary device's care
            var explicitBound = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial",
                IsActiveEnabled = true,

                // Both channels come from the second device's waist joint.
                // The stub's serial falls back to its GUID ("TESTOVR3").
                PositionSource = new JointSourceRef
                {
                    PluginId = "TESTOVR3", Serial = "TESTOVR3",
                    JointRole = TrackedJointType.JointSpineWaist
                },
                OrientationSource = new JointSourceRef
                {
                    PluginId = "TESTOVR3", Serial = "TESTOVR3",
                    JointRole = TrackedJointType.JointSpineWaist
                }
            };
            var plain = new AppTracker
            {
                Role = TrackerType.TrackerLeftFoot, Serial = "foot-serial",
                IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(explicitBound);
            AppData.Settings.Trackers.Add(plain);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            // Second device: exactly the tracker explicitly bound to it
            viewModel.SelectDevice(secondWrapper);
            var explicitRow = Assert.Single(viewModel.ActiveBindings);
            Assert.Same(explicitBound, explicitRow.Tracker);
            Assert.True(explicitRow.IsExplicitBinding);

            // Quick unbind clears the explicit binding
            viewModel.UnbindTrackerCommand.Execute(explicitRow);
            Assert.Null(explicitBound.PositionSource);
            Assert.Null(explicitBound.OrientationSource);
            Assert.Empty(viewModel.ActiveBindings);

            // Primary device: both active trackers, now none explicit
            viewModel.SelectDevice(firstWrapper);
            Assert.Equal(2, viewModel.ActiveBindings.Count);
            Assert.All(viewModel.ActiveBindings, row => Assert.False(row.IsExplicitBinding));
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // External refresh + connection controls
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void NotifyExternalChangePicksUpNewlyConfiguredDevices()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTEXT", "First device");
            AppData.Settings.ConfigureDevice(first);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();
            Assert.Single(viewModel.FlatRows);

            // Another component configures an instance behind the page's back
            var (extra, _) = RegisterDevice("TESTEXT2", "Extra device");
            AppData.Settings.ConfigureDevice(extra);

            DevicesPageViewModel.NotifyExternalChange();

            Assert.Equal(2, viewModel.FlatRows.Count);
            Assert.False(viewModel.IsSingleFlatMode);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task ReconnectCommandInitializesTheSelectedDevice()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, stub) = RegisterDevice("TESTCONN", "Reconnectable device");
            AppData.Settings.ConfigureDevice(wrapper);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            await viewModel.DisconnectDeviceCommand.ExecuteAsync(null);
            Assert.False(stub.IsInitialized);

            await viewModel.ReconnectDeviceCommand.ExecuteAsync(null);

            Assert.True(stub.IsInitialized);
            Assert.False(viewModel.IsBusyState);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Device-provided settings refresh, removal, and owoTrackVR port probe
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void SwitchingSelectedDeviceUpdatesDeviceProvidedSettingsHost()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var settingsA = new TextBlock { Text = "Settings A" };
            var settingsB = new TextBlock { Text = "Settings B" };

            var (first, stubA) = RegisterDevice("TESTSET-A", "Device A");
            var (second, stubB) = RegisterDevice("TESTSET-B", "Device B");
            stubA.SettingsRoot = settingsA;
            stubB.SettingsRoot = settingsB;

            AppData.Settings.ConfigureDevice(first);
            AppData.Settings.ConfigureDevice(second);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            var notifiedProps = new List<string>();
            void OnPropChanged(object _, System.ComponentModel.PropertyChangedEventArgs args) =>
                notifiedProps.Add(args.PropertyName);

            viewModel.PropertyChanged += OnPropChanged;
            try
            {
                var page = new Devices();
                var window = new Window { Content = page, Width = 1200, Height = 800 };
                try
                {
                    window.Show();
                    Assert.Same(settingsA, page.DeviceSettingsHost.Content);

                    viewModel.SelectDevice(second);
                    Assert.Contains(nameof(DevicesPageViewModel.SelectedSettingsRoot), notifiedProps);
                    Assert.Same(settingsB, page.DeviceSettingsHost.Content);
                }
                finally
                {
                    window.Close();
                }

                // Re-mounting a fresh Devices page after closing the previous window must not throw
                var secondPage = new Devices();
                var secondWindow = new Window { Content = secondPage, Width = 1200, Height = 800 };
                try
                {
                    secondWindow.Show();
                    Assert.Same(settingsB, secondPage.DeviceSettingsHost.Content);
                }
                finally
                {
                    secondWindow.Close();
                }
            }
            finally
            {
                viewModel.PropertyChanged -= OnPropChanged;
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task RemoveDeviceClearsSettingsBindingsAndSelectsNext()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTREM-1", "First device");
            var (second, stub2) = RegisterDevice("TESTREM-2", "Second device");
            stub2.IsInitialized = true;

            AppData.Settings.ConfigureDevice(first);
            AppData.Settings.ConfigureDevice(second);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist,
                Serial = "waist-rem",
                IsActiveEnabled = true,
                PositionSource = new JointSourceRef
                {
                    PluginId = second.Guid,
                    Serial = second.Serial,
                    JointRole = TrackedJointType.JointSpineWaist
                },
                OrientationSource = new JointSourceRef
                {
                    PluginId = second.Guid,
                    Serial = second.Serial,
                    JointRole = TrackedJointType.JointSpineWaist
                },
                Fusion = new JointFusionConfig
                {
                    Model = FusionModelType.HostPriorityFallback,
                    PositionSources =
                    [
                        new JointSourceRef { PluginId = first.Guid, Serial = first.Serial, JointRole = TrackedJointType.JointSpineWaist },
                        new JointSourceRef { PluginId = second.Guid, Serial = second.Serial, JointRole = TrackedJointType.JointSpineWaist }
                    ]
                }
            };
            AppData.Settings.Trackers.Add(tracker);

            var fusionRecord = new DeviceFusionRecord
            {
                Id = "fus-rem-1",
                TargetDeviceKey = first.DeviceKey,
                NativeFusionId = "native",
                AttachedSourceDeviceKeys = [second.DeviceKey],
                Enabled = true
            };
            AppData.Settings.DeviceFusions.Add(fusionRecord);
            AppData.Settings.ActiveProfile.EnabledDeviceFusionIds.Add(fusionRecord.Id);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();
            viewModel.SelectDevice(second);

            await viewModel.RemoveDeviceCommand.ExecuteAsync(second);

            Assert.False(stub2.IsInitialized);
            var remaining = Assert.Single(AppData.Settings.ConfiguredDevices);
            Assert.Equal(first.DeviceKey, remaining.DeviceKey);
            Assert.DoesNotContain(second.DeviceKey, AppData.Settings.ActiveProfile.ActiveDeviceKeys);
            Assert.Null(tracker.PositionSource);
            Assert.Null(tracker.OrientationSource);
            Assert.Null(tracker.Fusion);
            Assert.Empty(AppData.Settings.DeviceFusions);
            Assert.DoesNotContain(fusionRecord.Id, AppData.Settings.ActiveProfile.EnabledDeviceFusionIds);
            Assert.Same(first, viewModel.SelectedDevice);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task DisconnectButtonArmsRemoveWithDebounceAndAutoRevert()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, stub1) = RegisterDevice("TESTARM-1", "Armable device 1");
            var (second, stub2) = RegisterDevice("TESTARM-2", "Armable device 2");
            stub1.IsInitialized = true;
            stub2.IsInitialized = true;
            AppData.Settings.ConfigureDevice(first);
            AppData.Settings.ConfigureDevice(second);

            var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
            var confirmResult = false;
            var confirmCalls = 0;
            var page = new Devices
            {
                NowProvider = () => now,
                RemoveDebounceDuration = TimeSpan.FromMilliseconds(500),
                RemoveRevertDuration = TimeSpan.FromSeconds(3),
                ConfirmRemoveDeviceAsync = _ =>
                {
                    confirmCalls++;
                    return Task.FromResult(confirmResult);
                }
            };

            var window = new Window { Content = page, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                Assert.False(page.IsRemoveArmed);
                Assert.Equal(Symbol.PlugDisconnected, page.DisconnectDeviceIcon.Symbol);

                // First click: disconnects and arms X remove button
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(stub1.IsInitialized);
                Assert.True(page.IsRemoveArmed);
                Assert.Equal(Symbol.Dismiss, page.DisconnectDeviceIcon.Symbol);
                Assert.Equal(
                    Translator.Get.String("/DevicesPage/Buttons/Remove/ToolTip"),
                    ToolTip.GetTip(page.DisconnectDeviceButton));

                // Click within 500 ms debounce: ignored, no confirmation dialog shown
                now = now.AddMilliseconds(200);
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.True(page.IsRemoveArmed);
                Assert.Equal(0, confirmCalls);
                Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);

                // Click after 500 ms when user cancels confirmation: device stays configured, button resets
                now = now.AddMilliseconds(400);
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, confirmCalls);
                Assert.False(page.IsRemoveArmed);
                Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);

                // Verify auto-revert while 2 devices are configured
                page.RemoveRevertDuration = TimeSpan.FromMilliseconds(250);
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(page.IsRemoveArmed);

                for (var attempt = 0; attempt < 15 && page.IsRemoveArmed; attempt++)
                {
                    await Task.Delay(80);
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.False(page.IsRemoveArmed);
                Assert.Equal(Symbol.PlugDisconnected, page.DisconnectDeviceIcon.Symbol);
                Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);

                // Arm again, pass debounce, and confirm removal -> device is removed
                page.RemoveRevertDuration = TimeSpan.FromSeconds(3);
                confirmResult = true;
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(page.IsRemoveArmed);

                now = now.AddMilliseconds(600);
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(2, confirmCalls);
                Assert.False(page.IsRemoveArmed);
                Assert.Equal(Symbol.PlugDisconnected, page.DisconnectDeviceIcon.Symbol);
                var remaining = Assert.Single(AppData.Settings.ConfiguredDevices);
                Assert.Equal(second.DeviceKey, remaining.DeviceKey);

                // With only 1 device left, Disconnect shuts it down without arming X
                page.DisconnectDeviceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(stub2.IsInitialized);
                Assert.False(page.IsRemoveArmed);
                Assert.Equal(Symbol.PlugDisconnected, page.DisconnectDeviceIcon.Symbol);
                Assert.Single(AppData.Settings.ConfiguredDevices);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task CannotRemoveLastDeviceOrLeaveOnlyEmptyOrReadOnlyDevices()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = DevicesPageViewModel.Instance;

            // 1. Single configured device cannot be removed
            var (usable, _) = RegisterDevice("TESTGUARD-USABLE", "Usable device");
            AppData.Settings.ConfigureDevice(usable);
            viewModel.Rebuild();

            Assert.False(viewModel.CanRemoveDevice(usable));
            Assert.False(viewModel.CanRemoveSelectedDevice);
            Assert.False(viewModel.FlatRows[0].CanRemove);

            await viewModel.RemoveDeviceCommand.ExecuteAsync(usable);
            Assert.Single(AppData.Settings.ConfiguredDevices);

            // 2. Usable + empty (0 joints): cannot remove usable, CAN remove empty
            var emptyStub = new StubDevice();
            var emptyWrapper = new TrackingDevice("Empty device", "TESTGUARD-EMPTY", "", new Version(1, 0), emptyStub);
            AppPlugins.RegisterDeviceWrapper("TESTGUARD-EMPTY", emptyWrapper);
            AppData.Settings.ConfigureDevice(emptyWrapper);
            viewModel.Rebuild();

            Assert.False(viewModel.CanRemoveDevice(usable));
            Assert.True(viewModel.CanRemoveDevice(emptyWrapper));

            await viewModel.RemoveDeviceCommand.ExecuteAsync(usable);
            Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);

            await viewModel.RemoveDeviceCommand.ExecuteAsync(emptyWrapper);
            Assert.Single(AppData.Settings.ConfiguredDevices);

            // 3. Usable + placeholder-only ("INVALID" joint, like disconnected PSMove):
            //    cannot remove usable, and ShowNoJointsWarning activates when initialized without error
            var invalidStub = new StubDevice { IsInitialized = true };
            invalidStub.TrackedJoints.Add(new TrackedJoint { Name = "INVALID", Role = TrackedJointType.JointManual });
            var invalidWrapper = new TrackingDevice("Placeholder device", "TESTGUARD-INVALID", "", new Version(1, 0), invalidStub);
            AppPlugins.RegisterDeviceWrapper("TESTGUARD-INVALID", invalidWrapper);
            AppData.Settings.ConfigureDevice(invalidWrapper);
            viewModel.Rebuild();

            Assert.False(viewModel.CanRemoveDevice(usable));
            Assert.True(viewModel.CanRemoveDevice(invalidWrapper));
            viewModel.SelectDevice(invalidWrapper);
            Assert.True(viewModel.ShowNoJointsWarning);

            await viewModel.RemoveDeviceCommand.ExecuteAsync(invalidWrapper);
            Assert.Single(AppData.Settings.ConfiguredDevices);

            // 4. Usable + read-only source: cannot remove usable, CAN remove read-only
            var readOnlyStub = new StubDevice { IsReadOnlySource = true };
            readOnlyStub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, Vector3.Zero));
            var readOnlyWrapper = new TrackingDevice("ReadOnly tap", "TESTGUARD-RO", "", new Version(1, 0), readOnlyStub);
            AppPlugins.RegisterDeviceWrapper("TESTGUARD-RO", readOnlyWrapper);
            AppData.Settings.ConfigureDevice(readOnlyWrapper);
            viewModel.Rebuild();

            Assert.False(viewModel.CanRemoveDevice(usable));
            Assert.True(viewModel.CanRemoveDevice(readOnlyWrapper));

            await viewModel.RemoveDeviceCommand.ExecuteAsync(usable);
            Assert.Equal(2, AppData.Settings.ConfiguredDevices.Count);

            await viewModel.RemoveDeviceCommand.ExecuteAsync(readOnlyWrapper);
            Assert.Single(AppData.Settings.ConfiguredDevices);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task OwoTrackProviderSkipsOccupiedUdpPorts()
    {
        EnsureLoggerInitialized();

        // 1. Real OS probe detects a bound UDP socket as unavailable
        using (var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            var boundPort = ((IPEndPoint)blocker.Client.LocalEndPoint).Port;
            Assert.False(OwoTrackProvider.IsUdpPortAvailable(boundPort));
        }

        // 2. Provider skips ports reported unavailable by the probe when creating new instances
        var provider = new OwoTrackProvider
        {
            PortAvailabilityProbe = port => port is not 6969 and not 6970
        };

        try
        {
            var created = Assert.IsType<OwoTrack>(await provider.CreateDeviceAsync());
            Assert.Equal(6971, created.Port);
            Assert.Equal("owotrack-6971", created.Serial);
        }
        finally
        {
            await provider.Shutdown();
        }
    }

    [AvaloniaFact]
    public void PrimaryDeviceTeachingTipTriggersOnlyWhenGoingFromOneToTwoDevices()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (first, _) = RegisterDevice("TESTTIP-1", "Device 1");
            var (second, _) = RegisterDevice("TESTTIP-2", "Device 2");
            var (third, _) = RegisterDevice("TESTTIP-3", "Device 3");
            AppData.Settings.ConfigureDevice(first);

            var page = new Devices();
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.False(page.PrimaryDeviceTeachingTip.IsOpen);

                // 1 -> 2 devices: TeachingTip opens once
                AppData.Settings.ConfigureDevice(second);
                DevicesPageViewModel.Instance.Rebuild();
                Dispatcher.UIThread.RunJobs();
                Assert.True(page.PrimaryDeviceTeachingTip.IsOpen);
                Assert.Equal(1, page.PrimaryDeviceTipShownCount);

                // Adding a 3rd device (2 -> 3): must NOT trigger the TeachingTip again
                AppData.Settings.ConfigureDevice(third);
                DevicesPageViewModel.Instance.Rebuild();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, page.PrimaryDeviceTipShownCount);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void LargeDialogBackdropCoversTitlebarWithoutBlockingTitlebarHitTest()
    {
        EnsureLoggerInitialized();

        var dialog = new LargeDialog { Child = new Border { Width = 300, Height = 200 } };
        var window = new Window { Content = dialog, Width = 900, Height = 600 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.False(dialog.Backdrop.IsHitTestVisible);
            Assert.Equal(new Thickness(0), dialog.Backdrop.Margin);

            Assert.True(dialog.BackdropHitArea.IsHitTestVisible);
            Assert.Equal(new Thickness(0, 36, 0, 0), dialog.BackdropHitArea.Margin);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LoadOrMigrateSynthesizesDefaultProfilePreservingDevicesWhenAllProfilesDeleted()
    {
        EnsureLoggerInitialized();
        var tempPath = Path.Combine(Path.GetTempPath(), $"amethyst_empty_profiles_{Guid.NewGuid():N}.json");
        try
        {
            // 1. All profiles deleted from JSON while ConfiguredDevices and enabled Trackers remain
            var seeded = AppSettings.CreateDefaults();
            seeded.ConfiguredDevices.Add(new ConfiguredDeviceRecord
            {
                PluginId = "TEST-PLUGIN",
                Serial = "dev-1"
            });
            seeded.Profiles.Clear();
            AppSettings.Save(seeded, tempPath);

            var result = AppSettings.LoadOrMigrate(tempPath);
            Assert.Equal(SettingsLoadOutcome.LoadedCurrent, result.Outcome);
            var profile = Assert.Single(result.Settings.Profiles);
            Assert.Equal("default", profile.Id);
            Assert.Equal("default", result.Settings.ActiveProfileId);
            Assert.Contains("TEST-PLUGIN::dev-1", profile.ActiveDeviceKeys);
            Assert.NotEmpty(profile.EnabledTrackerSerials);

            // 2. Dangling ActiveProfileId pointing to a deleted profile syncs to surviving profile
            var seededDangling = AppSettings.CreateDefaults();
            seededDangling.Profiles.Clear();
            seededDangling.Profiles.Add(new TrackingProfile { Id = "custom-only", DisplayName = "Custom" });
            seededDangling.ActiveProfileId = "deleted-id";
            AppSettings.Save(seededDangling, tempPath);

            var danglingResult = AppSettings.LoadOrMigrate(tempPath);
            Assert.Equal("custom-only", danglingResult.Settings.ActiveProfileId);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [AvaloniaFact]
    public async Task ProfileSwitchShutsDownOutgoingDevicesInitializesIncomingAndHidesInactive()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (devA, stubA) = RegisterDevice("TESTPROF-A", "Device A");
            var (devB, stubB) = RegisterDevice("TESTPROF-B", "Device B");
            stubA.IsInitialized = true;
            stubB.IsInitialized = false;

            AppData.Settings.ConfigureDevice(devA, activate: true);
            AppData.Settings.ConfigureDevice(devB, activate: false);

            var profileB = new TrackingProfile
            {
                Id = "profile-b",
                DisplayName = "Profile B",
                ActiveDeviceKeys = [devB.DeviceKey]
            };
            AppData.Settings.Profiles.Add(profileB);

            var viewModel = DevicesPageViewModel.Instance;
            viewModel.Rebuild();

            // Active Default profile shows only Device A
            Assert.Same(devA, Assert.Single(viewModel.FlatRows).Device);
            Assert.True(stubA.IsInitialized);
            Assert.False(stubB.IsInitialized);

            // Switch to Profile B: Device A shuts down, Device B initializes, only Device B is shown
            Assert.True(await TrackingProfileManager.SwitchProfileAsync(profileB.Id));
            Assert.False(stubA.IsInitialized);
            Assert.True(stubB.IsInitialized);
            Assert.Same(devB, Assert.Single(viewModel.FlatRows).Device);

            // Switch back to Default: Device B shuts down, Device A initializes, only Device A is shown
            Assert.True(await TrackingProfileManager.SwitchProfileAsync(TrackingProfileManager.DefaultProfileId));
            Assert.True(stubA.IsInitialized);
            Assert.False(stubB.IsInitialized);
            Assert.Same(devA, Assert.Single(viewModel.FlatRows).Device);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void DeletingActiveProfileSwitchesBackToDefaultAndRaisesProfileSwitched()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (devA, stubA) = RegisterDevice("TESTDELP-A", "Default Device");
            var (devB, stubB) = RegisterDevice("TESTDELP-B", "Custom Device");
            stubA.IsInitialized = false;
            stubB.IsInitialized = true;

            AppData.Settings.ConfigureDevice(devA, activate: true);
            AppData.Settings.ConfigureDevice(devB, activate: false);

            var custom = new TrackingProfile
            {
                Id = "profile-custom",
                DisplayName = "Custom",
                ActiveDeviceKeys = [devB.DeviceKey]
            };
            AppData.Settings.Profiles.Add(custom);
            AppData.Settings.ActiveProfileId = custom.Id;

            var profilesVm = new ProfilesViewModel();
            string switchedTo = null;
            profilesVm.ProfileSwitched += (_, id) => switchedTo = id;

            var customCard = profilesVm.Profiles.First(p => p.Id == custom.Id);
            profilesVm.DeleteProfileCommand.Execute(customCard);

            Assert.Equal(TrackingProfileManager.DefaultProfileId, AppData.Settings.ActiveProfileId);
            Assert.Equal(TrackingProfileManager.DefaultProfileId, switchedTo);
            Assert.False(stubB.IsInitialized);
            Assert.True(stubA.IsInitialized);
            Assert.Same(devA, Assert.Single(DevicesPageViewModel.Instance.FlatRows).Device);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task SampleInstallersPreviewKinectSdkAndSteamVrDriverInGuidedSetup()
    {
        EnsureLoggerInitialized();
        var prevDeviceDelay = SampleDeviceSetupInstaller.StepDelay;
        var prevServiceDelay = SampleServiceSetupInstaller.StepDelay;
        SampleDeviceSetupInstaller.StepDelay = TimeSpan.Zero;
        SampleServiceSetupInstaller.StepDelay = TimeSpan.Zero;
        try
        {
            // 1. Sample device installer previews Kinect SDK EULA + installation progress
            var deviceInstaller = new SampleDeviceSetupInstaller();
            var sdkDep = Assert.Single(deviceInstaller.Dependencies);
            Assert.True(sdkDep.IsMandatory);
            Assert.False(sdkDep.IsInstalled);
            Assert.False(string.IsNullOrWhiteSpace(sdkDep.InstallerEula));

            var deviceStages = new List<string>();
            var devProgress = new Progress<InstallationProgress>(p => deviceStages.Add(p.StageTitle));
            Assert.True(await sdkDep.Install(devProgress, CancellationToken.None));
            Assert.True(sdkDep.IsInstalled);

            // 2. GuidedSetupServiceStepViewModel runs SampleServiceSetupInstaller before selecting service
            var serviceInstaller = new SampleServiceSetupInstaller();
            var driverDep = Assert.Single(serviceInstaller.Dependencies);
            Assert.True(driverDep.IsMandatory);
            Assert.False(driverDep.IsInstalled);

            var servicePlugin = new SetupPlugin
            {
                Name = "Sample Service",
                Guid = $"{SampleService.PluginGuid}:SETUP",
                CoreSetupData = new ServiceSetupData(),
                DependencyInstaller = serviceInstaller
            };

            var serviceStep = new GuidedSetupServiceStepViewModel([servicePlugin], initialServicePluginId: "");
            var card = Assert.Single(serviceStep.Services);

            // Clicking card opens info dialog first
            await serviceStep.SelectServiceCommand.ExecuteAsync(card);
            Assert.True(serviceStep.IsInfoDialogOpen);
            Assert.Null(serviceStep.SelectedService);

            // Confirming opens the SteamVR driver EULA gate
            await serviceStep.ConfirmInfoDialogCommand.ExecuteAsync(null);
            Assert.True(serviceStep.IsEulaPending);
            Assert.False(driverDep.IsInstalled);
            Assert.Null(serviceStep.SelectedService);

            // Accepting the EULA runs the simulated SteamVR driver registration and selects the service
            await serviceStep.AcceptEulaCommand.ExecuteAsync(null);
            Assert.False(serviceStep.IsEulaPending);
            Assert.True(driverDep.IsInstalled);
            Assert.Same(card, serviceStep.SelectedService);
            Assert.False(serviceStep.IsOverlayOpen);
        }
        finally
        {
            SampleDeviceSetupInstaller.StepDelay = prevDeviceDelay;
            SampleServiceSetupInstaller.StepDelay = prevServiceDelay;
        }
    }

    // ------------------------------------------------------------------
    // Stubs
    // ------------------------------------------------------------------

    private sealed class StubProvider(
        ITrackingDevice device,
        DeviceDiscoveryMode discoveryMode = DeviceDiscoveryMode.StaticOrManual) : ITrackingDeviceProvider
    {
        public DeviceDiscoveryMode DiscoveryMode => discoveryMode;

        public ObservableCollection<ITrackingDevice> Devices { get; } =
            device is null ? [] : [device];

        public object ProviderSettingsRoot => null;

        public bool SupportsMultipleDevices => false;

        public Task OnLoad() => Task.CompletedTask;

        public Task<ITrackingDevice> CreateDeviceAsync(
            string savedSerial = null, CancellationToken ct = default) =>
            Task.FromResult<ITrackingDevice>(device);

        public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task Shutdown() => Task.CompletedTask;
    }

    private sealed class StubDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];

        public bool IsInitialized { get; set; }
        public bool IsReadOnlySource { get; set; }

        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;

        public object SettingsRoot { get; set; } = new();
        public object SettingsInterfaceRoot => SettingsRoot;

        public int DeviceStatus => IsInitialized ? 0 : 1;
        public string DeviceStatusString => "Not connected\nE_NOT_CONNECTED\nConnect the device first!";

        public Uri ErrorDocsUri => new("https://example.org/docs");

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

    private sealed class StubSetupData(IDeviceVariantMetadata variant) : ICoreSetupData
    {
        public object PluginIcon => new TextBlock { Text = "icon" };
        public string GroupName => "Devices";
        public Type PluginType => typeof(ITrackingDevice);
        public IDeviceVariantMetadata Variant => variant;
        public SetupInfoDialogData InfoDialog => null;
    }

    private sealed class StubVariantMetadata(string familyId) : IDeviceVariantMetadata
    {
        public string DeviceFamilyId => familyId;
        public string DeviceFamilyName => "Test family";
        public string VariantId => "test";
        public string VariantName => "Test variant";
        public string VariantSummary => "A test variant";
        public IReadOnlyList<string> VariantTags => ["Windows", "Test"];
        public int VariantPriority => 0;
        public string ExclusiveHardwareFamily => null;
    }
}
