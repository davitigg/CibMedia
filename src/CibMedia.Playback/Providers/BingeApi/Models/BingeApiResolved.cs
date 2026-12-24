using CibMedia.Playback.Models;

namespace CibMedia.Playback.Providers.BingeApi.Models;

internal sealed record BingeApiResolved(
    int ServersOffered,
    IReadOnlyList<PlaybackStream> Streams,
    IReadOnlyList<PlaybackSubtitle> Subtitles);
