using CibMedia.Core.Common;
using CibMedia.Core.Playback;
using CibMedia.Playback.Models;

namespace CibMedia.Core.Infrastructure.Playback;

// The only place that knows what a resolver answers with.
internal static class PlaybackMapping
{
    // A provider is a name above this line, never one of the resolver's own values.
    public static IReadOnlyList<string> ToNames(this IReadOnlyList<PlaybackProvider> providers)
    {
        return [.. providers.Select(provider => provider.ToString())];
    }

    // The one failure a details page is allowed to read as "unavailable".
    public static UpstreamException NoStream()
    {
        return new UpstreamException(AppErrorKind.NotFound, "No playable stream was found for this title.");
    }

    // Every provider that answered, in its order, each with every stream it offers, best first.
    // The first stream is what plays unless something chooses otherwise.
    public static PlayableStream ToPlayableStream(this ResolvedPlayback playback)
    {
        var providers = playback.Sources
            .Select(ProviderOf)
            .Where(provider => provider.Streams.Count > 0)
            .ToArray();

        if (providers.Length == 0) throw NoStream();

        return new PlayableStream(providers, playback.MediaType is PlaybackMediaType.Livestream);
    }

    // Shared so a session-granted subtitle list maps the same way a resolved one does.
    public static IReadOnlyList<Subtitle> ToSubtitles(this IReadOnlyList<PlaybackSubtitle> subtitles)
    {
        return
        [
            .. subtitles.Select(subtitle =>
                new Subtitle(subtitle.Label, subtitle.Url, MimeTypeFor(subtitle.Url), subtitle.Language))
        ];
    }

    private static ProviderStreams ProviderOf(PlaybackSource source)
    {
        var streams = source.Streams
            .Select(EntryOf)
            .OfType<StreamEntry>()
            .ToArray();

        return new ProviderStreams(
            source.Provider.ToString(),
            new Dictionary<string, string>(source.Headers),
            source.Subtitles.ToSubtitles(),
            streams);
    }

    // A kind this client has no player for is left out rather than guessed at.
    private static StreamEntry? EntryOf(PlaybackStream stream)
    {
        return stream switch
        {
            HlsStream hls => new StreamEntry(hls.Url, true, hls.Label, null),
            ProgressiveStream file => new StreamEntry(file.Url, false, file.Label, LanguageOf(file.Language)),
            _ => null
        };
    }

    private static string? LanguageOf(string? language)
    {
        return string.IsNullOrWhiteSpace(language) ? null : language.ToLowerInvariant();
    }

    // ExoPlayer needs the subtitle format up front; without a MIME type the track silently
    // fails to load rather than erroring. A signed url names no format in its path, so a trailing
    // hint such as ?format=.vtt is read the same way when the path says nothing.
    private static string? MimeTypeFor(string url)
    {
        var path = url.Contains('?') ? url[..url.IndexOf('?')] : url;

        return MimeTypeNamedBy(path) ?? MimeTypeNamedBy(url);
    }

    private static string? MimeTypeNamedBy(string name)
    {
        return name switch
        {
            _ when name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) => "text/vtt",
            _ when name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) => "application/x-subrip",
            _ when name.EndsWith(".ttml", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) => "application/ttml+xml",
            _ when name.EndsWith(".ssa", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) => "text/x-ssa",
            _ => null
        };
    }
}
