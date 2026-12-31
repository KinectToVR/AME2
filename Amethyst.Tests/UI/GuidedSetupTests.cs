using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Installer.ViewModels;
using Amethyst.Installer.Views;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the guided setup (2.6): the first-time
///     walk-through over the shared device configurator and the service
///     cards, state preservation across Back navigation, the dependency
///     EULA / install gates with recoverable failures, the re-run
///     preselection, the ISetupWizardProvider modal host (step transitions,
///     log pane, progress), and the TrackingProfile create / switch flows
///     that never delete stored calibrations.
/// </summary>
public class GuidedSetupTests
{
    private const string LeftControllerTargetKey = "openvr::role::LeftController";
    private const string RightControllerTargetKey = "openvr::role::RightController";

    private static int _loggerInitialized;

    static GuidedSetupTests()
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
    ///     Swap in fresh settings (with the default profile and trackers),
    ///     empty device / endpoint / attempted-plugin registries, and an
    ///     isolated LocalSettings container for the DefaultSettings markers.
    ///     Returns the previous state for the finally-restore.
    /// </summary>
    private static (AppSettings Settings, AppDataContainer LocalSettings) Reset()
    {
        var previousSettings = AppData.Settings;
        var previousLocalSettings = PathsHandler.LocalSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();

        AppData.Settings = AppSettings.CreateDefaults();
        PathsHandler.LocalSettings = new AppDataContainer();
        return (previousSettings, previousLocalSettings);
    }

    private static void Restore(
        (AppSettings Settings, AppDataContainer LocalSettings) previous)
    {
        AppData.Settings = previous.Settings;
        PathsHandler.LocalSettings = previous.LocalSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();
    }

    // ------------------------------------------------------------------
    // The first-time walk-through: selection, navigation, finishing
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task FirstTimeSetupWalkthroughWritesSelectionMarkersOnly()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // A pre-existing configured device that finishing must never wipe
            var (keptWrapper, _) = RegisterDevice("KEEPBASE", "Kept camera");
            AppData.Settings.ConfigureDevice(keptWrapper);
            var keptTracker = AppData.Settings.Trackers[0];
            var trackerCount = AppData.Settings.Trackers.Count;

