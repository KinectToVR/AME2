using System.Collections.ObjectModel;
using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Pages;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;

namespace Amethyst.Controls;

public sealed partial class JointSettingsExpander : UserControl, INotifyPropertyChanged
{
    private bool _blockPropertyToggleSignals;
    private readonly List<AppTracker> _subscribedTrackers = [];

    public static readonly StyledProperty<TrackerType?> RoleProperty =
        AvaloniaProperty.Register<JointSettingsExpander, TrackerType?>(nameof(Role));
    
    public JointSettingsExpander()
    {
        InitializeComponent();
        ResubscribeListeners(); // Register for any pending changes
        Interfacing.AppSettingsRead += (_, _) => ResubscribeListeners();
    }

    public TrackerType Role
    {
        get => GetValue(RoleProperty) ?? TrackerType.TrackerHanded;
        set => SetValue(RoleProperty, value);
    }

    private static ObservableCollection<AppTracker> SettingsTrackers
    {
        get => Design.IsDesignMode ? [new AppTracker()] : AppData.Settings.Trackers;
        set => AppData.Settings.Trackers = value;
    }

    public List<AppTracker> Trackers
    {
        get
        {
            // Logic: get all trackers that match the requested role or its flipped equivalent
            // Then, either group them by whether they are supported (by the current service)
            // If they appear to be mixed, return only the supported ones (see the upper line)
            // And if that fails, return only the non-supported trackers (not to pair mixed)

            var trackers = SettingsTrackers.Where(x => x.Role == Role || (
                AppData.Settings.UseTrackerPairs && x.Role == TypeUtils.PairedTrackerTypeDictionary[Role])).ToList();

            // Never pair an active tracker with an inactive one (e.g. Right Elbow ON, Left Elbow OFF)
            if (trackers.Count > 1 && !(trackers.All(x => x.IsActive) || trackers.All(x => !x.IsActive)))
                trackers = trackers.Where(x => x.Role == Role).ToList();

            return trackers.All(x => x.IsSupported) || trackers.All(x => !x.IsSupported) ? trackers // All the same -> standard
                : trackers.Any(x => x.Role == Role && x.IsSupported) ? trackers.Where(x => x.IsSupported).ToList()
                : trackers.Where(x => !x.IsSupported).ToList();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != RoleProperty) return;

        // Role is assigned by the item template after this control and its
        // initial bindings have already been created. Rebuild every dependent
        // binding and move tracker listeners to the newly selected role.
        ResubscribeListeners();
        OnPropertyChanged(null, null);
    }

    public string Header => Interfacing.LocalizedJsonString(
        $"/SharedStrings/Joints/{(TrackersCount > 1 ? "Pairs" : "Enum")}/" +
        $"{(int)(Trackers.FirstOrDefault(x => x.Role == Role)?.Role ?? Role)}");

    public bool IsActive => Trackers.All(x => x.IsActive);

    public bool IsSupported => Trackers.All(x => x.IsSupported);

    /// <summary> Freeze the last active tracker's toggle ON so all trackers can never be turned off </summary>
    public bool CanToggleTracker =>
        IsSupported &&
        (!IsActiveEnabled ||
         SettingsTrackers.Where(x => Trackers.All(t => t.Role != x.Role)).Any(x => x.IsActive));

    public bool ShowBindingsSection => Trackers.Any(x => x.AvailableInputActions.Count > 0);

    public bool IsPairedTracker => TrackersCount > 1;

    public bool IsActiveEnabled
    {
        get => Trackers.All(x => x.IsActiveEnabled);
        set
        {
            Trackers.ToList().ForEach(x => x.IsActive = value);
            OnPropertyChanged(); // All
        }
    }

    public bool IsTrackerExpanderOpen
    {
        get => Trackers.FirstOrDefault()?.IsTrackerExpanderOpen ?? false;
        set => Trackers.FirstOrDefault(new AppTracker()).IsTrackerExpanderOpen = value;
    }

    public int PositionTrackingDisplayOption
    {
        get => NoPositionFilteringRequested ? -1 : Trackers.FirstOrDefault()?.PositionTrackingDisplayOption ?? -1;
        set
        {
            if (NoPositionFilteringRequested)
            {
                OnPropertyChanged();
                return; // Don't care
            }

            Trackers.ToList().ForEach(x => x.PositionTrackingDisplayOption = value);
        }
    }

