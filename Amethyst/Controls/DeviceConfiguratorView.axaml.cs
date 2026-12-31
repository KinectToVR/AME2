using System.ComponentModel;
using Amethyst.Controls.Relay;
using Amethyst.DesignTime;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Amethyst.Controls;

/// <summary>
///     The shared device-selection surface: a grey family sidebar, a
///     cascading variant column for multi-variant families, and a
///     contextual details pane. Confirming a choice flattens the
///     selectors into a breadcrumb with a 'Change selection' action;
///     hosts provide their own Cancel / Confirm buttons and render any
///     follow-up content through <see cref="HostContent" />.
/// </summary>
public partial class DeviceConfiguratorView : UserControl
{
    public static readonly StyledProperty<DeviceConfiguratorViewModel> ViewModelProperty =
        AvaloniaProperty.Register<DeviceConfiguratorView, DeviceConfiguratorViewModel>(nameof(ViewModel));

    public static readonly StyledProperty<object> HostContentProperty =
        AvaloniaProperty.Register<DeviceConfiguratorView, object>(nameof(HostContent));

    public static readonly StyledProperty<object> SidebarHeaderContentProperty =
        AvaloniaProperty.Register<DeviceConfiguratorView, object>(nameof(SidebarHeaderContent));

    public static readonly StyledProperty<object> SidebarFooterContentProperty =
        AvaloniaProperty.Register<DeviceConfiguratorView, object>(nameof(SidebarFooterContent));

    public static readonly StyledProperty<object> DetailFooterContentProperty =
        AvaloniaProperty.Register<DeviceConfiguratorView, object>(nameof(DetailFooterContent));

    public DeviceConfiguratorView()
    {
        InitializeComponent();

        // Opened directly in the designer: offer the sample plugin
        // metadata so the selectors always have families to list
        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SampleDeviceConfigurator();
    }

    /// <summary> The selection state this view renders </summary>
    public DeviceConfiguratorViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary> Host content shown below the breadcrumb once a choice is confirmed </summary>
    public object HostContent
    {
        get => GetValue(HostContentProperty);
        set => SetValue(HostContentProperty, value);
    }

    /// <summary> Optional header pinned to the top of the family sidebar </summary>
    public object SidebarHeaderContent
    {
        get => GetValue(SidebarHeaderContentProperty);
        set => SetValue(SidebarHeaderContentProperty, value);
    }

    /// <summary> Optional footer pinned under a separator at the bottom of the family sidebar (e.g. Cancel) </summary>
    public object SidebarFooterContent
    {
        get => GetValue(SidebarFooterContentProperty);
        set => SetValue(SidebarFooterContentProperty, value);
    }

    /// <summary> Optional footer pinned to the bottom of the right detail pane (e.g. Confirm) </summary>
    public object DetailFooterContent
    {
        get => GetValue(DetailFooterContentProperty);
        set => SetValue(DetailFooterContentProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != ViewModelProperty) return;
        if (change.OldValue is DeviceConfiguratorViewModel oldViewModel)
            oldViewModel.PropertyChanged -= ViewModelOnPropertyChanged;
        if (change.NewValue is not DeviceConfiguratorViewModel newViewModel) return;

        newViewModel.PropertyChanged += ViewModelOnPropertyChanged;
        SyncSelection();
    }

    private void ViewModelOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceConfiguratorViewModel.SelectedFamily))
        {
            if ((DeviceConfiguratorFamily)FamilyList.SelectedItem != ViewModel.SelectedFamily)
                FamilyList.SelectedItem = ViewModel.SelectedFamily;
            if ((DeviceConfiguratorEntry)VariantList.SelectedItem != ViewModel.SelectedVariant)
                VariantList.SelectedItem = ViewModel.SelectedVariant;
        }
        else if (e.PropertyName is nameof(DeviceConfiguratorViewModel.SelectedVariant)
                 or nameof(DeviceConfiguratorViewModel.ShowAdvancedVariants) &&
                 (DeviceConfiguratorEntry)VariantList.SelectedItem != ViewModel.SelectedVariant)
        {
            VariantList.SelectedItem = ViewModel.SelectedVariant;
        }

        if (e.PropertyName == nameof(DeviceConfiguratorViewModel.SelectedVariant) &&
            ViewModel is { IsRelayReceiverSelected: true })
        {
            RelaySetupControl?.Reset();
        }
    }

    private void SyncSelection()
    {
        FamilyList.SelectedItem = ViewModel.SelectedFamily;
        VariantList.SelectedItem = ViewModel.SelectedVariant;
    }

    private void FamilyList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var family = e.AddedItems.OfType<DeviceConfiguratorFamily>().FirstOrDefault();
        if (family is not null && ViewModel?.SelectedFamily != family)
            ViewModel.SelectFamily(family);
    }

    private void VariantList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var variant = e.AddedItems.OfType<DeviceConfiguratorEntry>().FirstOrDefault();
        if (variant is not null && ViewModel?.SelectedVariant != variant)
            ViewModel.SelectVariant(variant);
    }

    private void ChangeSelectionButton_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.ChangeSelection();
    }

    private void ShowAlternativeVariantsButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.ShowAdvancedVariants = true;
        SyncSelection();
    }

    private void RelaySetupControl_OnConnectionCommitted(object sender, RelayConnectionCommittedEventArgs e)
    {
        ViewModel?.NotifyRelayConnectionCommitted(e);
    }
}
