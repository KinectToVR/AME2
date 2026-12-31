using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Controls;
using Amethyst.Controls.Relay;
using Amethyst.DesignTime;
using Amethyst.Installer.ViewModels;
using Amethyst.Utils;
using Amethyst.Views;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FluentAvalonia.UI.Controls;
using Markdown.Avalonia;

namespace Amethyst.Installer.Views;

/// <summary>
///     The 4-step guided setup shell: Profile Name -> Tracking Devices
///     (hosting <see cref="DeviceConfiguratorView" /> in a <see cref="LargeDialog" />) ->
///     Tracking Service -> Review &amp; Finish. All state lives in
///     <see cref="GuidedSetupViewModel" />; this class wires UI events and the
///     modal <see cref="LargeDialog" /> lifecycle.
/// </summary>
public sealed partial class GuidedSetupView : UserControl
{
    private GuidedSetupViewModel _trackedViewModel;
    private GuidedSetupDeviceStepViewModel _trackedDeviceStep;
    private GuidedSetupServiceStepViewModel _trackedServiceStep;
    private LargeDialog _addDeviceDialog;
    private LargeDialog _serviceDialog;
    private Control _lastAddDeviceSource;
    private Control _lastServiceSource;
    private CancellationTokenSource _stepTransitionCts;
    private readonly List<string> _languageList = [];
    private bool _languageInitFinished;
    private bool _blockLanguageCloseSoundOnce;

    public GuidedSetupView()
    {
        InitializeComponent();
        Logger.Info($"Constructing page: '{GetType().FullName}'...");

        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;

        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SampleGuidedSetup();
    }

    /// <summary> The setup flow this view renders </summary>
    public GuidedSetupViewModel ViewModel
    {
        get => DataContext as GuidedSetupViewModel;
        set => DataContext = value;
    }

    private void OnDataContextChanged(object sender, EventArgs e)
    {
        if (_trackedViewModel is not null)
            _trackedViewModel.PropertyChanged -= ViewModelOnPropertyChanged;

        if (_trackedDeviceStep is not null)
            _trackedDeviceStep.PropertyChanged -= DeviceStepOnPropertyChanged;

        if (_trackedServiceStep is not null)
            _trackedServiceStep.PropertyChanged -= ServiceStepOnPropertyChanged;

        _trackedViewModel = ViewModel;
        if (_trackedViewModel is not null)
            _trackedViewModel.PropertyChanged += ViewModelOnPropertyChanged;

        _trackedDeviceStep = ViewModel?.DeviceStep;
        if (_trackedDeviceStep is not null)
            _trackedDeviceStep.PropertyChanged += DeviceStepOnPropertyChanged;

        _trackedServiceStep = ViewModel?.ServiceStep;
        if (_trackedServiceStep is not null)
            _trackedServiceStep.PropertyChanged += ServiceStepOnPropertyChanged;

        SyncAddDeviceDialog();
        SyncServiceDialog();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelStepTransition();

        if (_trackedViewModel is not null)
        {
            _trackedViewModel.PropertyChanged -= ViewModelOnPropertyChanged;
            _trackedViewModel = null;
        }

        if (_trackedDeviceStep is not null)
        {
            _trackedDeviceStep.PropertyChanged -= DeviceStepOnPropertyChanged;
            _trackedDeviceStep = null;
        }

        if (_trackedServiceStep is not null)
        {
            _trackedServiceStep.PropertyChanged -= ServiceStepOnPropertyChanged;
            _trackedServiceStep = null;
        }

        _addDeviceDialog?.HideImmediate();
        _addDeviceDialog = null;
        _serviceDialog?.HideImmediate();
        _serviceDialog = null;
    }

