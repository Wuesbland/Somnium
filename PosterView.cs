using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Somnium;

internal readonly record struct PosterFraming(double X, double Y, double Zoom)
{
    public static readonly PosterFraming Centered = new(50, 50, 100);

    internal PosterFraming Normalized => new(Clamp(X, 0, 100, 50), Clamp(Y, 0, 100, 50), Clamp(Zoom, 100, 180, 100));

    private static double Clamp(double value, double minimum, double maximum, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
}

public sealed class PosterView : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(ImageSource),
        typeof(PosterView), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HorizontalPositionProperty = FrameProperty(nameof(HorizontalPosition), 50);
    public static readonly DependencyProperty VerticalPositionProperty = FrameProperty(nameof(VerticalPosition), 50);
    public static readonly DependencyProperty ZoomProperty = FrameProperty(nameof(Zoom), 100);
    private Point _anchor;
    private PosterFraming _start;
    private MediaPlayer? _video;
    private CompatiblePosterVideo? _compatibleVideo;
    private bool _videoReady;
    private PosterFraming? _videoFraming;
    private string? _videoPath;
    private bool _repeatVideo;
    private bool _videoMuted;
    private readonly DispatcherTimer _openDeadline = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };

    public PosterView()
    {
        Unloaded += (_, _) => StopVideo();
        _openDeadline.Tick += (_, _) =>
        {
            if (_video is MediaPlayer player)
                TryCompatiblePlayback(player, new TimeoutException("Windows 播放器未能打开视频。"));
        };
    }

    internal event Action<Exception?>? VideoFinished;
    internal bool IsVideoOpen => _video is not null || _compatibleVideo is not null;

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double HorizontalPosition
    {
        get => (double)GetValue(HorizontalPositionProperty);
        set => SetValue(HorizontalPositionProperty, value);
    }

    public double VerticalPosition
    {
        get => (double)GetValue(VerticalPositionProperty);
        set => SetValue(VerticalPositionProperty, value);
    }

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public bool IsPanEnabled { get; set; }

    private PosterFraming Framing => new PosterFraming(HorizontalPosition, VerticalPosition, Zoom).Normalized;

    internal void SetFraming(PosterFraming framing)
    {
        var valid = framing.Normalized;
        SetCurrentValue(HorizontalPositionProperty, valid.X);
        SetCurrentValue(VerticalPositionProperty, valid.Y);
        SetCurrentValue(ZoomProperty, valid.Zoom);
    }

    internal void PlayVideo(string path, bool muted, bool repeat = false, PosterFraming? framing = null)
    {
        StopVideo();
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
        {
            VideoFinished?.Invoke(new FileNotFoundException("找不到所选的海报视频。", path));
            return;
        }

        _videoPath = path;
        _repeatVideo = repeat;
        _videoMuted = muted;
        _videoFraming = framing?.Normalized;
        if (CompatiblePosterVideo.IsAvailable && PosterVideoCodec.UsesAv1(path))
        {
            StartCompatiblePlayback(path);
            return;
        }

        var player = new MediaPlayer { IsMuted = muted };
        _video = player;
        player.MediaOpened += (_, _) =>
        {
            if (_video != player)
                return;
            if (player.NaturalVideoWidth <= 0 || player.NaturalVideoHeight <= 0)
            {
                TryCompatiblePlayback(player, new InvalidDataException("Windows 播放器未能解码视频画面。"));
                return;
            }
            _openDeadline.Stop();
            _videoReady = true;
            InvalidateVisual();
        };
        player.MediaEnded += (_, _) =>
        {
            if (_video != player)
                return;
            if (repeat)
            {
                player.Position = TimeSpan.Zero;
                player.Play();
            }
            else
                FinishVideo(player, null);
        };
        player.MediaFailed += (_, e) => TryCompatiblePlayback(player, e.ErrorException ?? new InvalidDataException("无法播放所选的视频。"));

        try
        {
            _openDeadline.Start();
            player.Open(new Uri(path, UriKind.Absolute));
            player.Play();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or COMException)
        {
            TryCompatiblePlayback(player, error);
        }
    }

    internal void SetVideoMuted(bool muted)
    {
        _videoMuted = muted;
        if (_video is not null)
            _video.IsMuted = muted;
        _compatibleVideo?.SetMuted(muted);
    }

    internal void StopVideo()
    {
        CloseWindowsPlayer();
        var compatible = _compatibleVideo;
        _compatibleVideo = null;
        compatible?.Dispose();
        _videoPath = null;
        _videoFraming = null;
        InvalidateVisual();
    }

    private void CloseWindowsPlayer()
    {
        _openDeadline.Stop();
        MediaPlayer? player = _video;
        _video = null;
        _videoReady = false;
        player?.Close();
    }

    private void TryCompatiblePlayback(MediaPlayer player, Exception error)
    {
        if (_video != player || _videoPath is not string path)
            return;

        Debug.WriteLine(error);
        CloseWindowsPlayer();
        InvalidateVisual();
        StartCompatiblePlayback(path);
    }

    private void StartCompatiblePlayback(string path)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int longestEdge = (int)Math.Ceiling(Math.Max(ActualWidth * dpi.DpiScaleX, ActualHeight * dpi.DpiScaleY));
        var fallback = new CompatiblePosterVideo(Dispatcher, Math.Clamp(longestEdge, 480, 1920));
        _compatibleVideo = fallback;
        fallback.FrameChanged += InvalidateVisual;
        fallback.Finished += failure =>
        {
            if (_compatibleVideo != fallback)
                return;
            StopVideo();
            VideoFinished?.Invoke(failure);
        };
        try
        {
            fallback.Start(path, _videoMuted, _repeatVideo);
        }
        catch (Exception failure) when (failure is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            StopVideo();
            VideoFinished?.Invoke(new InvalidOperationException("缺少兼容播放组件。请解压完整安装包，或按项目说明将 LibVLC 放入程序旁的 media 文件夹。", failure));
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or InvalidOperationException)
        {
            StopVideo();
            VideoFinished?.Invoke(failure);
        }
    }

    private void FinishVideo(MediaPlayer player, Exception? error)
    {
        if (_video != player)
            return;
        StopVideo();
        VideoFinished?.Invoke(error);
    }

    internal Rect ImageBounds()
    {
        ImageSource? frame = _compatibleVideo?.Frame;
        bool showingVideo = _videoReady || frame is not null;
        double naturalWidth = _videoReady ? _video!.NaturalVideoWidth : (frame ?? Source)?.Width ?? 0;
        double naturalHeight = _videoReady ? _video!.NaturalVideoHeight : (frame ?? Source)?.Height ?? 0;
        if (naturalWidth <= 0 || naturalHeight <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return Rect.Empty;

        PosterFraming framing = showingVideo && _videoFraming is PosterFraming videoFraming ? videoFraming : Framing;
        double scale = Math.Max(ActualWidth / naturalWidth, ActualHeight / naturalHeight) * framing.Zoom / 100;
        double width = naturalWidth * scale;
        double height = naturalHeight * scale;
        return new Rect((ActualWidth - width) * framing.X / 100, (ActualHeight - height) * framing.Y / 100, width, height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        Rect bounds = ImageBounds();
        if (bounds.IsEmpty)
            return;
        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        if (_videoReady)
            drawingContext.DrawVideo(_video, bounds);
        else
            drawingContext.DrawImage(_compatibleVideo?.Frame ?? Source, bounds);
        drawingContext.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Rect bounds = ImageBounds();
        if (!IsPanEnabled || bounds.IsEmpty || (bounds.Width - ActualWidth < 0.5 && bounds.Height - ActualHeight < 0.5))
            return;

        _anchor = e.GetPosition(this);
        _start = Framing;
        e.Handled = CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsMouseCaptured)
            return;

        Rect bounds = ImageBounds();
        if (bounds.IsEmpty || e.LeftButton != MouseButtonState.Pressed)
        {
            ReleaseMouseCapture();
            return;
        }
        Vector offset = e.GetPosition(this) - _anchor;
        double width = bounds.Width - ActualWidth;
        double height = bounds.Height - ActualHeight;
        if (width > 0.5)
            SetCurrentValue(HorizontalPositionProperty, Math.Clamp(_start.X - offset.X / width * 100, 0, 100));
        if (height > 0.5)
            SetCurrentValue(VerticalPositionProperty, Math.Clamp(_start.Y - offset.Y / height * 100, 0, 100));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private static DependencyProperty FrameProperty(string name, double initial) => DependencyProperty.Register(name,
        typeof(double), typeof(PosterView), new FrameworkPropertyMetadata(initial,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
}
