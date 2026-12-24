using CibMedia.Playback.Providers.VideoDb;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class VideoDbSessionUriTests
{
    [Fact]
    public void Mints_and_parses_a_sentinel_round_trip()
    {
        var url = VideoDbSessionUri.Mint("cbfa7f87bb3723a1", "start");

        Assert.Equal("videodb-session://cbfa7f87bb3723a1?quality=start", url);
        Assert.True(VideoDbSessionUri.IsSession(url));

        var (code, quality) = VideoDbSessionUri.Parse(url);
        Assert.Equal("cbfa7f87bb3723a1", code);
        Assert.Equal("start", quality);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://cdn3-videodb.online/vdb-stream/v2/cbfa7f87bb3723a1/master.m3u8")]
    [InlineData("https://cdn3-videodb.online/mp4/movies/x.mp4")]
    public void Recognises_only_the_sentinel_scheme(string? url)
    {
        Assert.False(VideoDbSessionUri.IsSession(url));
    }

    [Theory]
    [InlineData("https://cdn3-videodb.online/vdb-stream/v2/cbfa7f87bb3723a1/master.m3u8", "cbfa7f87bb3723a1")]
    [InlineData("https://cdn3-videodb.online/vdb-stream/v2/f1baf009ddab4f3a/master.m3u8", "f1baf009ddab4f3a")]
    [InlineData("https://s2.videodb.stream/s/down/9a30244aa415448b45373984e270f145/master.m3u8", "cbfa7f87bb3723a1")]
    [InlineData("https://s2.videodb.stream/s/down/cc379f50bb7181c82a416b31d2992116/master.m3u8", "5ffec5e89728a62e")]
    [InlineData("https://s2.videodb.stream/s/down/cc379f50bb7181c82a416b31d2992116_v2/master.m3u8", "700bff4391189cb9")]
    public void Reads_the_asset_code_from_a_gated_master(string master, string code)
    {
        Assert.Equal(code, VideoDbSessionUri.TryReadCode(master));
    }

    [Theory]
    [InlineData("https://cdn3-videodb.online/hls/down/9a30244aa415448b45373984e270f145/master.m3u8")]
    [InlineData("https://cdn3-videodb.online/mp4/dubbed/release/Inception_2010/Inception_2010_GEO_SD.mp4")]
    [InlineData("https://s2.videodb.stream/m/movies/12_22/Inception_2010/Inception_2010_ENG_HD.mp4")]
    [InlineData("https://example.com/other/master.m3u8")]
    public void Reads_no_code_from_anything_but_a_gated_master(string url)
    {
        Assert.Null(VideoDbSessionUri.TryReadCode(url));
    }
}
