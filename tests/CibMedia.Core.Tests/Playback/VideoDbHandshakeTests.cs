using System.Security.Cryptography;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers.VideoDb;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class VideoDbHandshakeTests
{
    [Fact]
    public void Exports_an_uncompressed_p256_point_that_reimports()
    {
        using var keypair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        var hex = VideoDbHandshake.PublicPointHex(keypair);

        Assert.Equal(130, hex.Length);
        Assert.StartsWith("04", hex);
        Assert.Matches("^[0-9a-f]+$", hex);

        var bytes = Convert.FromHexString(hex);
        using var reimported = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = bytes[1..33], Y = bytes[33..65] }
        });

        Assert.Equal(hex, VideoDbHandshake.PublicPointHex(reimported));
    }

    [Theory]
    [InlineData(null, "{\"asset\":\"cbfa7f87bb3723a1\",\"point\":\"04ab\",\"id\":\"\",\"mode\":\"n\"}")]
    [InlineData("prev-1", "{\"asset\":\"cbfa7f87bb3723a1\",\"point\":\"04ab\",\"id\":\"prev-1\",\"mode\":\"n\"}")]
    public void Builds_the_native_ticket_header(string? previousId, string expected)
    {
        Assert.Equal(expected, VideoDbHandshake.TicketHeaderJson("cbfa7f87bb3723a1", "04ab", previousId));
    }

    [Theory]
    [InlineData("{\"ticket\":\"t-123\"}", "t-123")]
    [InlineData("{\"nope\":1}", null)]
    [InlineData("{\"ticket\":5}", null)]
    public void Reads_the_ticket(string json, string? expected)
    {
        Assert.Equal(expected, VideoDbHandshake.ParseTicket(json));
    }

    [Fact]
    public void Encodes_the_session_body_with_an_opaque_ticket()
    {
        Assert.Equal("{\"ticket\":\"a/b+c=\\\"x\\\"\"}", VideoDbHandshake.SessionBodyJson("a/b+c=\"x\""));
        Assert.Equal("a/b+c=\"x\"", VideoDbHandshake.ParseTicket(VideoDbHandshake.SessionBodyJson("a/b+c=\"x\"")));
    }

    [Fact]
    public void Parses_a_native_session_into_play_url_subtitles_and_renewal()
    {
        const string code = "cbfa7f87bb3723a1";
        var headers = new Dictionary<string, string> { ["Referer"] = "https://em.kinoflix.co" };

        const string json =
            """
            {
              "video": "cbfa7f87bb3723a1",
              "id": "sess-9",
              "master": "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/master",
              "grant": "g",
              "expires": 1000120,
              "serverTime": 1000000000,
              "sidecars": {
                "Subtitles/subtitle_eng_4.vtt": "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/EcjIIGL5a8Za",
                "Subtitles/subtitle_rus_5.vtt": "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/UHKrT7dY8Aoa",
                "thumbnails.vtt": "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/hoWc6Hy7sg4J"
              }
            }
            """;

        var session = VideoDbHandshake.ParseSession(json, code, "start", "04abcd", headers, TimeSpan.FromSeconds(30));

        Assert.Equal(code, session.Video);
        Assert.Equal("sess-9", session.Id);
        Assert.Equal("start", session.Quality);
        Assert.Equal("04abcd", session.Point);
        Assert.Equal(
            "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/master?quality=start&format=.m3u8",
            session.PlayUrl);
        Assert.Equal("https://em.kinoflix.co", session.Headers["Referer"]);
        Assert.Equal(
            [
                new PlaybackSubtitle(
                    "English",
                    "en",
                    "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/EcjIIGL5a8Za?format=.vtt"),
                new PlaybackSubtitle(
                    "Russian",
                    "ru",
                    "https://em.kinoflix.tv/videodb-playback/v2/cbfa7f87bb3723a1/native/sess-9/UHKrT7dY8Aoa?format=.vtt")
            ],
            session.Subtitles);
        Assert.Equal(TimeSpan.FromSeconds(90), session.RenewIn);
    }

    [Theory]
    [InlineData("https://h/native/x/master", "https://h/native/x/master?quality=start&format=.m3u8")]
    [InlineData("https://h/native/x/master?t=abc", "https://h/native/x/master?t=abc&quality=start&format=.m3u8")]
    public void Builds_a_play_url_without_a_double_query(string master, string expected)
    {
        var json = "{\"video\":\"c\",\"id\":\"i\",\"master\":\"" + master + "\",\"expires\":2,\"serverTime\":1000}";

        var session = VideoDbHandshake.ParseSession(json, "c", "start", "04", new Dictionary<string, string>(), TimeSpan.Zero);

        Assert.Equal(expected, session.PlayUrl);
    }

    [Fact]
    public void Rejects_a_session_for_the_wrong_asset()
    {
        const string json =
            """{"video":"other","id":"x","master":"m","expires":1,"serverTime":0}""";

        Assert.Throws<InvalidOperationException>(() =>
            VideoDbHandshake.ParseSession(json, "cbfa7f87bb3723a1", "start", "04ab", new Dictionary<string, string>(), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Skips_a_sidecar_whose_value_is_not_a_string()
    {
        const string json =
            """
            {"video":"c","id":"i","master":"https://h/m","expires":2,"serverTime":1000,
             "sidecars":{"Subtitles/subtitle_eng_4.vtt":42,"Subtitles/subtitle_rus_5.vtt":"https://h/r"}}
            """;

        var session = VideoDbHandshake.ParseSession(json, "c", "start", "04", new Dictionary<string, string>(), TimeSpan.Zero);

        Assert.Equal([new PlaybackSubtitle("Russian", "ru", "https://h/r?format=.vtt")], session.Subtitles);
    }

    // Pure function of its arguments — no ambient clock is read, so the result cannot drift with a
    // skewed device clock (the emulator-clock-TLS trap).
    [Theory]
    [InlineData(1000120, 1000000000, 30, 90000)]
    [InlineData(1000000, 1000000000, 30, 5000)]
    [InlineData(1000020, 1000000000, 30, 5000)]
    public void Computes_renewal_from_server_fields_only(long expires, long serverTime, int leadSeconds, int expectedMs)
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            VideoDbHandshake.RenewInFrom(expires, serverTime, TimeSpan.FromSeconds(leadSeconds)));
    }
}
