namespace CibMedia.Core.Playback;

// A live grant to play one stream, kept alive by RenewAsync(this) before RenewIn elapses. A player
// prepared from it keeps playing across renewals: a renewed PlayUrl and Subtitles matter only to a
// player rebuilt from them. A grant that does not lapse has an infinite RenewIn. Handle is opaque to
// the head — the gateway reads it to rotate the grant.
public sealed record PlaybackSession(
    string PlayUrl,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<Subtitle> Subtitles,
    TimeSpan RenewIn,
    string Handle);
