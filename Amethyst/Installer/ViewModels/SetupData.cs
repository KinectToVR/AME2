using Avalonia.Controls;
using Avalonia;

namespace Amethyst.Installer.ViewModels;

public static class SetupData
{
    public static bool LimitedSetup { get; set; }
    public static bool LimitedHide { get; set; }
}

public static class Extensions
{
    public static void ScrollToElement(this ScrollViewer scrollViewer, Control element, bool isVerticalScrolling = true)
    {
        if (scrollViewer == null || element == null) return;
        if (scrollViewer.Content is not Control content) return;

        var ptNullable = element.TranslatePoint(new Avalonia.Point(0, 0), content);
        if (ptNullable == null) return;
        var pos = ptNullable.Value;

        scrollViewer.Offset = isVerticalScrolling ? new Vector(scrollViewer.Offset.X, pos.Y) : new Vector(pos.X, scrollViewer.Offset.Y);
    }
}
