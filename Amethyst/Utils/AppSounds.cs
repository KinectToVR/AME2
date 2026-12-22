using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Amethyst.Classes;
using LibVLCSharp.Shared;

namespace Amethyst.Utils;

public static class AppSounds
{
    private static readonly object LibVlcLock = new();
    private static LibVLC _libVlc;
    private static bool _libVlcInitFailed;

    private static readonly ConcurrentDictionary<AppSoundType, WavData> WavCache = new();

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

    private sealed record WavData(
        ushort FormatTag,
        ushort Channels,
        uint SampleRate,
        uint AvgBytesPerSec,
        ushort BlockAlign,
        ushort BitsPerSample,
        byte[] PcmData);

    private static string GetSoundPath(AppSoundType sound) =>
        Path.Join(Interfacing.ProgramLocation.Directory?.FullName ?? string.Empty,
            "Assets", "Sounds", sound + ".wav");

    private static WavData LoadWav(AppSoundType sound)
    {
        if (WavCache.TryGetValue(sound, out var cached))
            return cached;

        var soundPath = GetSoundPath(sound);
        if (!File.Exists(soundPath))
        {
            Logger.Warn($"Sound file {soundPath} could not be played because it does not exist.");
            return null;
        }

        var bytes = File.ReadAllBytes(soundPath);
        if (bytes.Length < 44 ||
            bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F' ||
            bytes[8] != 'W' || bytes[9] != 'A' || bytes[10] != 'V' || bytes[11] != 'E')
            return null;

        ushort formatTag = 0, channels = 0, blockAlign = 0, bitsPerSample = 0;
        uint sampleRate = 0, avgBytesPerSec = 0;
        byte[] pcmData = null;

        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var chunkId = System.Text.Encoding.ASCII.GetString(bytes, offset, 4);
            var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            var dataStart = offset + 8;

            if (chunkSize < 0 || dataStart + chunkSize > bytes.Length)
                break;

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dataStart + 4, 4));
                avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dataStart + 8, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 14, 2));
            }
            else if (chunkId == "data")
            {
                pcmData = new byte[chunkSize];
                Buffer.BlockCopy(bytes, dataStart, pcmData, 0, chunkSize);
                break;
            }

            offset = dataStart + chunkSize + (chunkSize & 1);
        }

        if (formatTag != 1 || pcmData is null || bitsPerSample != 16 || sampleRate == 0)
            return null;

        var wav = new WavData(formatTag, channels, sampleRate, avgBytesPerSec, blockAlign, bitsPerSample, pcmData);
        WavCache[sound] = wav;
        return wav;
    }

    private static byte[] ApplyVolume16BitPcm(byte[] source, float volume)
    {
        if (volume >= 0.999f) return source;

        var scaled = new byte[source.Length];
        for (var i = 0; i + 1 < source.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(source.AsSpan(i, 2));
            var scaledSample = (short)Math.Clamp((int)MathF.Round(sample * volume), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(scaled.AsSpan(i, 2), scaledSample);
        }

        return scaled;
    }

    // Play a desired sound
    public static void PlayAppSound(AppSoundType sound)
    {
        if (!AppData.Settings.EnableAppSounds) return;

        var volumePercent = Math.Clamp(AppData.Settings.AppSoundsVolume, 0u, 100u);
        if (volumePercent == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var wav = LoadWav(sound);
                    if (wav is not null)
                    {
                        PlayWindowsWaveOut(wav, volumePercent / 100f);
                        return;
                    }
                }
                else if (OperatingSystem.IsMacOS())
                {
                    var soundPath = GetSoundPath(sound);
                    if (File.Exists(soundPath))
                    {
                        using var proc = Process.Start(new ProcessStartInfo("afplay",
                            $"-v {(volumePercent / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} \"{soundPath}\"")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (proc is not null)
                        {
                            await proc.WaitForExitAsync();
                            return;
                        }
                    }
                }

                await PlayWithLibVlcAsync(sound, (int)volumePercent);
            }
            catch (Exception e)
            {
                Logger.Warn($"A sound file with type: {sound} " +
                            $"could not be played due to an unexpected error: {e.Message}");
            }
        });
    }

    [SupportedOSPlatform("windows")]
    private static void PlayWindowsWaveOut(WavData wav, float volume)
    {
        const uint waveMapper = 0xFFFFFFFF;
        const uint callbackEvent = 0x00050000;
        const uint whdrDone = 0x00000001;

        var pcm = ApplyVolume16BitPcm(wav.PcmData, volume);
        var format = new WaveFormatEx
        {
            wFormatTag = wav.FormatTag,
            nChannels = wav.Channels,
            nSamplesPerSec = wav.SampleRate,
            nAvgBytesPerSec = wav.AvgBytesPerSec,
            nBlockAlign = wav.BlockAlign,
            wBitsPerSample = wav.BitsPerSample,
            cbSize = 0
        };

        using var doneEvent = new AutoResetEvent(false);
        var openRes = WaveOutOpen(out var hWaveOut, waveMapper, ref format,
            doneEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, callbackEvent);
        if (openRes != 0)
            throw new InvalidOperationException($"waveOutOpen failed with error code {openRes}");

        var dataHandle = GCHandle.Alloc(pcm, GCHandleType.Pinned);
        var headerSize = (uint)Marshal.SizeOf<WaveHdr>();
        var headerPtr = Marshal.AllocHGlobal((int)headerSize);
        var prepared = false;

        try
        {
            var header = new WaveHdr
            {
                lpData = dataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)pcm.Length,
                dwFlags = 0,
                dwLoops = 0
            };
            Marshal.StructureToPtr(header, headerPtr, false);

            var prepRes = WaveOutPrepareHeader(hWaveOut, headerPtr, headerSize);
            if (prepRes != 0)
                throw new InvalidOperationException($"waveOutPrepareHeader failed with error code {prepRes}");
            prepared = true;

            var writeRes = WaveOutWrite(hWaveOut, headerPtr, headerSize);
            if (writeRes != 0)
                throw new InvalidOperationException($"waveOutWrite failed with error code {writeRes}");

            var expectedMs = (int)Math.Ceiling((pcm.Length / (double)wav.AvgBytesPerSec) * 1000.0) + 1500;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < expectedMs)
            {
                var current = Marshal.PtrToStructure<WaveHdr>(headerPtr);
                if ((current.dwFlags & whdrDone) != 0)
                    break;
                doneEvent.WaitOne(50);
            }
        }
        finally
        {
            if (prepared)
                WaveOutUnprepareHeader(hWaveOut, headerPtr, headerSize);

            Marshal.FreeHGlobal(headerPtr);
            dataHandle.Free();
            WaveOutClose(hWaveOut);
        }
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
                _libVlc = new LibVLC(enableDebugLogs: false, "--no-video", "--quiet");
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

    private static async Task PlayWithLibVlcAsync(AppSoundType sound, int volumePercent)
    {
        var vlc = GetOrCreateLibVlc();
        if (vlc is null) return;

        var soundPath = GetSoundPath(sound);
        if (!File.Exists(soundPath))
        {
            Logger.Warn($"Sound file {soundPath} could not be played because it does not exist.");
            return;
        }

        using var media = new Media(vlc, new Uri(soundPath));
        using var player = new MediaPlayer(media);
        player.Volume = volumePercent;

        var playbackDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Playing += (_, _) => player.Volume = volumePercent;
        player.EndReached += (_, _) => playbackDone.TrySetResult();
        player.EncounteredError += (_, _) => playbackDone.TrySetResult();
        player.Stopped += (_, _) => playbackDone.TrySetResult();

        if (!player.Play()) return;

        await Task.WhenAny(playbackDone.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        // Allow audio output buffer to drain before releasing the player
        await Task.Delay(150);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll", EntryPoint = "waveOutOpen")]
    private static extern uint WaveOutOpen(
        out IntPtr phwo,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
    private static extern uint WaveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", EntryPoint = "waveOutWrite")]
    private static extern uint WaveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
    private static extern uint WaveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", EntryPoint = "waveOutClose")]
    private static extern uint WaveOutClose(IntPtr hwo);
}
