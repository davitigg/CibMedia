using System.Text.Json;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers.VideoDb;
using CibMedia.Playback.Providers.VideoDb.Models;
using Xunit;

namespace CibMedia.Core.Tests.Playback;

public sealed class VideoDbPlaylistParserTests
{
    private const string Hls = "https://cdn3-videodb.online/hls/down/9a30244aa415448b45373984e270f145";

    private const string HlsMovie =
        $$"""
          [{"title":"მატრიცა","id":"movie-603","file":"{{Hls}}/master.m3u8","thumbnails":"{{Hls}}/thumbnails.vtt","subtitle":"[eng]{{Hls}}/Subtitles/subtitle_eng_4.vtt,[rus]{{Hls}}/Subtitles/subtitle_rus_5.vtt"}]
          """;

    private const string Mp4 = "https://cdn3-videodb.online/mp4";

    private const string PackedFile =
        $"[SD]{{ქართული}}{Mp4}/Inception_GEO_SD.mp4;{{Русский}}{Mp4}/Inception_RUS_HD.mp4;{{English}}{Mp4}/Inception_ENG_HD.mp4," +
        $"[HD]{{ქართული}}{Mp4}/Inception_GEO_HD.mp4;{{Русский}}{Mp4}/Inception_RUS_HD.mp4;{{English}}{Mp4}/Inception_ENG_HD.mp4";

    [Fact]
    public void Reads_an_hls_master_as_one_stream_with_its_subtitles()
    {
        var entry = Assert.Single(JsonSerializer.Deserialize<List<VideoDbEntry>>(HlsMovie, JsonSerializerOptions.Web)!);

        var stream = Assert.IsType<HlsStream>(Assert.Single(VideoDbPlaylistParser.ParseStreams(entry.File)));
        var subtitles = VideoDbPlaylistParser.ParseSubtitles(entry.Subtitle);

        Assert.Equal($"{Hls}/master.m3u8", stream.Url);
        Assert.Equal(
            [
                new PlaybackSubtitle("English", "en", $"{Hls}/Subtitles/subtitle_eng_4.vtt"),
                new PlaybackSubtitle("Russian", "ru", $"{Hls}/Subtitles/subtitle_rus_5.vtt")
            ],
            subtitles);
    }

    [Fact]
    public void Reads_a_packed_file_as_one_stream_per_distinct_file_georgian_first()
    {
        var streams = VideoDbPlaylistParser.ParseStreams(PackedFile).Cast<ProgressiveStream>();

        Assert.Equal(
            [
                ("Georgian HD", $"{Mp4}/Inception_GEO_HD.mp4"),
                ("Georgian SD", $"{Mp4}/Inception_GEO_SD.mp4"),
                ("English HD", $"{Mp4}/Inception_ENG_HD.mp4"),
                ("Russian HD", $"{Mp4}/Inception_RUS_HD.mp4")
            ],
            streams.Select(stream => (stream.Label, stream.Url)));
    }

    [Fact]
    public void Drops_subtitles_in_languages_the_app_does_not_ship()
    {
        Assert.Empty(VideoDbPlaylistParser.ParseSubtitles($"[fre]{Hls}/Subtitles/subtitle_fre_6.vtt"));
    }
}
