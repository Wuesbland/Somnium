using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Somnium;

internal readonly record struct ImageChange(bool Changed, string? Source);
internal sealed record GameEdit(Guid Id, string Title, string Executable, string Description, string Developer, DateOnly? ReleaseDate,
    ImageChange Cover, ImageChange Poster, PosterFraming Framing, string? PosterVideo, PosterFraming VideoFraming, int PosterDelaySeconds);

public partial class SettingsView : UserControl
{
    private enum SettingsPage { Games, System, Notices }

    private static readonly DependencyProperty MergeProgressProperty = DependencyProperty.Register(
        "MergeProgress", typeof(double), typeof(SettingsView), new PropertyMetadata(0.0, (view, _) =>
            ((SettingsView)view).UpdateBodyOutline()));

    internal const double SlideDistance = 30;
    private const string Executables = "Windows 可执行文件 (*.exe)|*.exe";
    private const string Images = "图片 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff";
    private const string Videos = "视频 (*.mp4;*.m4v;*.wmv;*.mov;*.avi)|*.mp4;*.m4v;*.wmv;*.mov;*.avi";
    private GameEntry? _game;
    private bool _updatingSelection;
    private ImageChange _cover;
    private ImageChange _poster;
    private string? _posterVideo;
    private DisplayPreferences _savedDisplay = new();
    private SettingsPage _settingsPage;
    private readonly BlurEffect _backdropBlur = BlurPane.Gaussian(0);
    private readonly GeometryGroup _backdropMask = new() { FillRule = FillRule.Nonzero };
    private readonly RectangleGeometry _titleMask = new();
    private readonly RectangleGeometry _backButtonMask = new();
    private readonly TranslateTransform _bodyMaskOffset = new();
    private readonly GeometryGroup _bodyMask = new();
    private (Size Size, double Radius, double Progress) _bodyShape;
    private VisualBrush? _backdrop;
    private Border? _backdropRaster;
    private Rect _backdropBounds = Rect.Empty;
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private Point _dragOrigin;
    private Guid? _dragCandidate;
    private Guid? _draggingGame;
    private CancellationTokenSource? _previewLoad;

    internal event Action? BackRequested;
    internal event Action<string>? AddRequested;
    internal event Action<Guid>? SelectionRequested;
    internal event Action<Guid>? RemoveRequested;
    internal event Action<Guid, int>? ReorderRequested;
    internal event Action<DisplayPreferences>? AppearanceChanged;
    internal bool IsReordering => _draggingGame.HasValue;
    internal bool IsPageTransitioning { get; private set; }
    internal Func<GameEdit, GameEntry>? SaveGame { get; set; }
    internal Action<DisplayPreferences>? SaveDisplayPreferences { get; set; }
    internal Artwork? Artwork { get; set; }

    public SettingsView()
    {
        InitializeComponent();
        _bodyMask.Transform = _bodyMaskOffset;
        _bodyMask.Children.Add(Geometry.Empty);
        _backdropMask.Children.Add(_titleMask);
        _backdropMask.Children.Add(_backButtonMask);
        _backdropMask.Children.Add(_bodyMask);
        BackdropClip.Clip = _backdropMask;
        BlurredScene.Effect = _backdropBlur;
        BlurredScene.CacheMode = new BitmapCache { RenderAtScale = 0.48 };
        LayoutUpdated += (_, _) => UpdateBackdropMask();
        Unloaded += (_, _) => CancelReorder();
        Unloaded += (_, _) => _previewLoad?.Cancel();
        _dragScroll.Tick += ScrollDuringDrag;
        CoverSizeSlider.Maximum = DisplayPreferences.MaximumCoverSize;
        CoverSizeSlider.Minimum = DisplayPreferences.MinimumCoverSize;
        FontSizeSlider.Minimum = DisplayPreferences.MinimumFontScale;
        FontSizeSlider.Maximum = DisplayPreferences.MaximumFontScale;
        CornerRadiusSlider.Maximum = DisplayPreferences.MaximumCornerScale;
        WaterLightSlider.Maximum = AmbientRipplesSlider.Maximum = CoverFlowRipplesSlider.Maximum = DisplayPreferences.MaximumWaterMotion;
        VideoDelay.Maximum = GameEntry.MaximumPosterDelaySeconds;
        VideoPreview.VideoFinished += error =>
        {
            StopVideoPreview();
            if (error is not null)
                SaveStatus.Text = $"无法预览视频。{error.Message}";
        };
        SetDisplayPreferences(new DisplayPreferences());
    }

