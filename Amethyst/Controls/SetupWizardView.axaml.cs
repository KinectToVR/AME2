
using System.Collections.Specialized;
using Amethyst.ViewModels;
using Avalonia.Controls;

namespace Amethyst.Controls;

/// <summary>
///     The modal content that hosts a plugin's ISetupWizardProvider: step
///     index, Back / Next / Busy state, live output pane, and elevated-run
///     log. Hosts open this inside a <see cref="Amethyst.Views.LargeDialog" />;
///     the wizard starts when the view is attached.
/// </summary>
public partial class SetupWizardView : UserControl
{
    private SetupWizardViewModel _viewModel;
    private bool _isAttached;

    public SetupWizardView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            Start();
        };
        DetachedFromVisualTree += (_, _) => _isAttached = false;
    }

    /// <summary> The wizard hosted in this view </summary>
    public SetupWizardViewModel ViewModel
    {
        get => _viewModel;
        set
        {
            if (_viewModel == value) return;

            if (_viewModel is not null)
                _viewModel.LogLines.CollectionChanged -= LogLinesOnCollectionChanged;

            _viewModel = value;
            DataContext = value;

            if (_viewModel is not null)
            {
                _viewModel.LogLines.CollectionChanged += LogLinesOnCollectionChanged;
                Start();
            }
        }
    }

    private void Start()
    {
        // Enter the first step once the host shows the view
        if (_isAttached)
            _ = ViewModel?.StartAsync();
    }

    private void LogLinesOnCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        // Keep the output pane pinned to the newest line
        if (e.Action == NotifyCollectionChangedAction.Add)
            LogScrollViewer?.ScrollToEnd();
    }
}
