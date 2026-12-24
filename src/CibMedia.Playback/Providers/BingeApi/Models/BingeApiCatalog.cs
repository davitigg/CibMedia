namespace CibMedia.Playback.Providers.BingeApi.Models;

internal sealed record BingeApiCatalog(string Ticket, string? ApiKey, IReadOnlyList<BingeApiServer> Servers);
