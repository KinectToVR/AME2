using Amethyst.Classes;
using LibVLCSharp.Shared;

namespace Amethyst.Utils;

public static class AppSounds
{
    private static readonly object LibVlcLock = new();
    private static LibVLC _libVlc;
    private static bool _libVlcInitFailed;

    // Sound types
    public enum AppSoundType
    {
        CalibrationAborted,
        CalibrationComplete,
        CalibrationPointCaptured,
        CalibrationStart,
        CalibrationTick,
        Error,
        Focus,
        GoBack,
        Hide,
        Invoke,
        MoveNext,
        MovePrevious,
        Show,
        ToggleOff,
        ToggleOn,
        TrackersConnected,
        TrackersDisconnected
    }

    private static LibVLC GetOrCreateLibVlc()
    {
        if (_libVlcInitFailed) return null;
        if (_libVlc is not null) return _libVlc;

        lock (LibVlcLock)
        {
            if (_libVlcInitFailed) return null;
            if (_libVlc is not null) return _libVlc;

            try
            {
                Core.Initialize();
                _libVlc = new LibVLC(enableDebugLogs: false, "--file-caching=0", "--no-video");
                return _libVlc;
            }
            catch (Exception e)
            {
                _libVlcInitFailed = true;
                Logger.Warn($"LibVLC initialization failed; app sounds disabled: {e.Message}");
                return null;
            }
        }
    }

    // Play a desired sound
    public static void PlayAppSound(AppSoundType sound)
    {
        if (!AppData.Settings.EnableAppSounds) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var vlc = GetOrCreateLibVlc();
                if (vlc is null) return;

                var soundPath = Path.Join(Interfacing.ProgramLocation.Directory?.FullName ?? string.Empty,
                    "Assets", "Sounds", sound + ".wav");

                if (!File.Exists(soundPath))
                {
                    Logger.Warn($"Sound file {soundPath} could not be played because it does not exist.");
                    return;
                }

                using var media = new Media(vlc, new Uri(soundPath));
                using var player = new MediaPlayer(media);
                player.Volume = (int)Math.Clamp(AppData.Settings.AppSoundsVolume, 0u, 100u);

                var playbackDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                player.EndReached += (_, _) => playbackDone.TrySetResult();
                player.EncounteredError += (_, _) => playbackDone.TrySetResult();
                player.Stopped += (_, _) => playbackDone.TrySetResult();

                if (!player.Play()) return;

                await Task.WhenAny(playbackDone.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            }
            catch (Exception e)
            {
                Logger.Warn($"A sound file with type: {sound} " +
                            $"could not be played due to an unexpected error: {e.Message}");
            }
        });
    }
}
