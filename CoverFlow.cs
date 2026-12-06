using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Somnium;

public sealed class CoverFlow : Grid
{
    internal const double ReflectionHeight = 0.38;
    internal const double ReflectionGap = 0.007;
    private const double CameraDistance = 14;
    private const double FieldOfView = 70;
    private const double SideAngle = 62 * Math.PI / 180;
    private const double StackSpacing = 0.265;
    private const double PerspectiveDepth = 1.3;
    private const int ConcurrentDecodes = 2;
    internal static readonly double CameraSpan = 2 * CameraDistance * Math.Tan(FieldOfView * Math.PI / 360);
    private static readonly double SideCosine = Math.Cos(SideAngle);
    private static readonly double SideSine = Math.Sin(SideAngle);
    internal static readonly MeshGeometry3D CardMesh = CreateQuad(new(-0.5, 0.5, 0),
        new(-0.5, -0.5 - ReflectionGap - ReflectionHeight, 0), new(0.5, -0.5 - ReflectionGap - ReflectionHeight, 0), new(0.5, 0.5, 0));
    private static readonly Material PlaceholderMaterial = CreatePlaceholderMaterial();

    private readonly CoverFlowScroll _scroll = new();
    private readonly CoverFlowCadence _cadence = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Model3DGroup _scene = new();
    private readonly Viewport3D _viewport;
    private readonly BitmapCache _backdropCache = new();
    private readonly LakeRipples _lakeRipples = new();
    private readonly Dictionary<int, Card> _visible = [];
    private readonly List<Card> _drawOrder = [];
    private readonly List<GeometryModel3D> _onScreen = [];
    private readonly Stack<Card> _reusable = [];
    private readonly Dictionary<CoverKey, TextureEntry> _textures = [];
    private readonly HashSet<CoverKey> _decoding = [];
    private IReadOnlyList<GameEntry> _games = [];
    private Artwork? _artwork;
    private int _center = -1;
    private int _first;
    private int _last;
    private long _textureUse;
    private double _lastUpdate;
    private bool _rendering;
    private TimeSpan? _lastFrame;
    private bool _focusedHidden;
    private double _detailSpace;
    private int _coverSize = DisplayPreferences.DefaultCoverSize;
    private double _lastRipple;
    private double _lastRipplePosition;
    private OrderMotion? _orderMotion;
    private RemovalFade? _removalFade;
    private readonly Queue<OrderChange> _orderChanges = new();
    private int? _selectionAfterOrder;

    public CoverFlow()
    {
        Children.Add(_lakeRipples);
        _viewport = CreateViewport(_scene);
        Children.Add(_viewport);
        SizeChanged += (_, _) => Draw();
        Unloaded += (_, _) => StopRendering();
    }

    internal static Viewport3D CreateViewport(Model3D content)
    {
        var viewport = new Viewport3D
        {
            IsHitTestVisible = false,
            ClipToBounds = false,
            Camera = new PerspectiveCamera(new Point3D(0, 0, CameraDistance), new Vector3D(0, 0, -1),
                new Vector3D(0, 1, 0), FieldOfView)
        };
        var world = new Model3DGroup();
        world.Children.Add(new AmbientLight(Colors.White));
        world.Children.Add(content);
        viewport.Children.Add(new ModelVisual3D { Content = world });
        return viewport;
    }

    internal static Point ProjectPoint(Point3D point, Size viewport)
    {
        double scale = viewport.Width / CameraSpan * CameraDistance / (CameraDistance - point.Z);
        return new Point(viewport.Width / 2 + point.X * scale, viewport.Height / 2 - point.Y * scale);
    }

    internal event Action<int>? SelectionChanged;
    internal event Action? MotionChanged;
    internal bool IsMoving => _rendering;
    internal int DisplayRefreshRate => _cadence.RefreshRate;
    internal bool IsReordering => _orderMotion is not null || _removalFade is not null || _orderChanges.Count != 0;
    internal double Position => _scroll.Position;
    internal Guid? FocusedGameId => _games.Count == 0 ? null : _games[_scroll.FocusedIndex].Id;
    private double CoverHeight => Math.Min(ActualHeight * 0.54, ActualWidth * 0.45) * _coverSize / 100;

