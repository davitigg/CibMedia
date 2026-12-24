using System.Net;
using System.Text.Json;
using CibMedia.Playback.Extensions;
using CibMedia.Playback.Logging;
using CibMedia.Playback.Providers.BingeApi.Models;
using Microsoft.Extensions.Caching.Memory;

namespace CibMedia.Playback.Providers.BingeApi;

internal sealed class BingeApiClient(
    HttpClient http,
    BingeApiOptions options,
    IMemoryCache cache,
    ILogger<BingeApiClient> logger
)
{
    // The bundle's url is versioned, so a key is held against the url it came from and a new
    // bundle is read the first time a page names it.
    private static readonly TimeSpan KeyTtl = TimeSpan.FromDays(30);

    // How long a title's ticket and server list serve further links. The player itself refreshes
    // the list at 100 minutes and calls the ticket stale at four hours.
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromHours(1);

    // One budget for the page, the player bundle and the sources list. The resolve of each server
    // is bounded by the provider's probe deadline instead.
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(8);

    public async Task<BingeApiCatalog?> GetCatalogAsync(string path, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue<BingeApiCatalog>(CatalogKey(path), out var held)) return held;

        using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        read.CancelAfter(ReadBudget);

        try
        {
            var catalog = await ReadCatalogAsync(path, read.Token);
            if (catalog is { Servers.Count: > 0 }) cache.Set(CatalogKey(path), catalog, CatalogTtl);

            return catalog;
        }
        catch (OperationCanceledException cancellation)
            when (read.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PlaybackTimeoutException($"the bingeapi page for {path}", cancellation);
        }
    }

    // Null when the server answers with nothing this app can play.
    public async Task<BingeApiResolveReply?> ResolveAsync(
        string path,
        BingeApiCatalog catalog,
        string sourceUrl,
        CancellationToken cancellationToken
    )
    {
        var uri = new Uri(
            BaseUri(),
            $"/api/player/resolve?src={Uri.EscapeDataString(sourceUrl)}");

        using var request = NewRequest(HttpMethod.Get, uri, catalog.Ticket);
        using var response = await http.SendAsync(request, cancellationToken);

        // A refused ticket is refused for every server it came with.
        if (response.StatusCode is HttpStatusCode.Forbidden) cache.Remove(CatalogKey(path));

        var body = await SuccessBodyAsync(response, "resolve", path, cancellationToken);
        if (body is null) return null;

        var reply = ReadReply<BingeApiResolveReply>(body, catalog.ApiKey, catalog.Ticket, path);

        return reply is { Ok: not false } && IsHls(reply) ? reply : null;
    }

    private static string CatalogKey(string path)
    {
        return $"playback:bingeapi:catalog:{path}";
    }

    private static bool IsHls(BingeApiResolveReply reply)
    {
        return Uri.TryCreate(reply.Url, UriKind.Absolute, out var url)
               && url.Scheme == Uri.UriSchemeHttps
               && (string.IsNullOrWhiteSpace(reply.Type)
                   || string.Equals(reply.Type, "hls", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<BingeApiCatalog?> ReadCatalogAsync(string path, CancellationToken cancellationToken)
    {
        var pageUrl = new Uri(BaseUri(), $"embed/{path}");

        using var pageRequest = NewRequest(HttpMethod.Get, pageUrl, ticket: null);
        using var pageResponse = await http.SendAsync(pageRequest, cancellationToken);

        // The embed answers a title it does not carry with a 404, which is a catalogue miss rather
        // than an outage.
        if (pageResponse.StatusCode is HttpStatusCode.NotFound) return null;

        var html = await SuccessBodyAsync(pageResponse, "page", path, cancellationToken);
        if (html is null) return null;

        var config = BingeApiPage.Read(html);
        if (config is null)
        {
            logger.BingeApiConfigUnreadable("the embed page carries no player config");

            return null;
        }

        var sourcesUrl = OnEmbedHost(pageUrl, config.SourcesUrl);
        if (sourcesUrl is null)
        {
            logger.BingeApiConfigUnreadable("the player config's sources url is not on the embed host");

            return null;
        }

        var apiKey = await ReadApiKeyAsync(pageUrl, config.BundleUrl, path, cancellationToken);

        using var sourcesRequest = NewRequest(HttpMethod.Get, sourcesUrl, config.Ticket);
        using var sourcesResponse = await http.SendAsync(sourcesRequest, cancellationToken);
        var body = await SuccessBodyAsync(sourcesResponse, "sources", path, cancellationToken);
        if (body is null) return null;

        var reply = ReadReply<BingeApiSourcesReply>(body, apiKey, config.Ticket, path);
        var servers = reply?.Servers
            ?.Where(server => !string.IsNullOrWhiteSpace(server.SourceUrl))
            .ToList() ?? [];

        return new BingeApiCatalog(config.Ticket, apiKey, servers);
    }

    private async Task<string?> ReadApiKeyAsync(
        Uri pageUrl,
        string? bundleUrl,
        string path,
        CancellationToken cancellationToken
    )
    {
        var url = bundleUrl is null ? null : OnEmbedHost(pageUrl, bundleUrl);
        if (url is null)
        {
            logger.BingeApiKeyUnreadable("the embed page names no player bundle on its own host");

            return null;
        }

        var cacheKey = $"playback:bingeapi:key:{url}";
        if (cache.TryGetValue<string>(cacheKey, out var cached)) return cached;

        using var request = NewRequest(HttpMethod.Get, url, ticket: null);
        using var response = await http.SendAsync(request, cancellationToken);
        var bundle = await SuccessBodyAsync(response, "bundle", path, cancellationToken);

        var key = bundle is null ? null : BingeApiKey.Read(bundle);
        if (key is null)
        {
            logger.BingeApiKeyUnreadable("the player bundle carries no key where the recipe looks");

            return null;
        }

        cache.Set(cacheKey, key, KeyTtl);

        return key;
    }

    private Uri? OnEmbedHost(Uri pageUrl, string url)
    {
        if (!Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var parsed)) return null;

        var absolute = parsed.IsAbsoluteUri ? parsed : new Uri(pageUrl, parsed);

        return absolute.Scheme == Uri.UriSchemeHttps
               && string.Equals(absolute.Host, options.Host, StringComparison.OrdinalIgnoreCase)
            ? absolute
            : null;
    }

    private static async Task<string?> SuccessBodyAsync(
        HttpResponseMessage response,
        string stage,
        string path,
        CancellationToken cancellationToken
    )
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode) return body;

        throw new UpstreamRefusedException(
            $"bingeapi {stage} for {path} returned {(int)response.StatusCode}.",
            response.StatusCode,
            response.RetryAfter() ?? ReadRetryAfter(body));
    }

    // {"ok":false,"error":"rate_limited","retry_after":562}
    private static TimeSpan? ReadRetryAfter(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);

            return document.RootElement.ValueKind is JsonValueKind.Object
                   && document.RootElement.TryGetProperty("retry_after", out var seconds)
                   && seconds.ValueKind is JsonValueKind.Number
                   && seconds.TryGetInt32(out var wait)
                ? TimeSpan.FromSeconds(wait)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private T? ReadReply<T>(string body, string? apiKey, string ticket, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind is JsonValueKind.Object
                && root.TryGetProperty("enc", out var encrypted)
                && encrypted.ValueKind is JsonValueKind.String)
            {
                return ReadEncrypted<T>(encrypted.GetString() ?? "", apiKey, ticket, path);
            }

            return JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException exception)
        {
            logger.BingeApiReplyUnreadable(path, exception);

            return default;
        }
    }

    // The envelope carries no checksum: a wrong key opens it to noise, so not being JSON is how
    // one shows.
    private T? ReadEncrypted<T>(string encrypted, string? apiKey, string ticket, string path)
    {
        if (apiKey is null) return default;

        try
        {
            var plain = BingeApiPayload.Decrypt(encrypted, BingeApiPayload.DeriveKey(apiKey, ticket));
            if (plain is not null) return JsonSerializer.Deserialize<T>(plain, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
        }

        logger.BingeApiDecryptFailed(path);

        return default;
    }

    private HttpRequestMessage NewRequest(HttpMethod method, Uri uri, string? ticket)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Referrer = BaseUri();

        if (ticket is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", $"https://{options.Host}");
            request.Headers.TryAddWithoutValidation("X-BB-Player", "1");
            request.Headers.TryAddWithoutValidation("X-BB-Ticket", ticket);
        }

        return request;
    }

    private Uri BaseUri()
    {
        return new Uri($"https://{options.Host}/");
    }
}
