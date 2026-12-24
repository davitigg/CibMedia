using CibMedia.Playback.Models;

namespace CibMedia.Playback.Providers.VideoDb;

// A live, short-lived grant to play one asset; Id is the session the server rotates from when
// renewing. Only PlayUrl carries the grant (…/native/<id>/<grant token>, new on every renewal) and it
// is read once at prepare; Master is the bare url it was built on. The playlists, segments and Subtitles it leads to sit under …/native/<id>/
// and stay good while the session is renewed. Headers go with every request the player makes.
public sealed record VideoDbSession(
    string Video,
    string Id,
    string Quality,
    string Point,
    string Master,
    string PlayUrl,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<PlaybackSubtitle> Subtitles,
    TimeSpan RenewIn);
