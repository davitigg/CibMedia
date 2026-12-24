using CibMedia.Core.Abstractions;
using CibMedia.Core.Playback;
using CibMedia.Playback.Providers.BingeApi;

namespace CibMedia.Core.Infrastructure.Playback;

// A server the lookup only named, asked for its link when it is played. The link does not lapse on
// a schedule, so it is never renewed ahead of time; a renewal is the head recovering from one that
// stopped playing, and gets a new link.
public sealed class BingeApiSessionGateway(BingeApiLinkService links) : IPlaybackSessions
{
    public bool Owns(string url)
    {
        return BingeApiLinkService.Owns(url);
    }

    public async Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
    {
        return Map(url, await links.GetAsync(url, ct).ConfigureAwait(false));
    }

    public async Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
    {
        return Map(previous.Handle, await links.RefreshAsync(previous.Handle, ct).ConfigureAwait(false));
    }

    private static PlaybackSession Map(string url, BingeApiLink link)
    {
        return new PlaybackSession(
            link.PlayUrl,
            link.Headers,
            link.Subtitles.ToSubtitles(),
            Timeout.InfiniteTimeSpan,
            url);
    }
}