    public int OrientationTrackingDisplayOption
    {
        get => Trackers.FirstOrDefault()?.OrientationTrackingDisplayOption ?? -1;
        set => Trackers.ToList().ForEach(x => x.OrientationTrackingDisplayOption = value);
    }

    public string ManagingDevicePlaceholder => Trackers.FirstOrDefault()?.ManagingDevicePlaceholder ?? "INVALID";
    public bool NoPositionFilteringRequested => Trackers.Any(x => x.NoPositionFilteringRequested);
    public bool AppOrientationSupported => Trackers.All(x => x.AppOrientationSupported);

    public bool Show
    {
        get
        {
            // Logic: get all trackers that match the requested role or its flipped equivalent
            // Then, either group them by whether they are supported (by the current service)
            // If they appear to be mixed, return only the supported ones (see the upper line)
            // And if that fails, return only the non-supported trackers (not to pair mixed)

            var trackers = Trackers;
            var count = trackers.All(x => x.IsSupported) || trackers.All(x => !x.IsSupported)
                ? trackers.Count
                : trackers.Count(x => x.IsSupported);

            if (!AppData.Settings.UseTrackerPairs)
                return count == 1;

            if (count > 1) return true;
            if (trackers.Count != 1) return false;

            var first = trackers[0];
            var reverseRole = TypeUtils.PairedTrackerTypeDictionaryReverse[first.Role];
            var matchingCount = 0;
            foreach (var x in SettingsTrackers)
            {
                if (x.IsSupported == first.IsSupported &&
                    x.IsActive == first.IsActive &&
                    (x.Role == first.Role || x.Role == reverseRole))
                    matchingCount++;
            }

            return matchingCount == 1;
        }
    }

    public string NotSupportedText =>
        Interfacing.LocalizedJsonString("/SharedStrings/Joints/NotSupported/Tooltip")
            .Format(AppPlugins.CurrentServiceEndpoint.Name);

    public int TrackersCount =>
        Trackers.All(x => x.IsSupported) ||
        Trackers.All(x => !x.IsSupported) ?
            Trackers.Count // All the same -> standard
            :
            Trackers.Count(x => x.IsSupported);

    public new event PropertyChangedEventHandler PropertyChanged;

    private void ResubscribeListeners()
    {
        // Unregister all reload events, including trackers selected before a
        // Role change (Trackers already filters using the new Role here).
        AppData.Settings.PropertyChanged -= OnPropertyChanged;
        SettingsTrackers.CollectionChanged -= OnPropertyChanged;
        Shared.Events.RequestJointSettingsRefreshEvent -= OnPropertyChanged;
        _subscribedTrackers.ForEach(x => x.PropertyChanged -= OnPropertyChanged);

        // Register for any pending changes
        AppData.Settings.PropertyChanged += OnPropertyChanged;
        SettingsTrackers.CollectionChanged += OnPropertyChanged;
        Shared.Events.RequestJointSettingsRefreshEvent += OnPropertyChanged;

        _subscribedTrackers.Clear();
        _subscribedTrackers.AddRange(Trackers);
        _subscribedTrackers.ForEach(x => x.PropertyChanged += OnPropertyChanged);
    }

