using System.Text.RegularExpressions;

namespace CibMedia.Playback.Providers.VideoDb;

// The one place that knows both the sentinel scheme and the shape of a session-gated master. A
// gated master (cdn3 /vdb-stream/v2/<code>/master.m3u8, 403 to everyone) is replaced at parse time
// with videodb-session://<code>?quality=start; the head resolves that to a live stream when it
// plays. Nothing above this file names the scheme or the cdn3 shape.
internal static partial class VideoDbSessionUri
{
    private const string Scheme = "videodb-session://";

    public const string StartQuality = "start";

    public static string Mint(string code, string quality)
    {
        return $"{Scheme}{code}?quality={quality}";
    }

    public static bool IsSession(string? url)
    {
        return url is not null && url.StartsWith(Scheme, StringComparison.Ordinal);
    }

    public static (string Code, string Quality) Parse(string url)
    {
        var rest = url.AsSpan(Scheme.Length);
        var query = rest.IndexOf('?');
        if (query < 0) return (rest.ToString(), StartQuality);

        var code = rest[..query].ToString();
        var quality = StartQuality;

        foreach (var part in rest[(query + 1)..].ToString().Split('&'))
        {
            if (part.StartsWith("quality=", StringComparison.Ordinal))
                quality = part["quality=".Length..];
        }

        return (code, quality);
    }

    // The 16-hex asset id the handshake keys on, or null for any other .m3u8 (an old or ungated
    // master is left to play as its own url). The shape is the provider player's own: it parses
    // /vdb-stream/v2/<16hex>/ and nothing else.
    public static string? TryReadCode(string masterFileUrl)
    {
        var match = GatedMasterRegex().Match(masterFileUrl);

        return match.Success ? match.Groups["code"].Value : null;
    }

    [GeneratedRegex(@"videodb\.online/vdb-stream/v2/(?<code>[0-9a-f]{16})/", RegexOptions.IgnoreCase)]
    private static partial Regex GatedMasterRegex();
}
