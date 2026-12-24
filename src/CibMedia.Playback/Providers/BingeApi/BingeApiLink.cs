using CibMedia.Playback.Models;

namespace CibMedia.Playback.Providers.BingeApi;

// What one server answered with, and the headers its hosts want.
public sealed record BingeApiLink(
    string PlayUrl,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<PlaybackSubtitle> Subtitles);