    internal void SetBackdrop(FrameworkElement source, TranslateTransform panelOffset)
    {
        _backdrop = new VisualBrush(source)
        {
            AutoLayoutContent = false, Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute
        };
        _backdropRaster = new Border { Background = _backdrop };
        BlurredScene.Background = new BitmapCacheBrush(_backdropRaster)
        {
            AutoLayoutContent = false, BitmapCache = new BitmapCache { RenderAtScale = 0.55 }
        };
        _backdropMask.Transform = panelOffset;
        FloatingPanels.RenderTransform = panelOffset;
    }

    internal void SetBackdropAppearance(int strength, int brightness)
    {
        _backdropBlur.Radius = BlurPane.RadiusFor(strength);
        BlurredScene.Opacity = brightness / 100.0;
        BackdropClip.Visibility = strength == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void UpdateBackdropMask()
    {
        UpdateBodyOutline();
        if (!BackdropClip.IsVisible || _backdrop is null || _backdropRaster is null)
            return;
        Point origin = (Point)(VisualTreeHelper.GetOffset(FloatingPanels) - VisualTreeHelper.GetOffset(BackdropClip));
        // Keep the sampled area fixed while the compositor moves the clip and panels together.
        var crop = new Rect(origin, FloatingPanels.RenderSize);
        double padding = BlurPane.RadiusFor(100);
        crop.Inflate(padding, padding + SlideDistance);
        crop.Intersect(new Rect(BackdropClip.RenderSize));
        if (!crop.IsEmpty && _backdropBounds != crop)
        {
            _backdropBounds = crop;
            Canvas.SetLeft(BlurredScene, crop.X);
            Canvas.SetTop(BlurredScene, crop.Y);
            BlurredScene.Width = crop.Width;
            BlurredScene.Height = crop.Height;
            _backdrop.Viewbox = crop;
            _backdropRaster.Measure(crop.Size);
            _backdropRaster.Arrange(new Rect(crop.Size));
        }
        SetMask(_titleMask, TitleOutline, TitleOutline.CornerRadius.TopLeft);
        SetMask(_backButtonMask, BackButton, RoundedChrome.ButtonRadius * RoundedChrome.GetScale(this));
        Point body = origin + (Vector)SettingsBody.TranslatePoint(new Point(), FloatingPanels);
        _bodyMaskOffset.X = body.X;
        _bodyMaskOffset.Y = body.Y;

        void SetMask(RectangleGeometry mask, FrameworkElement element, double radius)
        {
            mask.Rect = new Rect(origin + (Vector)element.TranslatePoint(new Point(), FloatingPanels), element.RenderSize);
            mask.RadiusX = Math.Min(radius, element.ActualWidth / 2);
            mask.RadiusY = Math.Min(radius, element.ActualHeight / 2);
        }
    }

    private void UpdateBodyOutline()
    {
        Size size = SettingsBody.RenderSize;
        double radius = RoundedChrome.PanelRadius * RoundedChrome.GetScale(this);
        double progress = (double)GetValue(MergeProgressProperty);
        if (_bodyShape == (size, radius, progress) || size.Width <= 1 || size.Height <= 1)
            return;
        _bodyShape = (size, radius, progress);

        var bounds = new Rect(0.5, 0.5, size.Width - 1, size.Height - 1);
        Geometry geometry = Rounded(bounds);
        double seam = SidebarColumn.Width.Value + PanelGapColumn.Width.Value / 2;
        if (progress < 1 && seam < bounds.Right)
        {
            // The inside edges advance past the seam so the outlines blend into the outer rectangle.
            double halfGap = PanelGapColumn.Width.Value / 2;
            double reach = progress * (halfGap + RoundedChrome.FitRadius(bounds.Size, radius)) - halfGap;
            double leftEnd = Math.Clamp(seam + reach, bounds.Left, bounds.Right);
            double rightStart = Math.Clamp(seam - reach, bounds.Left, bounds.Right);
            var left = Rounded(new Rect(bounds.Left, bounds.Top, leftEnd - bounds.Left, bounds.Height));
            var right = Rounded(new Rect(rightStart, bounds.Top, bounds.Right - rightStart, bounds.Height));
            geometry = reach < 0
                ? new GeometryGroup { FillRule = FillRule.Nonzero, Children = { left, right } }
                : Geometry.Combine(left, right, GeometryCombineMode.Union, null);
        }
        geometry.Freeze();
        SettingsOutline.Data = geometry;
        _bodyMask.Children[0] = geometry;

        RectangleGeometry Rounded(Rect rect)
        {
            double fitted = RoundedChrome.FitRadius(rect.Size, radius);
            return new RectangleGeometry(rect, fitted, fitted);
        }
    }

    internal void SetDisplayPreferences(DisplayPreferences preferences)
    {
        _savedDisplay = preferences;
        CoverSizeSlider.Value = preferences.CoverSizePercent;
        BlurStrengthSlider.Value = preferences.BlurStrengthPercent;
        BlurBrightnessSlider.Value = preferences.BlurBrightnessPercent;
        DetailBlurStrengthSlider.Value = preferences.DetailBlurStrengthPercent;
        DetailBlurBrightnessSlider.Value = preferences.DetailBlurBrightnessPercent;
        BorderBrightnessSlider.Value = preferences.BorderBrightnessPercent;
        CornerRadiusSlider.Value = preferences.CornerScalePercent;
        FontSizeSlider.Value = preferences.FontScalePercent;
        WaterLightSlider.Value = preferences.WaterLightPercent;
        AmbientRipplesSlider.Value = preferences.AmbientRipplesPercent;
        CoverFlowRipplesSlider.Value = preferences.CoverFlowRipplesPercent;
    }

    internal void ResetPage() => SetPage(SettingsPage.Games);

    internal async Task<bool> BackFromSubpage()
    {
        if (IsPageTransitioning)
            return true;
        switch (_settingsPage)
        {
            case SettingsPage.Notices:
                await ChangePage(SettingsPage.System, NoticesButton);
                return true;
            case SettingsPage.System:
                if (CommitDisplayPreferences())
                    await ChangePage(SettingsPage.Games, SystemSettingsButton);
                return true;
            default:
                return false;
        }
    }

    private async Task ChangePage(SettingsPage page, IInputElement focus)
    {
        if (IsPageTransitioning || page == _settingsPage)
            return;
        StopVideoPreview();
        IsPageTransitioning = true;
        SettingsBody.IsHitTestVisible = false;
        FrameworkElement outgoing = PageContent(_settingsPage);
        FrameworkElement incoming = PageContent(page);
        incoming.Opacity = 0;
        incoming.Visibility = Visibility.Visible;
        const int duration = 290;
        double from = _settingsPage == SettingsPage.Games ? 0 : 1;
        double to = page == SettingsPage.Games ? 0 : 1;
        if (from != to)
            BeginAnimation(MergeProgressProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            });
        outgoing.BeginAnimation(OpacityProperty, UiMotion.Fade(1, 0, 150));
        bool finished = await UiMotion.FadeAsync(incoming, UiMotion.Fade(0, 1, duration - 100, 100));
        SetPage(finished ? page : _settingsPage);
        SettingsBody.IsHitTestVisible = true;
        IsPageTransitioning = false;
        if (finished)
            Keyboard.Focus(focus);
    }

