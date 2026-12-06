using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Somnium;

internal sealed class CompatiblePosterVideo : IDisposable
{
    private static readonly string LibraryPath = Path.Combine(AppContext.BaseDirectory, "media", "libvlc.dll");
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _stateTimer;
    private readonly int _frameLimit;
    private readonly object _frames = new();
    private readonly Native.FrameLock _lockFrame;
    private readonly Native.FrameDisplay _displayFrame;
    private readonly Native.FrameSetup _setupFrame;
    private readonly Native.FrameCleanup _cleanFrame;
    private nint _instance;
    private nint _player;
    private nint _allocation;
    private nint _plane;
    private byte[]? _pixels;
    private (int Width, int Height, int Pitch) _format;
    private bool _pending;
    private bool _disposed;
    private bool _muted;
    private bool _repeat;
    private readonly Stopwatch _startup = new();

    internal CompatiblePosterVideo(Dispatcher dispatcher, int frameLimit)
    {
        _dispatcher = dispatcher;
        _frameLimit = frameLimit;
        _stateTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        _stateTimer.Tick += CheckPlayback;
        _lockFrame = LockFrame;
        _displayFrame = QueueFrame;
        _setupFrame = SetupFrame;
        _cleanFrame = CleanFrame;
    }

    internal WriteableBitmap? Frame { get; private set; }
    internal static bool IsAvailable => File.Exists(LibraryPath);
    internal event Action? FrameChanged;
    internal event Action<Exception?>? Finished;

    internal void Start(string path, bool muted, bool repeat)
    {
        int decodeThreads = Math.Min(Environment.ProcessorCount, 6);
        string[] options = ["--ignore-config", "--no-plugins-cache", "--no-video-title-show", "--no-spu", "--no-spdif", "--no-volume-save", "--quiet",
            $"--dav1d-thread-frames={decodeThreads}"];
        _muted = muted;
        _repeat = repeat;
        _instance = Native.Create(options.Length, options);
        if (_instance == 0)
            throw new InvalidOperationException("无法启动便携视频解码器。");

        nint media = Native.OpenFile(_instance, path);
        if (media == 0)
            throw new InvalidDataException("兼容解码器无法打开这个文件。");
        try { _player = Native.CreatePlayer(media); }
        finally { Native.ReleaseMedia(media); }
        if (_player == 0)
            throw new InvalidOperationException("无法创建兼容视频播放器。");

        Native.SetVideoCallbacks(_player, _lockFrame, 0, _displayFrame, 0);
        Native.SetFormatCallbacks(_player, _setupFrame, _cleanFrame);
        SetMuted(muted);
        if (Native.Play(_player) != 0)
            throw new InvalidDataException("兼容解码器无法播放这个文件。");
        _startup.Start();
        _stateTimer.Start();
    }

    internal void SetMuted(bool muted)
    {
        _muted = muted;
        if (_player != 0)
            Native.SetMute(_player, muted ? 1 : 0);
    }

    private uint SetupFrame(ref nint opaque, nint chroma, ref uint width, ref uint height, ref uint pitch, ref uint lines)
    {
        lock (_frames)
        {
            if (_disposed || width == 0 || height == 0)
                return 0;

            double scale = Math.Min(1, (double)_frameLimit / Math.Max(width, height));
            width = Math.Max(2, (uint)(width * scale) & ~1u);
            height = Math.Max(2, (uint)(height * scale) & ~1u);
            pitch = (width * 4 + 31) & ~31u;
            lines = (height + 31) & ~31u;
            int size = (int)(pitch * lines);

            ReleasePlane();
            try
            {
                _pixels = new byte[size];
                _allocation = Marshal.AllocHGlobal(size + 31);
                _plane = (nint)(((long)_allocation + 31) & ~31L);
            }
            catch (OutOfMemoryException)
            {
                ReleasePlane();
                return 0;
            }
            _format = ((int)width, (int)height, (int)pitch);
            Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
            return 1;
        }
    }

    private nint LockFrame(nint opaque, nint planes)
    {
        Marshal.WriteIntPtr(planes, _plane);
        return _plane;
    }

    private void QueueFrame(nint opaque, nint picture)
    {
        lock (_frames)
        {
            if (_disposed || _pixels is null || picture == 0)
                return;

            Marshal.Copy(picture, _pixels, 0, _pixels.Length);
            if (_pending)
                return;
            _pending = true;
            _dispatcher.BeginInvoke(DispatcherPriority.Render, PresentFrame);
        }
    }

