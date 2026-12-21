using Amethyst.Classes;
using Avalonia.Controls;

namespace Amethyst.Services;

public static class ClipboardService
{
    public static TopLevel Owner { get; set; }

    public static Task SetTextAsync(string text)
    {
        var topLevel = Owner ?? Shared.Main.TopLevel;
        return topLevel?.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
    }
}
