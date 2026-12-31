using Amethyst.Contract;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace plugin_Sample;

internal enum SampleMotionMode
{
    GuidedRoute,
    Idle,
    WalkInPlace,
    Stationary
}

internal enum SampleTrackingMode
{
    Tracked,
    Occlusions,
    NotTracked
}

internal sealed record SampleDeviceSettings
{
    public SampleMotionMode MotionMode { get; init; } = SampleMotionMode.GuidedRoute;
    public double MotionSpeed { get; init; } = 1.0;
    public SampleTrackingMode TrackingMode { get; init; } = SampleTrackingMode.Tracked;
}

internal sealed record SampleServiceSettings
{
    public bool HeadsetEnabled { get; init; } = true;
    public bool ControllersEnabled { get; init; } = true;
    public bool SynchronizeReference { get; init; } = true;
    public bool AnimateControllers { get; init; } = true;
    public bool FineAdjustment { get; init; }
    public double HeadsetYawDegrees { get; init; }
}

internal static class SampleText
{
    internal static string Get(IAmethystHost host, string key, string fallback)
    {
        if (host is null) return fallback;

        try
        {
            var value = host.RequestLocalizedString(key);
            return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
        }
        catch
        {
            return fallback;
        }
    }
}

internal static class SampleUi
{
    internal static StackPanel CreatePanel()
    {
        return new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10,
            Margin = new Thickness(0, 0, 8, 0)
        };
    }

    internal static void AddHeader(Panel panel, string text)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
    }

    internal static void AddDescription(Panel panel, string text)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap
        });
    }

    internal static void AddChoice<T>(Panel panel, string label, T value,
        IReadOnlyList<(T Value, string Label)> options, Action<T> changed)
        where T : struct, Enum
    {
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 220
        };

        var selectedIndex = 0;
        for (var i = 0; i < options.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = options[i].Label });
            if (EqualityComparer<T>.Default.Equals(options[i].Value, value)) selectedIndex = i;
        }

        combo.SelectedIndex = selectedIndex;
        combo.SelectionChanged += (sender, _) =>
        {
            if (sender is ComboBox selected &&
                selected.SelectedIndex >= 0 && selected.SelectedIndex < options.Count)
                changed(options[selected.SelectedIndex].Value);
        };

        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(combo);
    }

    internal static void AddToggle(Panel panel, string label, bool value, Action<bool> changed)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(0, 2, 0, 2)
        };
        var toggle = new ToggleSwitch
        {
            IsChecked = value,
            OnContent = string.Empty,
            OffContent = string.Empty,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.IsCheckedChanged += (sender, _) =>
        {
            if (sender is ToggleSwitch selected) changed(selected.IsChecked ?? false);
        };

        row.Children.Add(toggle);
        row.Children.Add(new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(row);
    }

    internal static void AddNumber(Panel panel, string label, double value,
        double minimum, double maximum, double increment, Action<double> changed)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12
        };
        var number = new NumericUpDown
        {
            Value = (decimal)value,
            Minimum = (decimal)minimum,
            Maximum = (decimal)maximum,
            Increment = (decimal)increment,
            Width = 140
        };
        number.ValueChanged += (sender, _) =>
        {
            if (sender is NumericUpDown numeric && numeric.Value.HasValue)
                changed((double)numeric.Value.Value);
        };

        row.Children.Add(new TextBlock
        {
            Text = label,
            MinWidth = 220,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(number);
        panel.Children.Add(row);
    }

    internal static void AddButton(Panel panel, string label, Action clicked)
    {
        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 180
        };
        button.Click += (_, _) => clicked();
        panel.Children.Add(button);
    }
}