    private void PresentFrame()
    {
        bool changed;
        lock (_frames)
        {
            _pending = false;
            if (_disposed || _pixels is null)
                return;

            var (width, height, pitch) = _format;
            changed = Frame is null || Frame.PixelWidth != width || Frame.PixelHeight != height;
            if (changed)
                Frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
            Frame!.WritePixels(new Int32Rect(0, 0, width, height), _pixels, pitch, 0);
        }
        if (changed)
        {
            SetMuted(_muted);
            FrameChanged?.Invoke();
        }
    }

    private void CheckPlayback(object? sender, EventArgs e)
    {
        switch (Native.State(_player))
        {
            case Native.PlaybackState.Ended when _repeat:
                if (Native.Play(_player) != 0)
                    Finished?.Invoke(new InvalidDataException("无法重新播放这个视频。"));
                break;
            case Native.PlaybackState.Ended:
                Finished?.Invoke(null);
                break;
            case Native.PlaybackState.Error:
                Finished?.Invoke(new InvalidDataException("兼容解码器无法读取视频或音频。"));
                break;
            default:
                if (Frame is null && _startup.ElapsedMilliseconds >= 8000)
                    Finished?.Invoke(new TimeoutException("兼容解码器未能读取视频画面。"));
                break;
        }
    }

    private void CleanFrame(nint opaque)
    {
        lock (_frames)
            ReleasePlane();
    }

    private void ReleasePlane()
    {
        Marshal.FreeHGlobal(_allocation);
        _allocation = _plane = 0;
        _pixels = null;
    }

    public void Dispose()
    {
        _stateTimer.Stop();
        lock (_frames)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pixels = null;
            Frame = null;
        }

        // Releasing the native player waits for its decoder callbacks to finish.
        _ = Task.Run(() =>
        {
            if (_player != 0)
                Native.ReleasePlayer(_player);
            if (_instance != 0)
                Native.Release(_instance);
            CleanFrame(0);
        });
    }

    private static class Native
    {
        private const string Library = "SomniumLibVlc";
        private static readonly Lazy<nint> LibraryHandle = new(() => NativeLibrary.Load(
            LibraryPath, typeof(Native).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories));

        static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) => name == Library ? LibraryHandle.Value : 0);

        internal enum PlaybackState { Idle, Opening, Buffering, Playing, Paused, Stopped, Ended, Error }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint FrameLock(nint opaque, nint planes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FrameDisplay(nint opaque, nint picture);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint FrameSetup(ref nint opaque, nint chroma,
            ref uint width, ref uint height, ref uint pitch, ref uint lines);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FrameCleanup(nint opaque);

        [DllImport(Library, EntryPoint = "libvlc_new", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint Create(int count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] options);
        [DllImport(Library, EntryPoint = "libvlc_release", CallingConvention = CallingConvention.Cdecl)] internal static extern void Release(nint instance);
        [DllImport(Library, EntryPoint = "libvlc_media_new_path", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint OpenFile(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
        [DllImport(Library, EntryPoint = "libvlc_media_release", CallingConvention = CallingConvention.Cdecl)] internal static extern void ReleaseMedia(nint media);
        [DllImport(Library, EntryPoint = "libvlc_media_player_new_from_media", CallingConvention = CallingConvention.Cdecl)] internal static extern nint CreatePlayer(nint media);
        [DllImport(Library, EntryPoint = "libvlc_media_player_release", CallingConvention = CallingConvention.Cdecl)] internal static extern void ReleasePlayer(nint player);
        [DllImport(Library, EntryPoint = "libvlc_media_player_play", CallingConvention = CallingConvention.Cdecl)] internal static extern int Play(nint player);
        [DllImport(Library, EntryPoint = "libvlc_media_player_get_state", CallingConvention = CallingConvention.Cdecl)] internal static extern PlaybackState State(nint player);
        [DllImport(Library, EntryPoint = "libvlc_audio_set_mute", CallingConvention = CallingConvention.Cdecl)] internal static extern void SetMute(nint player, int mute);
        [DllImport(Library, EntryPoint = "libvlc_video_set_callbacks", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetVideoCallbacks(nint player, FrameLock @lock, nint unlock, FrameDisplay display, nint opaque);
        [DllImport(Library, EntryPoint = "libvlc_video_set_format_callbacks", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetFormatCallbacks(nint player, FrameSetup setup, FrameCleanup clean);
    }
}
