namespace CibMedia.Playback.Providers.VideoDb;

// Embed mirrors to race. They front one backend, so any of them is a drop-in replacement when one
// starts failing. SessionHost serves the licence handshake (a third host, neither mirror) and
// EmbedOrigin is the origin that host's ticket check accepts.
internal sealed record VideoDbOptions(
    bool Enabled,
    IReadOnlyList<string> Hosts,
    string SessionHost,
    string EmbedOrigin);