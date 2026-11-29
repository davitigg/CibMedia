using System.Net;
using CibMedia.Core.Abstractions;
using CibMedia.Core.Playback;
using Microsoft.Extensions.Logging;

namespace CibMedia.Core.Infrastructure.Playback;

// A handshake that meets a blip gets another go a moment later: a Cloudflare 502, a DNS miss while
// the box's Wi-Fi wakes. Media3 rides those out on a plain stream's segments, and without this a
// session stream would fail on the first. A refusal, a 429 among them, or a reply that does not
// parse fails at once: asking again changes neither.
public sealed class RetryingPlaybackSessions(IPlaybackSessions inner, ILogger<RetryingPlaybackSessions> log)
    : IPlaybackSessions
{
    private const int Attempts = 3;

    // Room for three quick failures 2 s apart, not for another go after a request ran out its 10 s:
    // the viewer has already waited that long in front of a black screen or a frozen frame, and a
    // host that hangs once hangs again. A renewal that hangs is left to lapse into the recovery path.
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(8);

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public bool Owns(string url)
    {
        return inner.Owns(url);
    }

    public Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
    {
        return RetryAsync("open", () => inner.OpenAsync(url, ct), ct);
    }

    public Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
    {
        return RetryAsync("renewal", () => inner.RenewAsync(previous, ct), ct);
    }

    private async Task<PlaybackSession> RetryAsync(
        string operation,
        Func<Task<PlaybackSession>> handshake,
        CancellationToken ct)
    {
        var started = Clock.GetTimestamp();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await handshake().ConfigureAwait(false);
            }
            catch (Exception exception) when (attempt < Attempts
                                              && Clock.GetElapsedTime(started) + RetryDelay < RetryWindow
                                              && IsBlip(exception, ct))
            {
                log.LogWarning(
                    "Session {Operation} attempt {Attempt} of {Attempts} hit {Fault}; trying again.",
                    operation,
                    attempt,
                    Attempts,
                    exception.GetType().Name);
            }

            await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
        }
    }

    // No status means no answer came back at all: DNS, connect, TLS, a dropped connection. The
    // client's own timeout is a cancellation the caller never asked for.
    private static bool IsBlip(Exception exception, CancellationToken ct)
    {
        return exception switch
        {
            OperationCanceledException => !ct.IsCancellationRequested,
            HttpRequestException { StatusCode: null } => true,
            HttpRequestException { StatusCode: { } status } => status >= HttpStatusCode.InternalServerError,
            _ => false
        };
    }
}