    private void ViewModelOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GuidedSetupViewModel.CurrentStepIndex))
            _ = AnimateStepTransitionAsync();
    }

    private void CancelStepTransition()
    {
        var cts = _stepTransitionCts;
        _stepTransitionCts = null;
        if (cts is null) return;

        try { cts.Cancel(); } catch { /* ignore */ }
        cts.Dispose();
    }

    private async Task AnimateStepTransitionAsync()
    {
        if (!IsLoaded || StepContentHost is null) return;

        CancelStepTransition();
        var cts = new CancellationTokenSource();
        _stepTransitionCts = cts;

        var host = StepContentHost;
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(180),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0.0),
                    Setters =
                    {
                        new Setter(OpacityProperty, 0.0),
                        new Setter(TranslateTransform.YProperty, 10.0)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1.0),
                    Setters =
                    {
                        new Setter(OpacityProperty, 1.0),
                        new Setter(TranslateTransform.YProperty, 0.0)
                    }
                }
            }
        };

        try
        {
            await animation.RunAsync(host, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another transition or unloaded
        }
        catch (Exception)
        {
            // Headless-safe fallback
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                host.Opacity = 1.0;
                if (host.RenderTransform is TranslateTransform transform)
                    transform.Y = 0.0;
            }
        }
    }

    private void DeviceStepOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GuidedSetupDeviceStepViewModel.ActiveConfigurator))
            SyncAddDeviceDialog();
    }

    private void ServiceStepOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GuidedSetupServiceStepViewModel.IsOverlayOpen))
            SyncServiceDialog();
    }

    private void SyncServiceDialog()
    {
        var step = ViewModel?.ServiceStep;
        if (step is not { IsOverlayOpen: true })
        {
            var existing = _serviceDialog;
            _serviceDialog = null;
            existing?.Hide();
            return;
        }

        // Already open: in-place transitions between Info -> EULA -> Progress -> Error happen inside it
        if (_serviceDialog is { IsOpen: true })
            return;

        var modalShell = BuildServiceModalContent(step);
        var dialog = new LargeDialog { Child = modalShell };
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_serviceDialog, dialog))
            {
                _serviceDialog = null;
                if (step.IsOverlayOpen)
                    step.CancelInfoDialogCommand.Execute(null);
            }
        };

        _serviceDialog = dialog;
        dialog.Show(_lastServiceSource ?? this);
    }

    /// <summary>
    ///     Builds the Step 3 Service setup LargeDialog shell matching DeviceConfiguratorView:
    ///     header bar + info confirmation view + shared BuildModalHostContent (EULA / Progress / Error).
    /// </summary>
    private static Control BuildServiceModalContent(GuidedSetupServiceStepViewModel step)
    {
        var shell = new Grid
        {
            Width = 780,
            MaxWidth = 860,
            Height = 560,
            MaxHeight = 600,
            DataContext = step,
            RowDefinitions = RowDefinitions.Parse("Auto,*")
        };

        // Top Fluent header bar matching DeviceConfiguratorView's BreadcrumbHeader
        var headerTitle = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            FontSize = 18,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerTitle.Bind(TextBlock.TextProperty, new Binding("PendingService.Name"));

        var headerBar = new Border
        {
            Padding = new Thickness(24, 14),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerTitle
        };
        headerBar.Bind(Border.BackgroundProperty,
            headerBar.GetResourceObservable("CardBackgroundFillColorDefaultBrush"));
        headerBar.Bind(Border.BorderBrushProperty,
            headerBar.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        Grid.SetRow(headerBar, 0);
        shell.Children.Add(headerBar);

        // Body host: info confirmation OR shared EULA/progress/error host
        var bodyHost = new Grid();
        Grid.SetRow(bodyHost, 1);

        // Info confirmation view (shown before EULA / install when the service has an InfoDialog)
        var infoGrid = new Grid
        {
            Margin = new Thickness(28, 22, 28, 24),
            RowDefinitions = RowDefinitions.Parse("*,Auto")
        };
        infoGrid.Bind(IsVisibleProperty,
            new Binding(nameof(GuidedSetupServiceStepViewModel.IsInfoDialogContentVisible)));

        var infoScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            AllowAutoHide = true
        };
        var infoStack = new StackPanel { Spacing = 14 };

        var dialogTitle = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        dialogTitle.Bind(TextBlock.TextProperty, new Binding("PendingService.DialogTitle"));
        infoStack.Children.Add(dialogTitle);

        var dialogBody = new TextBlock
        {
            FontSize = 14,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };
        dialogBody.Bind(TextBlock.TextProperty, new Binding("PendingService.DialogBody"));
        infoStack.Children.Add(dialogBody);

        var bulletsList = new ItemsControl
        {
            ItemTemplate = new FuncDataTemplate<string>((text, _) =>
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Margin = new Thickness(0, 4)
                };
                row.Children.Add(new FluentIcons.Avalonia.Fluent.SymbolIcon
                {
                    Symbol = FluentIcons.Common.Symbol.ChevronRight,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.75
                });
                row.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 640
                });
                return row;
            })
        };
        bulletsList.Bind(ItemsControl.ItemsSourceProperty, new Binding("PendingService.DialogBullets"));
        bulletsList.Bind(IsVisibleProperty, new Binding("PendingService.HasDialogBullets"));
        infoStack.Children.Add(bulletsList);

        var warningBar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = false
        };
        warningBar.Bind(InfoBar.MessageProperty, new Binding("PendingService.DialogWarning"));
        warningBar.Bind(IsVisibleProperty, new Binding("PendingService.HasDialogWarning"));
        infoStack.Children.Add(warningBar);

        infoScroll.Content = infoStack;
        Grid.SetRow(infoScroll, 0);
        infoGrid.Children.Add(infoScroll);

        var infoButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        infoButtons.Children.Add(new Button
        {
            Classes = { "vr" },
            CornerRadius = new CornerRadius(4),
            MinWidth = 120,
            Padding = new Thickness(18, 10),
            FontWeight = FontWeight.SemiBold,
            Command = step.CancelInfoDialogCommand,
            Content = Translator.Get.String("/GuidedSetup/Service/DialogCancel")
        });
        infoButtons.Children.Add(new Button
        {
            Classes = { "accent", "vr" },
            CornerRadius = new CornerRadius(4),
            MinWidth = 120,
            Padding = new Thickness(18, 10),
            FontWeight = FontWeight.SemiBold,
            Command = step.ConfirmInfoDialogCommand,
            Content = Translator.Get.String("/GuidedSetup/Service/DialogOk")
        });
        Grid.SetRow(infoButtons, 1);
        infoGrid.Children.Add(infoButtons);

        bodyHost.Children.Add(infoGrid);
        bodyHost.Children.Add(BuildModalHostContent(step));
        shell.Children.Add(bodyHost);

        return shell;
    }

    private void SyncAddDeviceDialog()
    {
        var step = ViewModel?.DeviceStep;
        if (step?.ActiveConfigurator is null)
        {
            var existing = _addDeviceDialog;
            _addDeviceDialog = null;
            existing?.Hide();
            return;
        }

        var cancelButton = new Button
        {
            Classes = { "vr" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = Translator.Get.String("/DevicesPage/Buttons/Cancel"),
            Command = step.CancelAddDeviceModalCommand
        };

        var sidebarFooter = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        sidebarFooter.Children.Add(new Separator { Margin = new Thickness(2, 2, 2, 4) });
        sidebarFooter.Children.Add(cancelButton);

        var confirmButton = new Button
        {
            Classes = { "accent", "vr" },
            MinWidth = 130,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Content = Translator.Get.String("/GuidedSetup/Device/AddDevice"),
            Command = step.ConfirmAddDeviceCommand,
            DataContext = step
        };
        confirmButton.Bind(IsEnabledProperty, new Binding(nameof(GuidedSetupDeviceStepViewModel.CanConfirmModal)));

        var configurator = step.ActiveConfigurator;
        var configuratorView = new DeviceConfiguratorView
        {
            Width = 940,
            MaxWidth = 960,
            Height = 600,
            MaxHeight = 620,
            ViewModel = configurator,
            SidebarHeaderContent = new TextBlock
            {
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Text = Translator.Get.String("/GuidedSetup/Device/ModalTitle")
            },
            SidebarFooterContent = sidebarFooter,
            DetailFooterContent = confirmButton,
            HostContent = BuildModalHostContent(step)
        };

        var dialog = new LargeDialog { Child = configuratorView };

        void OnRelayConnectionCommitted(object sender, RelayConnectionCommittedEventArgs args)
        {
            configurator.RelayConnectionCommitted -= OnRelayConnectionCommitted;
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
            step.CompleteRelayConnectionAdd(args);
        }

        configurator.RelayConnectionCommitted += OnRelayConnectionCommitted;

        dialog.Closed += (_, _) =>
        {
            configurator.RelayConnectionCommitted -= OnRelayConnectionCommitted;
            if (ReferenceEquals(_addDeviceDialog, dialog))
            {
                _addDeviceDialog = null;
                if (step.ActiveConfigurator is not null)
                    step.CancelAddDeviceModalCommand.Execute(null);
            }
        };

        _addDeviceDialog = dialog;
        dialog.Show(_lastAddDeviceSource ?? this);
    }

    /// <summary>
    ///     Builds the post-confirm content inside the LargeDialog
    ///     (EULA gate, dependency installation progress, and recoverable error InfoBar).
    /// </summary>
    private static Control BuildModalHostContent(IDependencyInstallHost step)
    {
        var root = new Grid
        {
            DataContext = step,
            Margin = new Thickness(28, 22, 28, 24)
        };

        // EULA panel
        var eulaGrid = new Grid
        {
            RowDefinitions = RowDefinitions.Parse("Auto,*,Auto")
        };
        eulaGrid.Bind(IsVisibleProperty, new Binding(nameof(IDependencyInstallHost.IsEulaPending)));

        var eulaHeader = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 14) };
        eulaHeader.Children.Add(new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Text = Translator.Get.String("/GuidedSetup/Device/EulaTitle")
        });
        var eulaSubtitle = new TextBlock { FontSize = 13, Opacity = 0.72 };
        eulaSubtitle.Bind(TextBlock.TextProperty, new Binding(nameof(IDependencyInstallHost.EulaTitle)));
        eulaHeader.Children.Add(eulaSubtitle);
        Grid.SetRow(eulaHeader, 0);
        eulaGrid.Children.Add(eulaHeader);

        var eulaViewer = new MarkdownScrollViewer();
        eulaViewer.Bind(MarkdownScrollViewer.MarkdownProperty,
            new Binding(nameof(IDependencyInstallHost.EulaText)));
        var eulaBorder = new Border
        {
            Classes = { "cardSingle" },
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(20, 16),
            Child = eulaViewer
        };
        Grid.SetRow(eulaBorder, 1);
        eulaGrid.Children.Add(eulaBorder);

        var eulaButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        eulaButtons.Children.Add(new Button
        {
            Classes = { "vr" },
            CornerRadius = new CornerRadius(4),
            MinWidth = 120,
            Padding = new Thickness(18, 10),
            FontWeight = FontWeight.SemiBold,
            Command = step.DeclineEulaCommand,
            Content = Translator.Get.String("/GuidedSetup/Device/EulaDecline")
        });
        eulaButtons.Children.Add(new Button
        {
            Classes = { "accent", "vr" },
            CornerRadius = new CornerRadius(4),
            MinWidth = 120,
            Padding = new Thickness(18, 10),
            FontWeight = FontWeight.SemiBold,
            Command = step.AcceptEulaCommand,
            Content = Translator.Get.String("/GuidedSetup/Device/EulaAccept")
        });
        Grid.SetRow(eulaButtons, 2);
        eulaGrid.Children.Add(eulaButtons);

        // Progress panel
        var progressPanel = new StackPanel
        {
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Width = 460
        };
        progressPanel.Bind(IsVisibleProperty, new Binding(nameof(IDependencyInstallHost.HasProgress)));

        progressPanel.Children.Add(new FluentIcons.Avalonia.Fluent.SymbolIcon
        {
            Symbol = FluentIcons.Common.Symbol.ArrowDownload,
            FontSize = 36,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        var progressText = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        progressText.Bind(TextBlock.TextProperty, new Binding(nameof(IDependencyInstallHost.ProgressText)));
        progressPanel.Children.Add(progressText);

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        progressBar.Bind(ProgressBar.ValueProperty,
            new Binding(nameof(IDependencyInstallHost.ProgressFraction)) { TargetNullValue = 0.0 });
        progressBar.Bind(ProgressBar.IsIndeterminateProperty,
            new Binding(nameof(IDependencyInstallHost.ProgressIsIndeterminate)));
        progressPanel.Children.Add(progressBar);

        // Recoverable error panel (real FluentAvalonia InfoBar + Retry)
        var errorPanel = new StackPanel
        {
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 560
        };
        errorPanel.Bind(IsVisibleProperty, new Binding(nameof(IDependencyInstallHost.HasModalError)));

        var errorInfoBar = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsOpen = true,
            IsClosable = false
        };
        errorInfoBar.Bind(InfoBar.MessageProperty, new Binding(nameof(IDependencyInstallHost.ModalErrorText)));
        errorPanel.Children.Add(errorInfoBar);

        errorPanel.Children.Add(new Button
        {
            Classes = { "accent", "vr" },
            CornerRadius = new CornerRadius(4),
            MinWidth = 110,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Command = step.RetryInstallCommand,
            Content = Translator.Get.String("/GuidedSetup/Device/Retry")
        });

        root.Children.Add(eulaGrid);
        root.Children.Add(progressPanel);
        root.Children.Add(errorPanel);
        return root;
    }

    private void AddDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.DeviceStep is not { } step) return;
        _lastAddDeviceSource = sender as Control;
        step.OpenAddDeviceModalCommand.Execute(null);
    }

    private void RemoveDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not GuidedSetupSelectedDevice device) return;
        ViewModel?.DeviceStep.RemoveSelectedDeviceCommand.Execute(device);
    }

    private async void RelaySenderShortcut_Tapped(object sender, TappedEventArgs e)
    {
        if (ViewModel is null) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ViewModel.UseAsRelaySenderCommand.ExecuteAsync(null);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PopulateLanguages();
    }

    private void PopulateLanguages()
    {
        _languageInitFinished = false;
        LanguageOptionBox.Items.Clear();
        _languageList.Clear();

        if (Interfacing.GetAvailableResourceLanguages(entry =>
            {
                var code = Path.GetFileNameWithoutExtension(entry);
                _languageList.Add(code);
                LanguageOptionBox.Items.Add(Interfacing.GetLocalizedLanguageName(code));

                if (string.Equals(code, AppData.Settings.AppLanguage, StringComparison.OrdinalIgnoreCase))
                    LanguageOptionBox.SelectedIndex = LanguageOptionBox.Items.Count - 1;
            }).Count <= 0)
            return;

        LanguageComboButton.Flyout?.Hide();
        _blockLanguageCloseSoundOnce = true;
        _languageInitFinished = true;
    }

    private void LanguageOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_languageInitFinished) return;
        if (LanguageOptionBox.SelectedIndex < 0 || LanguageOptionBox.SelectedIndex >= _languageList.Count)
        {
            if (e.RemovedItems.Count > 0) LanguageOptionBox.SelectedItem = e.RemovedItems[0];
            return;
        }

        AppData.Settings.AppLanguage = _languageList[LanguageOptionBox.SelectedIndex];
        AppData.Settings.SaveSettings();

        Interfacing.LoadJsonStringResourcesEnglish();
        Interfacing.LoadJsonStringResources(AppData.Settings.AppLanguage);

        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();
        ViewModel?.RefreshLocalization();

        PopulateLanguages();
    }

    private void LanguageFlyout_Opened(object sender, EventArgs e)
    {
        if (!_languageInitFinished) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void LanguageFlyout_Closed(object sender, EventArgs e)
    {
        if (!_languageInitFinished) return;
        if (_blockLanguageCloseSoundOnce)
        {
            _blockLanguageCloseSoundOnce = false;
            return;
        }

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void ServiceCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not GuidedSetupServiceCardViewModel card) return;
        if (ViewModel?.ServiceStep is not { } step) return;

        _lastServiceSource = sender as Control;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        step.SelectServiceCommand.Execute(card);
    }
}
