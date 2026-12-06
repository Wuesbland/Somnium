using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Somnium;

internal sealed record GameEntry
{
    internal const int DefaultPosterDelaySeconds = 10;
    internal const int MaximumPosterDelaySeconds = 120;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public string Executable { get; init; } = "";
    public string? Cover { get; init; }
    public string? Poster { get; init; }
    public PosterFraming PosterFraming { get; init; } = PosterFraming.Centered;
    public string? PosterVideo { get; init; }
    public PosterFraming VideoFraming { get; init; } = PosterFraming.Centered;
    public int PosterDelaySeconds { get; init; } = DefaultPosterDelaySeconds;
    public string Description { get; init; } = "";
    [JsonPropertyName("Publisher")]
    public string Developer { get; init; } = "";
    public DateOnly? ReleaseDate { get; init; }
    // Preserve values from older libraries when editing other game fields.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double PlaySeconds { get; init; }
}

internal sealed record DisplayPreferences
{
    public const int DefaultCoverSize = 100;
    public const int MinimumCoverSize = 70;
    public const int MaximumCoverSize = 120;
    public const int DefaultBlurStrength = 50;
    public const int DefaultBlurBrightness = 74;
    public const int DefaultDetailBlurStrength = 65;
    public const int DefaultDetailBlurBrightness = 42;
    public const int DefaultBorderBrightness = 100;
    public const int DefaultCornerScale = 100;
    public const int MaximumCornerScale = 200;
    public const int DefaultFontScale = 100;
    public const int MinimumFontScale = 80;
    public const int MaximumFontScale = 150;
    public const int MaximumWaterMotion = 200;

    public int CoverSizePercent { get; init; } = DefaultCoverSize;
    public int BlurStrengthPercent { get; init; } = DefaultBlurStrength;
    public int BlurBrightnessPercent { get; init; } = DefaultBlurBrightness;
    public int DetailBlurStrengthPercent { get; init; } = DefaultDetailBlurStrength;
    public int DetailBlurBrightnessPercent { get; init; } = DefaultDetailBlurBrightness;
    public int BorderBrightnessPercent { get; init; } = DefaultBorderBrightness;
    public int CornerScalePercent { get; init; } = DefaultCornerScale;
    public int FontScalePercent { get; init; } = DefaultFontScale;
    public int WaterLightPercent { get; init; } = 100;
    public int AmbientRipplesPercent { get; init; } = 100;
    public int CoverFlowRipplesPercent { get; init; } = 100;

    public static int ClampCoverSize(int percent) => Math.Clamp(percent, MinimumCoverSize, MaximumCoverSize);

    public DisplayPreferences Normalized() => this with
    {
        CoverSizePercent = ClampCoverSize(CoverSizePercent),
        BlurStrengthPercent = Math.Clamp(BlurStrengthPercent, 0, 100),
        BlurBrightnessPercent = Math.Clamp(BlurBrightnessPercent, 0, 100),
        DetailBlurStrengthPercent = Math.Clamp(DetailBlurStrengthPercent, 0, 100),
        DetailBlurBrightnessPercent = Math.Clamp(DetailBlurBrightnessPercent, 0, 100),
        BorderBrightnessPercent = Math.Clamp(BorderBrightnessPercent, 0, 100),
        CornerScalePercent = Math.Clamp(CornerScalePercent, 0, MaximumCornerScale),
        FontScalePercent = Math.Clamp(FontScalePercent, MinimumFontScale, MaximumFontScale),
        WaterLightPercent = Math.Clamp(WaterLightPercent, 0, MaximumWaterMotion),
        AmbientRipplesPercent = Math.Clamp(AmbientRipplesPercent, 0, MaximumWaterMotion),
        CoverFlowRipplesPercent = Math.Clamp(CoverFlowRipplesPercent, 0, MaximumWaterMotion)
    };
}

internal sealed class GameLibrary(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private string LibraryPath => Path.Combine(directory, "library.json");
    private string DisplayPath => Path.Combine(directory, "display.json");
    private string SelectionPath => Path.Combine(directory, "selection.json");

    public static GameLibrary OpenDefault() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Somnium"));

    public List<GameEntry> Load()
    {
        if (!File.Exists(LibraryPath))
            return [];

        using var input = File.OpenRead(LibraryPath);
        return JsonSerializer.Deserialize<List<GameEntry>>(input)
            ?? throw new InvalidDataException("游戏库文件内容无效。");
    }

    public void Save(IReadOnlyList<GameEntry> games) => SaveJson(LibraryPath, games);

    public Guid? LoadSelection()
    {
        try
        {
            return File.Exists(SelectionPath) ? JsonSerializer.Deserialize<Guid?>(File.ReadAllText(SelectionPath)) : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveSelection(Guid game) => SaveJson(SelectionPath, game);

    public DisplayPreferences LoadDisplayPreferences()
    {
        try
        {
            if (File.Exists(DisplayPath))
            {
                using var input = File.OpenRead(DisplayPath);
                var preferences = JsonSerializer.Deserialize<DisplayPreferences>(input);
                if (preferences is not null)
                    return preferences.Normalized();
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return new DisplayPreferences();
    }

    public void SaveDisplayPreferences(DisplayPreferences preferences) => SaveJson(DisplayPath, preferences.Normalized());

    private void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(path)}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, value, JsonOptions);
                output.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public string? ResolveArt(string? relativePath) => relativePath is null ? null : Path.Combine(directory, relativePath);

    public string ImportArt(string source)
    {
        string relative = Path.Combine("artwork", $"{Guid.NewGuid():N}{Path.GetExtension(source).ToLowerInvariant()}");
        string destination = ResolveArt(relative)!;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination);
        return relative;
    }

    public void DeleteArt(string? relativePath)
    {
        if (relativePath is null)
            return;

        string name = Path.GetFileName(relativePath);
        if (!string.Equals(relativePath, Path.Combine("artwork", name), StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
            return;

        try
        {
            File.Delete(ResolveArt(relativePath)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
