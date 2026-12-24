using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CibMedia.Playback.Providers.VideoDb;

// The one place that knows both the sentinel scheme and the shape of a session-gated master. A
// gated master is replaced at parse time with videodb-session://<code>?quality=start; the head
// resolves that to a live stream when it plays. Nothing above this file names the scheme or a
// gated shape.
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

    // The 16-hex asset id the handshake keys on, or null for any other .m3u8 (an ungated master is
    // left to play as its own url). Both shapes are the provider player's own: one names the id, the
    // other names a folder whose playlists load for anyone while its keys 404 outside a session.
    public static string? TryReadCode(string masterFileUrl)
    {
        var gated = GatedMasterRegex().Match(masterFileUrl);
        if (gated.Success) return gated.Groups["code"].Value;

        var folder = GatedFolderRegex().Match(masterFileUrl);

        return folder.Success ? CodeOf(folder.Groups["folder"].Value) : null;
    }

    // The player's own derivation: the first eight bytes of the folder name's SHA-256.
    private static string CodeOf(string folder)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(folder)).AsSpan(0, 8));
    }

    [GeneratedRegex(@"videodb\.online/vdb-stream/v2/(?<code>[0-9a-f]{16})/", RegexOptions.IgnoreCase)]
    private static partial Regex GatedMasterRegex();

    [GeneratedRegex(@"videodb\.stream/s/down/(?<folder>[0-9a-f]{32}(?:_v[0-9]+|_locked_[0-9a-f]{32})?)/master\.m3u8")]
    private static partial Regex GatedFolderRegex();
}
