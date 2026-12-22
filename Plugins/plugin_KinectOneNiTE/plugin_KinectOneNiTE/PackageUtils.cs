using System.Diagnostics;
using Amethyst.Contract;

namespace plugin_KinectOneNiTE;

public class GestureDetector
{
    private bool Value { get; set; }
    private bool ValueBlock { get; set; }
    private Stopwatch Timer { get; set; } = new();

    public bool Update(bool value)
    {
        if (!Value && value)
        {
            ValueBlock = false;
            Timer.Restart();
            Value = true;
            return false;
        }

        if (!Value && !value)
        {
            ValueBlock = false;
            Timer.Reset();
            return false;
        }

        Value = value;

        switch (Timer.ElapsedMilliseconds)
        {
            case >= 1000 when !ValueBlock:
                KinectOneNiTE.HostStatic?.PlayAppSound(SoundType.Focus);
                ValueBlock = true;
                return true;
            case >= 3000 when ValueBlock:
                KinectOneNiTE.HostStatic?.PlayAppSound(SoundType.Focus);
                ValueBlock = false;
                Timer.Restart();
                return true;
            default:
                return false;
        }
    }
}
