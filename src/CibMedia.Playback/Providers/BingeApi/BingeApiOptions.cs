namespace CibMedia.Playback.Providers.BingeApi;

// Host is the embed origin, and its root is the Referer and Origin the segment hosts require.
internal sealed record BingeApiOptions(bool Enabled, string Host);
