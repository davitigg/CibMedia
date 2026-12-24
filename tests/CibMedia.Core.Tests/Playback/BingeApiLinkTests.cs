using System.Net;
using System.Text;
using System.Text.Json;
using CibMedia.Core.Abstractions;
using CibMedia.Core.Infrastructure.Playback;
using CibMedia.Core.Playback;
using CibMedia.Core.Tests.Fakes;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers;
using CibMedia.Playback.Providers.BingeApi;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class BingeApiLinkTests : IDisposable
{
    // Its own title: lookups in flight are shared by title across the process, tests in parallel included.
    private const int Title = 27205;

    private readonly FakeClock _clock = new();
    private readonly FakeOrigin _origin = new();
    private readonly BingeApiPlaybackProvider _provider;
    private readonly RetryingPlaybackSessions _sessions;

    public BingeApiLinkTests()
    {
        var options = new BingeApiOptions(true, "bingeapi.test");
        var cache = new MemoryCache(new MemoryCacheOptions { Clock = _clock });
        var client = new BingeApiClient(new HttpClient(_origin), options, cache, NullLogger<BingeApiClient>.Instance);

        _provider = new BingeApiPlaybackProvider(
            client, options, cache, NullLogger<BingeApiPlaybackProvider>.Instance);
        _sessions = new RetryingPlaybackSessions(
            new RoutedPlaybackSessions(
                new NoSessions(),
                new BingeApiSessionGateway(
                    new BingeApiLinkService(client, options, cache, NullLogger<BingeApiLinkService>.Instance))),
            NullLogger<RetryingPlaybackSessions>.Instance)
        {
            RetryDelay = TimeSpan.Zero
        };
    }

    public void Dispose()
    {
        _origin.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_lookup_asks_one_server_for_its_link_and_names_the_next_two()
    {
        var streams = await LookUpAsync();

        Assert.Equal(["Sirius", "Markab", "Yildun"], streams.Select(stream => stream.Label));
        Assert.Equal("https://cdn.test/Sirius.m3u8", streams[0].Url);
        Assert.Equal([false, true, true], streams.Select(stream => _sessions.Owns(stream.Url)));
        Assert.Equal(["Sirius"], _origin.Resolved);
    }

    [Fact]
    public async Task A_lookup_passes_over_servers_that_do_not_answer()
    {
        _origin.Down.Add("Sirius");

        var streams = await LookUpAsync();

        Assert.Equal(["Markab", "Yildun", "Vega"], streams.Select(stream => stream.Label));
        Assert.Equal(["Sirius", "Markab"], _origin.Resolved);
    }

    [Fact]
    public async Task A_title_no_server_answers_for_is_not_offered()
    {
        _origin.Down.UnionWith(["Sirius", "Markab", "Yildun", "Vega"]);

        Assert.Null(await _provider.GetMovieAsync(Title, Token));
    }

    [Fact]
    public async Task A_picked_server_is_asked_once_and_with_the_ticket_already_held()
    {
        var streams = await LookUpAsync();

        var session = await _sessions.OpenAsync(streams[1].Url, Token);
        await _sessions.OpenAsync(streams[1].Url, Token);

        Assert.Equal("https://cdn.test/Markab.m3u8", session.PlayUrl);
        Assert.Equal("https://bingeapi.test/", session.Headers["Referer"]);
        Assert.Equal("https://sub.test/Markab.vtt", Assert.Single(session.Subtitles).Url);
        Assert.Equal(Timeout.InfiniteTimeSpan, session.RenewIn);
        Assert.Equal(["Sirius", "Markab"], _origin.Resolved);
        Assert.Equal(1, _origin.Pages);
    }

    [Fact]
    public async Task A_server_picked_long_after_the_lookup_reads_a_new_ticket_first()
    {
        var streams = await LookUpAsync();
        _clock.UtcNow += TimeSpan.FromHours(2);

        var session = await _sessions.OpenAsync(streams[1].Url, Token);

        Assert.Equal("https://cdn.test/Markab.m3u8", session.PlayUrl);
        Assert.Equal(2, _origin.Pages);
    }

    [Fact]
    public async Task A_link_that_stopped_playing_is_replaced_by_a_new_one()
    {
        var streams = await LookUpAsync();
        var session = await _sessions.OpenAsync(streams[1].Url, Token);

        await _sessions.RenewAsync(session, Token);

        Assert.Equal(["Sirius", "Markab", "Markab"], _origin.Resolved);
    }

    [Fact]
    public async Task Falling_back_asks_each_next_server_in_turn_when_one_fails()
    {
        var streams = await LookUpAsync();
        _origin.Down.Add("Markab");
        var playing = new PlayableStream(
        [
            new ProviderStreams(
                "BingeApi",
                new Dictionary<string, string>(),
                [],
                [.. streams.Select(stream => new StreamEntry(stream.Url, true, stream.Label, null))])
        ]);

        var first = playing.NextFallback(new HashSet<string> { "Sirius" })!;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _sessions.OpenAsync(first.Current.Url, Token));
        var second = first.NextFallback(new HashSet<string> { "Sirius", "Markab" })!;
        var session = await _sessions.OpenAsync(second.Current.Url, Token);

        Assert.Equal("https://cdn.test/Yildun.m3u8", session.PlayUrl);
        Assert.Null(second.NextFallback(new HashSet<string> { "Sirius", "Markab", "Yildun" }));
    }

    [Fact]
    public async Task A_refused_pick_leaves_the_origin_alone_for_as_long_as_it_asked()
    {
        var streams = await LookUpAsync();
        _origin.Limited = true;

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _sessions.OpenAsync(streams[1].Url, Token));
        var asked = _origin.Requests;

        _clock.UtcNow += TimeSpan.FromMinutes(30);
        await Assert.ThrowsAsync<PlaybackOutageException>(() => _sessions.OpenAsync(streams[2].Url, Token));
        await Assert.ThrowsAsync<PlaybackOutageException>(() => _provider.GetMovieAsync(Title + 1, Token));
        Assert.Equal(asked, _origin.Requests);

        _origin.Limited = false;
        _clock.UtcNow += TimeSpan.FromMinutes(2);
        Assert.NotNull(await _provider.GetMovieAsync(Title + 1, Token));
    }

    private async Task<IReadOnlyList<HlsStream>> LookUpAsync()
    {
        var source = await _provider.GetMovieAsync(Title, Token);

        return [.. source!.Streams.Cast<HlsStream>()];
    }

    private sealed class FakeClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class NoSessions : IPlaybackSessions
    {
        public bool Owns(string url)
        {
            return false;
        }

        public Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
        {
            throw new InvalidOperationException();
        }

        public Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
        {
            throw new InvalidOperationException();
        }
    }

    // Four servers whose token is their own name, and a limit stated only in the reply's body.
    private sealed class FakeOrigin : HttpMessageHandler
    {
        private const string Resolve = "/api/player/resolve?src=";

        private static readonly string[] Servers = ["Sirius", "Markab", "Yildun", "Vega"];

        public HashSet<string> Down { get; } = [];

        public bool Limited { get; set; }

        public int Requests { get; private set; }

        public int Pages { get; private set; }

        public List<string> Resolved { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;

            return Task.FromResult(Answer(request.RequestUri!.PathAndQuery));
        }

        private HttpResponseMessage Answer(string path)
        {
            if (Limited)
                return Reply(
                    """{"ok":false,"error":"rate_limited","retry_after":1874}""",
                    HttpStatusCode.TooManyRequests);

            if (path.StartsWith("/embed/", StringComparison.Ordinal))
            {
                Pages++;

                return Reply(Page());
            }

            if (path == "/api/player/sources")
                return Reply(JsonSerializer.Serialize(
                    new { ok = true, servers = Servers.Select(name => new { label = name, source_url = name }) }));

            if (!path.StartsWith(Resolve, StringComparison.Ordinal)) return Reply("var x=1;");

            var server = path[Resolve.Length..];
            Resolved.Add(server);

            return Down.Contains(server)
                ? Reply("", HttpStatusCode.NotFound)
                : Reply(
                    $$"""{"ok":true,"url":"https://cdn.test/{{server}}.m3u8","type":"hls","subtitles":[{"label":"English","lang":"en","url":"https://sub.test/{{server}}.vtt"}]}""");
        }

        private static string Page()
        {
            var config = Encoding.UTF8.GetBytes("""window.__BB_PLAYER__={ticket:"t",sourcesUrl:"/api/player/sources"}""");

            return $"<script>var k=[7],d=[{string.Join(",", config.Select(value => value ^ 7))}]</script>"
                   + "<script src=\"/assets/js/player/player.bundle.min.js?v=1\"></script>";
        }

        private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
