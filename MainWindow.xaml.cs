using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Somnium;

public partial class MainWindow : Window
{
    private enum Page { Library, Settings, Search, Detail, Exit }
    private const double PosterHeightFraction = 0.64;
    private const double DetailBlurStart = PosterHeightFraction * 0.58;
    private const uint NearestMonitor = 2;

    private readonly GameLibrary _library;
    private List<GameEntry> _games;
    private readonly Artwork _artwork;
    private readonly ResourceDictionary _baseBorderPalette;
    private ResourceDictionary? _activeBorderPalette;
    private int _borderBrightness = -1;
    private readonly PlaySessions _sessions;
    private readonly TranslateTransform _settingsOffset = new();
    private readonly DispatcherTimer _selectionTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _posterVideoTimer = new(DispatcherPriority.Background);
    private Guid? _rememberedGame;
    private bool _closed;
    private HwndSource? _windowSource;
    private nint _renderMonitor;
    private DispatcherOperation? _fontUpdate;
    private double _fontScale = 1;
    private Page _page;
    private int _selected;
    private bool _transitioning;
    private bool _hintShown;
    private bool _hintFromPointer;
    private bool _suppressPointerHint;
    private double? _previousY;
    private double? _previousX;
    private bool _searchHintShown;
    private bool _suppressSearchHint;
    private Guid? _detailId;
    private Action? _returnFlipToCover;
    private bool _posterVideoMuted;
    private (FlipFaceKey Key, BitmapSource Image)? _flipFace;
    private Page _promptReturnPage;
    private IInputElement? _promptReturnFocus;
    private Action? _promptConfirm;
    private bool _promptClosing;

    public MainWindow() : this(GameLibrary.OpenDefault()) { }

    internal MainWindow(GameLibrary library)
    {
        _library = library;
        _games = _library.Load();
        _rememberedGame = _library.LoadSelection();
        _selected = Math.Max(0, _games.FindIndex(game => game.Id == _rememberedGame));
        _artwork = new Artwork(_library);
        _sessions = new PlaySessions(Dispatcher);
        _sessions.Exited += UpdatePlayState;
        InitializeComponent();
        _baseBorderPalette = (ResourceDictionary)FindResource("BorderPalette");
        LakeSurface.SetSource(LakeImage.Source);
        Activated += (_, _) =>
        {
            UpdateLakeMotion();
            UpdateDisplayRefreshRate(force: true);
        };
        Deactivated += (_, _) => UpdateLakeMotion();
        Settings.Artwork = _artwork;
        Settings.SetBackdrop(LibraryScene, _settingsOffset);
        DetailBlurredArtwork.SampleWithoutBlur = true;
        BlurPane.SetBackdrop(DetailBlurredArtwork, LibraryScene);
        FlipBlur.SampleWithoutBlur = true;
        BlurPane.SetBackdrop(FlipBlur, LibraryScene);
        Settings.SaveGame = SaveGame;
        Settings.SaveDisplayPreferences = preferences =>
        {
            _library.SaveDisplayPreferences(preferences);
            Flow.SetCoverSize(preferences.CoverSizePercent);
        };
        Settings.AddRequested += AddGame;
        Settings.SelectionRequested += SelectInSettings;
        Settings.RemoveRequested += ConfirmRemoveGame;
        Settings.ReorderRequested += ReorderInSettings;
        Settings.BackRequested += () => _ = Back();
        _selectionTimer.Tick += (_, _) => RememberSelection();
        _posterVideoTimer.Tick += (_, _) => PlayPosterVideo();
        Wallpaper.VideoFinished += error =>
        {
            if (error is not null && _page == Page.Detail)
            {
                VideoStatus.Text = $"视频播放失败。{error.Message}";
                VideoStatus.Visibility = Visibility.Visible;
            }
        };
        Flow.SelectionChanged += SyncSelection;
        Flow.MotionChanged += FlowMotionChanged;
        DisplayPreferences preferences = _library.LoadDisplayPreferences();
        Settings.SetDisplayPreferences(preferences);
        Settings.AppearanceChanged += ApplyAppearance;
        ApplyAppearance(preferences);
        _fontUpdate?.Abort();
        ApplyFontScale();
        Flow.SetCoverSize(preferences.CoverSizePercent);
        Flow.SetLibrary(_games, _artwork, _selected);
        ScheduleSelectionMemory();
        SetPage(Page.Library);
        Loaded += (_, _) =>
        {
            FillMonitor();
            Keyboard.Focus(Root);
        };
    }

    private GameEntry? SelectedGame => _games.Count == 0 ? null : _games[_selected];

    private void SetPage(Page page)
    {
        _page = page;
        UpdateLakeMotion();
        Root.Cursor = page == Page.Library ? Cursors.None : Cursors.Arrow;
        Root.ForceCursor = page == Page.Library;
        Mouse.UpdateCursor();
    }

    private void UpdateLakeMotion() => LakeSurface.SetMoving(IsActive);