    private FrameworkElement PageContent(SettingsPage page) => page switch
    {
        SettingsPage.System => SystemOptions,
        SettingsPage.Notices => LicenseNotices,
        _ => GamesPage
    };

    private void SetPage(SettingsPage page)
    {
        _settingsPage = page;
        SetValue(MergeProgressProperty, page == SettingsPage.Games ? 0.0 : 1.0);
        BeginAnimation(MergeProgressProperty, null);
        foreach (FrameworkElement content in new FrameworkElement[] { GamesPage, SystemOptions, LicenseNotices })
        {
            content.Visibility = content == PageContent(page) ? Visibility.Visible : Visibility.Collapsed;
            content.Opacity = 1;
            content.BeginAnimation(OpacityProperty, null);
        }
        BackCaption.Text = page switch
        {
            SettingsPage.System => "返回设置",
            SettingsPage.Notices => "返回系统设置",
            _ => "返回封面"
        };
        AutomationProperties.SetName(BackButton, BackCaption.Text);
    }

    private async void OpenSystemSettings(object sender, RoutedEventArgs e) => await ChangePage(SettingsPage.System, FontSizeSlider);

    private async void OpenNotices(object sender, RoutedEventArgs e) => await ChangePage(SettingsPage.Notices, BackButton);

    internal void Present(IReadOnlyList<GameEntry> games, GameEntry? selected)
    {
        _updatingSelection = true;
        GamesList.ItemsSource = games.ToArray();
        GameCount.Text = games.Count.ToString();
        SelectGame(selected);
        if (selected is not null)
            GamesList.ScrollIntoView(selected);
    }