    public void OnPropertyChanged(object propName = null, object e = null)
    {
        var wasBlocked = _blockPropertyToggleSignals;
        _blockPropertyToggleSignals = true;
        try
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(
                propName is string ? propName.ToString() : null));
        }
        finally
        {
            _blockPropertyToggleSignals = wasBlocked;
        }
    }

    private void TrackerCombo_OnDropDownOpened(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void TrackerCombo_OnDropDownClosed(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private async void TrackerToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        // Don't react to pre-init / re-hydration signals
        if (!IsLoaded || !Shared.Settings.SettingsTabSetupFinished ||
            _blockPropertyToggleSignals) return;

        // Check if any trackers are enabled
        if ((!(sender as ToggleSwitch)!.IsChecked ?? false) && !SettingsTrackers
                .Where(x => Trackers.All(tracker => tracker.Role != x.Role)).Any(x => x.IsActive))
        {
            Logger.Warn("All supported trackers have been disabled, force-re-enabling!");
            Trackers.ForEach(x =>
            {
                x.IsActive = true; // Force re-enable this tracker
                x.OnPropertyChanged("IsActive");
                x.OnPropertyChanged("IsActiveEnabled");
            });

            _blockPropertyToggleSignals = true;
            OnPropertyChanged(); // Refresh UI
            _blockPropertyToggleSignals = false;
            return;
        }
        // This change was valid, proceed further
        else
        {
            // Update tracker data before the next event
            // (TrackersConfigChanged) can access/reset it
            _blockPropertyToggleSignals = true;
            IsActiveEnabled = (sender as ToggleSwitch)!.IsChecked ?? false;
            _blockPropertyToggleSignals = false;

            // Update states if the change is valid
            if (Interfacing.AppTrackersInitialized)
                foreach (var tracker in Trackers)
                    for (var i = 0; i < 3; i++)
                    {
                        // Try 3 times cause why not
                        // Update status in server
                        var trackerBase = tracker.GetTrackerBase();
                        trackerBase.ConnectionState = (sender as ToggleSwitch)!.IsChecked ?? false;

                        await AppPlugins.CurrentServiceEndpoint.SetTrackerStates([trackerBase]);
                        await Task.Delay(20);
                    }

            // Notify about our pending changes
            if (Interfacing.AppTrackersSpawned)
                AppPlugins.TrackersConfigChanged();

            if (Show) // Play a sound (if the expander is valid)
                AppSounds.PlayAppSound((sender as ToggleSwitch)!.IsChecked ?? false ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
        }

        // Request a check for already-added trackers and refresh sibling CanToggleTracker bindings
        Logger.Info("Requesting a check for already-added trackers...");
        Interfacing.AlreadyAddedTrackersScanRequested = true;
        AppData.Settings.SaveSettings();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(null, EventArgs.Empty);
    }

    private void TrackerExpander_Expanding(object o, CancelRoutedEventArgs cancelRoutedEventArgs)
    {
        // Don't react to pre-init signals
        if (!IsLoaded || !Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void TrackerExpander_Collapsed(object o, RoutedEventArgs routedEventArgs)
    {
        // Don't react to pre-init signals
        if (!IsLoaded || !Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void PositionFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedIndex: < 0 } cb && !NoPositionFilteringRequested && e.RemovedItems.Count > 0)
            cb.SelectedItem = e.RemovedItems[0];
    }

    private void OrientationOptionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedIndex: < 0 } cb && e.RemovedItems.Count > 0)
            cb.SelectedItem = e.RemovedItems[0];
    }

    private void ActionConfigButton_OnClick(object sender, RoutedEventArgs e)
    {
        // ignored
    }

    private void InputActionToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem { DataContext: InputActionEntry entry, Parent: ItemsRepeater parent } item ||
            parent.GetValue(AttachedObject.AttachedObjectProperty) is not AppTracker tracker) return;

        if (!tracker.InputActions.ContainsKey(AppData.Settings.ServiceEndpointPluginId))
            tracker.InputActions[AppData.Settings.ServiceEndpointPluginId] = [];

        // Set up the binding placeholder now
        if (item.IsChecked)
            tracker.InputActions[AppData.Settings.ServiceEndpointPluginId][entry.Action] = null;
        else
            tracker.InputActions[AppData.Settings.ServiceEndpointPluginId].Remove(
                tracker.InputActions[AppData.Settings.ServiceEndpointPluginId]
                    .FirstOrDefault(x => x.Key.Guid == entry.Action.Guid).Key ?? entry.Action);

        // Refresh everything
        _blockPropertyToggleSignals = true;
        OnPropertyChanged(); // Refresh UI
        Trackers.ForEach(x =>
        {
            x.OnPropertyChanged("InputActionEntries");
            x.OnPropertyChanged("InputActionBindingEntries");
        });
        _blockPropertyToggleSignals = false;

        // Hide and save
        if (((parent.Parent as StackPanel)?.Parent as FlyoutPresenter)?
            .Parent is Popup popup)
            popup.IsOpen = false;

        AppData.Settings.SaveSettings();
    }

    private void BindingFlyoutItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { DataContext: InputActionBindingEntry entry } item ||
            item.GetValue(AttachedString.AttachedStringProperty) is not { } command) return;

        var tracker = Trackers.FirstOrDefault(x => x.Role == entry.Action.Tracker);
        if (tracker is null) return; // Not related to the updated selection

        switch (command)
        {
            case "HIDE":
                // Remove the action from our bindings
                tracker.InputActions[AppData.Settings.ServiceEndpointPluginId].Remove(
                    tracker.InputActions[AppData.Settings.ServiceEndpointPluginId]
                        .FirstOrDefault(x => x.Key.Guid == entry.Action.Guid).Key ?? entry.Action);
                break;
            case "DISABLE":
                // Set up the command as "null" so it's shown but disabled
                tracker.InputActions[AppData.Settings.ServiceEndpointPluginId][entry.Action] = null;
                break;
            default:
                return;
        }

        // Refresh everything
        _blockPropertyToggleSignals = true;
        OnPropertyChanged(); // Refresh UI
        Trackers.ForEach(x =>
        {
            x.OnPropertyChanged("InputActionEntries");
            x.OnPropertyChanged("InputActionBindingEntries");
        });
        _blockPropertyToggleSignals = false;

        // Hide and save
        if ((((((item.Parent as StackPanel)?.Parent as Grid)?.Parent as Grid)?.Parent as Grid)?
                .Parent as FlyoutPresenter)?.Parent is Popup popup) popup.IsOpen = false;

        // Hide and save
        AppData.Settings.SaveSettings();
    }

    private void BindingPickerButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Control button)
            FlyoutBase.GetAttachedFlyout(button)?.ShowAt(TopLevel.GetTopLevel(this) as Control ?? this);
    }

    private void JointSourcePickerButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenJointSourcePicker(sender, ViewModels.SourceChannel.Both);
    }

    private void JointPositionSourceButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenJointSourcePicker(sender, ViewModels.SourceChannel.Position);
    }

    private void JointOrientationSourceButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenJointSourcePicker(sender, ViewModels.SourceChannel.Orientation);
    }

    private static void OpenJointSourcePicker(object sender, ViewModels.SourceChannel channel)
    {
        if (sender is not Control { DataContext: AppTracker tracker } button) return;

        var picker = new JointSourcePicker
        {
            DataContext = new ViewModels.JointSourcePickerViewModel(tracker, channel)
        };
        var dialog = new Views.LargeDialog { Child = picker };
        dialog.Show(button);
    }

    private void ButtonFlyout_Opening(object sender, EventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        if (sender is not Flyout flyout) return;
        if (flyout.Content is not Grid { DataContext: InputActionBindingEntry entry } grid) return;
        if ((((grid.Children.FirstOrDefault() as Grid)?.Children?.FirstOrDefault() as Grid)?
                .Children?.FirstOrDefault() as ScrollViewer)?.Content is not TreeView tree) return;

        var tracker = Trackers.FirstOrDefault(x => x.Role == entry.Action.Tracker);
        if (tracker is null) return; // Not related to the updated selection

        tree.Items.Clear(); // Remove everything first
        AppPlugins.TrackingDevicesList.Values
            .Where(x => x.TrackedJoints.Any(y => y.SupportedInputActions.Count != 0))
            .OrderByDescending(x => x.Name).Select(device => new TreeViewNodeEx(device.Name,
                device.TrackedJoints.Where(joint => joint.SupportedInputActions.Count != 0)
                    .Select(joint => new TreeViewNodeEx(joint.Name, joint.SupportedInputActions
                        .Select(action => new TreeViewNodeEx(action.Name, entry,
                            entry.Action, device.Guid, joint.Role, action)), entry)).ToList(),
                entry)).ToList().ForEach(x => tree.Items.Add(x));

        tree.SelectionChanged -= Tree_ItemInvoked;
        tree.SelectionChanged += Tree_ItemInvoked;

        entry.TreeSelectedAction = null;
        InputActionBindingEntry.TreeCurrentAction = null;
    }

    private void Tree_ItemInvoked(object o, SelectionChangedEventArgs args)
    {
        if (o is not TreeView sender) return;
        if (!sender.IsLoaded) return;
        if (args.AddedItems.Count < 1) return;

        if (args.AddedItems[0] is not TreeViewNodeEx { HasData: true } node)
        {
            sender.SelectionMode = SelectionMode.Toggle;

            if (args.AddedItems[0] is not
                TreeViewNodeEx { HasData: false, Entry: not null } node1) return;

            var shouldAnimate1 = node1.Entry.TreeSelectedAction != node1.Source;
            node1.Entry.TreeSelectedAction = node1.Source;

            if (!shouldAnimate1) return;
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Focus);

            return; // Give up now...
        }

        sender.SelectionMode = SelectionMode.Single;
        sender.SelectedItem = node;

        var shouldAnimate = node.Entry.TreeSelectedAction != node.Source;
        node.Entry.TreeSelectedAction = node.Source;
        InputActionBindingEntry.TreeCurrentAction = node.Source;

        if (!shouldAnimate) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private void ButtonFlyout_Closing(object o,
        CancelEventArgs cancelEventArgs)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        InputActionBindingEntry.TreeCurrentAction = null;
    }

    private void SplitButton_OnClick(object o, RoutedEventArgs routedEventArgs)
    {
        if (o is not SplitButton sender) return;
        if (!sender.IsLoaded || sender.GetValue(AttachedObject.AttachedObjectProperty)
                is not InputActionBindingEntry entry) return; // Sanity check -> give up

        var tracker = Trackers.FirstOrDefault(x => x.Role == entry.Action.Tracker);
        if (tracker is null) return; // Not related to the updated selection

        // Set up the command binding
        tracker.InputActions[AppData.Settings.ServiceEndpointPluginId]
            [entry.Action] = entry.TreeSelectedAction;

        // Refresh everything
        _blockPropertyToggleSignals = true;
        OnPropertyChanged(); // Refresh UI
        Trackers.ForEach(x =>
        {
            x.OnPropertyChanged("InputActionEntries");
            x.OnPropertyChanged("InputActionBindingEntries");
        });
        _blockPropertyToggleSignals = false;

        AppData.Settings.SaveSettings(); // Save and signal
        if (((((sender.Parent as Grid)?.Parent as Grid)?.Parent as Grid)?.Parent as FlyoutPresenter)?
            .Parent is Popup popup) popup.IsOpen = false; // Hide the flyout

        if (!AppPlugins.GetDevice(entry.TreeSelectedAction.Device, out var device)) return;
        device.SignalJoint(device.TrackedJoints.FindIndex(x => x.Role == entry.TreeSelectedAction.Tracker));
    }
}

