using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the shared device configurator: family grouping,
///     the cascading variant column, the contextual detail panes, and the
///     confirmed-selection breadcrumb with its 'Change selection' restore.
/// </summary>
public class DeviceConfiguratorTests
{
    private static int _loggerInitialized;

    private static void EnsureLoggerInitialized()
    {
        // View constructors and localized-string lookups log, which throws
        // unless a log file was configured.
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    private static DeviceConfiguratorEntry Entry(
        string pluginId, string name,
        string familyId = null, string familyName = null,
        string variantId = null, string variantName = null,
        int priority = 0, bool isSupported = true,
        SetupInfoDialogData infoDialog = null,
        DeviceUnsupportedReason reason = DeviceUnsupportedReason.None)
    {
        IDeviceVariantMetadata variant = familyId is null ? null : new StubVariantMetadata(
            familyId, familyName ?? name, variantId ?? pluginId, variantName ?? name,
            priority, $"Summary of {name}");

        return new DeviceConfiguratorEntry(
            pluginId, name,
            IsSupported: isSupported, CoreSetupData: new StubSetupData(variant, infoDialog),
            UnsupportedReason: reason);
    }

    private static (DeviceConfiguratorView View, Window Window) ShowView(
        DeviceConfiguratorViewModel viewModel)
    {
        var view = new DeviceConfiguratorView { ViewModel = viewModel };
        var window = new Window { Content = view, Width = 900, Height = 500 };
        window.Show();
        return (view, window);
    }

    [Fact]
    public void VariantPluginsCollapseIntoSingleFamilyRows()
    {
        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("K360", "Kinect 360", "k2vr.kinect360", "Xbox 360 Kinect", "sdk", "Microsoft Kinect SDK 1.8"),
            Entry("K360N", "Kinect 360 NiTE", "k2vr.kinect360", "Xbox 360 Kinect", "nite", "NiTE / OpenNI2", priority: 1),
            Entry("K1", "Kinect One", "k2vr.kinectone", "Xbox One Kinect", "sdk", "Microsoft Kinect SDK 2.0"),
            Entry("OSC", "Open Sound Control")
        ]);

        // Three variant plugins collapse into two family rows; the plugin
        // without variant metadata forms its own single-entry family
        Assert.Equal(3, viewModel.Families.Count);

        var kinect360 = viewModel.Families[0];
        Assert.Equal("Xbox 360 Kinect", kinect360.FamilyName);
        Assert.Equal(2, kinect360.Variants.Count);
        Assert.True(kinect360.HasMultipleVariants);
        Assert.Equal("nite", kinect360.DefaultVariant.Variant.VariantId);

