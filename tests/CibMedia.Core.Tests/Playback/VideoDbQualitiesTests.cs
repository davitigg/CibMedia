using System.Net;
using System.Text;
using CibMedia.Playback.Providers.VideoDb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class VideoDbQualitiesTests
{
    private const string Code = "cbfa7f87bb3723a1";
    private const string Master = $"https://session.test/videodb-playback/v2/{Code}/native/id/token";

    [Fact]
    public void Joins_every_quality_under_the_audio_of_the_first()
    {
        var joined = VideoDbQualities.Join([MasterFor("480p"), MasterFor("1080p")]);

        Assert.Equal(
            """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="English",URI="https://session.test/audio"
            #EXT-X-STREAM-INF:NAME="480p",AUDIO="audio"
            https://session.test/480p
            #EXT-X-STREAM-INF:NAME="1080p",AUDIO="audio"
            https://session.test/1080p

            """.ReplaceLineEndings("\n"),
            joined);
    }

    [Fact]
    public void Joins_nothing_out_of_masters_that_carry_no_variant()
    {
        Assert.Null(VideoDbQualities.Join([]));
        Assert.Null(VideoDbQualities.Join(["#EXTM3U\n"]));
    }

    [Fact]
    public void Reads_only_labels_that_name_a_height()
    {
        Assert.Equal(["480p", "2160p"], VideoDbQualities.ReadLabels("""["480p","auto","2160p","1080p&x=1",null]"""));
    }

    [Fact]
    public async Task A_session_plays_every_quality_it_grants()
    {
        var session = await OpenAsync(new FakeSessionHost());

        var encoded = session.PlayUrl["data:application/vnd.apple.mpegurl;base64,".Length..];
        var master = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("https://session.test/480p", master);
        Assert.Contains("https://session.test/1080p", master);
    }

    [Theory]
    [InlineData("quality=list")]
    [InlineData("quality=1080p")]
    public async Task A_session_whose_qualities_do_not_read_still_plays_the_one_it_opened_with(string refused)
    {
        var session = await OpenAsync(new FakeSessionHost { Refused = refused });

        Assert.Equal($"{Master}?quality=start&format=.m3u8", session.PlayUrl);
    }

    private static Task<VideoDbSession> OpenAsync(FakeSessionHost host)
    {
        var client = new VideoDbSessionClient(
            new HttpClient(host),
            new VideoDbOptions(true, ["mirror.test"], "session.test", "https://embed.test"),
            NullLogger<VideoDbSessionClient>.Instance);

        return client.OpenAsync(
            Code, "start", previousId: null, point: null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    private static string MasterFor(string label)
    {
        return $"""
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="English",URI="https://session.test/audio"
                #EXT-X-STREAM-INF:NAME="{label}",AUDIO="audio"
                https://session.test/{label}

                """.ReplaceLineEndings("\n");
    }

    private sealed class FakeSessionHost : HttpMessageHandler
    {
        public string? Refused { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.ToString();

            if (Refused is not null && url.Contains(Refused, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));

            var body = url switch
            {
                _ when url.EndsWith("site-ticket.php", StringComparison.Ordinal) => """{"ticket":"t"}""",
                _ when url.EndsWith("/session", StringComparison.Ordinal) =>
                    $$"""{"video":"{{Code}}","id":"id","master":"{{Master}}","expires":1000900,"serverTime":1000000000}""",
                _ when url.Contains("quality=list", StringComparison.Ordinal) => """["480p","1080p"]""",
                _ when url.Contains("quality=480p", StringComparison.Ordinal) => MasterFor("480p"),
                _ => MasterFor("1080p")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
