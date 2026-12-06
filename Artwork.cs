using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Somnium;

internal sealed class Artwork(GameLibrary library)
{
    private readonly Dictionary<Guid, (string? Path, string Title, ImageSource Image)> _covers = [];
    private readonly Dictionary<Guid, (string? Path, string Title, ImageSource Image)> _posters = [];

    public ImageSource Cover(GameEntry game)
    {
        if (_covers.Count >= 40 && !_covers.ContainsKey(game.Id))
            _covers.Clear();
        return ImageFor(game, true, _covers);
    }

    public ImageSource Poster(GameEntry game)
    {
        if (!_posters.ContainsKey(game.Id))
            _posters.Clear();
        return ImageFor(game, false, _posters);
    }

    internal (ImageSource Cover, ImageSource Poster) LoadPreview(GameEntry game, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ImageSource cover = CreateImage(game, game.Cover, true, 360);
        cancellation.ThrowIfCancellationRequested();
        ImageSource poster = CreateImage(game, game.Poster ?? game.Cover, false, 960);
        return (cover, poster);
    }

    public void Invalidate(Guid id)
    {
        _covers.Remove(id);
        _posters.Remove(id);
    }

    private ImageSource ImageFor(GameEntry game, bool cover,
        Dictionary<Guid, (string? Path, string Title, ImageSource Image)> cache)
    {
        string? path = cover ? game.Cover : game.Poster ?? game.Cover;
        if (cache.TryGetValue(game.Id, out var entry) && entry.Path == path && entry.Title == game.Title)
            return entry.Image;

        ImageSource image = CreateImage(game, path, cover, cover ? 900 : 2560);
        cache[game.Id] = (path, game.Title, image);
        return image;
    }

    private ImageSource CreateImage(GameEntry game, string? path, bool cover, int maximumDimension)
    {
        if (path is not null)
        {
            try
            {
                BitmapSource loaded = Load(library.ResolveArt(path)!, maximumDimension);
                return cover ? CropCover(loaded) : loaded;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException) { }
        }
        return Placeholder(game, cover);
    }

    internal BitmapSource CoverTexture(GameEntry game)
    {
        ImageSource image = CreateImage(game, game.Cover, true, 828);
        BitmapSource pixels;
        if (image is BitmapSource bitmap)
        {
            pixels = bitmap.Format == PixelFormats.Pbgra32 ? bitmap
                : new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0);
        }
        else
        {
            var visual = new DrawingVisual();
            using (DrawingContext drawing = visual.RenderOpen())
                drawing.DrawImage(image, new Rect(0, 0, 360, 540));
            var rendered = new RenderTargetBitmap(360, 540, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            pixels = rendered;
        }
        return WithReflection(pixels);
    }

    internal static BitmapSource WithReflection(BitmapSource cover)
    {
        int width = cover.PixelWidth;
        int height = cover.PixelHeight;
        int stride = width * 4;
        int gap = (int)Math.Round(height * CoverFlow.ReflectionGap);
        int reflection = Math.Max(1, (int)Math.Round(height * CoverFlow.ReflectionHeight));
        var texture = new byte[stride * (height + gap + reflection)];
        cover.CopyPixels(texture, stride, 0);
        for (int y = 0; y < reflection; y++)
        {
            double fade = 0.325 * (1 - (double)y / reflection);
            int source = (height - 1 - y) * stride;
            int destination = (height + gap + y) * stride;
            for (int i = 0; i < stride; i++)
                texture[destination + i] = (byte)(texture[source + i] * fade);
        }

        BitmapSource combined = BitmapSource.Create(width, height + gap + reflection, 96, 96,
            PixelFormats.Pbgra32, null, texture, stride);
        combined.Freeze();
        return combined;
    }

    public static BitmapSource Load(string path, int maximumDimension)
    {
        using var input = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        BitmapFrame frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = input;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > maximumDimension)
        {
            if (width >= height)
                bitmap.DecodePixelWidth = maximumDimension;
            else
                bitmap.DecodePixelHeight = maximumDimension;
        }
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource CropCover(BitmapSource image)
    {
        int width = Math.Max(1, Math.Min(image.PixelWidth, (int)(image.PixelHeight * 2.0 / 3)));
        int height = Math.Max(1, Math.Min(image.PixelHeight, (int)(image.PixelWidth * 1.5)));
        var cropped = new CroppedBitmap(image, new Int32Rect((image.PixelWidth - width) / 2,
            (image.PixelHeight - height) / 2, width, height));
        cropped.Freeze();
        return cropped;
    }

    private static DrawingImage Placeholder(GameEntry game, bool cover)
    {
        double width = cover ? 400 : 1200;
        const double height = 600;
        Color[] palette = [Color.FromRgb(126, 96, 166), Color.FromRgb(65, 130, 137),
            Color.FromRgb(166, 90, 114), Color.FromRgb(83, 108, 175), Color.FromRgb(154, 110, 78)];
        Color color = palette[game.Id.ToByteArray()[0] % palette.Length];
        var drawing = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, width, height)) };
        using (DrawingContext context = drawing.Open())
        {
            context.DrawRectangle(new LinearGradientBrush(color, Color.FromRgb(15, 18, 32), 130), null,
                new Rect(0, 0, width, height));
            Point center = new(width * 0.68, height * 0.39);
            for (int ring = 1; ring <= 9; ring++)
            {
                double radius = ring * 30;
                context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(30, 246, 237, 255)), 1.5),
                    center, radius, radius);
            }

            if (cover)
            {
                var title = new FormattedText(game.Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface(App.UiFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 38, Brushes.White, 1)
                {
                    MaxTextWidth = width - 84,
                    MaxTextHeight = 210,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                context.DrawLine(new Pen(Brushes.White, 2), new Point(42, 351), new Point(83, 351));
                context.DrawText(title, new Point(42, 374));
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

}
