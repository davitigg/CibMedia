using CibMedia.Playback.Models;
using CibMedia.Playback.Providers.BingeApi.Models;

namespace CibMedia.Playback.Providers.BingeApi;

internal static class BingeApiMapping
{
    // Under the names the viewer picks from. A name is how a server is found again, so one that
    // repeats is offered once.
    public static IEnumerable<(BingeApiServer Server, string Label)> Label(IReadOnlyList<BingeApiServer> servers)
    {
        return servers
            .Select((server, index) => (Server: server, Label: LabelFor(server, index)))
            .DistinctBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase);
    }

    private static string LabelFor(BingeApiServer server, int index)
    {
        return string.IsNullOrWhiteSpace(server.Label) ? $"Server {index + 1}" : server.Label.Trim();
    }

    public static IReadOnlyList<PlaybackSubtitle> ParseSubtitles(IReadOnlyList<BingeApiSubtitle>? subtitles)
    {
        if (subtitles is null) return [];

        var parsed = new List<PlaybackSubtitle>();

        foreach (var subtitle in subtitles)
        {
            if (string.IsNullOrWhiteSpace(subtitle.Url)) continue;

            var language = LanguageOf(subtitle.Lang);
            if (language is null) continue;

            var label = string.IsNullOrWhiteSpace(subtitle.Label)
                ? PlaybackLanguages.Name(language)!
                : subtitle.Label.Trim();

            parsed.Add(new PlaybackSubtitle(label, language, subtitle.Url.Trim()));
        }

        return parsed;
    }

    private static string? LanguageOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var code = value.Trim();
        var separator = code.IndexOf('-');
        if (separator > 0) code = code[..separator];

        return PlaybackLanguages.IsSupported(code) ? code.ToLowerInvariant() : null;
    }
}
