using CibMedia.Core.Abstractions;
using CibMedia.Core.Playback;
using CibMedia.Playback.Providers.VideoDb;

namespace CibMedia.Core.Infrastructure.Playback;

// Adapts the VideoDb session service to the port the head depends on, exactly as LocalStreamProvider
// adapts the resolver. The grant's provider-side parts (asset, quality, prior id) ride back to a
// renewal in the opaque Handle, so the head carries one record and never names them.
public sealed class VideoDbSessionGateway(VideoDbSessionService sessions) : IPlaybackSessions
{
    public bool Owns(string url)
    {
        return VideoDbSessionService.Owns(url);
    }

    public async Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
    {
        return Map(await sessions.OpenAsync(url, ct).ConfigureAwait(false));
    }

    public async Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
    {
        var (code, quality, point, id) = Decode(previous.Handle);

        return Map(await sessions
            .RenewAsync(code: code, quality: quality, point: point, previousId: id, ct)
            .ConfigureAwait(false));
    }

    private static PlaybackSession Map(VideoDbSession session)
    {
        return new PlaybackSession(
            session.PlayUrl,
            session.Headers,
            session.Subtitles.ToSubtitles(),
            session.RenewIn,
            Encode(session.Video, session.Quality, session.Point, session.Id));
    }

    // '\n' delimits: the code is hex, the quality a bare word and the point hex, so only the id —
    // read as everything after the third delimiter — can carry one.
    private static string Encode(string code, string quality, string point, string id)
    {
        return $"{code}\n{quality}\n{point}\n{id}";
    }

    private static (string Code, string Quality, string Point, string Id) Decode(string handle)
    {
        // Limit 4 keeps any further '\n' inside the id, which is why the id is encoded last.
        var parts = handle.Split('\n', 4);

        return (parts[0], parts[1], parts[2], parts[3]);
    }
}
