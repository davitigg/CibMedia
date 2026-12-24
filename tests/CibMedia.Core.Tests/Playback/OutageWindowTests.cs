using System.Net;
using CibMedia.Playback.Extensions;
using CibMedia.Playback.Providers;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class OutageWindowTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void Holds_the_long_window_for_an_origin_turning_the_box_away(HttpStatusCode refusal)
    {
        var window = ITmdbPlaybackProvider.OutageFor(new HttpRequestException("refused", null, refusal));

        Assert.Equal(ITmdbPlaybackProvider.RefusedTtl, window);
    }

    // A bad gateway is the upstream having a moment, and the window skips every other title for its
    // length. Five minutes of those over one 502 is what this guards against.
    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public void Holds_the_short_window_for_an_upstream_having_a_bad_moment(HttpStatusCode fault)
    {
        var window = ITmdbPlaybackProvider.OutageFor(new HttpRequestException("upstream", null, fault));

        Assert.Equal(ITmdbPlaybackProvider.TimedOutTtl, window);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "1874", 1874)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "5", 5)]
    [InlineData(HttpStatusCode.TooManyRequests, "Fri, 25 Dec 2026 00:10:00 GMT", 600)]
    [InlineData(HttpStatusCode.TooManyRequests, "86400", 3600)]
    [InlineData(HttpStatusCode.TooManyRequests, "Sat, 26 Dec 2026 00:00:00 GMT", 3600)]
    public void Waits_as_long_as_the_reply_asks_up_to_an_hour(HttpStatusCode refusal, string retryAfter, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), ITmdbPlaybackProvider.OutageFor(Refusal(refusal, retryAfter)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("Thu, 24 Dec 2026 23:00:00 GMT")]
    public void Holds_the_long_window_when_a_refusal_asks_for_no_wait(string? retryAfter)
    {
        var window = ITmdbPlaybackProvider.OutageFor(Refusal(HttpStatusCode.TooManyRequests, retryAfter));

        Assert.Equal(ITmdbPlaybackProvider.RefusedTtl, window);
    }

    private static HttpRequestException Refusal(HttpStatusCode status, string? retryAfter)
    {
        using var response = new HttpResponseMessage(status);
        response.Headers.Date = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        if (retryAfter is not null) response.Headers.Add("Retry-After", retryAfter);

        return Assert.ThrowsAny<HttpRequestException>(response.EnsureAnswered);
    }

    [Fact]
    public void Holds_the_short_window_for_a_request_that_ran_out_of_time()
    {
        Assert.Equal(ITmdbPlaybackProvider.TimedOutTtl, ITmdbPlaybackProvider.OutageFor(new TaskCanceledException()));
    }
}
