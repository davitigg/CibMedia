using System.Net;
using CibMedia.Core.Abstractions;
using CibMedia.Core.Infrastructure.Playback;
using CibMedia.Core.Tests.Fakes;
using CibMedia.Playback.Providers.VideoDb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CibMedia.Core.Tests.Infrastructure;

public sealed class RetryingPlaybackSessionsTests
{
    private const string SessionUrl = "videodb-session://cbfa7f87bb3723a1?quality=start";

    // 0 is a request that never got a status back: DNS, connect, TLS, a dropped connection.
    [Theory]
    [InlineData(0)]
    [InlineData(502)]
    [InlineData(523)]
    public async Task A_request_that_got_no_answer_or_a_server_error_is_tried_again(int status)
    {
        var inner = new FakePlaybackSessions(Fault(status));

        var session = await Retrying(inner).OpenAsync(SessionUrl, CancellationToken.None);

        Assert.Same(FakePlaybackSessions.Granted, session);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    public async Task A_refusal_fails_at_once(int status)
    {
        var refusal = Fault(status);
        var inner = new FakePlaybackSessions(refusal);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(
            () => Retrying(inner).OpenAsync(SessionUrl, CancellationToken.None));

        Assert.Same(refusal, thrown);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task A_reply_that_does_not_parse_fails_at_once()
    {
        var inner = new FakePlaybackSessions(new InvalidDataException("videodb session reply unreadable: <html>"));

        await Assert.ThrowsAsync<InvalidDataException>(() => Retrying(inner).OpenAsync(SessionUrl, CancellationToken.None));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Three_blips_in_a_row_fail_with_the_last()
    {
        var last = Fault(503);
        var inner = new FakePlaybackSessions(Fault(0), Fault(502), last);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(
            () => Retrying(inner).OpenAsync(SessionUrl, CancellationToken.None));

        Assert.Same(last, thrown);
        Assert.Equal(3, inner.Calls);
    }

    // An attempt's length is what its timeout cost: 5 s is the connect timeout, 10 s the request's.
    [Theory]
    [InlineData(1, 3)]
    [InlineData(5, 2)]
    [InlineData(10, 1)]
    public async Task A_timeout_is_tried_again_only_while_the_window_has_room(int secondsPerAttempt, int attempts)
    {
        var clock = new ManualClock();
        var inner = new FakePlaybackSessions(TimedOut(), TimedOut(), TimedOut())
        {
            OnCall = () => clock.Elapsed += TimeSpan.FromSeconds(secondsPerAttempt)
        };

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Retrying(inner, clock).OpenAsync(SessionUrl, CancellationToken.None));

        Assert.Equal(attempts, inner.Calls);
    }

    [Fact]
    public async Task A_renewal_is_tried_again_like_an_open()
    {
        var inner = new FakePlaybackSessions(Fault(0));

        var renewed = await Retrying(inner).RenewAsync(FakePlaybackSessions.Granted, CancellationToken.None);

        Assert.Same(FakePlaybackSessions.Granted, renewed);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_not_tried_again()
    {
        using var caller = new CancellationTokenSource();
        var inner = new FakePlaybackSessions(Fault(0)) { OnCall = caller.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Retrying(inner).OpenAsync(SessionUrl, caller.Token));

        Assert.Equal(1, inner.Calls);
    }

    // The client's half of the rule: a reply that came back but does not parse must not look like
    // no answer at all, or every unreadable reply would be fetched three times.
    [Theory]
    [InlineData("<html><body>Just a moment...</body></html>")]
    [InlineData("{}")]
    public async Task A_ticket_reply_that_does_not_parse_is_asked_for_once(string reply)
    {
        var upstream = new ScriptedUpstream((HttpStatusCode.OK, reply));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => OverTheWire(upstream).OpenAsync(SessionUrl, CancellationToken.None));

        Assert.Equal(1, upstream.Requests);
    }

    [Fact]
    public async Task A_server_error_from_the_session_host_is_asked_again()
    {
        var upstream = new ScriptedUpstream(
            (HttpStatusCode.BadGateway, "<html>502 Bad Gateway</html>"),
            (HttpStatusCode.OK, """{"ticket":"t-1"}"""),
            (HttpStatusCode.OK,
                """{"video":"cbfa7f87bb3723a1","id":"s-1","master":"https://session.test/native/s-1/g","expires":1000120,"serverTime":1000000000}"""),
            (HttpStatusCode.OK, "[]"));

        var session = await OverTheWire(upstream).OpenAsync(SessionUrl, CancellationToken.None);

        Assert.StartsWith("https://session.test/native/s-1/g", session.PlayUrl, StringComparison.Ordinal);
        Assert.Equal(4, upstream.Requests);
    }

    private static HttpRequestException Fault(int status)
    {
        return status == 0
            ? new HttpRequestException("No address associated with hostname")
            : new HttpRequestException($"videodb ticket returned {status}.", null, (HttpStatusCode)status);
    }

    private static TaskCanceledException TimedOut()
    {
        return new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 10 seconds elapsing.",
            new TimeoutException());
    }

    private static RetryingPlaybackSessions Retrying(IPlaybackSessions inner, TimeProvider? clock = null)
    {
        return new RetryingPlaybackSessions(inner, NullLogger<RetryingPlaybackSessions>.Instance)
        {
            RetryDelay = TimeSpan.Zero,
            Clock = clock ?? TimeProvider.System
        };
    }

    private static RetryingPlaybackSessions OverTheWire(HttpMessageHandler upstream)
    {
        var client = new VideoDbSessionClient(
            new HttpClient(upstream),
            new VideoDbOptions(true, ["videodb.test"], "session.test", "https://embed.test"),
            NullLogger<VideoDbSessionClient>.Instance);

        return Retrying(new VideoDbSessionGateway(new VideoDbSessionService(client)));
    }

    // Time moves only when a test moves it, so an attempt lasts as long as the case says.
    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            return Elapsed.Ticks;
        }
    }

    // Answers each request with the next scripted reply, and with the last one once the script runs
    // out, so a request too many shows in the count rather than as a fault of the stub's own.
    private sealed class ScriptedUpstream(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new(replies);

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            var (status, body) = _replies.Count > 1 ? _replies.Dequeue() : _replies.Peek();

            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
