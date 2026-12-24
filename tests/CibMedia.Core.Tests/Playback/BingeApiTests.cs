using System.Net;
using System.Text;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers.BingeApi;
using CibMedia.Playback.Providers.BingeApi.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class BingeApiTests
{
    private const string ApiKey = "0123456789abcdef0123456789abcdef";
    private const string Ticket = "ticket-abc";

    private const string BundlePath = "/assets/js/player/player.bundle.min.js?v=1";

    private const string EncryptedSources =
        "AAECAwQFBgcICQoLDA0OD0vPvcjn8P4zkjgVkjHQl7m627A0efXSwsXoFgRF-XwPCRPS23gmDiF2BeAyccx4Z6Q0PQGpqzrf-xj6abThEGeSiRnglkc-CcA7ZCQOZKApYGqnjTSVjgKoc8e37v-f";

    [Fact]
    public void Derives_the_reply_key_and_opens_an_encrypted_reply()
    {
        var key = BingeApiPayload.DeriveKey(ApiKey, Ticket);

        Assert.Equal("706cca3c9f455cf387fa058ccd5f8ad9c1c58456f44ff2c29229a6b9e3aedebe", Convert.ToHexStringLower(key));
        Assert.Equal(
            """{"ok":true,"servers":[{"id":"s1","label":"Sirius","quality":"FULL HD","source_url":"token-1"}]}""",
            BingeApiPayload.Decrypt(EncryptedSources, key));
    }

    [Fact]
    public void Refuses_a_payload_shorter_than_its_iv()
    {
        Assert.Null(BingeApiPayload.Decrypt("AAECAw", BingeApiPayload.DeriveKey(ApiKey, Ticket)));
    }

    [Fact]
    public void Reads_the_ticket_and_sources_path_out_of_the_obfuscated_player_config()
    {
        var html = Page(Ticket, "/api/player/sources");

        var config = BingeApiPage.Read(html);

        Assert.NotNull(config);
        Assert.Equal(Ticket, config.Ticket);
        Assert.Equal("/api/player/sources", config.SourcesUrl);
    }

    [Fact]
    public void Finds_the_player_bundle_the_page_loads()
    {
        Assert.Equal(BundlePath, BingeApiPage.Read(Page(Ticket, "/api/player/sources"))!.BundleUrl);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public void Reads_the_key_out_of_the_bundle_however_its_table_is_rotated(int rotation)
    {
        Assert.Equal(ApiKey, BingeApiKey.Read(Bundle(rotation)));
    }

    [Fact]
    public void Reads_no_key_from_a_bundle_that_does_not_spell_one()
    {
        Assert.Null(BingeApiKey.Read(Bundle(3).Replace("+'ef'", "+'xy'")));
        Assert.Null(BingeApiKey.Read("var x=1;"));
    }

    [Fact]
    public async Task Opens_encrypted_replies_with_the_key_its_own_bundle_carries()
    {
        var upstream = new FakeUpstream { Sources = $$"""{"enc":"{{EncryptedSources}}"}""", FirstServerPlays = true };
        var provider = Provider(upstream);

        var source = await provider.GetMovieAsync(603, TestContext.Current.CancellationToken);
        await provider.GetEpisodeAsync(603, 1, 1, TestContext.Current.CancellationToken);

        Assert.Equal("Sirius", Assert.IsType<HlsStream>(Assert.Single(source!.Streams)).Label);
        Assert.Equal(2, upstream.Asked.Count(url => url.EndsWith("/api/player/sources", StringComparison.Ordinal)));
        Assert.Single(upstream.Asked, url => url.Contains("player.bundle", StringComparison.Ordinal));
    }

    [Fact]
    public void Ignores_a_page_without_player_config()
    {
        Assert.Null(BingeApiPage.Read("<html><script>var x = 1;</script></html>"));
    }

    [Fact]
    public void Maps_only_the_languages_the_app_ships()
    {
        BingeApiSubtitle[] subtitles =
        [
            new("English", "en", "https://sub.test/en.vtt"),
            new("Russian", "ru-RU", "https://sub.test/ru.vtt"),
            new("", "ka", "https://sub.test/ka.vtt"),
            new("German", "de", "https://sub.test/de.vtt"),
            new("Broken", "en", " ")
        ];

        Assert.Equal(
            [
                new PlaybackSubtitle("English", "en", "https://sub.test/en.vtt"),
                new PlaybackSubtitle("Russian", "ru", "https://sub.test/ru.vtt"),
                new PlaybackSubtitle("Georgian", "ka", "https://sub.test/ka.vtt")
            ],
            BingeApiMapping.ParseSubtitles(subtitles));
    }

    [Fact]
    public async Task Falls_back_to_the_next_server_and_returns_its_stream()
    {
        var upstream = new FakeUpstream();
        var provider = Provider(upstream);

        var source = await provider.GetMovieAsync(603, TestContext.Current.CancellationToken);

        Assert.NotNull(source);
        Assert.Equal(PlaybackProvider.BingeApi, source!.Provider);
        Assert.Equal("https://bingeapi.test/", source.Headers["Referer"]);
        Assert.Equal("https://bingeapi.test", source.Headers["Origin"]);
        var stream = Assert.IsType<HlsStream>(Assert.Single(source.Streams));
        Assert.Equal("Markab", stream.Label);
        Assert.Equal("https://cdn.test/master.m3u8", stream.Url);
        Assert.Equal([new PlaybackSubtitle("English", "en", "https://sub.test/en.vtt")], source.Subtitles);
        Assert.Contains(upstream.Asked, url => url.Contains("token-1", StringComparison.Ordinal));
        Assert.Contains(upstream.Asked, url => url.Contains("token-2", StringComparison.Ordinal));
    }

    private static BingeApiPlaybackProvider Provider(FakeUpstream upstream)
    {
        var options = new BingeApiOptions(true, "bingeapi.test");
        var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new BingeApiClient(
            new HttpClient(upstream),
            options,
            cache,
            NullLogger<BingeApiClient>.Instance);

        return new BingeApiPlaybackProvider(
            client,
            options,
            cache,
            NullLogger<BingeApiPlaybackProvider>.Instance);
    }

    // The live bundle's shape: a rotated table, a longer run of arithmetic that is not one, a map of
    // the same name in an outer scope, and the key as a sum of lookups ending in a literal.
    private static string Bundle(int rotation)
    {
        string[] table = ["getRes", "0123456", "method", "789abcd", "ef01234", "status", "decryp", "onread", "string", "56789abcd", "salt"];
        var rotated = table.Skip(rotation).Concat(table.Take(rotation)).Select(entry => $"'{Encode(entry)}'");
        var arithmetic = string.Join(",", Enumerable.Repeat("-0x168f615a+0x6993bf2c", 40));

        return $"function Z(){{var Zf=[{string.Join(",", rotated)}];return Zf;}}var S=[{arithmetic}];"
               + "var Zb={D:0x1};(function(k){var Zb={k:0x12d,D:0x107,C:0x109};"
               + "var E=ZJ(Zb.D)+ZJ(Zb.C)+ZJ(0x10a)+ZJ(271)+'ef';})();";
    }

    private static string Encode(string value)
    {
        return string.Concat(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Select(character =>
            char.IsAsciiLetterUpper(character) ? char.ToLowerInvariant(character)
            : char.IsAsciiLetterLower(character) ? char.ToUpperInvariant(character)
            : character));
    }

    private static string Page(string ticket, string sourcesUrl)
    {
        var config = $$"""
            window.__BB_PLAYER__ = { ticket: "{{ticket}}", sourcesUrl: "{{sourcesUrl}}" };
            """;
        var key = new byte[] { 5, 17, 42, 99 };
        var data = Encoding.UTF8.GetBytes(config);
        var encoded = data.Select((value, index) => (byte)(value ^ key[index % key.Length]));

        return $"<html><script src=\"{BundlePath}\"></script><script>(function(){{var k=[{string.Join(",", key)}],d=[{string.Join(",", encoded)}],s=\"\",i;for(i=0;i<d.length;i++){{s+=String.fromCharCode(d[i]^k[i%k.length]);}}try{{(0,eval)(decodeURIComponent(escape(s)));}}catch(e){{}}}})();</script></html>";
    }

    private sealed class FakeUpstream : HttpMessageHandler
    {
        private readonly List<string> _asked = [];

        public IReadOnlyList<string> Asked => _asked;

        public string Sources { get; init; } =
            """{"ok":true,"servers":[{"id":"s1","label":"Sirius","quality":"FULL HD","source_url":"token-1"},{"id":"s2","label":"Markab","quality":"FULL HD","source_url":"token-2"}]}""";

        public bool FirstServerPlays { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.ToString();
            lock (_asked) _asked.Add(url);

            if (url.StartsWith("https://bingeapi.test/embed/", StringComparison.Ordinal))
                return Task.FromResult(Text(Page(Ticket, "/api/player/sources")));

            if (url == $"https://bingeapi.test{BundlePath}") return Task.FromResult(Text(Bundle(3)));

            if (url is "https://bingeapi.test/api/player/sources")
            {
                Assert.Equal("1", Header(request, "X-BB-Player"));
                Assert.Equal(Ticket, Header(request, "X-BB-Ticket"));

                return Task.FromResult(Text(Sources));
            }

            if (url.Contains("token-1", StringComparison.Ordinal) && !FirstServerPlays)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

            if (url.Contains("token-", StringComparison.Ordinal))
                return Task.FromResult(Text(
                    """{"ok":true,"url":"https://cdn.test/master.m3u8","type":"hls","quality":"FULL HD","subtitles":[{"label":"English","lang":"en","url":"https://sub.test/en.vtt"},{"label":"German","lang":"de","url":"https://sub.test/de.vtt"}]}"""));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
        }

        private static string? Header(HttpRequestMessage request, string name)
        {
            return request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        }

        private static HttpResponseMessage Text(string body)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
        }
    }
}