            var device = DevicePlugin("DEVICE1", "Test camera");
            var installedDevice = DevicePlugin("DEVICE2", "Other camera",
                installer: new StubDependencyInstaller
                {
                    Dependencies = { new StubDependency { IsInstalled = true } }
                });
            var service = ServicePlugin("SERVICE1", "Test VR");
            var otherService = ServicePlugin("SERVICE2", "Other VR");

            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [device, installedDevice],
                ServicePlugins = [service, otherService]
            });

            // First-time setup (!IsNewProfile) is a 2-step shell: Devices (1) -> Service (2)
            Assert.Equal(2, viewModel.Steps.Count);
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.Equal(GuidedSetupStepKind.Device, viewModel.CurrentStep.Kind);
            Assert.True(viewModel.DeviceStep.IsCurrent);
            Assert.Equal(1, viewModel.DeviceStep.StepNumber);
            Assert.Equal(2, viewModel.ServiceStep.StepNumber);
            Assert.False(viewModel.CanGoNext); // No device added yet
            Assert.False(viewModel.CanGoBack);
            Assert.Equal(Translator.Get.String("/GuidedSetup/Buttons/Next"),
                viewModel.NextButtonText);

            // Open the modal DeviceConfiguratorViewModel (SimplifiedMode) and add DEVICE1
            viewModel.DeviceStep.OpenAddDeviceModal();
            Assert.True(viewModel.DeviceStep.IsModalOpen);
            var configurator = viewModel.DeviceStep.ActiveConfigurator;
            Assert.NotNull(configurator);
            Assert.True(configurator.SimplifiedMode);
            Assert.Contains(configurator.Families, family => family.FamilyId == "plugin:DEVICE1");
            Assert.Contains(configurator.Families, family => family.FamilyId == "plugin:DEVICE2");
            configurator.SelectFamily(
                configurator.Families.Single(family => family.FamilyId == "plugin:DEVICE1"));
            Assert.True(configurator.CanConfirm);
            Assert.True(viewModel.DeviceStep.CanConfirmModal);

            await viewModel.DeviceStep.ConfirmAddDeviceAsync();
            Assert.False(viewModel.DeviceStep.IsModalOpen);
            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            Assert.Equal("DEVICE1", viewModel.ConfirmedDevicePluginId);
            Assert.True(viewModel.CanGoNext);

            // Step 1 -> Step 2 (Service)
            await viewModel.NextAsync();
            Assert.Equal(1, viewModel.CurrentStepIndex);
            Assert.True(viewModel.DeviceStep.IsCompleted);
            Assert.False(viewModel.DeviceStep.IsCurrent);
            Assert.True(viewModel.ServiceStep.IsCurrent);
            Assert.True(viewModel.IsLastStep);
            Assert.Equal(Translator.Get.String("/GuidedSetup/Buttons/Finish"),
                viewModel.NextButtonText);

            // Finish: selecting a plain service card on the last step commits and finishes setup
            var completed = 0;
            GuidedSetupResult result = null;
            viewModel.SetupCompleted += (_, chosen) =>
            {
                completed++;
                result = chosen;
            };

            var card = viewModel.ServiceStep.Services
                .Single(serviceCard => serviceCard.PluginId == "SERVICE1");
            Assert.False(viewModel.CanGoNext); // Nothing selected yet
            await viewModel.ServiceStep.SelectServiceAsync(card);
            Assert.Equal(card, viewModel.ServiceStep.SelectedService);
            Assert.True(card.IsSelected);

            Assert.Equal(1, completed);
            Assert.Equal("DEVICE1", result!.DevicePluginId);
            Assert.Equal("SERVICE1", result.ServicePluginId);
            Assert.Equal("DEVICE1", DefaultSettings.TrackingDevice);
            Assert.Equal("SERVICE1", DefaultSettings.ServiceEndpoint);
            Assert.True(DefaultSettings.SetupFinished);

            // Existing configured device and trackers are preserved alongside the newly added device
            Assert.Contains(AppData.Settings.ConfiguredDevices, d => d.PluginId == "KEEPBASE");
            Assert.Contains(AppData.Settings.ConfiguredDevices, d => d.PluginId == "DEVICE1");
            Assert.Contains(keptWrapper.DeviceKey, AppData.Settings.ActiveProfile.ActiveDeviceKeys);
            Assert.Equal(trackerCount, AppData.Settings.Trackers.Count);
            Assert.Contains(keptTracker, AppData.Settings.Trackers);
            Assert.Contains(AppData.Settings.Profiles,
                profile => profile.Id == TrackingProfileManager.DefaultProfileId);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task BackNavigationPreservesStepsAndSelections()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")],
                IsNewProfile = true,
                InitialProfileName = "Gaming"
            });

            // Walk Profile (0) -> Device (1) -> Service (2)
            await viewModel.NextAsync(); // Profile -> Device
            await AddFirstDeviceAsync(viewModel);
            await viewModel.NextAsync(); // Device -> Service
            Assert.Equal(2, viewModel.CurrentStepIndex);

            // Back from the service (2 -> 1): the added device survives
            viewModel.GoBack();
            Assert.Equal(1, viewModel.CurrentStepIndex);
            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            Assert.Equal("DEVICE1", viewModel.DeviceStep.ConfirmedPluginId);
            Assert.True(viewModel.DeviceStep.IsCompleted);
            Assert.True(viewModel.CanGoNext);
            Assert.True(viewModel.CanGoBack);

            // Back to the profile step (1 -> 0): CanGoBack becomes false
            viewModel.GoBack();
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.False(viewModel.CanGoBack);

            // Forward again preserves every added device and choice
            await viewModel.NextAsync();
            Assert.Equal(1, viewModel.CurrentStepIndex);
            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            Assert.Equal("DEVICE1", viewModel.DeviceStep.ConfirmedPluginId);

            await viewModel.NextAsync();
            Assert.Equal(2, viewModel.CurrentStepIndex);

            // Selecting a service commits the service step and advances to Review (3)
            await viewModel.ServiceStep.SelectServiceAsync(viewModel.ServiceStep.Services[0]);
            Assert.Equal(3, viewModel.CurrentStepIndex);
            Assert.Equal("SERVICE1", viewModel.ServiceStep.SelectedService?.PluginId);
            Assert.True(viewModel.ServiceStep.IsCompleted);
            Assert.True(viewModel.IsLastStep);

            // Cancel is surfaced to the host (App closes the setup window)
            var cancelled = 0;
            viewModel.CancelRequested += (_, _) => cancelled++;
            viewModel.Cancel();
            Assert.Equal(1, cancelled);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The device step: dependency EULA / install gates
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void LimitedSetupMarksUninstallableDependenciesWithTheirOwnReason()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var previousLimitedSetup = SetupData.LimitedSetup;
        try
        {
            // Continuing without elevation limits the setup: devices whose
            // mandatory dependencies aren't installed can't be chosen
            SetupData.LimitedSetup = true;

            var limitedDevice = DevicePlugin("DEVLIMITED", "Limited camera",
                installer: new StubDependencyInstaller
                {
                    Dependencies = { new StubDependency { Name = "Missing driver" } }
                });
            var readyDevice = DevicePlugin("DEVREADY", "Ready camera");

            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [limitedDevice, readyDevice],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")]
            });

            viewModel.DeviceStep.OpenAddDeviceModal();
            var configurator = viewModel.DeviceStep.ActiveConfigurator;
            var limitedVariant = configurator.Families
                .SelectMany(family => family.Variants)
                .Single(variant => variant.PluginId == "DEVLIMITED");

            Assert.False(limitedVariant.IsSupported);
            Assert.Equal(DeviceUnsupportedReason.MissingDependencies,
                limitedVariant.UnsupportedReason);

            // Selecting it surfaces the concrete reason and gates modal Confirm
            configurator.SelectFamily(configurator.Families.Single(
                family => family.Variants.Contains(limitedVariant)));
            Assert.Equal(Translator.Get.String("/DeviceConfigurator/Unsupported/Dependencies"),
                configurator.SelectedVariantUnsupportedText);
            Assert.False(viewModel.DeviceStep.CanConfirmModal);

            // The healthy device stays selectable
            var readyVariant = configurator.Families
                .SelectMany(family => family.Variants)
                .Single(variant => variant.PluginId == "DEVREADY");
            Assert.True(readyVariant.IsSupported);
            Assert.Equal(DeviceUnsupportedReason.None, readyVariant.UnsupportedReason);
        }
        finally
        {
            SetupData.LimitedSetup = previousLimitedSetup;
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task DeviceDependenciesGateOnEulaThenInstall()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var eulaDependency = new StubDependency
            {
                Name = "Driver pack", InstallerEula = "Test EULA text"
            };
            var plainDependency = new StubDependency { Name = "Runtime" };
            var optionalDependency = new StubDependency
            {
                Name = "Bonus tool", IsMandatory = false
            };

            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins =
                [
                    DevicePlugin("DEVICE1", "Test camera", installer: new StubDependencyInstaller
                    {
                        Dependencies = { eulaDependency, plainDependency, optionalDependency }
                    })
                ],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")]
            });

            viewModel.DeviceStep.OpenAddDeviceModal();
            var configurator = viewModel.DeviceStep.ActiveConfigurator;
            configurator.SelectFamily(configurator.Families[0]);
            Assert.True(viewModel.DeviceStep.CanConfirmModal);

            // First Confirm: the EULA gate opens inside the modal, nothing is installed
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();
            Assert.True(viewModel.DeviceStep.IsModalOpen);
            Assert.True(viewModel.DeviceStep.IsEulaPending);
            Assert.Equal("Driver pack", viewModel.DeviceStep.EulaTitle);
            Assert.Equal("Test EULA text", viewModel.DeviceStep.EulaText);
            Assert.Equal(0, eulaDependency.InstallCalls);
            Assert.False(viewModel.DeviceStep.CanConfirmModal);

            // Declining re-arms the gate on the next attempt
            viewModel.DeviceStep.DeclineEula();
            Assert.False(viewModel.DeviceStep.IsEulaPending);
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();
            Assert.True(viewModel.DeviceStep.IsEulaPending);
            Assert.Equal(0, eulaDependency.InstallCalls);

            // Accepting installs the missing mandatory dependencies, adds the device, and closes the modal
            await viewModel.DeviceStep.AcceptEulaAsync();
            Assert.False(viewModel.DeviceStep.IsEulaPending);
            Assert.False(viewModel.DeviceStep.IsModalOpen);
            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            Assert.Equal(1, eulaDependency.InstallCalls);
            Assert.Equal(1, plainDependency.InstallCalls);
            Assert.Equal(0, optionalDependency.InstallCalls); // Optional: skipped
            Assert.True(eulaDependency.IsInstalled);
            Assert.True(plainDependency.IsInstalled);

            // The progress state is reset after a successful install
            Assert.Null(viewModel.DeviceStep.ProgressFraction);
            Assert.False(viewModel.DeviceStep.HasProgress);
            Assert.Equal(string.Empty, viewModel.DeviceStep.ProgressText);
            Assert.False(viewModel.DeviceStep.HasModalError);

            // Advancing moves cleanly to the Service step
            await viewModel.NextAsync();
            Assert.Equal(1, viewModel.CurrentStepIndex);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task DeviceDependencyFailureIsRecoverableAndRetryable()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var dependency = new StubDependency
            {
                Name = "Driver pack",
                // Fails on the first attempt, succeeds on the retry
                InstallOutcome = stub => stub.InstallCalls > 1
            };

            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins =
                [
                    DevicePlugin("DEVICE1", "Test camera", installer: new StubDependencyInstaller
                    {
                        Dependencies = { dependency }
                    })
                ],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")]
            });

            viewModel.DeviceStep.OpenAddDeviceModal();
            viewModel.DeviceStep.ActiveConfigurator.SelectFamily(
                viewModel.DeviceStep.ActiveConfigurator.Families[0]);

            // The failed install is recoverable: an error shows inside the modal,
            // the modal stays open, and the confirmed selection is kept for retry
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();
            Assert.True(viewModel.DeviceStep.IsModalOpen);
            Assert.Equal(1, dependency.InstallCalls);
            Assert.True(viewModel.DeviceStep.HasModalError);
            Assert.Equal(Translator.Get.String("/GuidedSetup/Device/InstallFailed")
                .Format(dependency.Name), viewModel.DeviceStep.ModalErrorText);
            Assert.True(viewModel.DeviceStep.ActiveConfigurator.IsSelectionConfirmed);

            // The retry succeeds, adds the device, and closes the modal
            await viewModel.DeviceStep.RetryInstallAsync();
            Assert.False(viewModel.DeviceStep.IsModalOpen);
            Assert.Equal(2, dependency.InstallCalls);
            Assert.False(viewModel.DeviceStep.HasModalError);
            Assert.Single(viewModel.DeviceStep.SelectedDevices);

            await viewModel.NextAsync();
            Assert.Equal(1, viewModel.CurrentStepIndex);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The service step: the Cancel / Ok info dialog gate
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ServiceInfoDialogGatesSelectionUntilConfirmed()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins =
                [
                    ServicePlugin("SERVICE1", "Plain VR"),
                    ServicePlugin("SERVICE2", "Dialog VR",
                        setupData: new StubSetupData(new SetupInfoDialogData(
                            "/GuidedSetup/Service/Title", "/GuidedSetup/Service/Selected",
                            ["/GuidedSetup/Service/DialogOk"], "/GuidedSetup/Service/DialogCancel")))
                ]
            });

            await AddFirstDeviceAsync(viewModel);
            await viewModel.NextAsync(); // Device -> Service
            Assert.Equal(1, viewModel.CurrentStepIndex);

            var dialogCard = viewModel.ServiceStep.Services
                .Single(card => card.PluginId == "SERVICE2");
            var plainCard = viewModel.ServiceStep.Services
                .Single(card => card.PluginId == "SERVICE1");

            // The dialog's strings resolve from their keys
            Assert.Equal(Translator.Get.String("/GuidedSetup/Service/Title"),
                dialogCard.DialogTitle);
            Assert.Equal(Translator.Get.String("/GuidedSetup/Service/Selected"),
                dialogCard.DialogBody);
            Assert.Equal(new[] { Translator.Get.String("/GuidedSetup/Service/DialogOk") },
                dialogCard.DialogBullets);

            // Selecting a card with setup info opens the dialog, nothing is
            // selected yet
            await viewModel.ServiceStep.SelectServiceAsync(dialogCard);
            Assert.True(viewModel.ServiceStep.IsInfoDialogOpen);
            Assert.Equal(dialogCard, viewModel.ServiceStep.PendingService);
            Assert.Null(viewModel.ServiceStep.SelectedService);
            Assert.False(dialogCard.IsSelected);
            Assert.False(viewModel.ServiceStep.CanProceed);

            // Cancel closes the dialog without selecting
            viewModel.ServiceStep.CancelInfoDialog();
            Assert.False(viewModel.ServiceStep.IsInfoDialogOpen);
            Assert.Null(viewModel.ServiceStep.PendingService);
            Assert.Null(viewModel.ServiceStep.SelectedService);

            // Ok selects the pending service, exclusively
            await viewModel.ServiceStep.SelectServiceAsync(dialogCard);
            await viewModel.ServiceStep.ConfirmInfoDialogAsync();
            Assert.Equal(dialogCard, viewModel.ServiceStep.SelectedService);
            Assert.True(dialogCard.IsSelected);
            Assert.False(plainCard.IsSelected);
            Assert.False(viewModel.ServiceStep.IsInfoDialogOpen);
            Assert.True(viewModel.ServiceStep.CanProceed);

            // Re-selecting the active card is a no-op (no dialog re-opens)
            await viewModel.ServiceStep.SelectServiceAsync(dialogCard);
            Assert.False(viewModel.ServiceStep.IsInfoDialogOpen);
            Assert.Equal(dialogCard, viewModel.ServiceStep.SelectedService);

            // A plain card selects immediately without opening an info dialog
            var plainStep = new GuidedSetupServiceStepViewModel(
                [ServicePlugin("SERVICE1", "Plain VR")], initialServicePluginId: "");
            var freshPlainCard = Assert.Single(plainStep.Services);
            await plainStep.SelectServiceAsync(freshPlainCard);
            Assert.Equal(freshPlainCard, plainStep.SelectedService);
            Assert.True(freshPlainCard.IsSelected);
            Assert.False(plainStep.IsInfoDialogOpen);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The re-run flow: current choices are preselected
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ReRunSetupPreselectsCurrentChoices()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins =
                [
                    DevicePlugin("DEVICE1", "First camera"),
                    DevicePlugin("DEVICE2", "Current camera")
                ],
                ServicePlugins =
                [
                    ServicePlugin("SERVICE1", "First VR"),
                    ServicePlugin("SERVICE2", "Current VR")
                ],
                InitialDevicePluginId = "DEVICE2",
                InitialServicePluginId = "SERVICE2"
            });

            // The current base device is pre-populated in SelectedDevices on the device step
            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            Assert.Equal("DEVICE2", viewModel.DeviceStep.ConfirmedPluginId);
            Assert.True(viewModel.DeviceStep.CanProceed);

            // The current service endpoint is already selected
            Assert.Equal("SERVICE2", viewModel.ServiceStep.SelectedService?.PluginId);
            Assert.True(viewModel.ServiceStep.Services
                .Single(card => card.PluginId == "SERVICE2").IsSelected);

            // The pre-populated choices walk straight through the 2-step shell
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.Equal("DEVICE2", viewModel.DeviceStep.ConfirmedPluginId);
            await viewModel.NextAsync(); // Device -> Service
            Assert.Equal(1, viewModel.CurrentStepIndex);
            Assert.Equal("SERVICE2", viewModel.ServiceStep.SelectedService?.PluginId);
            Assert.True(viewModel.IsLastStep);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The ISetupWizardProvider modal host
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task SetupWizardHostRunsStepsWithLogAndProgress()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var stepA = new StubWizardStep("a");
            var stepB = new StubWizardStep("b");
            stepA.OnNext = host =>
            {
                host.AppendLog("Hello", LogSeverity.Warning);
                host.ReportProgress(0.5, "Working");
                return Task.FromResult(true);
            };

            var viewModel = new SetupWizardViewModel(new StubWizardProvider(stepA, stepB));

            Assert.Equal("Test wizard", viewModel.Title);
            Assert.Equal(2, viewModel.StepCount);
            Assert.Equal(stepA, viewModel.CurrentStep);
            Assert.IsType<TextBlock>(viewModel.CurrentStepContent);
            Assert.False(viewModel.IsLastStep);
            Assert.False(viewModel.CanGoBack);
            Assert.Equal(Translator.Get.String("/SetupWizard/StepLabel")
                .Format("1", "2"), viewModel.StepIndexLabel);
            Assert.Equal(Translator.Get.String("/SetupWizard/Buttons/Next"),
                viewModel.NextButtonText);

            // Entering is idempotent: re-showing the host re-enters nothing
            await viewModel.StartAsync();
            await viewModel.StartAsync();
            Assert.Equal(1, stepA.Entered);

            // A blocked step disables Next and fires no transitions
            stepA.CanProceed = false;
            Assert.False(viewModel.CanGoNext);
            await viewModel.NextAsync();
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.Equal(0, stepA.Left);

            // Unblocking re-enables Next; the step's work runs, its log and
            // progress land in the host, and the flow advances
            stepA.CanProceed = true;
            Assert.True(viewModel.CanGoNext);

            await viewModel.NextAsync();
            Assert.Equal(1, viewModel.CurrentStepIndex);
            Assert.Equal(1, stepA.Left);
            Assert.Equal(1, stepB.Entered);
            Assert.Contains("[Warn] Hello", viewModel.LogLines);
            Assert.True(viewModel.HasProgress);
            Assert.Equal(0.5, viewModel.ProgressFraction);
            Assert.Equal("Working", viewModel.StatusText);
            Assert.False(viewModel.IsProgressIndeterminate);

            // A null fraction flips the bar to indeterminate
            viewModel.ReportProgress(null);
            Assert.True(viewModel.IsProgressIndeterminate);

            // Localized strings resolve through the host
            Assert.Equal(Translator.Get.String("/GuidedSetup/Title"),
                viewModel.RequestLocalizedString("/GuidedSetup/Title"));

            // Back re-enters the previous step, the log pane survives
            await viewModel.BackAsync();
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.Equal(2, stepA.Entered);
            Assert.Equal(1, stepB.Left);
            Assert.Contains("[Warn] Hello", viewModel.LogLines);

            // A false OnNextAsync keeps the user on the current step,
            // without leaving it
            stepA.OnNext = _ => Task.FromResult(false);
            await viewModel.NextAsync();
            Assert.Equal(0, viewModel.CurrentStepIndex);
            Assert.Equal(1, stepA.Left);

            // The last step's Next finishes the wizard
            stepA.OnNext = null;
            await viewModel.NextAsync();
            var finished = 0;
            viewModel.Finished += (_, _) => finished++;
            stepB.OnNext = host =>
            {
                host.AppendLog("Done", LogSeverity.Error);
                return Task.FromResult(true);
            };

            await viewModel.NextAsync();
            Assert.Equal(1, finished);
            Assert.Contains("[Error] Done", viewModel.LogLines);

            // Close asks the host to dismiss the modal
            var closeRequested = 0;
            viewModel.CloseRequested += (_, _) => closeRequested++;
            viewModel.Close();
            Assert.Equal(1, closeRequested);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Tracking profiles: capture and switch without deleting anything
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void ProfileCaptureAndSwitchTogglesEnableFlagsWithoutDeleting()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // Two active configured devices, and an unused third plugin
            var (baseWrapper, _) = RegisterDevice("DEVBASE", "Primary camera");
            var (overrideWrapper, _) = RegisterDevice("DEVOVER", "Additional camera");
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);
            AppData.Settings.DisabledPluginIds.Add("DEVOTHER");
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Guid = "DEVBASE", PluginType = AppPlugins.PluginType.TrackingDevice
            });
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Guid = "DEVOVER", PluginType = AppPlugins.PluginType.TrackingDevice
            });
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Guid = "DEVOTHER", PluginType = AppPlugins.PluginType.TrackingDevice
            });

            // The default lower-body trackers (waist + feet) are enabled out
            // of the box, the elbows are not; one enabled and one disabled
            // handoff rule, one enabled fusion
            var waist = AppData.Settings.Trackers
                .Single(tracker => tracker.Role == TrackerType.TrackerWaist);
            var leftFoot = AppData.Settings.Trackers
                .Single(tracker => tracker.Role == TrackerType.TrackerLeftFoot);
            var rightFoot = AppData.Settings.Trackers
                .Single(tracker => tracker.Role == TrackerType.TrackerRightFoot);
            var elbow = AppData.Settings.Trackers
                .Single(tracker => tracker.Role == TrackerType.TrackerLeftElbow);
            waist.IsActiveEnabled = true;
            elbow.IsActiveEnabled = false;

            var leftRule = new HandoffRule { TargetKey = LeftControllerTargetKey };
            var rightRule = new HandoffRule { TargetKey = RightControllerTargetKey, Enabled = false };
            AppData.Settings.HandoffRules.Add(leftRule);
            AppData.Settings.HandoffRules.Add(rightRule);

            var fusion = new DeviceFusionRecord
            {
                Id = "fusion-1", TargetDeviceKey = baseWrapper.DeviceKey
            };
            AppData.Settings.DeviceFusions.Add(fusion);

            // Capture: every used device, enabled tracker, rule, and fusion
            var profile = TrackingProfileManager.CreateProfileFromCurrent("Gaming");
            Assert.NotEqual(TrackingProfileManager.DefaultProfileId, profile.Id);
            Assert.Contains(profile, AppData.Settings.Profiles);
            Assert.Equal(TrackingProfileManager.DefaultProfileId, AppData.Settings.ActiveProfileId);

            Assert.Equal(new[] { baseWrapper.DeviceKey, overrideWrapper.DeviceKey },
                profile.ActiveDeviceKeys.ToList());
            Assert.Equal(
                new[] { leftFoot.Serial, rightFoot.Serial, waist.Serial }.Order().ToList(),
                profile.EnabledTrackerSerials.ToList());
            Assert.Equal(new[] { LeftControllerTargetKey },
                profile.EnabledHandoffTargetKeys.ToList());
            Assert.Equal(new[] { "fusion-1" }, profile.EnabledDeviceFusionIds.ToList());

            // Flip everything away from the captured state
            waist.IsActiveEnabled = false;
            elbow.IsActiveEnabled = true;
            leftRule.Enabled = false;
            rightRule.Enabled = true;
            fusion.Enabled = false;
            AppData.Settings.DisabledPluginIds.Add("DEVBASE");
            AppData.Settings.DisabledPluginIds.Remove("DEVOTHER");

            // Switch: only the enable flags flip, nothing is deleted
            Assert.True(TrackingProfileManager.SwitchProfile(profile.Id));
            Assert.True(waist.IsActiveEnabled);
            Assert.False(elbow.IsActiveEnabled);
            Assert.True(leftRule.Enabled);
            Assert.False(rightRule.Enabled);
            Assert.True(fusion.Enabled);
            Assert.Equal(profile.Id, AppData.Settings.ActiveProfileId);

            // Profile switches never rewrite the plugin-loader preference:
            // the manually flipped DisabledPluginIds state survives either way
            Assert.Contains("DEVBASE", AppData.Settings.DisabledPluginIds);
            Assert.DoesNotContain("DEVOVER", AppData.Settings.DisabledPluginIds);
            Assert.DoesNotContain("DEVOTHER", AppData.Settings.DisabledPluginIds);

            // The stored objects are the very same instances, same counts
            Assert.Same(waist, AppData.Settings.Trackers
                .Single(tracker => tracker.Serial == waist.Serial));
            Assert.Same(elbow, AppData.Settings.Trackers
                .Single(tracker => tracker.Serial == elbow.Serial));
            Assert.Equal(2, AppData.Settings.HandoffRules.Count);
            Assert.Contains(leftRule, AppData.Settings.HandoffRules);
            Assert.Contains(rightRule, AppData.Settings.HandoffRules);
            Assert.Single(AppData.Settings.DeviceFusions);
            Assert.Same(fusion, AppData.Settings.DeviceFusions[0]);

            // The default profile is protected; unknown ids are rejected
            Assert.False(TrackingProfileManager.RenameProfile(
                TrackingProfileManager.DefaultProfileId, "Nope"));
            Assert.False(TrackingProfileManager.DeleteProfile(
                TrackingProfileManager.DefaultProfileId));
            Assert.False(TrackingProfileManager.SwitchProfile("does-not-exist"));
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void ProfilesViewModelCreatesSwitchesAndDeletesCards()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new ProfilesViewModel();

            // Only the default standard profile and built-in Tracking Relay profile exist; default is active
            var defaultCard = Assert.Single(viewModel.StandardProfiles);
            var relayCard = Assert.Single(viewModel.RelaySenderProfiles);
            Assert.True(relayCard.IsRelaySender);
            Assert.Equal(2, viewModel.Profiles.Count);
            Assert.True(defaultCard.IsDefault);
            Assert.True(defaultCard.IsActive);
            Assert.False(viewModel.CanCreate); // No name typed yet
            Assert.False(viewModel.HasError);

            // An empty name is a recoverable error
            viewModel.CreateProfileCommand.Execute(null);
            Assert.True(viewModel.HasError);
            Assert.Equal(Translator.Get.String("/Profiles/NameEmpty"), viewModel.ErrorText);
            Assert.Single(viewModel.StandardProfiles);

            // Creating captures the current setup into a new inactive card
            viewModel.NewProfileName = "Gaming";
            Assert.True(viewModel.CanCreate);
            viewModel.CreateProfileCommand.Execute(null);
            Assert.False(viewModel.HasError);
            Assert.Equal(string.Empty, viewModel.NewProfileName);
            Assert.Equal(2, viewModel.StandardProfiles.Count);
            Assert.Equal(3, viewModel.Profiles.Count);

            var gamingCard = viewModel.StandardProfiles.Single(card => card.DisplayName == "Gaming");
            Assert.False(gamingCard.IsActive);
            Assert.False(gamingCard.IsDefault);
            // AppSettings.CreateDefaults() enables 3 default trackers (waist + feet)
            Assert.Equal(Translator.Get.String("/Profiles/Summary")
                .Format("0", "3", "0", "0"), gamingCard.SummaryText);

            // Switching applies the profile and refreshes the cards
            var switched = 0;
            string switchedTo = null;
            viewModel.ProfileSwitched += (_, id) =>
            {
                switched++;
                switchedTo = id;
            };

            viewModel.SwitchProfileCommand.Execute(gamingCard);
            Assert.Equal(1, switched);
            Assert.Equal(gamingCard.Id, switchedTo);
            Assert.Equal(gamingCard.Id, AppData.Settings.ActiveProfileId);
            Assert.True(viewModel.StandardProfiles.Single(card => card.Id == gamingCard.Id).IsActive);
            Assert.False(viewModel.StandardProfiles.Single(card => card.IsDefault).IsActive);

            // Re-running the setup is surfaced to the host (the Devices page
            // asks for confirmation and restarts the app)
            var reRunRequested = 0;
            viewModel.ReRunSetupRequested += (_, _) => reRunRequested++;
            viewModel.ReRunSetupCommand.Execute(null);
            Assert.Equal(1, reRunRequested);

            // The default card can't be deleted
            viewModel.DeleteProfileCommand.Execute(
                viewModel.StandardProfiles.Single(card => card.IsDefault));
            Assert.Equal(2, viewModel.StandardProfiles.Count);

            // Deleting the active profile falls back to the default
            viewModel.DeleteProfileCommand.Execute(
                viewModel.StandardProfiles.Single(card => card.Id == gamingCard.Id));
            Assert.Single(viewModel.StandardProfiles);
            Assert.Equal(2, viewModel.Profiles.Count);
            Assert.Equal(TrackingProfileManager.DefaultProfileId,
                AppData.Settings.ActiveProfileId);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // View smoke tests
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task GuidedSetupViewRendersTheStepShell()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")]
            });

            var view = new GuidedSetupView { ViewModel = viewModel };
            var window = new Window { Content = view, Width = 1200, Height = 700 };
            window.Show();

            Assert.Equal(viewModel, view.ViewModel);
            Assert.True(view.SetupRoot.IsVisible); // The shell tree rendered

            // Walk Profile -> Device -> Service and verify the shell re-templates cleanly
            await viewModel.NextAsync();
            Assert.Equal(GuidedSetupStepKind.Device, viewModel.CurrentStep.Kind);
            await AddFirstDeviceAsync(viewModel);
            await viewModel.NextAsync();
            Assert.Equal(GuidedSetupStepKind.Service, viewModel.CurrentStep.Kind);
            Assert.True(view.SetupRoot.IsVisible);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task SetupReviewRendersTheCapturedSummary()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")],
                IsNewProfile = true,
                InitialProfileName = "Gaming"
            });

            await WalkToReviewAsync(viewModel);

            var review = new SetupReview { DataContext = viewModel.ReviewStep };
            var window = new Window { Content = review, Width = 900, Height = 600 };
            window.Show();

            Assert.True(review.ReviewRoot.IsVisible);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void SetupWizardViewStartsHostedStepsAndStreamsLogs()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var stepA = new StubWizardStep("a");
            var stepB = new StubWizardStep("b");
            var viewModel = new SetupWizardViewModel(new StubWizardProvider(stepA, stepB));

            var view = new SetupWizardView { ViewModel = viewModel };
            var window = new Window { Content = view, Width = 1000, Height = 640 };
            window.Show();

            // Showing the view starts the wizard: the first step is entered
            Assert.Equal(1, stepA.Entered);

            Assert.Equal(viewModel, view.ViewModel);
            Assert.True(view.WizardRoot.IsVisible);
            Assert.NotNull(view.LogScrollViewer);

            // Appended lines land in the log pane
            viewModel.AppendLog("Streaming", LogSeverity.Info);
            Assert.Equal(new[] { "Streaming" }, viewModel.LogLines.ToList());
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void ProfilesViewRendersProfileCards()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            TrackingProfileManager.CreateProfileFromCurrent("Gaming");
            var viewModel = new ProfilesViewModel();
            Assert.Equal(2, viewModel.StandardProfiles.Count);
            Assert.Single(viewModel.RelaySenderProfiles);
            Assert.Equal(3, viewModel.Profiles.Count);

            var view = new ProfilesView { ViewModel = viewModel };
            var window = new Window { Content = view, Width = 960, Height = 640 };
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(viewModel, view.ViewModel);
            Assert.True(view.IsVisible);
            Assert.True(view.ProfilesListBox.IsVisible);
            Assert.Equal(2, view.ProfilesListBox.ItemCount);
            window.Close();
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Test helpers
    // ------------------------------------------------------------------

    /// <summary> Open the modal configurator, select the first family, and confirm </summary>
    private static async Task AddFirstDeviceAsync(GuidedSetupViewModel viewModel)
    {
        viewModel.DeviceStep.OpenAddDeviceModal();
        var configurator = viewModel.DeviceStep.ActiveConfigurator;
        configurator.SelectFamily(configurator.Families[0]);
        await viewModel.DeviceStep.ConfirmAddDeviceAsync();
    }

    // ------------------------------------------------------------------
    // Wave 1: Profile validation, multi-instance devices, service cards
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ProfileStepRejectsDuplicateAndInvalidNamesAndAllowsOwnNameOnReRun()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var existing = TrackingProfileManager.CreateProfileFromCurrent("VRChat");
            var defaultName = AppData.Settings.ActiveProfile.DisplayName;

            // New profile flow: duplicate (case-insensitive) and invalid chars are rejected
            var newProfileVm = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")],
                IsNewProfile = true,
                InitialProfileName = "Fresh Profile"
            });

            Assert.False(newProfileVm.ProfileStep.HasValidationError);
            Assert.True(newProfileVm.ProfileStep.CanProceed);
            Assert.True(newProfileVm.CanGoNext);

            // Duplicate profile name (case-insensitive)
            newProfileVm.ProfileStep.ProfileName = "vrchat";
            Assert.True(newProfileVm.ProfileStep.IsDuplicateProfileName);
            Assert.True(newProfileVm.ProfileStep.HasValidationError);
            Assert.False(newProfileVm.ProfileStep.CanProceed);
            Assert.False(newProfileVm.CanGoNext);
            await newProfileVm.NextAsync();
            Assert.Equal(0, newProfileVm.CurrentStepIndex);

            // Invalid filename / control characters
            foreach (var invalidName in new[] { "My/Profile", "Bad:Name", "Tab\tName" })
            {
                newProfileVm.ProfileStep.ProfileName = invalidName;
                Assert.True(newProfileVm.ProfileStep.HasInvalidCharacters, $"Expected invalid: {invalidName}");
                Assert.True(newProfileVm.ProfileStep.HasValidationError, $"Expected error: {invalidName}");
                Assert.False(newProfileVm.ProfileStep.CanProceed);
                Assert.False(newProfileVm.CanGoNext);
                await newProfileVm.NextAsync();
                Assert.Equal(0, newProfileVm.CurrentStepIndex);
            }

            // Re-run flow (!IsNewProfile): keeping the current profile's own name is allowed
            var rerunVm = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [DevicePlugin("DEVICE1", "Test camera")],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")],
                IsNewProfile = false,
                InitialProfileName = defaultName
            });

            Assert.False(rerunVm.ProfileStep.IsDuplicateProfileName);
            Assert.False(rerunVm.ProfileStep.HasValidationError);
            Assert.True(rerunVm.ProfileStep.CanProceed);

            // Same own name with different casing is still allowed
            rerunVm.ProfileStep.ProfileName = defaultName.ToUpperInvariant();
            Assert.False(rerunVm.ProfileStep.IsDuplicateProfileName);
            Assert.False(rerunVm.ProfileStep.HasValidationError);
            Assert.True(rerunVm.ProfileStep.CanProceed);

            // Colliding with another profile is still rejected
            rerunVm.ProfileStep.ProfileName = existing.DisplayName.ToLowerInvariant();
            Assert.True(rerunVm.ProfileStep.IsDuplicateProfileName);
            Assert.True(rerunVm.ProfileStep.HasValidationError);
            Assert.False(rerunVm.ProfileStep.CanProceed);
        }
        finally
        {
            Restore(previous);
        }
    }

    [Fact]
    public void ProfilesViewModelCommitRenameRejectsDuplicatesAndInvalidCharacters()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var alpha = TrackingProfileManager.CreateProfileFromCurrent("Alpha");
            TrackingProfileManager.CreateProfileFromCurrent("Beta");

            var vm = new ProfilesViewModel();
            vm.SelectedProfile = vm.Profiles.Single(p => p.Id == alpha.Id);

            // Case-insensitive duplicate of another profile is rejected
            vm.EditableProfileName = "beta";
            vm.CommitRename();
            Assert.True(vm.HasError);
            Assert.Equal("Alpha", vm.SelectedProfile.DisplayName);
            Assert.Equal("Alpha", vm.EditableProfileName);

            // Invalid filename / control characters are rejected
            foreach (var invalidName in new[] { "My/Profile", "Bad:Name", "Ctrl\nChar" })
            {
                vm.EditableProfileName = invalidName;
                vm.CommitRename();
                Assert.True(vm.HasError, $"Expected error for: {invalidName}");
                Assert.Equal("Alpha", vm.SelectedProfile.DisplayName);
                Assert.Equal("Alpha", vm.EditableProfileName);
            }

            // Keeping own name (even with different casing) is not rejected as duplicate
            vm.EditableProfileName = "alpha";
            vm.CommitRename();
            Assert.False(vm.HasError);
            Assert.Equal("alpha", vm.SelectedProfile.DisplayName);

            // Valid unique rename succeeds
            vm.EditableProfileName = "Gamma";
            vm.CommitRename();
            Assert.False(vm.HasError);
            Assert.Equal("Gamma", vm.SelectedProfile.DisplayName);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task MultiInstanceDevicePluginAllowsMultipleInstancesWithUniqueNamesAndPersistsBoth()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var multiPlugin = DevicePlugin("SAMPLE", "Sample Device", supportsMultipleDevices: true);
            var servicePlugin = ServicePlugin("SERVICE1", "Test VR");

            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [multiPlugin],
                ServicePlugins = [servicePlugin]
            });

            await viewModel.NextAsync(); // Profile -> Device

            // Add first instance
            viewModel.DeviceStep.OpenAddDeviceModal();
            var configurator1 = viewModel.DeviceStep.ActiveConfigurator;
            configurator1.SelectFamily(configurator1.Families.Single(f => f.FamilyId == "plugin:SAMPLE"));
            Assert.True(configurator1.CanConfirm);
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();

            Assert.Single(viewModel.DeviceStep.SelectedDevices);
            var first = viewModel.DeviceStep.SelectedDevices[0];
            Assert.Equal("Sample Device", first.DisplayName);
            Assert.Equal("SAMPLE", first.InstanceId);
            Assert.Equal("SAMPLE::SAMPLE", first.InstanceKey);

            // Add second instance of the same multi-instance plugin
            viewModel.DeviceStep.OpenAddDeviceModal();
            var configurator2 = viewModel.DeviceStep.ActiveConfigurator;
            var secondVariant = configurator2.Families
                .SelectMany(f => f.Variants)
                .Single(v => v.PluginId == "SAMPLE");
            Assert.True(secondVariant.IsSupported);
            Assert.Equal(DeviceUnsupportedReason.None, secondVariant.UnsupportedReason);

            configurator2.SelectFamily(configurator2.Families.Single(f => f.FamilyId == "plugin:SAMPLE"));
            Assert.True(configurator2.CanConfirm);
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();

            Assert.Equal(2, viewModel.DeviceStep.SelectedDevices.Count);
            var second = viewModel.DeviceStep.SelectedDevices[1];
            Assert.Equal("Sample Device (1)", second.DisplayName);
            Assert.Equal("SAMPLE#1", second.InstanceId);
            Assert.Equal("SAMPLE::SAMPLE#1", second.InstanceKey);
            Assert.NotEqual(first.InstanceId, second.InstanceId);
            Assert.NotEqual(first.InstanceKey, second.InstanceKey);

            // Finish and verify both are persisted as separate ConfiguredDeviceRecords
            await viewModel.NextAsync(); // Device -> Service
            viewModel.ServiceStep.SelectService(viewModel.ServiceStep.Services[0]);
            await viewModel.NextAsync(); // Service -> Review
            await viewModel.NextAsync(); // Finish

            var persisted = AppData.Settings.ConfiguredDevices
                .Where(d => d.PluginId == "SAMPLE")
                .ToList();
            Assert.Equal(2, persisted.Count);
            Assert.Contains(persisted, d => d.Serial == "SAMPLE" && d.DeviceKey == "SAMPLE::SAMPLE");
            Assert.Contains(persisted, d =>
                d.Serial == "SAMPLE#1" &&
                d.DeviceKey == "SAMPLE::SAMPLE#1" &&
                d.CustomDisplayName == "Sample Device (1)");
            Assert.Equal(2, persisted.Select(d => d.DeviceKey).Distinct().Count());
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task SingleInstanceDevicePluginBlocksSecondInstanceWithAlreadyConfigured()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var singlePlugin = DevicePlugin("SINGLE1", "Single Camera", supportsMultipleDevices: false);
            var viewModel = new GuidedSetupViewModel(new GuidedSetupOptions
            {
                DevicePlugins = [singlePlugin],
                ServicePlugins = [ServicePlugin("SERVICE1", "Test VR")]
            });

            await viewModel.NextAsync(); // Profile -> Device

            // Add first instance
            viewModel.DeviceStep.OpenAddDeviceModal();
            viewModel.DeviceStep.ActiveConfigurator.SelectFamily(
                viewModel.DeviceStep.ActiveConfigurator.Families[0]);
            await viewModel.DeviceStep.ConfirmAddDeviceAsync();
            Assert.Single(viewModel.DeviceStep.SelectedDevices);

            // Second attempt is blocked with AlreadyConfigured
            viewModel.DeviceStep.OpenAddDeviceModal();
            var configurator = viewModel.DeviceStep.ActiveConfigurator;
            var variant = configurator.Families
                .SelectMany(f => f.Variants)
                .Single(v => v.PluginId == "SINGLE1");
            Assert.False(variant.IsSupported);
            Assert.Equal(DeviceUnsupportedReason.AlreadyConfigured, variant.UnsupportedReason);

            configurator.SelectFamily(configurator.Families[0]);
            Assert.False(configurator.CanConfirm);
            Assert.False(viewModel.DeviceStep.CanConfirmModal);
        }
        finally
        {
            Restore(previous);
        }
    }

    [Fact]
    public void ServiceCardDescriptionUsesLiteralNonKeyBodyInsteadOfPublisher()
    {
        EnsureLoggerInitialized();

        const string literalDescription = "Connect Amethyst to SteamVR as a virtual tracker driver.";
        var steamVrPlugin = ServicePlugin(
            "STEAMVR", "SteamVR",
            setupData: new StubSetupData(new SetupInfoDialogData("SteamVR", literalDescription, [])),
            publisher: "K2VR Team");

        var card = new GuidedSetupServiceCardViewModel(steamVrPlugin);
        Assert.Equal(literalDescription, card.Description);
        Assert.NotEqual("K2VR Team", card.Description);

        // Unresolved localization key starting with '/' falls back to Publisher
        var keyOnlyPlugin = ServicePlugin(
            "OTHERVR", "Other VR",
            setupData: new StubSetupData(new SetupInfoDialogData("Other", "/Unresolved/Body/Key", [])),
            publisher: "K2VR Team");

        var fallbackCard = new GuidedSetupServiceCardViewModel(keyOnlyPlugin);
        Assert.Equal("K2VR Team", fallbackCard.Description);
    }

    /// <summary> Walk the whole 4-step shell to the review step </summary>
    private static async Task WalkToReviewAsync(GuidedSetupViewModel viewModel)
    {
        await viewModel.NextAsync(); // Profile -> Device

        await AddFirstDeviceAsync(viewModel);
        await viewModel.NextAsync(); // Device -> Service

        await viewModel.ServiceStep.SelectServiceAsync(viewModel.ServiceStep.Services[0]);
    }

    /// <summary> A device stub exposing one tracked joint </summary>
    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name)
    {
        var stub = new StubDevice();
        stub.TrackedJoints.Add(new TrackedJoint
        {
            Name = TrackedJointType.JointSpineWaist.ToString(),
            Role = TrackedJointType.JointSpineWaist,
            Position = new Vector3(1f, 0f, 0f),
            Orientation = Quaternion.Identity,
            TrackingState = TrackedJointState.StateTracked
        });

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    /// <summary> A metadata-only device setup plugin handle </summary>
    private static SetupPlugin DevicePlugin(string guid, string name,
        StubDependencyInstaller installer = null, StubSetupData setupData = null,
        bool supportsMultipleDevices = false) => new()
    {
        Name = name,
        Guid = $"{guid}:SETUP",
        Publisher = "Test publisher",
        Website = "https://example.org",
        DependencyInstaller = installer,
        CoreSetupData = setupData,
        SupportsMultipleDevices = supportsMultipleDevices
    };

    /// <summary> A metadata-only service setup plugin handle </summary>
    private static SetupPlugin ServicePlugin(string guid, string name,
        StubSetupData setupData = null, string publisher = "Test publisher") => new()
    {
        Name = name,
        Guid = $"{guid}:SETUP",
        Publisher = publisher,
        Website = "https://example.org",
        CoreSetupData = setupData
    };

    // ------------------------------------------------------------------
    // Stubs
    // ------------------------------------------------------------------

    private sealed class StubDependency : IDependency
    {
        /// <summary> Decides the install outcome; defaults to success </summary>
        public Func<StubDependency, bool> InstallOutcome { get; init; }

        public string Name { get; init; } = "Test dependency";

        public bool IsMandatory { get; init; } = true;

        public bool IsInstalled { get; set; }

        public string InstallerEula { get; init; } = "";

        public int InstallCalls { get; private set; }

        public Task<bool> Install(
            IProgress<InstallationProgress> progress, CancellationToken cancellationToken)
        {
            InstallCalls++;
            var outcome = InstallOutcome?.Invoke(this) ?? true;
            IsInstalled = outcome;
            return Task.FromResult(outcome);
        }
    }

    private sealed class StubDependencyInstaller : IDependencyInstaller
    {
        public List<IDependency> Dependencies { get; } = [];

        public List<IFix> Fixes { get; } = [];

        public IDependencyInstaller.ILocalizationHost Host { get; set; }
    }

    /// <summary> Setup data stub carrying an optional info dialog </summary>
    private sealed class StubSetupData(
        SetupInfoDialogData infoDialog = null) : ICoreSetupData
    {
        public object PluginIcon => new TextBlock();
        public string GroupName => "Services";
        public Type PluginType => typeof(IServiceEndpoint);
        public IDeviceVariantMetadata Variant => null;
        public SetupInfoDialogData InfoDialog => infoDialog;
    }

    /// <summary> A scripted setup wizard step </summary>
    private sealed class StubWizardStep : ISetupWizardStep
    {
        private bool _canProceed = true;

        public StubWizardStep(string stepId)
        {
            StepId = stepId;
        }

        public string StepId { get; }

        public string Title => $"Step {StepId}";

        public object ContentView { get; } = new TextBlock();

        public bool CanProceed
        {
            get => _canProceed;
            set
            {
                if (_canProceed == value) return;
                _canProceed = value;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool IsBusy { get; set; }

        public event EventHandler StateChanged;

        /// <summary> The step's Next work; null means plain success </summary>
        public Func<ISetupWizardHost, Task<bool>> OnNext { get; set; }

        public int Entered { get; private set; }

        public int Left { get; private set; }

        public Task OnEnterAsync(ISetupWizardHost host, CancellationToken ct = default)
        {
            Entered++;
            return Task.CompletedTask;
        }

        public Task<bool> OnNextAsync(ISetupWizardHost host, CancellationToken ct = default)
        {
            return OnNext?.Invoke(host) ?? Task.FromResult(true);
        }

        public Task OnLeaveAsync(CancellationToken ct = default)
        {
            Left++;
            return Task.CompletedTask;
        }
    }

    /// <summary> A setup wizard provider stub </summary>
    private sealed class StubWizardProvider(params StubWizardStep[] steps) : ISetupWizardProvider
    {
        public string WizardTitle => "Test wizard";

        public IReadOnlyList<ISetupWizardStep> CreateSteps() => steps;
    }

    private class StubDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];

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