    private void ApplyAppearance(DisplayPreferences preferences)
    {
        LakeSurface.SetMotion(preferences.WaterLightPercent, preferences.AmbientRipplesPercent);
        Flow.SetRippleMotion(preferences.CoverFlowRipplesPercent);
        ApplyBorderBrightness(preferences.BorderBrightnessPercent);
        double cornerScale = preferences.CornerScalePercent / 100.0;
        if (RoundedChrome.GetScale(this) != cornerScale)
        {
            RoundedChrome.SetScale(this, cornerScale);
            Settings.UpdateBackdropMask();
        }
        BlurPane.SetStrength(Root, preferences.BlurStrengthPercent);
        BlurPane.SetBrightness(Root, preferences.BlurBrightnessPercent);
        Settings.SetBackdropAppearance(preferences.BlurStrengthPercent, preferences.BlurBrightnessPercent);
        BlurPane.SetStrength(DetailBlurredArtwork, preferences.DetailBlurStrengthPercent);
        BlurPane.SetBrightness(DetailBlurredArtwork, preferences.DetailBlurBrightnessPercent);
        BlurPane.SetStrength(FlipBlur, preferences.DetailBlurStrengthPercent);
        BlurPane.SetBrightness(FlipBlur, preferences.DetailBlurBrightnessPercent);
        double scale = preferences.FontScalePercent / 100.0;
        if (_fontScale != scale)
        {
            _fontScale = scale;
            _fontUpdate ??= Dispatcher.InvokeAsync(ApplyFontScale, DispatcherPriority.Render);
        }
    }

    private void ApplyBorderBrightness(int percent)
    {
        if (_borderBrightness == percent)
            return;

        var palette = new ResourceDictionary();
        foreach (string key in _baseBorderPalette.Keys)
        {
            var source = (SolidColorBrush)_baseBorderPalette[key];
            var brush = new SolidColorBrush(source.Color) { Opacity = percent / 100.0 };
            brush.Freeze();
            palette.Add(key, brush);
        }

        var dictionaries = Resources.MergedDictionaries;
        if (_activeBorderPalette is null)
            dictionaries.Add(palette);
        else
            dictionaries[dictionaries.IndexOf(_activeBorderPalette)] = palette;
        _activeBorderPalette = palette;
        _borderBrightness = percent;
    }

    private void ApplyFontScale()
    {
        _fontUpdate = null;
        Typography.SetScale(this, _fontScale);
        UpdateDetailTitleSize(DetailCard.Height);
    }

    private void UpdateDetailTitleSize(double height)
    {
        if (double.IsFinite(height))
            DetailTitle.FontSize = Math.Clamp(height * 0.052, 24, 46) * _fontScale;
    }

    private void SyncSelection(int visualIndex = -1)
    {
        if (Flow.FocusedGameId is not Guid focused || SelectedGame?.Id == focused)
            return;
        int index = (uint)visualIndex < (uint)_games.Count && _games[visualIndex].Id == focused
            ? visualIndex : _games.FindIndex(game => game.Id == focused);
        if (index < 0)
            return;
        _selected = index;
        ScheduleSelectionMemory();
    }

    private void ScheduleSelectionMemory()
    {
        _selectionTimer.Stop();
        if (!_closed && !Flow.IsMoving && SelectedGame is GameEntry game && game.Id != _rememberedGame)
            _selectionTimer.Start();
    }

    private void FlowMotionChanged()
    {
        ScheduleSelectionMemory();
        if (Settings.IsVisible && !_transitioning)
            Settings.FloatingPanels.CacheMode = Flow.IsMoving ? new BitmapCache() : null;
    }

    private void RememberSelection()
    {
        _selectionTimer.Stop();
        if (SelectedGame is not GameEntry game || game.Id == _rememberedGame)
            return;
        try
        {
            _library.SaveSelection(game.Id);
            _rememberedGame = game.Id;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }
    }

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (Settings.IsReordering)
        {
            if (e.Key is Key.Down or Key.Escape or Key.BrowserBack)
            {
                Settings.CancelReorder();
                e.Handled = true;
            }
            return;
        }
        if (_transitioning || Settings.IsPageTransitioning || _promptClosing)
        {
            e.Handled = e.Key != Key.System;
            return;
        }

