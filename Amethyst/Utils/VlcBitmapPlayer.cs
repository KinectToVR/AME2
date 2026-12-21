using System.Runtime.InteropServices;
using Amethyst.Classes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace Amethyst.Utils;

/// <summary>
///     Renders LibVLC video frames directly into an Avalonia <see cref="WriteableBitmap" />
///     so video participates in normal Avalonia layout/clipping/visibility without native HWND airspace issues.
/// </summary>
public sealed class VlcBitmapPlayer : IDisposable
{
    private readonly object _lock = new();
    private readonly uint _width;
    private readonly uint _height;
    private readonly uint _pitch;

    private volatile bool _disposed;
    private volatile bool _playing;
    private int _frameRenderPending;

    private Image _targetImage;
    private WriteableBitmap _bitmap;
    private byte[] _frameBuffer;
    private GCHandle _frameHandle;

    private LibVLC _libVlc;
    private Media _media;
    private MediaPlayer _player;

    private MediaPlayer.LibVLCVideoLockCb _lockCallback;
    private MediaPlayer.LibVLCVideoDisplayCb _displayCallback;

    public VlcBitmapPlayer(uint width = 1280, uint height = 720)
    {
        _width = width;
        _height = height;
        _pitch = width * 4;
    }

    public void Initialize(Image targetImage, string avaresUri, string cacheFileName, bool autoPlay = true)
    {
        if (_disposed) return;

        _targetImage = targetImage;
        _bitmap = new WriteableBitmap(
            new PixelSize((int)_width, (int)_height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        _targetImage.Source = _bitmap;

        _frameBuffer = new byte[_pitch * _height];
        _frameHandle = GCHandle.Alloc(_frameBuffer, GCHandleType.Pinned);
        var framePtr = _frameHandle.AddrOfPinnedObject();

        _lockCallback = (_, planes) =>
        {
            Marshal.WriteIntPtr(planes, framePtr);
            return IntPtr.Zero;
        };

        _displayCallback = (_, _) =>
        {
            if (_disposed || !_playing) return;
            if (Interlocked.Exchange(ref _frameRenderPending, 1) != 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (_disposed || _bitmap is null || _frameBuffer is null || _targetImage is null) return;
                    using var fb = _bitmap.Lock();
                    Marshal.Copy(_frameBuffer, 0, fb.Address, _frameBuffer.Length);
                    _targetImage.InvalidateVisual();
                }
                catch
                {
                    // ignored
                }
                finally
                {
                    Interlocked.Exchange(ref _frameRenderPending, 0);
                }
            }, DispatcherPriority.Render);
        };

        _playing = autoPlay;

        Task.Run(() =>
        {
            try
            {
                Core.Initialize();
                if (_disposed) return;

                var vlc = new LibVLC(enableDebugLogs: false, "--no-audio");
                var cacheDir = Path.Join(Interfacing.TemporaryFolder.GetLocalPath(), "Visuals");
                Directory.CreateDirectory(cacheDir);
                var videoPath = Path.Join(cacheDir, cacheFileName);
                if (!File.Exists(videoPath))
                {
                    using var src = AssetLoader.Open(new Uri(avaresUri));
                    using var dst = File.Create(videoPath);
                    src.CopyTo(dst);
                }

                var media = new Media(vlc, new Uri(videoPath), ":input-repeat=65535");
                var player = new MediaPlayer(media);
                player.SetVideoFormat("RV32", _width, _height, _pitch);
                player.SetVideoCallbacks(_lockCallback, null, _displayCallback);

                lock (_lock)
                {
                    if (_disposed)
                    {
                        player.Dispose();
                        media.Dispose();
                        vlc.Dispose();
                        return;
                    }

                    _libVlc = vlc;
                    _media = media;
                    _player = player;
                    if (_playing) _player.Play();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not initialize video '{cacheFileName}': {ex.Message}");
            }
        });
    }

    public void Play()
    {
        if (_disposed) return;
        _playing = true;
        Task.Run(() =>
        {
            lock (_lock)
            {
                if (!_disposed && _playing) _player?.Play();
            }
        });
    }

    public void Stop()
    {
        if (_disposed) return;
        _playing = false;
        Task.Run(() =>
        {
            lock (_lock)
            {
                if (_disposed || _player is null) return;
                _player.Stop();
                _player.Position = 0f;
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _playing = false;

        if (_targetImage is not null)
        {
            var img = _targetImage;
            _targetImage = null;
            if (Dispatcher.UIThread.CheckAccess()) img.Source = null;
            else Dispatcher.UIThread.Post(() => img.Source = null);
        }

        MediaPlayer player;
        Media media;
        LibVLC vlc;
        lock (_lock)
        {
            player = _player;
            media = _media;
            vlc = _libVlc;
            _player = null;
            _media = null;
            _libVlc = null;
        }

        var handle = _frameHandle;
        _frameHandle = default;
        var bmp = _bitmap;
        _bitmap = null;
        bmp?.Dispose();

        Task.Run(() =>
        {
            try
            {
                player?.Stop();
                player?.Dispose();
                media?.Dispose();
                vlc?.Dispose();
            }
            catch
            {
                // ignored
            }
            finally
            {
                if (handle.IsAllocated) handle.Free();
            }
        });
    }
}
