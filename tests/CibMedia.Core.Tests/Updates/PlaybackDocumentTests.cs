using System.Text.Json.Nodes;
using CibMedia.Core.Infrastructure.Playback;
using Xunit;

namespace CibMedia.Core.Tests.Updates;

public sealed class PlaybackDocumentTests
{
    private const string Complete = """
        {
          "videoDb": { "enabled": true, "hosts": ["videodb.test"], "sessionHost": "session.test", "embedOrigin": "https://embed.test" },
          "xpass": { "enabled": true, "playerHost": "play.test", "subtitleHost": "sub.test" },
          "liveball": {
            "enabled": true,
            "pageHosts": ["liveball.test"],
            "keyPages": ["https://liveball.test/news/ufc"]
          },
          "bingeApi": { "enabled": true, "host": "bingeapi.test" }
        }
        """;

    private static readonly string Shipped = Complete.Replace("videodb.test", "shipped.test");

    [Fact]
    public void A_document_the_next_launch_would_accept_is_kept()
    {
        Assert.True(PlaybackDocument.IsUsable(Complete));
    }

    [Fact]
    public void A_stack_turned_off_still_has_to_be_described()
    {
        Assert.True(PlaybackDocument.IsUsable(Complete.Replace("\"enabled\": true", "\"enabled\": false")));
    }

    [Theory]
    [InlineData("\"hosts\": [\"videodb.test\"]", "\"hosts\": []")]
    [InlineData("\"playerHost\": \"play.test\"", "\"playerHost\": \"\"")]
    [InlineData("\"pageHosts\": [\"liveball.test\"]", "\"pageHosts\": [\" \"]")]
    [InlineData("\"https://liveball.test/news/ufc\"", "\"http://liveball.test/news/ufc\"")]
    [InlineData("\"sessionHost\": \"session.test\"", "\"sessionHost\": \"https://session.test\"")]
    [InlineData("\"embedOrigin\": \"https://embed.test\"", "\"embedOrigin\": \"embed.test\"")]
    [InlineData("\"embedOrigin\": \"https://embed.test\"", "\"embedOrigin\": \"https://embed.test/\"")]
    [InlineData("\"embedOrigin\": \"https://embed.test\"", "\"embedOrigin\": \"http://embed.test\"")]
    [InlineData("\"embedOrigin\": \"https://embed.test\"", "\"embedOrigin\": \"https://user@embed.test\"")]
    [InlineData("\"sessionHost\": \"session.test\"", "\"sessionHost\": \"2001:db8::1\"")]
    [InlineData("\"host\": \"bingeapi.test\"", "\"host\": \"https://bingeapi.test\"")]
    public void A_document_that_would_throw_at_launch_is_refused(string published, string broken)
    {
        Assert.False(PlaybackDocument.IsUsable(Complete.Replace(published, broken)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("{ \"videoDb\": { \"hosts\": \"one string, not a list\" } }")]
    public void A_document_that_is_not_one_is_refused(string json)
    {
        Assert.False(PlaybackDocument.IsUsable(json));
    }

    [Fact]
    public void A_refusal_names_the_field_that_caused_it()
    {
        var withoutSessionHost = Complete.Replace("\"sessionHost\": \"session.test\", ", "");

        Assert.Contains("videoDb.sessionHost", PlaybackDocument.Refusal(withoutSessionHost));
    }

    [Fact]
    public void A_fetched_document_this_build_accepts_is_read_at_launch()
    {
        Assert.Equal(Complete, PlaybackDocument.Choose(Complete, Shipped));
    }

    [Fact]
    public void A_fetched_document_an_upgrade_outgrew_gives_way_to_the_shipped_one()
    {
        var fetchedBeforeSessions = Complete.Replace(
            ", \"sessionHost\": \"session.test\", \"embedOrigin\": \"https://embed.test\"",
            "");

        Assert.Equal(Shipped, PlaybackDocument.Choose(fetchedBeforeSessions, Shipped));
    }

    [Fact]
    public void With_nothing_fetched_the_shipped_document_is_read()
    {
        Assert.Equal(Shipped, PlaybackDocument.Choose(null, Shipped));
    }

    [Fact]
    public void The_document_the_apk_ships_registers()
    {
        Assert.True(PlaybackDocument.IsUsable(File.ReadAllText(RepositoryFile("src/CibMedia.Playback/playback.json"))));
    }

    // Main publishes this block to every box, and a box on this build ignores one it refuses.
    [Fact]
    public void The_block_main_publishes_registers()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(RepositoryFile("manifest.json")))!;

        Assert.True(PlaybackDocument.IsUsable(manifest["playback"]!.ToJsonString()));
    }

    private static string RepositoryFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "CibMedia.slnx"))) return Path.Combine(directory.FullName, relativePath);
        }

        throw new InvalidOperationException("No repository root above the test assembly.");
    }
}
