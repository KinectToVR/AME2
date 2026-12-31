using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Controls;

/// <summary>
///     The 2D body silhouette of the Smart Preset Configurator: white circles
///     mark configured/enabled roles, an accent ring marks preset coverage
///     (zero per-device colors). Clicking FBT nodes opens the unified
///     <see cref="JointSourcePicker" />; clicking Head or Controller nodes
///     opens an informational <see cref="TeachingTip" /> about HMD/controller
///     emulation and Tracking Handoff.
/// </summary>
public partial class BodySilhouetteControl : UserControl
{
    private bool _tipOffersHandoff;
    private bool _tipOffersRegisterDriver;

    public BodySilhouetteControl()
    {
        InitializeComponent();

        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SamplePresetConfigurator();

        Loaded += (_, _) =>
        {
            DrawBones();
            TryShowOverrideHint();
        };
    }

    public static readonly StyledProperty<SmartPresetConfiguratorViewModel> ViewModelProperty =
        AvaloniaProperty.Register<BodySilhouetteControl, SmartPresetConfiguratorViewModel>(
            nameof(ViewModel));

    public SmartPresetConfiguratorViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private void DrawBones()
    {
        if (BoneLayer.Children.Count > 0) return;

        IBrush stroke = Brushes.Gray;
        if (this.TryFindResource("TextFillColorTertiaryBrush", ActualThemeVariant,
                out var resource) && resource is IBrush brush)
            stroke = brush;

        foreach (var (fromRole, toRole) in PresetSilhouetteLayout.Bones)
        {
            var (x1, y1) = PresetSilhouetteLayout.Positions[fromRole];
            var (x2, y2) = PresetSilhouetteLayout.Positions[toRole];

            BoneLayer.Children.Add(new Line
            {
                StartPoint = new Point(x1, y1),
                EndPoint = new Point(x2, y2),
                StrokeThickness = 3,
                Stroke = stroke,
                StrokeDashArray = [4, 3],
                IsHitTestVisible = false
            });
        }
    }

    private void TryShowOverrideHint()
    {
        if (Design.IsDesignMode || AppData.Settings.TeachingTipShownSilhouetteOverride)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (AppData.Settings.TeachingTipShownSilhouetteOverride || !IsVisible)
                return;

            var waistButton = JointNodesControl.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.DataContext is SilhouetteJointNode { Role: TrackerType.TrackerWaist });
            if (waistButton is null) return;

            AppData.Settings.TeachingTipShownSilhouetteOverride = true;
            AppData.Settings.SaveSettings();

            OverrideHintTeachingTip.Target = waistButton;
            OverrideHintTeachingTip.IsOpen = true;
        }, DispatcherPriority.Background);
    }

    private void JointNode_Click(object sender, RoutedEventArgs e)
    {
        OverrideHintTeachingTip.IsOpen = false;
        if (ViewModel is null) return;
        if (sender is not Control { DataContext: SilhouetteJointNode node } button) return;

        // Head & Controller nodes show an informational TeachingTip about
        // HMD/controller emulation and Tracking Handoff instead of direct binding.
        if (node.Role is TrackerType.TrackerHead or TrackerType.TrackerLeftHand or TrackerType.TrackerRightHand)
        {
            ShowSpecialNodeTip(button, node.Role);
            e.Handled = true;
            return;
        }

        if (!node.IsSupported) return;

        // Edit a detached staged clone so changes only persist when the user clicks Apply
        var stagedTracker = ViewModel.GetStagedTrackerForEdit(node.Role);
        var pickerVm = new JointSourcePickerViewModel(stagedTracker);
        pickerVm.JointApplied += (_, _) => ViewModel.StageCustomTrackerEdit(stagedTracker);

        var picker = new JointSourcePicker { DataContext = pickerVm };
        var dialog = new LargeDialog { Child = picker };
        dialog.Show(button);
        e.Handled = true;
    }

    private void ShowSpecialNodeTip(Control target, TrackerType role)
    {
        SpecialNodeTeachingTip.Target = target;
        var sink = AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink;

        if (sink is { IsInterceptAvailable: false })
        {
            _tipOffersHandoff = false;
            _tipOffersRegisterDriver = true;
            SpecialNodeTeachingTip.Title = role == TrackerType.TrackerHead
                ? "Headset Emulation & Anchoring"
                : "Controller Handoff & Emulation";
            SpecialNodeTeachingTip.Subtitle =
                "The unified 00Amethyst SteamVR driver hooks are not active yet. " +
                "Register 00Amethyst and restart SteamVR to enable pose interception, " +
                "headset/controller emulation, and Tracking Handoff.";
            SpecialNodeTeachingTip.ActionButtonContent = "Register 00Amethyst & restart SteamVR";
            SpecialNodeTeachingTip.IsOpen = true;
            return;
        }

        _tipOffersRegisterDriver = false;
        if (role == TrackerType.TrackerHead)
        {
            _tipOffersHandoff = false;
            SpecialNodeTeachingTip.Title = "Headset Emulation & Anchoring";
            SpecialNodeTeachingTip.Subtitle =
                "Headset emulation is an advanced setting configured from the tracker gear menu in Settings. " +
                "For IMU-only setups, use the Waist Only preset to anchor your waist relative to the HMD.";
            SpecialNodeTeachingTip.ActionButtonContent = null;
        }
        else
        {
            _tipOffersHandoff = sink is not null;
            SpecialNodeTeachingTip.Title = "Controller Handoff & Emulation";
            SpecialNodeTeachingTip.Subtitle =
                "To rescue WMR or inside-out controller tracking dropouts with your optical sensor, " +
                "configure Tracking Handoff under Settings -> Tracking Output. " +
                "Full controller emulation can be toggled in the tracker gear menu.";
            SpecialNodeTeachingTip.ActionButtonContent = _tipOffersHandoff ? "Open Handoff Manager" : null;
        }

        SpecialNodeTeachingTip.IsOpen = true;
    }

    private async void SpecialNodeTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        sender.IsOpen = false;

        if (_tipOffersRegisterDriver)
        {
            try
            {
                var sink = AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink;
                var registered = sink is not null && await sink.RegisterInterceptDriverAsync();
                if (!registered)
                {
                    AppPlugins.CurrentServiceEndpoint?.Service
                        .RequestServiceRestart("Register 00Amethyst driver");
                }
            }
            catch (Exception e)
            {
                Logger.Error(e);
            }

            return;
        }

        if (!_tipOffersHandoff) return;

        var handoffDialog = new LargeDialog
        {
            Child = new HandoffManagerView()
        };
        handoffDialog.Show(SpecialNodeTeachingTip.Target as Control);
    }
}