        switch (e.Key)
        {
            case Key.Down when _page != Page.Search:
            case Key.Escape:
            case Key.BrowserBack:
                e.Handled = true;
                if (!e.IsRepeat)
                    await Back();
                break;
            case Key.Left when _page == Page.Library:
            case Key.Right when _page == Page.Library:
                e.Handled = true;
                Flow.Step(e.Key == Key.Left ? -1 : 1);
                break;
            case Key.Up when _page == Page.Library:
                e.Handled = true;
                SetHint(true, false);
                break;
            case Key.Left when _page == Page.Exit:
            case Key.Right when _page == Page.Exit:
                e.Handled = true;
                Keyboard.Focus(e.Key == Key.Left && CancelExit.IsVisible ? CancelExit : ConfirmExit);
                break;
            case Key.Space or Key.Enter when _page == Page.Detail && VideoSound.IsKeyboardFocused:
                e.Handled = true;
                if (!e.IsRepeat)
                    SetVideoMuted(!_posterVideoMuted);
                break;
            case Key.Space or Key.Enter when _page is Page.Library or Page.Detail or Page.Exit:
                e.Handled = true;
                if (!e.IsRepeat)
                    await Select();
                break;
        }
    }

    private async void MousePressed(object sender, MouseButtonEventArgs e)
    {
        if (Settings.IsReordering)
        {
            if (e.ChangedButton is MouseButton.Right or MouseButton.XButton1)
            {
                Settings.CancelReorder();
                e.Handled = true;
            }
            return;
        }
        if (_transitioning || Settings.IsPageTransitioning || _promptClosing)
        {
            if (e.ChangedButton == MouseButton.Right)
                _returnFlipToCover?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.ChangedButton is MouseButton.Right or MouseButton.XButton1)
        {
            e.Handled = true;
            await Back();
        }
        else if (e.ChangedButton == MouseButton.Left && _page == Page.Library)
        {
            e.Handled = true;
            await Select();
        }
    }

    private void WheelMoved(object sender, MouseWheelEventArgs e)
    {
        if (_page != Page.Library || _transitioning)
            return;

        e.Handled = true;
        Flow.Wheel(-e.Delta / 120.0);
    }

    private void PointerMoved(object sender, MouseEventArgs e)
    {
        if (_page != Page.Library || _transitioning)
            return;

        Point point = e.GetPosition(Root);
        UpdateSearchPointer(point.X);
        if (!_searchHintShown)
            UpdatePointerHint(point.Y);
    }

    private void UpdatePointerHint(double y)
    {
        if (y >= Root.ActualHeight / 6)
        {
            _suppressPointerHint = false;
            if (_hintShown && _hintFromPointer)
                SetHint(false, true);
        }
        else if (!_hintShown && !_suppressPointerHint && (_previousY is null || y < _previousY))
        {
            SetHint(true, true);
        }
        _previousY = y;
    }

    private void UpdateSearchPointer(double x)
    {
        if (x >= Root.ActualWidth / 11)
        {
            _suppressSearchHint = false;
            SetSearchHint(false);
        }
        else if (!_suppressSearchHint && (_previousX is null || x < _previousX))
            SetSearchHint(true);
        _previousX = x;
    }

    private void DismissSearchHint()
    {
        _previousX = Mouse.GetPosition(Root).X;
        _suppressSearchHint = _previousX < Root.ActualWidth / 11;
        SetSearchHint(false);
    }

    private void SetSearchHint(bool shown)
    {
        if (shown == _searchHintShown)
            return;
        _searchHintShown = shown;
        if (shown)
        {
            SetHint(false, false);
            SearchGlyph.OpacityMask = (Brush)FindResource("SearchIcon");
            SearchHint.Visibility = Visibility.Visible;
        }
        var duration = TimeSpan.FromMilliseconds(shown ? 240 : 170);
        var easing = new CubicEase { EasingMode = shown ? EasingMode.EaseOut : EasingMode.EaseIn };
        var opacity = new DoubleAnimation(shown ? 1 : 0, duration) { EasingFunction = easing };
        opacity.Completed += (_, _) =>
        {
            if (!_searchHintShown)
                SearchHint.Visibility = Visibility.Collapsed;
        };
        SearchHint.BeginAnimation(OpacityProperty, opacity);
        SearchHintOffset.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(shown ? 0 : -30, duration) { EasingFunction = easing });
    }

    private async Task ChangeSearch(bool opening)
    {
        _transitioning = true;
        if (opening)
        {
            SearchGlyph.OpacityMask = (Brush)FindResource("SearchPressedIcon");
            DismissHint();
            DismissSearchHint();
            SearchQuery.Clear();
            UpdateSearchResults();
            SearchHost.Visibility = Visibility.Visible;
            SetPage(Page.Search);
        }
        double from = opening ? 0 : 1;
        double to = 1 - from;
        var duration = TimeSpan.FromMilliseconds(opening ? 260 : 200);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fade = new DoubleAnimation(from, to, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => completion.TrySetResult(true);
        Closed += WindowClosed;
        SearchPanel.Opacity = to;
        SearchOffset.X = -42 * (1 - to);
        SearchOffset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-42 * (1 - from), SearchOffset.X, duration)
            { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
        SearchPanel.BeginAnimation(OpacityProperty, fade);
        bool completed = await completion.Task;
        Closed -= WindowClosed;
        if (!completed)
            return;
        _transitioning = false;
        if (opening)
            Keyboard.Focus(SearchQuery);
        else
        {
            SearchHost.Visibility = Visibility.Collapsed;
            SetPage(Page.Library);
            DismissSearchHint();
            DismissHint();
            Keyboard.Focus(Root);
        }

        void WindowClosed(object? sender, EventArgs e) => completion.TrySetResult(false);
    }

    private void SearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_page == Page.Search)
            UpdateSearchResults();
    }

    private void UpdateSearchResults()
    {
        string query = SearchQuery.Text.Trim();
        GameEntry[] matches = _games.Where(game => game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        SearchResults.ItemsSource = matches;
        NoSearchResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_page == Page.Search && SearchResults.SelectedItem is GameEntry game)
        {
            int index = _games.FindIndex(entry => entry.Id == game.Id);
            if (index >= 0)
                Flow.MoveTo(index);
        }
    }

    private Task Select()
    {
        if (_page == Page.Library)
        {
            if (_searchHintShown)
                return ChangeSearch(true);
            if (_hintShown)
            {
                Flow.SettleSelection();
                return CloseOrOpenSettings(true);
            }
            if (Flow.IsReordering)
                return Task.CompletedTask;
            Flow.SettleSelection();
            if (SelectedGame is GameEntry game)
                return CloseOrOpenDetail(game, true);
        }
        if (_page == Page.Detail)
            LaunchGame();
        if (_page == Page.Exit)
            return DismissPrompt(ConfirmExit.IsKeyboardFocused);
        return Task.CompletedTask;
    }

    private async Task Back()
    {
        switch (_page)
        {
            case Page.Library when _hintShown:
                DismissHint();
                break;
            case Page.Library when _searchHintShown:
                DismissSearchHint();
                break;
            case Page.Library:
                Flow.SettleSelection();
                ShowPrompt("退出 Somnium？", null, "退出", Close);
                break;
            case Page.Settings:
                if (!await Settings.BackFromSubpage() && Settings.Commit())
                    await CloseOrOpenSettings(false);
                break;
            case Page.Search:
                await ChangeSearch(false);
                break;
            case Page.Detail when SelectedGame is GameEntry game:
                await CloseOrOpenDetail(game, false);
                break;
            case Page.Exit:
                await DismissPrompt(false);
                break;
        }
    }

    private void DismissHint()
    {
        _previousY = Mouse.GetPosition(Root).Y;
        _suppressPointerHint = _previousY < Root.ActualHeight / 6;
        SetHint(false, false);
    }

    private void SetHint(bool shown, bool fromPointer)
    {
        if (_hintShown == shown)
        {
            if (shown && !fromPointer)
                _hintFromPointer = false;
            return;
        }
        _hintShown = shown;
        _hintFromPointer = fromPointer;
        if (shown)
        {
            SetSearchHint(false);
            SettingsGlyph.OpacityMask = (Brush)FindResource("SettingsIcon");
            SettingsHint.Visibility = Visibility.Visible;
        }

        var duration = TimeSpan.FromMilliseconds(shown ? 245 : 175);
        var ease = new CubicEase { EasingMode = shown ? EasingMode.EaseOut : EasingMode.EaseIn };
        var opacity = new DoubleAnimation(shown ? 1 : 0, duration) { EasingFunction = ease };
        opacity.Completed += (_, _) =>
        {
            if (!_hintShown)
                SettingsHint.Visibility = Visibility.Collapsed;
        };
        SettingsHint.BeginAnimation(OpacityProperty, opacity);
        HintOffset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(shown ? 0 : -30, duration) { EasingFunction = ease });
        var scale = new DoubleAnimation(shown ? 1 : 0.88, duration) { EasingFunction = ease };
        HintScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        HintScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void RootLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (SearchHost is not null && SearchAnchor is not null)
        {
            SearchAnchor.Width = e.NewSize.Width / 7;
            SearchHost.Width = SearchAnchor.Width + Math.Clamp(SearchAnchor.Width * 0.23, 24, 64);
            SearchFeather.StartPoint = new Point(SearchAnchor.Width, 0);
            SearchFeather.EndPoint = new Point(SearchHost.Width, 0);
        }
        if (Settings?.IsVisible == true)
            SetPosterPreviewAspect();
    }

    private async Task CloseOrOpenSettings(bool opening)
    {
        _transitioning = true;
        if (!opening)
            Settings.StopVideoPreview();
        Settings.FloatingPanels.CacheMode = new BitmapCache();
        if (opening)
        {
            SettingsGlyph.OpacityMask = (Brush)FindResource("SettingsPressedIcon");
            DismissHint();
            double pixelWidth = Math.Max(1, Root.ActualWidth * VisualTreeHelper.GetDpi(Root).DpiScaleX);
            Flow.SetBackdropSampling(true, Math.Clamp(1280 / pixelWidth, 0.35, 1));
            SetPosterPreviewAspect();
            Settings.ResetPage();
            Settings.Present(_games, SelectedGame);
            Settings.BackdropClip.Opacity = Settings.FloatingPanels.Opacity = 0;
            Settings.Visibility = Visibility.Visible;
            Settings.UpdateLayout();
            Settings.UpdateBackdropMask();
        }
        if (!await AnimateSettings(opening))
            return;
        Settings.FloatingPanels.CacheMode = opening && Flow.IsMoving ? new BitmapCache() : null;
        _transitioning = false;

        if (opening)
        {
            SetPage(Page.Settings);
            Settings.FocusEntry();
        }
        else
        {
            Settings.Visibility = Visibility.Collapsed;
            Flow.SetBackdropSampling(false);
            SetPage(Page.Library);
            DismissHint();
            Keyboard.Focus(Root);
        }
    }

    private Task<bool> AnimateSettings(bool opening)
    {
        double from = opening ? 0 : 1;
        double to = 1 - from;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var duration = TimeSpan.FromMilliseconds(opening ? 320 : 260);
        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var fade = CreateAnimation(from, to);
        fade.Completed += (_, _) => Finish(true);
        Closed += WindowClosed;

        Settings.BackdropClip.Opacity = Settings.FloatingPanels.Opacity = to;
        double offset = -SettingsView.SlideDistance;
        _settingsOffset.Y = offset * (1 - to);
        _settingsOffset.BeginAnimation(TranslateTransform.YProperty, CreateAnimation(offset * (1 - from), offset * (1 - to)));
        Settings.BackdropClip.BeginAnimation(OpacityProperty, CreateAnimation(from, to));
        Settings.FloatingPanels.BeginAnimation(OpacityProperty, fade);
        return completion.Task;

        DoubleAnimation CreateAnimation(double start, double end) => new(start, end, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        void WindowClosed(object? sender, EventArgs e) => Finish(false);

        void Finish(bool completed)
        {
            Closed -= WindowClosed;
            completion.TrySetResult(completed);
        }
    }

    private async Task CloseOrOpenDetail(GameEntry game, bool opening)
    {
        _transitioning = true;
        if (opening)
        {
            double pixelWidth = Math.Max(1, Root.ActualWidth * VisualTreeHelper.GetDpi(Root).DpiScaleX);
            Flow.SetBackdropSampling(true, Math.Clamp(1440 / pixelWidth, 0.35, 1));
            _detailId = game.Id;
            ImageSource poster = _artwork.Poster(game);
            Wallpaper.Source = poster;
            Wallpaper.SetFraming(game.PosterFraming);
            DetailTitle.Text = game.Title;
            Description.Text = game.Description;
            bool hasDescription = !string.IsNullOrWhiteSpace(game.Description);
            bool hasDeveloper = !string.IsNullOrWhiteSpace(game.Developer);
            string? date = game.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool hasDate = date is not null;
            DetailDeveloper.Text = hasDeveloper ? $"开发商 {game.Developer}" : "";
            DetailDeveloper.Visibility = hasDeveloper ? Visibility.Visible : Visibility.Collapsed;
            DetailReleaseDate.Text = hasDate ? $"发行日期 {date}" : "";
            DetailReleaseDate.Visibility = hasDate ? Visibility.Visible : Visibility.Collapsed;
            ReleaseMetadata.Visibility = hasDeveloper || hasDate ? Visibility.Visible : Visibility.Collapsed;
            Description.Visibility = hasDescription ? Visibility.Visible : Visibility.Collapsed;
            DescriptionViewport.Visibility = hasDescription || hasDeveloper || hasDate ? Visibility.Visible : Visibility.Collapsed;
            DescriptionViewport.ScrollToTop();
            bool hasVideo = !string.IsNullOrWhiteSpace(game.PosterVideo);
            PosterReplayArea.Visibility = VideoSound.Visibility = hasVideo ? Visibility.Visible : Visibility.Collapsed;
            VideoStatus.Visibility = Visibility.Collapsed;
            DetailTitle.Margin = new Thickness(0, 0, hasVideo ? VideoSound.Width : 0, 10);
            SetVideoMuted(true);
            UpdatePlayState();
        }
        else
            StopPosterPlayback();
        ArrangeDetail(Root.RenderSize);
        Flow.SetFocusedHidden(true);
        Flip.SetFaces(Flow.FocusedMaterial, GetFlipBack(game, opening));
        DetailLayer.Visibility = Visibility.Hidden;
        FlipBlurLayer.Visibility = Visibility.Visible;
        FlipBlurLayer.UpdateLayout();
        Flip.Visibility = Visibility.Visible;

        bool showDetail = await AnimateFlip(opening);
        if (_closed)
            return;
        Flip.Visibility = Visibility.Collapsed;
        FlipBlurLayer.Visibility = Visibility.Collapsed;
        Flip.ClearFaces();
        _transitioning = false;

        if (showDetail)
        {
            DetailLayer.Visibility = Visibility.Visible;
            SetPage(Page.Detail);
            Keyboard.Focus(PlayButton.IsEnabled ? PlayButton : Root);
            if (game.PosterVideo is not null)
            {
                int seconds = Math.Clamp(game.PosterDelaySeconds, 0, GameEntry.MaximumPosterDelaySeconds);
                if (seconds == 0)
                    PlayPosterVideo();
                else
                {
                    _posterVideoTimer.Interval = TimeSpan.FromSeconds(seconds);
                    _posterVideoTimer.Start();
                }
            }
        }
        else
        {
            DetailLayer.Visibility = Visibility.Collapsed;
            Wallpaper.Source = null;
            Flow.SetFocusedHidden(false);
            Flow.SetBackdropSampling(false);
            _detailId = null;
            SetPage(Page.Library);
            DismissHint();
            Keyboard.Focus(Root);
        }
    }

    private void PlayPosterVideo()
    {
        _posterVideoTimer.Stop();
        if (_page == Page.Detail && !Wallpaper.IsVideoOpen && _detailId is Guid id &&
            _games.Find(game => game.Id == id) is GameEntry { PosterVideo: string path } game)
        {
            VideoStatus.Visibility = Visibility.Collapsed;
            Wallpaper.PlayVideo(path, muted: _posterVideoMuted, framing: game.VideoFraming);
        }
    }

    private void ReplayPosterVideo(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        PlayPosterVideo();
    }

    private void StopPosterPlayback()
    {
        _posterVideoTimer.Stop();
        Wallpaper.StopVideo();
    }

    private void VideoSoundClick(object sender, RoutedEventArgs e) => SetVideoMuted(!_posterVideoMuted);

    private void SetVideoMuted(bool muted)
    {
        _posterVideoMuted = muted;
        Wallpaper.SetVideoMuted(muted);
        MutedGlyph.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        VolumeGlyph.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(VideoSound, muted ? "取消视频静音" : "静音视频");
    }

    private BitmapSource GetFlipBack(GameEntry game, bool opening)
    {
        double dpi = VisualTreeHelper.GetDpi(DetailCard).DpiScaleX;
        var key = new FlipFaceKey(game, new Size(DetailCard.Width, DetailCard.Height), dpi,
            Typography.GetScale(DetailCard), RoundedChrome.GetScale(DetailCard), _borderBrightness, PlayButton.IsEnabled,
            _posterVideoMuted, opening ? 0 : DescriptionViewport.VerticalOffset,
            VideoStatus.Visibility == Visibility.Visible ? VideoStatus.Text : null);
        if (_flipFace is { } face && face.Key == key)
            return face.Image;

        DetailLayer.Visibility = Visibility.Visible;
        DetailLayer.UpdateLayout();
        BitmapSource image = CaptureCardBack();
        // Store just the most recent static face. The live poster and video remain separate.
        _flipFace = (key, image);
        return image;
    }

    private readonly record struct FlipFaceKey(GameEntry Game, Size Size, double Dpi, double FontScale,
        double CornerScale, int BorderBrightness, bool CanPlay, bool Muted, double DescriptionOffset, string? VideoError);

    private BitmapSource CaptureCardBack()
    {
        // The projected blur is composed under the moving face, keeping the background live.
        DetailBlurredArtwork.Visibility = Visibility.Hidden;
        try
        {
            double scale = Math.Min(VisualTreeHelper.GetDpi(DetailCard).DpiScaleX, 1320 / DetailCard.ActualWidth);
            return CaptureVisual(DetailCard, scale);
        }
        finally
        {
            DetailBlurredArtwork.Visibility = Visibility.Visible;
        }
    }

    private static BitmapSource CaptureVisual(FrameworkElement element, double scale)
    {
        Size size = element.RenderSize;
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(size.Height * scale)), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        bitmap.Freeze();
        return bitmap;
    }

    private void DrawFlip(double progress)
    {
        Size viewport = Root.RenderSize;
        Rect front = Flow.FocusedBounds();
        Rect back = BackBounds(viewport);
        Flip.SetPose(viewport, front, back, progress);
        if (FlipBlurLayer.IsVisible && viewport.Width > 0 && viewport.Height > 0)
        {
            var origin = new Point(Canvas.GetLeft(FlipBlurMask), Canvas.GetTop(FlipBlurMask));
            double radius = RoundedChrome.FitRadius(back.Size, RoundedChrome.GetClipRadius(DetailCard));
            FlipBlurMask.Clip = Flip.BackdropClip(viewport, back, DetailBlurStart, radius, origin);
        }
        Flow.SetDetailSpace(DetailClearance(front, back) * progress);
        DetailShade.Opacity = 0.16 * progress;
    }

    private static Rect BackBounds(Size viewport)
    {
        double width = Math.Min(viewport.Width * 0.66, viewport.Height * 1.20);
        double height = Math.Min(viewport.Height * 0.84, width * 1.08);
        return new Rect((viewport.Width - width) / 2, (viewport.Height - height) / 2, width, height);
    }

    private static double DetailClearance(Rect front, Rect back) => Math.Max(0, (back.Width - front.Width) / 2 + 4);

    private void SetPosterPreviewAspect()
    {
        Rect frame = BackBounds(Root.RenderSize);
        if (frame.Width > 0 && frame.Height > 0)
            Settings.SetPosterAspect(frame.Width / (frame.Height * PosterHeightFraction));
    }

    private Task<bool> AnimateFlip(bool opening)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cadence = new CoverFlowCadence();
        TimeSpan? previousFrame = null;
        bool toBack = opening;
        double phase = opening ? 0 : 1;
        double reverseFrom = phase;
        double reverseTime = 0;
        DrawFlip(phase);
        var clock = Stopwatch.StartNew();

        if (opening)
            _returnFlipToCover = Reverse;
        CompositionTarget.Rendering += RenderFrame;
        Closed += WindowClosed;
        return completion.Task;

        void Reverse()
        {
            // Retrace the easing curve from the last drawn pose.
            toBack = false;
            reverseFrom = phase;
            reverseTime = clock.Elapsed.TotalSeconds;
            _returnFlipToCover = null;
        }

        void RenderFrame(object? sender, EventArgs args)
        {
            var frame = (RenderingEventArgs)args;
            if (previousFrame == frame.RenderingTime)
                return;
            previousFrame = frame.RenderingTime;

            double elapsed = clock.Elapsed.TotalSeconds;
            cadence.SetRefreshRate(Flow.DisplayRefreshRate);
            if (!cadence.TakeFrame(elapsed))
                return;

            phase = toBack ? Math.Min(1, elapsed / 0.360) : Math.Max(0, reverseFrom - (elapsed - reverseTime) / 0.330);
            DrawFlip(phase * phase * (3 - 2 * phase));
            if (phase == (toBack ? 1 : 0))
                Finish(toBack);
        }

        void WindowClosed(object? sender, EventArgs args) => Finish(false);

        void Finish(bool showDetail)
        {
            _returnFlipToCover = null;
            CompositionTarget.Rendering -= RenderFrame;
            Closed -= WindowClosed;
            completion.SetResult(showDetail);
        }
    }

    private void DetailSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeDetail(e.NewSize);

    private void DescriptionScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.Source != DescriptionViewport)
            return;

        if (e.ExtentHeight <= e.ViewportHeight || e.ViewportHeight <= 0)
        {
            DescriptionViewport.OpacityMask = null;
            return;
        }

        double fade = Math.Min(0.2, 12 / e.ViewportHeight);
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        edge.GradientStops.Add(new GradientStop(e.VerticalOffset > 0.5 ? Colors.Transparent : Colors.White, 0));
        edge.GradientStops.Add(new GradientStop(Colors.White, fade));
        edge.GradientStops.Add(new GradientStop(Colors.White, 1 - fade));
        edge.GradientStops.Add(new GradientStop(e.VerticalOffset < DescriptionViewport.ScrollableHeight - 0.5 ? Colors.Transparent : Colors.White, 1));
        edge.Freeze();
        DescriptionViewport.OpacityMask = edge;
    }

    private void ArrangeDetail(Size viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
            return;

        Rect bounds = BackBounds(viewport);
        if (DetailCard.Width == bounds.Width && DetailCard.Height == bounds.Height)
            return;
        DetailCard.Width = bounds.Width;
        DetailCard.Height = bounds.Height;
        PosterArea.Height = bounds.Height * PosterHeightFraction;
        DetailBlurredArtwork.Height = bounds.Height * (1 - DetailBlurStart);
        var sample = new Rect(0, 0, viewport.Width, viewport.Height);
        double motionMargin = bounds.Height * 0.21;
        var crop = new Rect(bounds.X - bounds.Width * 0.08, bounds.Top + bounds.Height * DetailBlurStart - motionMargin,
            bounds.Width * 1.16, DetailBlurredArtwork.Height + 2 * motionMargin);
        crop.Intersect(sample);
        Canvas.SetLeft(FlipBlurMask, crop.X);
        Canvas.SetTop(FlipBlurMask, crop.Y);
        FlipBlurMask.Width = crop.Width;
        FlipBlurMask.Height = crop.Height;
        UpdateDetailTitleSize(bounds.Height);
        double padding = Math.Clamp(bounds.Width * 0.039, 18, 55);
        DetailContents.Margin = new Thickness(padding, 0, padding, Math.Clamp(bounds.Height * 0.038, 14, 42));
        VideoSound.Margin = new Thickness(0, Math.Max(0, PosterArea.Height * 0.79 - VideoSound.Height / 2), padding, 0);
        if (_detailId.HasValue && !_transitioning)
            Flow.SetDetailSpace(DetailClearance(Flow.FocusedBounds(), bounds));
    }

    private void ShowPrompt(string title, string? message, string primary, Action? confirm = null)
    {
        if (_page != Page.Exit)
        {
            _promptReturnPage = _page;
            _promptReturnFocus = Keyboard.FocusedElement;
        }

        _promptConfirm = confirm;
        PromptTitle.Text = title;
        PromptMessage.Text = message ?? "";
        PromptDetails.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        CancelExit.Visibility = confirm is null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmExit.Content = primary;
        SetPage(Page.Exit);
        ExitLayer.Visibility = Visibility.Visible;
        BlurPane.SetBackdrop(PromptBlur, WindowScene);
        ExitLayer.UpdateLayout();

        ExitLayer.BeginAnimation(OpacityProperty, UiMotion.Fade(ExitLayer.Opacity, 1, 210));
        Keyboard.Focus(confirm is null ? ConfirmExit : CancelExit);
    }

    private async Task DismissPrompt(bool confirmed)
    {
        if (_page != Page.Exit || _promptClosing)
            return;
        _promptClosing = true;
        Action? action = confirmed ? _promptConfirm : null;
        bool finished = await UiMotion.FadeAsync(ExitLayer, UiMotion.Fade(ExitLayer.Opacity, 0, 165));
        _promptClosing = false;
        if (!finished)
            return;

        ExitLayer.Visibility = Visibility.Collapsed;
        ExitLayer.BeginAnimation(OpacityProperty, null);
        BlurPane.SetBackdrop(PromptBlur, null);
        _promptConfirm = null;
        SetPage(_promptReturnPage);
        if (_page == Page.Library)
            DismissHint();
        Keyboard.Focus(_promptReturnFocus is UIElement { IsVisible: true, IsEnabled: true } previous ? previous : Root);
        _promptReturnFocus = null;
        action?.Invoke();
    }

    private async void CancelExitClick(object sender, RoutedEventArgs e) => await DismissPrompt(false);
    private async void ConfirmExitClick(object sender, RoutedEventArgs e) => await DismissPrompt(true);
    private void PlayClick(object sender, RoutedEventArgs e) => LaunchGame();

    private void LaunchGame()
    {
        if (_detailId is not Guid id || _games.Find(game => game.Id == id) is not GameEntry game)
            return;
        try
        {
            _sessions.Launch(game);
            StopPosterPlayback();
            UpdatePlayState();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowPrompt("无法开始游戏", error.Message, "好");
        }
    }

    private void UpdatePlayState()
    {
        if (_detailId is not Guid id)
            return;

        bool running = _sessions.IsRunning(id);
        PlayButton.IsEnabled = !running;
        PlayLabel.Text = running ? "正在运行" : "开始游戏";
    }

    private static string ValidateExecutable(string path, bool checkExists = true)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 Windows 游戏的 .exe 启动文件。");
        string fullPath = Path.GetFullPath(path);
        if (checkExists && !File.Exists(fullPath))
            throw new FileNotFoundException("找不到所选的游戏启动文件。");
        return fullPath;
    }

    private void AddGame(string path)
    {
        try
        {
            string executable = ValidateExecutable(path);
            int existing = _games.FindIndex(game => string.Equals(game.Executable, executable, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                SelectInSettings(_games[existing].Id);
                return;
            }

            var game = new GameEntry { Title = Path.GetFileNameWithoutExtension(executable), Executable = executable };
            _library.Save([.. _games, game]);
            _games.Add(game);
            Flow.RefreshCount();
            Flow.MoveTo(_games.Count - 1);
            Settings.Present(_games, game);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowPrompt("无法添加游戏", error.Message, "好");
        }
    }

    private void SelectInSettings(Guid id)
    {
        int index = _games.FindIndex(game => game.Id == id);
        if (index < 0)
            return;
        Flow.MoveTo(index);
        Settings.SelectGame(_games[index]);
    }

    private void ReorderInSettings(Guid id, int insertionIndex)
    {
        int from = _games.FindIndex(game => game.Id == id);
        if (from < 0)
            return;
        int destination = Math.Clamp(insertionIndex, 0, _games.Count);
        if (destination > from)
            destination--;
        if (destination == from)
        {
            SelectInSettings(id);
            return;
        }

        GameEntry game = _games[from];
        List<GameEntry> order = [.. _games];
        order.RemoveAt(from);
        order.Insert(destination, game);
        try
        {
            _library.Save(order);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowPrompt("无法保存游戏顺序", error.Message, "好");
            return;
        }

        _games = order;
        Flow.Reorder(_games, from, destination);
        SyncSelection();
        Settings.Present(_games, game);
    }

    private void ConfirmRemoveGame(Guid id)
    {
        if (_games.Find(game => game.Id == id) is GameEntry game)
            ShowPrompt($"移除《{game.Title}》？", "仅从 Somnium 游戏库移除，游戏文件会保留。", "移除", () => RemoveGame(id));
    }

    private void RemoveGame(Guid id)
    {
        int from = _games.FindIndex(game => game.Id == id);
        if (from < 0)
            return;
        List<GameEntry> remaining = [.. _games];
        remaining.RemoveAt(from);
        try
        {
            _library.Save(remaining);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowPrompt("无法移除游戏", error.Message, "好");
            return;
        }

        _artwork.Invalidate(id);
        _games = remaining;
        _selected = Math.Max(0, from - 1);
        Flow.Remove(_games, from, _selected);
        SyncSelection();
        Settings.Present(_games, _games.Count == 0 ? null : _games[Math.Max(0, from - 1)]);
    }

    private string? ApplyImageChange(ImageChange change, string? existing, List<string> imported)
    {
        if (!change.Changed)
            return existing;
        if (change.Source is null)
            return null;
        string path = _library.ImportArt(change.Source);
        imported.Add(path);
        return path;
    }

    private GameEntry SaveGame(GameEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Title))
            throw new ArgumentException("请输入游戏名称。");
        int index = _games.FindIndex(game => game.Id == edit.Id);
        GameEntry old = _games[index];
        string executable = ValidateExecutable(edit.Executable, edit.Executable != old.Executable);
        if (edit.PosterVideo is string video && video != old.PosterVideo && (!Path.IsPathFullyQualified(video) || !File.Exists(video)))
            throw new FileNotFoundException("找不到所选的海报视频。", video);
        List<string> imported = [];
        GameEntry saved;
        try
        {
            saved = old with
            {
                Title = edit.Title,
                Executable = executable,
                Description = edit.Description,
                Developer = edit.Developer,
                ReleaseDate = edit.ReleaseDate,
                Cover = ApplyImageChange(edit.Cover, old.Cover, imported),
                Poster = ApplyImageChange(edit.Poster, old.Poster, imported),
                PosterFraming = edit.Framing.Normalized,
                PosterVideo = edit.PosterVideo,
                VideoFraming = edit.VideoFraming.Normalized,
                PosterDelaySeconds = Math.Clamp(edit.PosterDelaySeconds, 0, GameEntry.MaximumPosterDelaySeconds)
            };
            GameEntry[] update = [.. _games];
            update[index] = saved;
            _library.Save(update);
        }
        catch
        {
            foreach (string path in imported)
                _library.DeleteArt(path);
            throw;
        }

        _games[index] = saved;
        if (old.Cover != saved.Cover)
            _library.DeleteArt(old.Cover);
        if (old.Poster != saved.Poster)
            _library.DeleteArt(old.Poster);
        _artwork.Invalidate(saved.Id);
        Flow.RefreshCover(saved);
        return saved;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        Page activePage = _page == Page.Exit ? _promptReturnPage : _page;
        if (_promptClosing || activePage == Page.Settings && !Settings.Commit())
            e.Cancel = true;
        base.OnClosing(e);
        if (!e.Cancel)
            RememberSelection();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _windowSource?.RemoveHook(DisplayWindowMessage);
        _fontUpdate?.Abort();
        _selectionTimer.Stop();
        StopPosterPlayback();
        _sessions.Dispose();
        base.OnClosed(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = (HwndSource?)PresentationSource.FromVisual(this);
        _windowSource?.AddHook(DisplayWindowMessage);
        UpdateDisplayRefreshRate(force: true);
    }

    private nint DisplayWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int windowPositionChanged = 0x0047;
        const int displayChanged = 0x007E;
        if (message is windowPositionChanged or displayChanged)
            UpdateDisplayRefreshRate(force: message == displayChanged);
        return 0;
    }

    private void UpdateDisplayRefreshRate(bool force)
    {
        if (_windowSource is not { Handle: not 0 } source)
            return;
        nint monitor = MonitorFromWindow(source.Handle, NearestMonitor);
        if (!force && monitor == _renderMonitor)
            return;

        _renderMonitor = monitor;
        const int currentSettings = -1;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        int hz = GetMonitorInfo(monitor, ref info) && EnumDisplaySettings(info.DeviceName, currentSettings, ref mode) && mode.Frequency > 1
            ? mode.Frequency
            : 0;
        Flow.SetDisplayRefreshRate(hz);
    }

    private void FillMonitor()
    {
        const uint noZOrderOrActivate = 0x0014;
        nint window = new WindowInteropHelper(this).Handle;
        nint monitor = MonitorFromWindow(window, NearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(monitor, ref info))
        {
            MonitorRect bounds = info.Monitor;
            if (SetWindowPos(window, 0, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, noZOrderOrActivate))
                return;
        }
        WindowState = WindowState.Maximized;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public MonitorRect Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    // Only the size and refresh frequency members of the Unicode DEVMODE are needed.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string deviceName, int mode, ref DisplayMode settings);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
