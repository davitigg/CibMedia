using CibMedia.Playback.Providers;

namespace CibMedia.Playback.Extensions;

internal static class UpstreamReplies
{
    // EnsureSuccessStatusCode, keeping the wait the reply asked for.
    public static void EnsureAnswered(this HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;

        throw new UpstreamRefusedException(
            $"Response status code does not indicate success: {(int)response.StatusCode} ({response.ReasonPhrase}).",
            response.StatusCode,
            response.RetryAfter());
    }

    public static TimeSpan? RetryAfter(this HttpResponseMessage response)
    {
        return response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            // Against the reply's own clock where it states one: the box's can be weeks out.
            { Date: { } date } => date - (response.Headers.Date ?? DateTimeOffset.UtcNow),
            _ => null
        };
    }
}
