using System.Text.RegularExpressions;
using CibMedia.Playback.Models;

namespace CibMedia.Playback.Providers.VideoDb;

internal static partial class VideoDbPlaylistParser
{
    private const string HlsMarker = ".m3u8";

    private static readonly Dictionary<string, string> AudioLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ქართული"] = PlaybackLanguages.Georgian,
        ["English"] = PlaybackLanguages.English,
        ["Русский"] = PlaybackLanguages.Russian
    };

    private static readonly Dictionary<string, string> SubtitleLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = PlaybackLanguages.English,
        ["rus"] = PlaybackLanguages.Russian
    };

    // The shape is decided per entry by the catalogue and cannot be forced, so the value itself is
    // the only reliable signal for which branch to take.
    public static IReadOnlyList<PlaybackStream> ParseStreams(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return [];

        if (!file.Contains(HlsMarker, StringComparison.OrdinalIgnoreCase))
            return ParseProgressiveStreams(file);

        // A gated master is replaced by a session sentinel the head opens at play time; any other
        // master plays as its own url. Nothing to name it by; PlaybackSource fills the label in.
        return VideoDbSessionUri.TryReadCode(file) is { } code
            ? [new HlsStream(VideoDbSessionUri.Mint(code, VideoDbSessionUri.StartQuality), string.Empty)]
            : [new HlsStream(file, string.Empty)];
    }

    public static IReadOnlyList<PlaybackSubtitle> ParseSubtitles(string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(subtitle)) return [];

        var parsed = new List<PlaybackSubtitle>();

        foreach (var track in subtitle.Split(','))
        {
            var match = TaggedRegex().Match(track);
            if (!match.Success) continue;

            var language = SubtitleLanguages.GetValueOrDefault(match.Groups["tag"].Value.Trim());
            var url = match.Groups["value"].Value.Trim();
            if (language is null || url.Length is 0) continue;

            parsed.Add(new PlaybackSubtitle(PlaybackLanguages.Name(language)!, language, url));
        }

        return parsed;
    }

    private static List<PlaybackStream> ParseProgressiveStreams(string file)
    {
        var parsed = new List<(string? Quality, string Language, string Url)>();

        foreach (var bucket in file.Split(','))
        {
            var match = TaggedRegex().Match(bucket);
            if (!match.Success) continue;

            var tag = match.Groups["tag"].Value.Trim();
            var quality = tag.Length is 0 ? null : tag;

            foreach (Match pair in PairRegex().Matches(match.Groups["value"].Value))
            {
                var language = MapAudioLanguage(pair.Groups["language"].Value);
                if (language is null) continue;

                parsed.Add((quality, language, pair.Groups["url"].Value));
            }
        }

        return parsed
            .OrderBy(stream => PlaybackLanguages.Rank(stream.Language))
            .ThenBy(stream => QualityRank(stream.Quality))
            // The quality buckets routinely hold the same file twice; keeping both would offer a
            // choice that changes nothing.
            .DistinctBy(stream => stream.Url)
            .Select(PlaybackStream (stream) => new ProgressiveStream(
                stream.Url,
                $"{PlaybackLanguages.Name(stream.Language)} {stream.Quality}".Trim(),
                stream.Quality,
                stream.Language))
            .ToList();
    }

    private static string? MapAudioLanguage(string label)
    {
        return AudioLanguages.GetValueOrDefault(label.Trim());
    }

    private static int QualityRank(string? quality)
    {
        return quality?.ToUpperInvariant() switch
        {
            "HD" => 0,
            "SD" => 2,
            _ => 1
        };
    }

    [GeneratedRegex(@"^\[(?<tag>[^\]]+)\](?<value>.*)$")]
    private static partial Regex TaggedRegex();

    [GeneratedRegex(@"\{(?<language>[^}]*)\}(?<url>[^;]+)")]
    private static partial Regex PairRegex();
}