    internal void SetLibrary(IReadOnlyList<GameEntry> games, Artwork artwork, int position)
    {
        _games = games;
        _artwork = artwork;
        _orderMotion = null;
        _removalFade = null;
        _orderChanges.Clear();
        _selectionAfterOrder = null;
        _center = -1;
        _scene.Children.Clear();
        foreach (Card card in _visible.Values)
            Recycle(card);
        _visible.Clear();
        _scroll.Reset(position, _games.Count);
        StopRendering();
        Draw();
        SelectionChanged?.Invoke(_scroll.FocusedIndex);
    }

    internal void Step(int step)
    {
        if (IsReordering)
            return;
        _scroll.Step(step);
        RequestRender();
    }

    internal void MoveTo(int index)
    {
        if (IsReordering)
        {
            _selectionAfterOrder = index;
            return;
        }
        _scroll.MoveTo(index);
        RequestRender();
    }

    internal void RefreshCount()
    {
        _scroll.SetCount(_games.Count);
        Draw();
    }

    internal void Reorder(IReadOnlyList<GameEntry> games, int from, int destination) =>
        QueueOrder(new OrderChange(games, from, destination));

    internal void Remove(IReadOnlyList<GameEntry> games, int from, int destination) =>
        QueueOrder(new OrderChange(games, from, destination, Removing: true));

    private void QueueOrder(OrderChange change)
    {
        bool processing = IsReordering;
        _orderChanges.Enqueue(change);
        _selectionAfterOrder = null;
        if (!processing)
            PrepareOrder();
    }

    private void PrepareOrder()
    {
        if (!_orderChanges.TryPeek(out OrderChange? next))
            return;
        // Keep rendering the old order until the dragged cover is exactly centered.
        if (Position != next.From)
        {
            _scroll.MoveTo(next.From);
            RequestRender();
            return;
        }

        _orderChanges.Dequeue();
        double now = _clock.Elapsed.TotalSeconds;
        if (next.Removing)
        {
            _removalFade = new RemovalFade(next, now);
            RequestRender();
        }
        else
            StartOrderMotion(next, now);
    }

    private void StartOrderMotion(OrderChange next, double now)
    {
        _games = next.Games;
        _orderMotion = _games.Count == 0 ? null : new OrderMotion(next.From, next.To, now,
            next.Removing ? 0.41 : Math.Min(1.35, 0.55 + Math.Abs(next.To - next.From) * 0.065), next.Removing);
        _scroll.Reset(next.To, _games.Count);
        _scene.Children.Clear();
        foreach (Card card in _visible.Values)
            Recycle(card);
        _visible.Clear();
        _center = -1;
        RequestRender();
        SelectionChanged?.Invoke(next.To);
        Draw();
        if (_orderMotion is null)
            ContinueAfterOrder();
    }

    private void FinishOrder()
    {
        if (_orderMotion is null)
            return;
        _orderMotion = null;
        _center = -1;
        Draw();
        ContinueAfterOrder();
    }

    private void ContinueAfterOrder()
    {
        if (_orderChanges.Count != 0)
            PrepareOrder();
        else if (_selectionAfterOrder is int index)
        {
            _selectionAfterOrder = null;
            _scroll.MoveTo(index);
        }
    }

    internal void SetBackdropSampling(bool sampling, double scale = 1)
    {
        if (sampling)
            _backdropCache.RenderAtScale = scale;
        _viewport.CacheMode = sampling ? _backdropCache : null;
    }

    internal void RefreshCover(GameEntry game)
    {
        CoverKey key = CoverKey.For(game);
        foreach (var (index, card) in _visible)
        {
            if (card.Key.Id != game.Id || card.Key == key || CoverKey.For(_games[index]) != key)
                continue;
            card.Key = key;
            if (_textures.TryGetValue(key, out TextureEntry? texture))
                card.Model.Material = texture.Material;
            QueueTextures();
            return;
        }
    }