        var osc = viewModel.Families[2];
        Assert.Single(osc.Variants);
        Assert.False(osc.HasMultipleVariants);
        Assert.Equal("Open Sound Control", osc.FamilyName);
    }

    [AvaloniaFact]
    public void EmptyStateShowsInitiallyAndConfirmIsDisabled()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
            [Entry("A1", "Device A", "fam.a", "Family A", "a")]);
        var (view, _) = ShowView(viewModel);

        Assert.True(view.EmptyStatePanel.IsVisible);
        Assert.True(view.SelectorGrid.IsVisible);
        Assert.False(view.VariantColumn.IsVisible);
        Assert.False(view.FamilyOverviewPanel.IsVisible);
        Assert.False(view.VariantDetailsPanel.IsVisible);
        Assert.False(view.BreadcrumbHeader.IsVisible);
        Assert.False(view.HostContentPresenter.IsVisible);
        Assert.False(viewModel.CanConfirm);
    }

    [AvaloniaFact]
    public void MultiVariantFamilyOpensCascadingColumnWithoutReplacingFamilyList()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("A1", "A SDK", "fam.a", "Family A", "sdk", "A Official SDK"),
            Entry("A2", "A NiTE", "fam.a", "Family A", "nite", "A NiTE", priority: 1),
            Entry("B1", "Device B", "fam.b", "Family B", "b")
        ]);
        var (view, _) = ShowView(viewModel);

        // Select the multi-variant family through the actual sidebar
        view.FamilyList.SelectedItem = viewModel.Families[0];

        Assert.True(view.FamilyList.IsVisible); // The device list stays visible
        Assert.True(view.VariantColumn.IsVisible); // The variant column opens beside it
        Assert.True(view.FamilyOverviewPanel.IsVisible); // 'Which one should I choose?'
        Assert.False(view.EmptyStatePanel.IsVisible);
        Assert.False(view.VariantDetailsPanel.IsVisible);
        Assert.False(viewModel.CanConfirm); // A variant is still required
        Assert.Equal(2, view.VariantList.ItemCount);
    }

    [AvaloniaFact]
    public void SelectingAVariantShowsDetailsAndEnablesConfirm()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("A1", "A SDK", "fam.a", "Family A", "sdk", "A Official SDK"),
            Entry("A2", "A NiTE", "fam.a", "Family A", "nite", "A NiTE", priority: 1)
        ]);
        var (view, _) = ShowView(viewModel);

        view.FamilyList.SelectedItem = viewModel.Families[0];
        view.VariantList.SelectedItem = viewModel.SelectedFamily.Variants[1];

        Assert.True(view.VariantDetailsPanel.IsVisible);
        Assert.False(view.FamilyOverviewPanel.IsVisible);
        Assert.True(view.VariantColumn.IsVisible); // Open for a different choice
        Assert.True(viewModel.CanConfirm);
        Assert.Equal("A Official SDK", viewModel.SelectedVariant.DisplayName);
    }

    [AvaloniaFact]
    public void ConfirmFlattensSelectorsIntoBreadcrumbAndChangeSelectionRestores()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("A1", "A SDK", "fam.a", "Family A", "sdk", "A Official SDK"),
            Entry("A2", "A NiTE", "fam.a", "Family A", "nite", "A NiTE", priority: 1)
        ]);
        var (view, _) = ShowView(viewModel);

        view.FamilyList.SelectedItem = viewModel.Families[0];
        var variant = viewModel.SelectedFamily.Variants[0];
        view.VariantList.SelectedItem = variant;

        var result = viewModel.ConfirmSelection();

        Assert.NotNull(result);
        Assert.Equal("A2", result.PluginId);
        Assert.Equal("fam.a", result.DeviceFamilyId);
        Assert.Equal("nite", result.VariantId);

        Assert.True(viewModel.IsSelectionConfirmed);
        Assert.True(view.BreadcrumbHeader.IsVisible);
        Assert.True(view.HostContentPresenter.IsVisible);
        Assert.False(view.SelectorGrid.IsVisible);
        Assert.Equal("Family A > A NiTE", viewModel.Breadcrumb);

        // Change selection restores the selectors with the previous choice
        viewModel.ChangeSelection();

        Assert.False(viewModel.IsSelectionConfirmed);
        Assert.True(view.SelectorGrid.IsVisible);
        Assert.False(view.BreadcrumbHeader.IsVisible);
        Assert.Same(viewModel.Families[0], viewModel.SelectedFamily);
        Assert.Same(variant, viewModel.SelectedVariant);
        Assert.True(viewModel.CanConfirm);
        Assert.Same(variant, view.VariantList.SelectedItem);
    }

    [AvaloniaFact]
    public void SingleVariantFamilySkipsVariantColumnAndCarriesTheChoice()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
            [Entry("B1", "Device B", "fam.b", "Family B", "b")]);
        var (view, _) = ShowView(viewModel);

        view.FamilyList.SelectedItem = viewModel.Families[0];

        Assert.False(view.VariantColumn.IsVisible); // Nothing to cascade
        Assert.True(view.VariantDetailsPanel.IsVisible);
        Assert.NotNull(viewModel.SelectedVariant); // Auto-selected with the family
        Assert.Equal("B1", viewModel.SelectedVariant.PluginId);
        Assert.True(viewModel.CanConfirm);

        var result = viewModel.ConfirmSelection();
        Assert.NotNull(result);
        Assert.Equal("Family B", viewModel.Breadcrumb); // No variant suffix
    }

    [AvaloniaFact]
    public void UnsupportedSelectionKeepsConfirmDisabled()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("A1", "A SDK", "fam.a", "Family A", "sdk", "A Official SDK"),
            Entry("A2", "A NiTE", "fam.a", "Family A", "nite", "A NiTE", priority: 1),
            Entry("B1", "Device B", "fam.b", "Family B", "b", isSupported: false,
                reason: DeviceUnsupportedReason.AlreadyConfigured)
        ]);
        var (view, _) = ShowView(viewModel);

        // The unsupported plugin forms the second family
        view.FamilyList.SelectedItem = viewModel.Families[1];

        Assert.NotNull(viewModel.SelectedVariant);
        Assert.True(viewModel.IsSelectedVariantUnsupported);
        Assert.False(viewModel.CanConfirm);
        Assert.True(view.VariantDetailsPanel.IsVisible);
        Assert.Null(viewModel.ConfirmSelection());

        // A supported variant of another family still confirms
        view.FamilyList.SelectedItem = viewModel.Families[0];
        view.VariantList.SelectedItem = viewModel.SelectedFamily.Variants[0];
        Assert.True(viewModel.CanConfirm);
        Assert.NotNull(viewModel.ConfirmSelection());
    }

    [Fact]
    public void UnsupportedReasonsMapToTheirOwnExplanationTexts()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("OK", "Ready device"),
            Entry("SINGLE", "Spent device", isSupported: false,
                reason: DeviceUnsupportedReason.AlreadyConfigured),
            Entry("HUB", "Undetected hub device", isSupported: false,
                reason: DeviceUnsupportedReason.NotDiscovered),
            Entry("DEPS", "Limited device", isSupported: false,
                reason: DeviceUnsupportedReason.MissingDependencies),
            Entry("LEGACY", "Broken device", isSupported: false)
        ]);

        void SelectFamilyAt(int index) => viewModel.SelectFamily(viewModel.Families[index]);

        // Each concrete reason surfaces its own explanation...
        SelectFamilyAt(1);
        Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/AlreadyConfigured"),
            viewModel.SelectedVariantUnsupportedText);

        SelectFamilyAt(2);
        Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/NotDiscovered"),
            viewModel.SelectedVariantUnsupportedText);

        SelectFamilyAt(3);
        Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/Dependencies"),
            viewModel.SelectedVariantUnsupportedText);

        // ...while an unsupported entry without a reason falls back to the
        // generic "not available in this build" card
        SelectFamilyAt(4);
        Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported"),
            viewModel.SelectedVariantUnsupportedText);

        // A supported selection has nothing to explain
        SelectFamilyAt(0);
        Assert.False(viewModel.IsSelectedVariantUnsupported);
    }

    [AvaloniaFact]
    public void ChangingFamilyResetsOnlyTheVariantSelection()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("A1", "A SDK", "fam.a", "Family A", "sdk", "A Official SDK"),
            Entry("A2", "A NiTE", "fam.a", "Family A", "nite", "A NiTE", priority: 1),
            Entry("C1", "C SDK", "fam.c", "Family C", "sdk", "C Official SDK"),
            Entry("C2", "C NiTE", "fam.c", "Family C", "nite", "C NiTE")
        ]);
        var (view, _) = ShowView(viewModel);

        view.FamilyList.SelectedItem = viewModel.Families[0];
        view.VariantList.SelectedItem = viewModel.SelectedFamily.Variants[0];

        // Switch to the other multi-variant family
        view.FamilyList.SelectedItem = viewModel.Families[1];

        Assert.Equal("Family C", viewModel.SelectedFamily.FamilyName);
        Assert.Null(viewModel.SelectedVariant); // Only the variant was reset
        Assert.True(view.FamilyOverviewPanel.IsVisible);
        Assert.False(viewModel.CanConfirm);
    }

    [Fact]
    public void BusyAndErrorStatesGateConfirmAndInteraction()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
            [Entry("A1", "Device A", "fam.a", "Family A", "a")]);
        viewModel.SelectFamily(viewModel.Families[0]);
        Assert.True(viewModel.CanConfirm);

        viewModel.IsBusy = true;
        Assert.False(viewModel.CanConfirm);
        Assert.False(viewModel.AllowInteraction);

        viewModel.IsBusy = false;
        viewModel.ErrorText = "Driver installation failed";
        Assert.True(viewModel.HasError);
        Assert.False(viewModel.CanConfirm);

        viewModel.ErrorText = "";
        Assert.True(viewModel.CanConfirm);
    }

    [Fact]
    public void InfoDialogKeysResolveToDisplayStrings()
    {
        EnsureLoggerInitialized();

        // No localization resources are loaded in the test host, so
        // localized keys resolve to themselves: deterministic to assert
        var infoDialog = new SetupInfoDialogData(
            "Title", "Body", ["Step 1", "Step 2"], "Careful!");
        var viewModel = new DeviceConfiguratorViewModel(
            [Entry("A1", "Device A", "fam.a", "Family A", "a", infoDialog: infoDialog)]);
        viewModel.SelectFamily(viewModel.Families[0]);

        Assert.True(viewModel.HasWarning);
        Assert.Equal("Careful!", viewModel.WarningText);
        Assert.True(viewModel.HasInstructions);
        Assert.Equal(new[] { "Step 1", "Step 2" }, viewModel.InstructionBullets);
    }

    [AvaloniaFact]
    public void SimplifiedModeAutoSelectsHighestPriorityVariantAndTogglesAdvancedVariants()
    {
        EnsureLoggerInitialized();

        var viewModel = new DeviceConfiguratorViewModel(
        [
            Entry("K360_NITE", "Kinect 360 NiTE", "k2vr.kinect360", "Xbox 360 Kinect", "nite", "NiTE / OpenNI2", priority: 50),
            Entry("K360_SDK", "Kinect 360 SDK", "k2vr.kinect360", "Xbox 360 Kinect", "sdk", "Microsoft Kinect SDK 1.8", priority: 100)
        ], simplifiedMode: true);
        var (view, window) = ShowView(viewModel);
        try
        {
            Assert.True(viewModel.SimplifiedMode);
            Assert.False(viewModel.ShowAdvancedVariants);

            view.FamilyList.SelectedItem = viewModel.Families[0];

            // Auto-selects highest-priority OS-supported variant (SDK priority 100 > NiTE priority 50)
            Assert.NotNull(viewModel.SelectedVariant);
            Assert.Equal("K360_SDK", viewModel.SelectedVariant.PluginId);
            Assert.True(viewModel.CanConfirm);

            // Variant column stays hidden and HasHiddenVariants is true
            Assert.False(viewModel.ShowVariantColumn);
            Assert.False(view.VariantColumn.IsVisible);
            Assert.True(viewModel.HasHiddenVariants);

            // Flipping ShowAdvancedVariants opens the variant column
            viewModel.ShowAdvancedVariants = true;
            Assert.True(viewModel.ShowVariantColumn);
            Assert.True(view.VariantColumn.IsVisible);
            Assert.False(viewModel.HasHiddenVariants);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ResolveInfoStringResolvesSetupPluginKeysWhenSetupSuffixStripped()
    {
        EnsureLoggerInitialized();

        const string baseGuid = "SAMPLE_SETUP_RESOLVE_TEST";
        const string setupGuid = $"{baseGuid}:SETUP";
        var setupPlugin = new SetupPlugin
        {
            Name = "Sample Device",
            Guid = setupGuid,
            LocalizationResourcesRoot = (new LocalisationFileJson
            {
                Messages =
                [
                    new LocalizedMessage
                    {
                        Id = "SetupDebugOnly",
                        Translation = "Debug-only sample device"
                    }
                ]
            }, string.Empty)
        };

        AppPlugins.InstallerPluginsList.Add(setupPlugin);
        try
        {
            var infoDialog = new SetupInfoDialogData(
                "Title", "Body", ["SetupDebugOnly"], "SetupDebugOnly");
            var viewModel = new DeviceConfiguratorViewModel(
                [Entry(baseGuid, "Sample Device", "fam.sample", "Sample Device", "sample", infoDialog: infoDialog)]);
            viewModel.SelectFamily(viewModel.Families[0]);

            Assert.True(viewModel.HasWarning);
            Assert.Equal("Debug-only sample device", viewModel.WarningText);
            Assert.True(viewModel.HasInstructions);
            Assert.Equal(new[] { "Debug-only sample device" }, viewModel.InstructionBullets);
        }
        finally
        {
            AppPlugins.InstallerPluginsList.Remove(setupPlugin);
        }
    }

    private sealed class StubSetupData(
        IDeviceVariantMetadata variant, SetupInfoDialogData infoDialog) : ICoreSetupData
    {
        public object PluginIcon => new TextBlock { Text = "icon" };
        public string GroupName => "Devices";
        public Type PluginType => typeof(ITrackingDevice);
        public IDeviceVariantMetadata Variant => variant;
        public SetupInfoDialogData InfoDialog => infoDialog;
    }

    private sealed class StubVariantMetadata(
        string familyId, string familyName, string variantId, string variantName,
        int priority, string summary) : IDeviceVariantMetadata
    {
        public string DeviceFamilyId => familyId;
        public string DeviceFamilyName => familyName;
        public string VariantId => variantId;
        public string VariantName => variantName;
        public string VariantSummary => summary;
        public IReadOnlyList<string> VariantTags => ["Windows", "Test"];
        public int VariantPriority => priority;
        public string ExclusiveHardwareFamily => null;
    }
}