    internal void SelectGame(GameEntry? selected)
    {
        _updatingSelection = true;
        GamesList.SelectedItem = selected;
        _updatingSelection = false;
        PresentGame(selected);
    }

    internal void FocusEntry() => Keyboard.Focus(_game is null ? AddButton : BackButton);

    private void PresentGame(GameEntry? game)
    {
        bool sameGame = _game?.Id == game?.Id;
        _game = game;
        _cover = default;
        _poster = default;
        EmptyState.Visibility = game is null ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;
        SaveStatus.Text = "";
        TitleInput.Text = game?.Title ?? "";
        PathInput.Text = game?.Executable ?? "";
        DescriptionInput.Text = game?.Description ?? "";
        DeveloperInput.Text = game?.Developer ?? "";
        ReleaseDateInput.Text = game?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        _previewLoad?.Cancel();
        if (!sameGame || game is null)
        {
            CoverPreview.Source = null;
            PosterPreview.Source = null;
        }
        SetPosterFraming(game?.PosterFraming ?? PosterFraming.Centered);
        SetPosterVideo(game?.PosterVideo);
        VideoPreview.SetFraming(game?.VideoFraming ?? PosterFraming.Centered);
        VideoDelay.Value = game?.PosterDelaySeconds ?? GameEntry.DefaultPosterDelaySeconds;
        if (game is not null && Artwork is Artwork artwork)
            LoadPreviews(game, artwork);
    }

    private async void LoadPreviews(GameEntry game, Artwork artwork)
    {
        using var load = new CancellationTokenSource();
        _previewLoad = load;
        try
        {
            var preview = await Task.Run(() => artwork.LoadPreview(game, load.Token), load.Token);
            if (!load.IsCancellationRequested)
            {
                if (!_cover.Changed)
                    CoverPreview.Source = preview.Cover;
                if (!_poster.Changed)
                    PosterPreview.Source = preview.Poster;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_previewLoad == load)
                _previewLoad = null;
        }
    }

    internal void SetPosterAspect(double aspect)
    {
        if (!double.IsFinite(aspect) || aspect <= 0)
            return;
        PosterPreviewFrame.Height = PosterPreviewFrame.Width / aspect;
        VideoPreviewFrame.Height = VideoPreviewFrame.Width / aspect;
    }

    private void AppearanceValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        AppearanceChanged?.Invoke(ReadDisplayPreferences());

