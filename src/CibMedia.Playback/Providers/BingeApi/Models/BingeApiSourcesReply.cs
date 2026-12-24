namespace CibMedia.Playback.Providers.BingeApi.Models;

internal sealed record BingeApiSourcesReply(bool? Ok, IReadOnlyList<BingeApiServer>? Servers);