public static class AttachedObject
{
    public static readonly AttachedProperty<object> AttachedObjectProperty =
        AvaloniaProperty.RegisterAttached<Control, object>(
            "AttachedObject",
            typeof(AttachedObject)
        );

    public static void SetAttachedObject(AvaloniaObject element, object value)
    {
        element.SetValue(AttachedObjectProperty, value);
    }

    public static object GetAttachedObject(AvaloniaObject element)
    {
        return element.GetValue(AttachedObjectProperty);
    }
}

internal class TreeViewNode
{
    public string Content { get; set; }
    public ObservableCollection<TreeViewNodeEx> Children { get; } = [];
}

internal class TreeViewNodeEx : TreeViewNode
{
    public InputActionBindingEntry Entry { get; set; }
    public InputActionEndpoint Endpoint { get; set; }
    public InputActionSource Source { get; set; }

    public bool HasData => Source is not null && Endpoint is not null;

    public TreeViewNodeEx(string name, IEnumerable<TreeViewNodeEx> children,
        InputActionBindingEntry entry = null, InputActionEndpoint endpoint = null,
        InputActionSource source = null)
    {
        Content = name;
        Endpoint = endpoint;
        Source = source;
        Entry = entry;

        children.ToList().ForEach(Children.Add);
    }

    public TreeViewNodeEx(string name, InputActionBindingEntry entry = null,
        InputActionEndpoint endpoint = null, string device = null,
        TrackedJointType? tracker = null, IKeyInputAction source = null)
    {
        Content = name;
        Endpoint = endpoint;
        Entry = entry;

        if (string.IsNullOrEmpty(device) ||
            source is null || tracker is null) return;

        Source = new InputActionSource { Device = device, Guid = source.Guid, Name = source.Name, Tracker = tracker.Value };
    }
}