    private DisplayPreferences ReadDisplayPreferences() => new()
    {
        CoverSizePercent = (int)Math.Round(CoverSizeSlider.Value),
        BlurStrengthPercent = (int)Math.Round(BlurStrengthSlider.Value),
        BlurBrightnessPercent = (int)Math.Round(BlurBrightnessSlider.Value),
        DetailBlurStrengthPercent = (int)Math.Round(DetailBlurStrengthSlider.Value),
        DetailBlurBrightnessPercent = (int)Math.Round(DetailBlurBrightnessSlider.Value),
        BorderBrightnessPercent = (int)Math.Round(BorderBrightnessSlider.Value),
        CornerScalePercent = (int)Math.Round(CornerRadiusSlider.Value),
        FontScalePercent = (int)Math.Round(FontSizeSlider.Value),
        WaterLightPercent = (int)Math.Round(WaterLightSlider.Value),
        AmbientRipplesPercent = (int)Math.Round(AmbientRipplesSlider.Value),
        CoverFlowRipplesPercent = (int)Math.Round(CoverFlowRipplesSlider.Value)
    };

    internal bool Commit(bool reportSuccess = false)
    {
        if (!CommitDisplayPreferences())
            return false;

        if (_game is null || SaveGame is null)
            return true;

        string title = TitleInput.Text.Trim();
        string executable = PathInput.Text.Trim().Trim('"');
        string description = DescriptionInput.Text.Trim();
        string developer = DeveloperInput.Text.Trim();
        string dateText = ReleaseDateInput.Text.Trim();
        DateOnly? releaseDate = null;
        if (dateText.Length > 0)
        {
            if (!DateOnly.TryParseExact(dateText, ["yyyy-M-d", "yyyy/M/d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
            {
                SaveStatus.Text = "请输入有效的发行日期（YYYY-MM-DD）。";
                return false;
            }
            releaseDate = parsed;
        }
        var framing = new PosterFraming(PosterX.Value, PosterY.Value, PosterZoom.Value).Normalized;
        var videoFraming = new PosterFraming(VideoX.Value, VideoY.Value, VideoZoom.Value).Normalized;
        int delay = (int)Math.Round(VideoDelay.Value);
        if (!_cover.Changed && !_poster.Changed && title == _game.Title && executable == _game.Executable
            && description == _game.Description && developer == (_game.Developer ?? "") && releaseDate == _game.ReleaseDate
            && framing == _game.PosterFraming.Normalized && _posterVideo == _game.PosterVideo
            && videoFraming == _game.VideoFraming.Normalized && delay == _game.PosterDelaySeconds)
        {
            if (reportSuccess)
                SaveStatus.Text = "已保存";
            return true;
        }

        try
        {
            GameEntry saved = SaveGame(new GameEdit(_game.Id, title, executable, description, developer, releaseDate, _cover, _poster, framing,
                _posterVideo, videoFraming, delay));
            int item = GamesList.SelectedIndex;
            if (item >= 0 && GamesList.ItemsSource is GameEntry[] list)
            {
                list[item] = saved;
                _updatingSelection = true;
                GamesList.Items.Refresh();
                GamesList.SelectedIndex = item;
                _updatingSelection = false;
            }
            PresentGame(saved);
            if (reportSuccess)
                SaveStatus.Text = "已保存";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SaveStatus.Text = error.Message;
            return false;
        }
    }

    private bool CommitDisplayPreferences()
    {
        DisplayPreferences preferences = ReadDisplayPreferences();
        if (preferences == _savedDisplay || SaveDisplayPreferences is null)
        {
            DisplayStatus.Visibility = Visibility.Collapsed;
            return true;
        }

        try
        {
            SaveDisplayPreferences(preferences);
            _savedDisplay = preferences;
            DisplayStatus.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DisplayStatus.Text = $"无法保存显示设置。{error.Message}";
            DisplayStatus.Visibility = Visibility.Visible;
            return false;
        }
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || GamesList.SelectedItem is not GameEntry selected || selected.Id == _game?.Id)
            return;

        _updatingSelection = true;
        GamesList.SelectedItem = _game;
        _updatingSelection = false;
        if (Commit())
            SelectionRequested?.Invoke(selected.Id);
    }

    private void GamePointerDown(object sender, MouseButtonEventArgs e)
    {
        _dragCandidate = (e.OriginalSource is DependencyObject hit &&
            ItemsControl.ContainerFromElement(GamesList, hit) is ListBoxItem { Content: GameEntry game }) ? game.Id : null;
        _dragOrigin = e.GetPosition(GamesList);
    }

    private void GamePointerUp(object sender, MouseButtonEventArgs e)
    {
        _dragCandidate = null;
        if (_draggingGame is not Guid game)
            return;
        Point point = e.GetPosition(GamesList);
        CancelReorder();
        DropGameAt(game, point);
        e.Handled = true;
    }

    private void GamePointerMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CancelReorder();
            return;
        }
        Point point = e.GetPosition(GamesList);
        if (!IsReordering)
        {
            if (_dragCandidate is not Guid game || GamesList.Items.Count < 2)
                return;
            Vector movement = point - _dragOrigin;
            if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!StartReorder(game))
                return;
        }
        UpdateDropMarker(point);
        e.Handled = true;
    }

    private bool StartReorder(Guid game)
    {
        if (!GamesList.CaptureMouse())
            return false;
        _draggingGame = game;
        GamesList.ForceCursor = true;
        GamesList.Cursor = Cursors.SizeNS;
        return true;
    }

    private void GameLostCapture(object sender, MouseEventArgs e)
    {
        if (e.Source == GamesList && IsReordering)
            CancelReorder();
    }

    internal void CancelReorder()
    {
        _dragCandidate = null;
        if (!IsReordering)
            return;
        _draggingGame = null;
        GamesList.ForceCursor = false;
        GamesList.ClearValue(CursorProperty);
        GamesList.ReleaseMouseCapture();
        ClearDropMarker();
    }

    private void DropGameAt(Guid game, Point point)
    {
        if (FindInsertion(point) is { } insertion && Commit())
            ReorderRequested?.Invoke(game, insertion.Index);
    }

    private ScrollViewer? GameListScroll => GamesList.Template.FindName("GameListScroll", GamesList) as ScrollViewer;

    private (int Index, double Y, Size Viewport)? FindInsertion(Point point)
    {
        if (GameListScroll is not ScrollViewer scroll || scroll.Template.FindName("PART_ScrollContentPresenter", scroll) is not ScrollContentPresenter viewport ||
            !new Rect(viewport.RenderSize).Contains(point))
            return null;

        int index;
        double y;
        if (GamesList.InputHitTest(point) is DependencyObject hit && ItemsControl.ContainerFromElement(GamesList, hit) is ListBoxItem row)
        {
            index = GamesList.ItemContainerGenerator.IndexFromContainer(row);
            y = row.TranslatePoint(new Point(), GamesList).Y;
            if (point.Y >= y + row.ActualHeight / 2)
            {
                index++;
                y += row.ActualHeight;
            }
        }
        else if (GamesList.ItemContainerGenerator.ContainerFromIndex(GamesList.Items.Count - 1) is ListBoxItem last)
        {
            y = last.TranslatePoint(new Point(0, last.ActualHeight), GamesList).Y;
            if (point.Y < y)
                return null;
            index = GamesList.Items.Count;
        }
        else
            return null;

        return (index, y, viewport.RenderSize);
    }

    private void UpdateDropMarker(Point point)
    {
        if (FindInsertion(point) is not { } insertion)
        {
            ClearDropMarker();
            return;
        }
        GameDropMarker.Width = Math.Max(0, insertion.Viewport.Width - 10);
        Canvas.SetTop(GameDropMarker, Math.Clamp(insertion.Y - 1, 0, Math.Max(0, insertion.Viewport.Height - 2)));
        GameDropMarker.Visibility = Visibility.Visible;
        _dragScroll.Start();
    }

    private void ScrollDuringDrag(object? sender, EventArgs e)
    {
        if (GameListScroll is not ScrollViewer scroll || !IsReordering)
        {
            ClearDropMarker();
            return;
        }
        Point point = Mouse.GetPosition(GamesList);
        const double edge = 24;
        if (point.Y < edge && scroll.VerticalOffset > 0)
            scroll.LineUp();
        else if (point.Y >= GamesList.ActualHeight - edge && scroll.VerticalOffset < scroll.ScrollableHeight)
            scroll.LineDown();
        else
            return;

        GamesList.UpdateLayout();
        UpdateDropMarker(point);
    }

    private void ClearDropMarker()
    {
        _dragScroll.Stop();
        GameDropMarker.Visibility = Visibility.Collapsed;
    }

    private string? Pick(string title, string filter)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private void AddClick(object sender, RoutedEventArgs e)
    {
        if (Commit() && Pick("添加游戏", Executables) is string path)
            AddRequested?.Invoke(path);
    }

    private void PathClick(object sender, RoutedEventArgs e)
    {
        if (Pick("选择游戏启动文件", Executables) is string path)
            PathInput.Text = path;
    }

    private void SelectImage(bool cover)
    {
        string? path = Pick(cover ? "选择游戏封面" : "选择游戏海报", Images);
        if (path is null)
            return;

        try
        {
            var preview = Somnium.Artwork.Load(path, 720);
            if (cover)
            {
                _cover = new ImageChange(true, path);
                CoverPreview.Source = preview;
            }
            else
            {
                _poster = new ImageChange(true, path);
                PosterPreview.Source = preview;
            }
            SaveStatus.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException)
        {
            SaveStatus.Text = $"无法打开图片。{error.Message}";
        }
    }

    private void ClearCoverClick(object sender, RoutedEventArgs e)
    {
        _cover = new ImageChange(true, null);
        CoverPreview.Source = null;
        SaveStatus.Text = "";
    }

    private void ClearPosterClick(object sender, RoutedEventArgs e)
    {
        _poster = new ImageChange(true, null);
        PosterPreview.Source = null;
        SaveStatus.Text = "";
    }

    private void ChooseVideoClick(object sender, RoutedEventArgs e)
    {
        if (Pick("选择海报视频", Videos) is not string path)
            return;
        SetPosterVideo(path);
        StartVideoPreview();
    }

    private void SetPosterVideo(string? path)
    {
        StopVideoPreview();
        _posterVideo = path;
        VideoOptions.Visibility = ClearVideoButton.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        VideoFilename.Text = Path.GetFileName(path) ?? "";
        VideoFilename.ToolTip = path;
    }

    private void StartVideoPreview()
    {
        if (_posterVideo is not string path)
            return;
        SaveStatus.Text = "";
        VideoPreview.PlayVideo(path, muted: true, repeat: true);
        VideoPreviewButton.Content = VideoPreview.IsVideoOpen ? "停止预览" : "预览视频";
        VideoPreviewFrame.BringIntoView();
    }

    internal void StopVideoPreview()
    {
        VideoPreview.StopVideo();
        VideoPreviewButton.Content = "预览视频";
    }

    private void PreviewVideoClick(object sender, RoutedEventArgs e)
    {
        if (VideoPreview.IsVideoOpen)
            StopVideoPreview();
        else
            StartVideoPreview();
    }

    private void ClearVideoClick(object sender, RoutedEventArgs e)
    {
        SetPosterVideo(null);
        SaveStatus.Text = "";
    }

    private void CenterVideoClick(object sender, RoutedEventArgs e) => VideoPreview.SetFraming(PosterFraming.Centered);

    private void CoverClick(object sender, RoutedEventArgs e) => SelectImage(true);
    private void PosterClick(object sender, RoutedEventArgs e) => SelectImage(false);
    private void CenterPosterClick(object sender, RoutedEventArgs e) => SetPosterFraming(PosterFraming.Centered);
    private void SaveClick(object sender, RoutedEventArgs e) => Commit(true);
    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (_game is not null && CommitDisplayPreferences())
            RemoveRequested?.Invoke(_game.Id);
    }
    private void BackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void SetPosterFraming(PosterFraming framing)
    {
        var valid = framing.Normalized;
        PosterX.Value = valid.X;
        PosterY.Value = valid.Y;
        PosterZoom.Value = valid.Zoom;
    }
}
