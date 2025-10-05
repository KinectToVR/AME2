using Amethyst.Classes;
using LibVLCSharp.Shared;

namespace Amethyst.Utils;

public static class AppSounds
{
    private static LibVLC _libVlc;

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

    // Play a desired sound
    public static void PlayAppSound(AppSoundType sound)
    {
        Logger.Warn("App sounds are disabled. TODO");
        return;
        
        Task.Run(async () =>
        {
            try
            {
                if (_libVlc == null)
                {
                    // Initialize LibVLC if not already done
                    Core.Initialize();
                    _libVlc = new LibVLC(enableDebugLogs: true, "--file-caching=0");
                }

                // Check if the sound file even exists & if sounds are on
                if (AppData.Settings.EnableAppSounds &&
                    File.Exists(Path.Join(Interfacing.ProgramLocation.Directory!.ToString(),
                        "Assets", "Sounds", sound + ".wav")))
                {
                    using var player = new MediaPlayer(new Media(_libVlc,
                        // new Uri("avares://Assets/Sounds/" + sound + ".wav")));
                        new Uri(Path.Join(Interfacing.ProgramLocation.Directory.ToString(), "Assets", "Sounds", sound + ".wav"))));

                    player.Volume = (int)AppData.Settings.AppSoundsVolume; // 0–100 scale
                    player.Play();

                    // Wait for playback to finish
                    while (player.IsPlaying)
                    {
                        await Task.Delay(100);
                    }
                }
                else
                {
                    Logger.Warn(
                        $"Sound file {Path.Join(Interfacing.ProgramLocation.Directory?.ToString(), "Assets", "Sounds", sound + ".wav")}" +
                        "could not be played because it does not exist, please check if it's there.");
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"A sound file with type: {sound} " +
                            $"could not be played due to an unexpected error: {e.Message}");
            }
        });
    }
}
