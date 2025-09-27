using System.Numerics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Amethyst.Utils;

public static class EffectExtensions
{
    /// <summary>
    /// Animate a blur in or out.
    /// </summary>
    /// <param name="control">The target control.</param>
    /// <param name="blurIn">
    /// true = blur in (0 → 100),  
    /// false = blur out (100 → 0)
    /// </param>
    /// <param name="durationSeconds">Animation length in seconds.</param>
    private static async Task AnimateBlurAsync(this Control control,
        bool blurIn,
        double durationSeconds = 0.8)
    {
        if (control == null) return;

        // Reuse existing blur or create one
        var blur = control.Effect as BlurEffect ?? new BlurEffect { Radius = blurIn ? 0 : 100 };
        control.Effect = blur;

        // Keyframes depend on direction
        var start = blurIn ? 0d : 100d;
        var end = blurIn ? 100d : 0d;

        var anim = new Animation
        {
            Duration = TimeSpan.FromSeconds(durationSeconds),
            // Smooth accelerate/decelerate
            Easing = new CubicEaseInOut(), // built-in cubic easing
            Children =
            {
                new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(BlurEffect.RadiusProperty, start) } },
                new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(BlurEffect.RadiusProperty, end) } }
            }
        };

        await anim.RunAsync(blur);
    }

    /// <summary>Convenience: blur in (0 → 100).</summary>
    public static Task BlurIn(this Control control, double durationSeconds = 0.8)
        => control.AnimateBlurAsync(true, durationSeconds);

    /// <summary>Convenience: blur out (100 → 0).</summary>
    public static Task BlurOut(this Control control, double durationSeconds = 0.8)
        => control.AnimateBlurAsync(false, durationSeconds);

    /// <summary>
    /// Runs an entrance animation on a control: from blurred + offset + transparent → normal.
    /// </summary>
    /// <param name="control">The control to animate.</param>
    /// <param name="durationSeconds">Duration of entrance.</param>
    /// <param name="moveOffset">How far (in pixels) to offset for slide effect.</param>
    public static async Task EntranceAsync(this Control control,
        double durationSeconds = 0.8, Vector2? moveOffset = null)
    {
        if (control == null) return;
        var offset = moveOffset ?? new Vector2(0, 8); // default: slide up

        // Ensure control is visible and in the visual tree
        if (!control.IsVisible) return;

        // Setup initial state
        var translateTransform = new TranslateTransform(offset.X, offset.Y);
        control.RenderTransform = translateTransform;
        
        // Build animation
        var anim = new Animation
        {
            Duration = TimeSpan.FromSeconds(durationSeconds),
            Easing = new CubicEaseOut(),
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 0d),
                        new Setter(TranslateTransform.XProperty, translateTransform.X),
                        new Setter(TranslateTransform.YProperty, translateTransform.Y)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 1d),
                        new Setter(TranslateTransform.XProperty, 0d),
                        new Setter(TranslateTransform.YProperty, 0d)
                    }
                }
            }
        };
        
        // Since we have to animate both control + effect + transform, we can do:
        await anim.RunAsync(control);

        // Optionally clean up: remove blur effect or transform, so it's normal
        // control.Effect = null; // if you don’t want to keep effect
        control.RenderTransform = null;
    }
}
