using System.Net;

namespace CibMedia.Playback.Providers;

// An unsuccessful reply together with how long it asked to be left alone, which a plain
// HttpRequestException has nowhere to carry.
internal sealed class UpstreamRefusedException(string message, HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException(message, null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
