using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CibMedia.Playback.Providers.BingeApi.Models;

namespace CibMedia.Playback.Providers.BingeApi;

// The player config is an XOR-obfuscated inline script that evals a window assignment. Only the
// ticket and sources path are read from it, so the script is decoded rather than executed.
internal static partial class BingeApiPage
{
    public static BingeApiPlayerConfig? Read(string html)
    {
        foreach (Match script in ScriptRegex().Matches(html))
        {
            var payload = ConfigRegex().Match(script.Groups["body"].Value);
            if (!payload.Success) continue;

            var decoded = Decode(payload.Groups["key"].Value, payload.Groups["data"].Value);
            if (decoded is null) continue;

            var text = Encoding.UTF8.GetString(decoded);
            if (!text.Contains("__BB_PLAYER__", StringComparison.Ordinal)) continue;

            var ticket = TicketRegex().Match(text).Groups["value"].Value;
            var sourcesUrl = SourcesUrlRegex().Match(text).Groups["value"].Value;

            return ticket.Length is 0 || sourcesUrl.Length is 0
                ? null
                : new BingeApiPlayerConfig(ticket, sourcesUrl, ReadBundleUrl(html));
        }

        return null;
    }

    private static string? ReadBundleUrl(string html)
    {
        var bundle = BundleRegex().Match(html);

        return bundle.Success ? WebUtility.HtmlDecode(bundle.Groups["url"].Value) : null;
    }

    private static byte[]? Decode(string keyText, string dataText)
    {
        var key = Parse(keyText);
        var data = Parse(dataText);
        if (key.Length is 0 || data.Length is 0) return null;

        var bytes = new byte[data.Length];
        for (var index = 0; index < bytes.Length; index++)
            bytes[index] = (byte)(data[index] ^ key[index % key.Length]);

        return bytes;
    }

    private static int[] Parse(string text)
    {
        return
        [
            .. text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse)
        ];
    }

    [GeneratedRegex(@"<script[^>]*>(?<body>[\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"<script[^>]*\bsrc=""(?<url>[^""]*/player\.bundle[^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex BundleRegex();

    [GeneratedRegex(@"var k=\[(?<key>[\d\s,]+)\],d=\[(?<data>[\d\s,]+)\]")]
    private static partial Regex ConfigRegex();

    [GeneratedRegex(@"ticket:\s*""(?<value>[^""]+)""")]
    private static partial Regex TicketRegex();

    [GeneratedRegex(@"sourcesUrl:\s*""(?<value>[^""]+)""")]
    private static partial Regex SourcesUrlRegex();
}
