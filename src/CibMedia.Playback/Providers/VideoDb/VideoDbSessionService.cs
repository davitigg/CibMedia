namespace CibMedia.Playback.Providers.VideoDb;

// The playback-side home of the session: it owns the one lifetime constant and turns a sentinel url
// (or a prior session's parts) into a live grant. Stateless about which grant is current — the head
// that plays it holds that and asks to renew in time.
public sealed class VideoDbSessionService
{
    // The resolver states its own lifetime: renew this far ahead of the server's expiry. The native
    // grant lasts ~15 min, so a session renews roughly every 14.5 min.
    private static readonly TimeSpan RenewLead = TimeSpan.FromSeconds(30);

    private readonly VideoDbSessionClient client;

    internal VideoDbSessionService(VideoDbSessionClient client)
    {
        this.client = client;
    }

    public static bool Owns(string url)
    {
        return VideoDbSessionUri.IsSession(url);
    }

    public Task<VideoDbSession> OpenAsync(string sessionUrl, CancellationToken cancellationToken)
    {
        var (code, quality) = VideoDbSessionUri.Parse(sessionUrl);

        return client.OpenAsync(code, quality, previousId: null, point: null, RenewLead, cancellationToken);
    }

    public Task<VideoDbSession> RenewAsync(
        string code,
        string quality,
        string point,
        string previousId,
        CancellationToken cancellationToken
    )
    {
        return client.OpenAsync(code, quality, previousId: previousId, point: point, RenewLead, cancellationToken);
    }
}
