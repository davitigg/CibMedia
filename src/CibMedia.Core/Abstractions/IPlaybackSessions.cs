using CibMedia.Core.Playback;

namespace CibMedia.Core.Abstractions;

// Playing a stream that is granted only for a short window: open it when play starts, renew it
// before it lapses. The port names the need, not any provider — Owns says whether a url is one it
// grants, so the head never learns which provider or scheme is behind it.
public interface IPlaybackSessions
{
    bool Owns(string url);

    Task<PlaybackSession> OpenAsync(string url, CancellationToken ct);

    Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct);
}
