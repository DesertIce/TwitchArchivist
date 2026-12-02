using System.Globalization;
using System.Text.RegularExpressions;

namespace TwitchArchivist.Services.Twitch;

/// <summary>
/// Picks the best quality Twitch actually serves from <c>TwitchDownloaderCLI info --format M3U8</c> output.
/// TwitchDownloaderCLI's default "best" quality also considers variants Twitch lists as unavailable
/// (for example 1440p HEVC sources restricted to logged-in viewers), which then fail with 403 Forbidden.
/// The M3U8 info output only lists playable variants as <c>#EXT-X-STREAM-INF</c> entries.
/// </summary>
public static partial class TwitchDownloaderQualitySelector
{
    private const string StreamInfoPrefix = "#EXT-X-STREAM-INF:";

    public static string? SelectBestAvailableQuality(string m3u8)
    {
        var variants = m3u8
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(StreamInfoPrefix, StringComparison.Ordinal))
            .Select(ParseVariant)
            .OfType<Variant>()
            .ToList();

        var landscapeVariants = variants.Where(x => x.Width >= x.Height).ToList();
        var candidates = landscapeVariants.Count > 0 ? landscapeVariants : variants;

        return candidates
            .OrderByDescending(x => (double)x.Width * x.Height * x.FrameRate)
            .ThenByDescending(x => x.Width * x.Height)
            .Select(x => x.Quality)
            .FirstOrDefault();
    }

    private static Variant? ParseVariant(string streamInfoLine)
    {
        var resolution = ResolutionRegex().Match(streamInfoLine);
        var quality = StableVariantIdRegex().Match(streamInfoLine) is { Success: true } stableVariantId
            ? stableVariantId
            : IvsNameRegex().Match(streamInfoLine);
        if (!resolution.Success || !quality.Success)
        {
            // Audio-only variants have no resolution and are never the best video quality.
            return null;
        }

        var frameRate = FrameRateRegex().Match(streamInfoLine) is { Success: true } frameRateMatch &&
            double.TryParse(frameRateMatch.Groups["value"].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedFrameRate)
                ? parsedFrameRate
                : 0;

        return new Variant(
            quality.Groups["value"].Value,
            int.Parse(resolution.Groups["width"].ValueSpan, CultureInfo.InvariantCulture),
            int.Parse(resolution.Groups["height"].ValueSpan, CultureInfo.InvariantCulture),
            frameRate);
    }

    // Attributes are matched individually because TwitchDownloaderCLI 1.56.6 omits the comma after FRAME-RATE.
    [GeneratedRegex(@"RESOLUTION=(?<width>\d+)x(?<height>\d+)")]
    private static partial Regex ResolutionRegex();

    [GeneratedRegex(@"FRAME-RATE=(?<value>\d+(?:\.\d+)?)")]
    private static partial Regex FrameRateRegex();

    [GeneratedRegex("STABLE-VARIANT-ID=\"(?<value>[^\"]+)\"")]
    private static partial Regex StableVariantIdRegex();

    [GeneratedRegex("IVS-NAME=\"(?<value>[^\"]+)\"")]
    private static partial Regex IvsNameRegex();

    private sealed record Variant(string Quality, int Width, int Height, double FrameRate);
}