    internal void Wheel(double notches)
    {
        if (IsReordering)
            return;
        _scroll.Wheel(notches, _clock.Elapsed.TotalSeconds);
        RequestRender();
    }

    internal void SettleSelection()
    {
        if (IsReordering)
            return;
        double previous = Position;
        int index = _scroll.SettleSelection();
        StopRendering();
        if (previous != Position)
            Draw();
        SelectionChanged?.Invoke(index);
    }

    internal Rect FocusedBounds()
    {
        double height = CoverHeight;
        double width = height * 2 / 3;
        double centerY = Math.Min(ActualHeight * 0.435, ActualHeight * 0.99 - height * (0.5 + ReflectionGap + ReflectionHeight));
        return new Rect((ActualWidth - width) / 2, centerY - height / 2, width, height);
    }

    internal void SetCoverSize(int percent)
    {
        int size = DisplayPreferences.ClampCoverSize(percent);
        if (_coverSize == size)
            return;
        _coverSize = size;
        Draw();
    }

    internal void SetRippleMotion(int percent) => _lakeRipples.SetMotion(percent);

    internal void SetDisplayRefreshRate(int refreshRate) => _cadence.SetRefreshRate(refreshRate);

    internal Material FocusedMaterial => _visible.TryGetValue(_center, out Card? card) ? card.Model.Material : PlaceholderMaterial;

    internal void SetFocusedHidden(bool hidden)
    {
        if (_focusedHidden == hidden)
            return;
        _focusedHidden = hidden;
        Draw();
    }

    internal void SetDetailSpace(double distance)
    {
        if (_detailSpace == distance)
            return;
        _detailSpace = distance;
        Draw();
    }

    private void RequestRender()
    {
        if ((!_scroll.IsMoving && _orderMotion is null && _removalFade is null) || _rendering)
            return;
        _rendering = true;
        _lastUpdate = _clock.Elapsed.TotalSeconds;
        _lastFrame = null;
        _cadence.Reset();
        _lastRipple = double.NegativeInfinity;
        _lastRipplePosition = double.NaN;
        CompositionTarget.Rendering += OnRendering;
        MotionChanged?.Invoke();
    }

