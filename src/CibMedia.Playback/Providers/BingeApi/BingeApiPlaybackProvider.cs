using System.Net;
using CibMedia.Playback.Extensions;
using CibMedia.Playback.Logging;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers.BingeApi.Models;
using Microsoft.Extensions.Caching.Memory;

namespace CibMedia.Playback.Providers.BingeApi;

internal sealed class BingeApiPlaybackProvider(
    BingeApiClient client,
    BingeApiOptions options,
    IMemoryCache cache,
    ILogger<BingeApiPlaybackProvider> logger
) : ITmdbPlaybackProvider
{
    private const string OutageKey = "playback:bingeapi:unavailable";
    private const int EnoughStreams = 3;

    private static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(12);

    public PlaybackProvider Provider => PlaybackProvider.BingeApi;

    public bool Enabled => options.Enabled;

    public Task<PlaybackSource?> GetMovieAsync(int tmdbId, CancellationToken cancellationToken)
    {
        return BuildSourceAsync($"movie/{tmdbId}", cancellationToken);
    }

    public Task<PlaybackSource?> GetEpisodeAsync(
        int tmdbId,
        int season,
        int episode,
        CancellationToken cancellationToken
    )
    {
        return BuildSourceAsync($"tv/{tmdbId}/{season}/{episode}", cancellationToken);
    }

    private async Task<PlaybackSource?> BuildSourceAsync(string path, CancellationToken cancellationToken)
    {
        var resolved = await cache.GetOrStoreAsync(
            $"playback:bingeapi:{path}",
            async token => await ResolveAsync(path, token),
            Lifetime,
            cancellationToken);

        if (resolved.Streams.Count is 0) return null;

        var headers = new Dictionary<string, string>
        {
            ["Referer"] = $"https://{options.Host}/",
            ["Origin"] = $"https://{options.Host}",
            ["User-Agent"] = BrowserUserAgent.Value
        };

        return new PlaybackSource(
            Provider,
            headers,
            resolved.Streams,
            resolved.Subtitles);
    }

    private static TimeSpan Lifetime(BingeApiResolved resolved)
    {
        return resolved is { ServersOffered: > 0, Streams.Count: 0 }
            ? ITmdbPlaybackProvider.UnverifiedTtl
            : ITmdbPlaybackProvider.AnswerTtl;
    }

    private async Task<BingeApiResolved> ResolveAsync(string path, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(OutageKey, out _)) throw new PlaybackOutageException(Provider);

        try
        {
            var catalog = await client.GetCatalogAsync(path, cancellationToken);
            if (catalog is null || catalog.Servers.Count is 0)
                return new BingeApiResolved(0, [], []);

            var (streams, subtitles) = await ResolveServersAsync(path, catalog, cancellationToken);

            if (streams.Count is 0) logger.BingeApiNothingVerified(path, catalog.Servers.Count);

            return new BingeApiResolved(
                catalog.Servers.Count,
                streams,
                streams.Count is 0 ? [] : subtitles);
        }
        catch (Exception exception) when (exception.IsUpstreamFault(cancellationToken))
        {
            var window = ITmdbPlaybackProvider.OutageFor(exception);

            cache.Set(OutageKey, true, window);

            logger.ProviderOutageOpened(Provider, window, exception);

            throw;
        }
    }

    private async Task<(List<PlaybackStream> Streams, IReadOnlyList<PlaybackSubtitle> Subtitles)> ResolveServersAsync(
        string path,
        BingeApiCatalog catalog,
        CancellationToken cancellationToken
    )
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(ProbeDeadline);

        var streams = new List<PlaybackStream>();
        IReadOnlyList<PlaybackSubtitle> subtitles = [];

        try
        {
            for (var index = 0; index < catalog.Servers.Count && streams.Count < EnoughStreams; index++)
            {
                if (probe.IsCancellationRequested) break;

                var server = catalog.Servers[index];
                if (string.IsNullOrWhiteSpace(server.SourceUrl)) continue;

                try
                {
                    var reply = await client.ResolveAsync(path, catalog, server.SourceUrl!, probe.Token);
                    if (reply is null || !IsHls(reply)) continue;

                    streams.Add(new HlsStream(reply.Url!, BingeApiMapping.LabelFor(server, index)));
                    if (subtitles.Count is 0) subtitles = BingeApiMapping.ParseSubtitles(reply.Subtitles);
                }
                catch (OperationCanceledException)
                    when (probe.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested) throw;
                    if (exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }) throw;

                    logger.BingeApiServerUnverified(server.Label, path, exception);
                }
            }
        }
        finally
        {
            await probe.CancelAsync();
        }

        return (streams, subtitles);
    }

    private static bool IsHls(BingeApiResolveReply reply)
    {
        if (string.IsNullOrWhiteSpace(reply.Url)) return false;
        if (!Uri.TryCreate(reply.Url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;

        return string.IsNullOrWhiteSpace(reply.Type)
               || string.Equals(reply.Type, "hls", StringComparison.OrdinalIgnoreCase);
    }
}
