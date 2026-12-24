using System.Text.Json.Serialization;

namespace CibMedia.Playback.Providers.BingeApi.Models;

internal sealed record BingeApiServer
{
    public string? Label { get; init; }

    [JsonPropertyName("source_url")]
    public string? SourceUrl { get; init; }
}
