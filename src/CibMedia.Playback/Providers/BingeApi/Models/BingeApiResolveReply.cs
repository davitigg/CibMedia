namespace CibMedia.Playback.Providers.BingeApi.Models;

internal sealed record BingeApiResolveReply(
    bool? Ok,
    string? Url,
    string? Type,
    IReadOnlyList<BingeApiSubtitle>? Subtitles);