    private void StopRendering()
    {
        if (!_rendering)
            return;
        CompositionTarget.Rendering -= OnRendering;
        _rendering = false;
        MotionChanged?.Invoke();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame || _lastFrame == frame.RenderingTime)
            return;
        _lastFrame = frame.RenderingTime;
        double now = _clock.Elapsed.TotalSeconds;
        if (!_cadence.TakeFrame(now))
            return;
        if (_removalFade is RemovalFade fade)
        {
            _lastUpdate = now;
            double t = Math.Clamp((now - fade.Start) / 0.24, 0, 1);
            if (t == 1)
            {
                _removalFade = null;
                StartOrderMotion(fade.Change, now);
                if (!IsReordering && !_scroll.IsMoving)
                    StopRendering();
            }
            else
                FadeRemovedCover(fade.Change.From, 1 - t * t * (3 - 2 * t));
            return;
        }
        if (_orderMotion is OrderMotion order)
        {
            _lastUpdate = now;
            if (now - order.Start >= order.Duration)
            {
                FinishOrder();
                if (!IsReordering && !_scroll.IsMoving)
                    StopRendering();
            }
            else
                Draw();
            return;
        }
        double previous = Position;
        int previousFocus = _scroll.FocusedIndex;
        _scroll.Advance(now - _lastUpdate, now);
        _lastUpdate = now;
        if (Position != previous)
        {
            Draw();
            AddRipples(now, previous);
        }
        if (_scroll.FocusedIndex != previousFocus)
            SelectionChanged?.Invoke(_scroll.FocusedIndex);
        if (!_scroll.IsMoving)
        {
            if (_orderChanges.Count != 0)
                PrepareOrder();
            else
                StopRendering();
        }
    }

    private void FadeRemovedCover(int index, double opacity)
    {
        if (!_visible.TryGetValue(index, out Card? card) || card.Model.Material is not DiffuseMaterial material)
            return;
        if (material.IsFrozen)
        {
            material = material.CloneCurrentValue();
            card.Model.Material = material;
        }
        material.Brush.Opacity = opacity;
    }

    private void AddRipples(double now, double previous)
    {
        double position = Position;
        if (now - _lastRipple < 0.085 || Math.Abs(position - _lastRipplePosition) < 0.17 || ActualWidth <= 0)
            return;
        _lastRipple = now;
        _lastRipplePosition = position;
        int focused = _scroll.FocusedIndex;
        int entering = Math.Clamp(focused + Math.Sign(position - previous), 0, _games.Count - 1);
        double coverWidth = CoverHeight * 2 / 3;
        Emit(focused, 0.23);
        if (entering != focused)
            Emit(entering, 0.14);

        void Emit(int index, double strength)
        {
            if (!_visible.TryGetValue(index, out Card? card))
                return;
            Point3D foot = card.Transform.Matrix.Transform(new Point3D(0, -0.5, 0));
            Point point = ProjectPoint(foot, RenderSize);
            _lakeRipples.Emit(point, coverWidth, strength);
        }
    }

    private void Draw()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _games.Count == 0)
            return;

        double pixelsPerUnit = ActualWidth / CameraSpan;
        Rect front = FocusedBounds();
        double coverHeight = front.Height;
        double height = coverHeight / pixelsPerUnit;
        double width = front.Width / pixelsPerUnit;
        double y = (ActualHeight / 2 - front.Top - coverHeight / 2) / pixelsPerUnit;
        double halfScreenInCovers = ActualWidth / (coverHeight * 4 / 3);
        int radius = Math.Clamp(2 + (int)Math.Ceiling((halfScreenInCovers - 0.48) / StackSpacing), 4, 40);
        double position = Position;
        double orderProgress = 1;
        if (_orderMotion is OrderMotion order)
        {
            double t = Math.Clamp((_clock.Elapsed.TotalSeconds - order.Start) / order.Duration, 0, 1);
            orderProgress = t * t * (3 - 2 * t);
            position = order.From + (order.To - order.From) * orderProgress;
        }
        int center = Math.Clamp((int)Math.Floor(position + 0.5), 0, _games.Count - 1);
        int first = Math.Max(0, center - radius);
        int last = Math.Min(_games.Count - 1, center + radius);
        if (center != _center || first != _first || last != _last)
            UpdateScene(center, first, last);

        double extra = _detailSpace / pixelsPerUnit;
        double viewEdge = CameraSpan / 2 + 2 / pixelsPerUnit;
        foreach (var (index, card) in _visible)
        {
            double offset = index - position;
            bool pinned = _orderMotion is { Removing: false } motion && index == motion.To;
            if (_orderMotion is OrderMotion turning)
            {
                int oldIndex = turning.PreviousIndex(index);
                offset = pinned ? 0
                    : oldIndex + (index - oldIndex) * orderProgress - position;
            }
            Matrix3D pose = CardPose(offset, width, height, y);
            if (_orderMotion is { Removing: false } && !pinned)
                pose.OffsetZ -= width * 0.95 * Math.Pow(Math.Max(0, 1 - Math.Abs(offset)), 2) * Math.Min(1, (1 - orderProgress) * 12);
            if (extra != 0 && offset != 0)
            {
                double insideZ = pose.OffsetZ - Math.Abs(pose.M13) / 2;
                pose.OffsetX += Math.Sign(offset) * extra * (CameraDistance - insideZ) / CameraDistance;
            }
            card.OnScreen = IsWithinViewport(pose, viewEdge);
            if (card.OnScreen && card.Transform.Matrix != pose)
                card.Transform.Matrix = pose;
        }
        UpdateDrawOrder();
    }

    private static bool IsWithinViewport(Matrix3D pose, double viewEdge)
    {
        // Test the projected endpoints in camera space, including a small edge margin.
        double leftX = pose.OffsetX - pose.M11 * 0.5;
        double rightX = pose.OffsetX + pose.M11 * 0.5;
        double leftEdge = viewEdge * (CameraDistance - pose.OffsetZ + pose.M13 * 0.5) / CameraDistance;
        double rightEdge = viewEdge * (CameraDistance - pose.OffsetZ - pose.M13 * 0.5) / CameraDistance;
        return !(leftX > leftEdge && rightX > rightEdge) && !(leftX < -leftEdge && rightX < -rightEdge);
    }

    private static Matrix3D CardPose(double offset, double width, double height, double y)
    {
        int direction = Math.Sign(offset);
        double distance = Math.Abs(offset);
        double turn = Math.Min(1, distance);
        double tail = Math.Max(0, distance - 1);
        double angle = SideAngle * (turn + turn * turn * turn * (1 - turn));
        double cosine = turn == 1 ? SideCosine : Math.Cos(angle);
        double sine = turn == 1 ? SideSine : Math.Sin(angle);
        double depth = width * sine * PerspectiveDepth;
        double z = -width * (0.46 * turn + 0.12 * tail);

        // Place the receding edges in screen space so the center pair opens a narrow seam.
        // At rest the side cover tucks slightly behind the front cover.
        double insideEdge = width * (turn - 0.5 - 0.02 * turn + 0.10 * turn * (1 - turn) + StackSpacing * tail);
        double insideZ = z - depth / 2;
        double x = direction * (insideEdge * (CameraDistance - insideZ) / CameraDistance + width * cosine / 2);
        return new Matrix3D(width * cosine, 0, direction * depth, 0, 0, height, 0, 0,
            -direction * sine, 0, cosine, 0, x, y, z, 1);
    }

    private void UpdateScene(int center, int first, int last)
    {
        int pinned = _orderMotion is { Removing: false } motion ? motion.To : -1;
        foreach (int index in _visible.Keys.Where(index => (index < first || index > last) && index != pinned).ToArray())
        {
            if (_visible.Remove(index, out Card? card))
                Recycle(card);
        }

        _center = center;
        _first = first;
        _last = last;
        _drawOrder.Clear();
        for (int index = first; index < center; index++)
            _drawOrder.Add(CardAt(index));
        for (int index = last; index > center; index--)
            _drawOrder.Add(CardAt(index));
        _drawOrder.Add(CardAt(center));
        if (pinned >= 0 && (pinned < first || pinned > last))
            _drawOrder.Add(CardAt(pinned));
        QueueTextures();
    }

    private void UpdateDrawOrder()
    {
        Card? hidden = _focusedHidden ? _visible[_center] : null;
        _onScreen.Clear();
        foreach (Card card in _drawOrder)
        {
            if (card.OnScreen && card != hidden)
                _onScreen.Add(card.Model);
        }

        // Keep existing 3D resources in the scene when only neighboring draw order changes.
        Model3DCollection children = _scene.Children;
        for (int index = 0; index < _onScreen.Count; index++)
        {
            GeometryModel3D model = _onScreen[index];
            if (index < children.Count && children[index] == model)
                continue;
            int previous = children.IndexOf(model);
            if (previous >= 0)
                children.RemoveAt(previous);
            children.Insert(index, model);
        }
        while (children.Count > _onScreen.Count)
            children.RemoveAt(children.Count - 1);
    }

    private Card CardAt(int index)
    {
        if (!_visible.TryGetValue(index, out Card? card))
        {
            card = _reusable.TryPop(out Card? existing) ? existing : new Card();
            card.Key = CoverKey.For(_games[index]);
            card.Model.Material = _textures.TryGetValue(card.Key, out TextureEntry? texture) ? texture.Material : PlaceholderMaterial;
            _visible.Add(index, card);
        }
        if (_textures.TryGetValue(card.Key, out TextureEntry? entry))
            entry.Used = ++_textureUse;
        return card;
    }

    private void Recycle(Card card)
    {
        card.Model.Material = PlaceholderMaterial;
        _reusable.Push(card);
    }

    private void QueueTextures()
    {
        if (_artwork is not Artwork artwork || Dispatcher.HasShutdownStarted || _decoding.Count >= ConcurrentDecodes)
            return;

        if (_orderMotion is OrderMotion order)
            TryLoad(order.To, artwork);
        int radius = Math.Max(_center - _first, _last - _center);
        for (int offset = 0; offset <= radius && _decoding.Count < ConcurrentDecodes; offset++)
        {
            TryLoad(_center + offset, artwork);
            if (offset != 0 && _decoding.Count < ConcurrentDecodes)
                TryLoad(_center - offset, artwork);
        }
    }

    private void TryLoad(int index, Artwork artwork)
    {
        if (!_visible.TryGetValue(index, out Card? card) || _textures.ContainsKey(card.Key) || !_decoding.Add(card.Key))
            return;
        _ = LoadTexture(_games[index], card.Key, artwork);
    }

    private async Task LoadTexture(GameEntry game, CoverKey key, Artwork artwork)
    {
        Material material = PlaceholderMaterial;
        try
        {
            material = await Task.Run(() => MaterialFor(artwork.CoverTexture(game))).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
            or NotSupportedException or FileFormatException or COMException)
        {
            Debug.WriteLine(error);
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _decoding.Remove(key);
                _textures[key] = new TextureEntry(material, ++_textureUse);
                foreach (Card card in _visible.Values)
                {
                    if (card.Key == key)
                        card.Model.Material = material;
                }
                TrimTextures();
                QueueTextures();
            });
        }
    }

    private void TrimTextures()
    {
        int extra = _textures.Count - Math.Max(34, _visible.Count + 10);
        if (extra <= 0)
            return;

        var active = _visible.Values.Select(card => card.Key).ToHashSet();
        foreach (CoverKey key in _textures.Where(pair => !active.Contains(pair.Key)).OrderBy(pair => pair.Value.Used)
            .Take(extra).Select(pair => pair.Key).ToArray())
            _textures.Remove(key);
    }

    internal static MeshGeometry3D CreateQuad(Point3D topLeft, Point3D bottomLeft, Point3D bottomRight, Point3D topRight)
    {
        var mesh = new MeshGeometry3D
        {
            Positions = new Point3DCollection([topLeft, bottomLeft, bottomRight, topRight]),
            TextureCoordinates = new PointCollection([new(0, 0), new(0, 1), new(1, 1), new(1, 0)]),
            TriangleIndices = new Int32Collection([0, 1, 2, 0, 2, 3])
        };
        mesh.Freeze();
        return mesh;
    }

    private static Material CreatePlaceholderMaterial()
    {
        const int width = 12;
        const int height = 18;
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int shade = 12 - i / (width * 4) / 2;
            pixels[i] = (byte)(24 + shade);
            pixels[i + 1] = (byte)(17 + shade);
            pixels[i + 2] = (byte)(18 + shade);
            pixels[i + 3] = 255;
        }
        var cover = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        return MaterialFor(Artwork.WithReflection(cover));
    }

    internal static Material MaterialFor(ImageSource image)
    {
        var material = new DiffuseMaterial(new ImageBrush(image) { Stretch = Stretch.Fill });
        material.Freeze();
        return material;
    }

    private sealed record OrderChange(IReadOnlyList<GameEntry> Games, int From, int To, bool Removing = false);
    private sealed record RemovalFade(OrderChange Change, double Start);

    private sealed record OrderMotion(int From, int To, double Start, double Duration, bool Removing)
    {
        public int PreviousIndex(int index)
        {
            if (Removing)
                return index >= From ? index + 1 : index;
            if (index == To)
                return From;
            if (To > From && index >= From && index < To)
                return index + 1;
            if (To < From && index > To && index <= From)
                return index - 1;
            return index;
        }
    }

    private readonly record struct CoverKey(Guid Id, string? Path, string Title)
    {
        public static CoverKey For(GameEntry game) => new(game.Id, game.Cover, game.Title);
    }

    private sealed class TextureEntry(Material material, long used)
    {
        public readonly Material Material = material;
        public long Used = used;
    }

    private sealed class Card
    {
        public CoverKey Key;
        public bool OnScreen;
        public readonly MatrixTransform3D Transform = new();
        public readonly GeometryModel3D Model;

        public Card() => Model = new GeometryModel3D(CardMesh, PlaceholderMaterial) { Transform = Transform };
    }
}
