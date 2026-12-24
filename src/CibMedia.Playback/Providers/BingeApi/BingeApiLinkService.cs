using System.Net;
using CibMedia.Playback.Extensions;
using CibMedia.Playback.Logging;
using CibMedia.Playback.Models;
using Microsoft.Extensions.Caching.Memory;

namespace CibMedia.Playback.Providers.BingeApi;

// Asks for the link of a server the lookup only named, once the viewer picks it or playback falls
// back to it. Every link asked for counts against the origin's limit, and most are never played.
public sealed class BingeApiLinkService
{
    // The ticket and the server list may both have to be read again, in front of a black screen.
    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(12);

    private readonly BingeApiClient client;
    private readonly BingeApiOptions options;
    private readonly IMemoryCache cache;
    private readonly ILogger<BingeApiLinkService> logger;

    internal BingeApiLinkService(
        BingeApiClient client,
        BingeApiOptions options,
        IMemoryCache cache,
        ILogger<BingeApiLinkService> logger
    )
    {
        this.client = client;
        this.options = options;
        this.cache = cache;
        this.logger = logger;
    }

    public static bool Owns(string url)
    {
        return BingeApiServerUri.IsServer(url);
    }

    // Held as long as a lookup's own link is, so coming back to the player does not ask again.
    public async Task<BingeApiLink> GetAsync(string serverUrl, CancellationToken cancellationToken)
    {
        return await cache.GetOrStoreAsync(
            CacheKey(serverUrl),
            async token => await ResolveAsync(serverUrl, token),
            _ => ITmdbPlaybackProvider.AnswerTtl,
            cancellationToken);
    }

    // For a link that stopped playing: the held one is the one that failed.
    public Task<BingeApiLink> RefreshAsync(string serverUrl, CancellationToken cancellationToken)
    {
        cache.Remove(CacheKey(serverUrl));

        return GetAsync(serverUrl, cancellationToken);
    }

    private static string CacheKey(string serverUrl)
    {
        return $"playback:bingeapi:link:{serverUrl}";
    }

    private async Task<BingeApiLink> ResolveAsync(string serverUrl, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(BingeApiPlaybackProvider.OutageKey, out _))
            throw new PlaybackOutageException(PlaybackProvider.BingeApi);

        var (path, label) = BingeApiServerUri.Parse(serverUrl);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ResolveBudget);

        try
        {
            var catalog = await client.GetCatalogAsync(path, budget.Token);
            var server = catalog is null
                ? null
                : BingeApiMapping.Label(catalog.Servers).FirstOrDefault(candidate => candidate.Label == label).Server;

            var reply = server is null
                ? null
                : await client.ResolveAsync(path, catalog!, server.SourceUrl!, budget.Token);

            return reply is null
                ? throw new InvalidDataException($"bingeapi server {label} has no playable link for {path}.")
                : new BingeApiLink(reply.Url!, options.StreamHeaders(), BingeApiMapping.ParseSubtitles(reply.Subtitles));
        }
        catch (OperationCanceledException cancellation)
            when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PlaybackTimeoutException($"bingeapi server {label} for {path}", cancellation);
        }
        // Only the limit speaks for the whole stack. Any other fault here is this server's.
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.TooManyRequests)
        {
            var window = ITmdbPlaybackProvider.OutageFor(exception);

            cache.Set(BingeApiPlaybackProvider.OutageKey, true, window);

            logger.ProviderOutageOpened(PlaybackProvider.BingeApi, window, exception);

            throw;
        }
    }
}
