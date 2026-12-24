using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CibMedia.Playback.Logging;
using CibMedia.Playback.Providers;

namespace CibMedia.Playback.Providers.VideoDb;

// Opens a native playback session: a ticket keyed to a one-shot ECDH public point, then a session
// that hands back a playable master. The embed origin, not the raced mirror, is what the service's
// ticket check accepts. A non-success status throws, so the head's failure path treats it like any
// other upstream fault.
internal sealed class VideoDbSessionClient(HttpClient http, VideoDbOptions options, ILogger<VideoDbSessionClient> logger)
{
    private const int CaptureBodyLimit = 2000;

    // The player is waiting on this, and the grant plays without it.
    private static readonly TimeSpan QualitiesBudget = TimeSpan.FromSeconds(4);

    public async Task<VideoDbSession> OpenAsync(
        string code,
        string quality,
        string? previousId,
        string? point,
        TimeSpan renewLead,
        CancellationToken cancellationToken
    )
    {
        var stage = "point";

        try
        {
            // The point is the session binding: a renewal must present the same one the first grant
            // was minted against, so it rides through the session rather than being generated afresh.
            // Native mode never uses the private key, so only the public point is kept.
            if (point is null)
            {
                using var keypair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                point = VideoDbHandshake.PublicPointHex(keypair);
            }

            stage = "ticket";
            var ticket = await RequestTicketAsync(code, point, previousId, cancellationToken);

            stage = "session";
            var session = await RequestSessionAsync(code, quality, point, ticket, renewLead, cancellationToken);

            if (await JoinQualitiesAsync(session, cancellationToken) is { } joined)
                session = session with { PlayUrl = joined };

            logger.VideoDbSessionOpened(code, session.Id, session.RenewIn);

            return session;
        }
        // A refusal is logged where its status and body are read, and a cancellation is the caller's.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                                          && exception is not HttpRequestException { StatusCode: not null })
        {
            logger.VideoDbSessionFailed(stage, exception);
            throw;
        }
    }

    private async Task<string> RequestTicketAsync(
        string code,
        string point,
        string? previousId,
        CancellationToken cancellationToken
    )
    {
        using var request = Build(HttpMethod.Get, $"https://{options.SessionHost}/videodb-playback/v2/site-ticket.php");
        request.Headers.Add("X-VideoDB-Playback", VideoDbHandshake.TicketHeaderJson(code, point, previousId));

        var body = await SendAsync("ticket", request, cancellationToken);

        return Read("ticket", body, VideoDbHandshake.ParseTicket)
               ?? throw new InvalidDataException($"videodb ticket for {code} carried none: {Capture(body)}");
    }

    private async Task<VideoDbSession> RequestSessionAsync(
        string code,
        string quality,
        string point,
        string ticket,
        TimeSpan renewLead,
        CancellationToken cancellationToken
    )
    {
        using var request = Build(HttpMethod.Post, $"https://{options.SessionHost}/videodb-playback/v2/{code}/session");
        request.Content = new StringContent(VideoDbHandshake.SessionBodyJson(ticket), Encoding.UTF8, "application/json");

        var body = await SendAsync("session", request, cancellationToken);

        return Read("session", body, reply => VideoDbHandshake.ParseSession(reply, code, quality, point, StreamHeaders(), renewLead));
    }

    // Null leaves the grant on the one quality it opened with, which plays on its own: a fault here
    // costs the picture its sharpness, never the title.
    private async Task<string?> JoinQualitiesAsync(VideoDbSession session, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(QualitiesBudget);

        try
        {
            var labels = VideoDbQualities.ReadLabels(
                await ReadGrantedAsync(VideoDbHandshake.QualityListUrl(session.Master), budget.Token));

            var masters = await Task.WhenAll(labels.Select(label =>
                ReadGrantedAsync(VideoDbHandshake.PlayUrl(session.Master, label), budget.Token)));

            return VideoDbQualities.Join(masters) is { } master ? VideoDbQualities.ToDataUrl(master) : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                                          && exception is HttpRequestException
                                              or OperationCanceledException
                                              or JsonException)
        {
            logger.VideoDbQualitiesUnread(session.Video, session.Quality, exception);

            return null;
        }
    }

    private async Task<string> ReadGrantedAsync(string url, CancellationToken cancellationToken)
    {
        using var request = Build(HttpMethod.Get, url);
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    // A 200 the parser cannot read is a changed shape or an HTML error page, and the body is the only
    // thing that says which, so it travels with the failure. Not an HttpRequestException: one with no
    // status reads as no answer at all, which is retried, and this answer would only come back again.
    private static T Read<T>(string stage, string body, Func<string, T> parse)
    {
        try
        {
            return parse(body);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException
                                              or FormatException or ArgumentException)
        {
            throw new InvalidDataException($"videodb {stage} reply unreadable: {Capture(body)}", exception);
        }
    }

    private HttpRequestMessage Build(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Referrer = new Uri($"{options.EmbedOrigin}/");
        request.Headers.Add("Origin", options.EmbedOrigin);

        return request;
    }

    private async Task<string> SendAsync(string stage, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode) return body;

        logger.VideoDbHandshakeRefused(stage, (int)response.StatusCode, Capture(body));

        throw new HttpRequestException($"videodb {stage} returned {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private Dictionary<string, string> StreamHeaders()
    {
        return new Dictionary<string, string>
        {
            ["Referer"] = $"{options.EmbedOrigin}/",
            ["User-Agent"] = BrowserUserAgent.Value
        };
    }

    private static string Capture(string body)
    {
        return body.Length <= CaptureBodyLimit ? body : body[..CaptureBodyLimit];
    }
}
