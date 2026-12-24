using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CibMedia.Playback.Models;
using CibMedia.Playback.Providers;

namespace CibMedia.Playback.Providers.VideoDb;

// The handshake the service's own player runs in "native" mode: no per-segment keys, only a ticket
// and a session that hands back a playable master. Everything here is pure so it tests off a
// device; VideoDbSessionClient does the I/O around it.
internal static partial class VideoDbHandshake
{
    private const string NativeMode = "n";

    // Relaxed so the bytes match the player's own JSON.stringify: the default encoder turns '+' in a
    // ticket into +, which parses back the same but is not what the service sees from a browser.
    // These go in an HTTP header and a JSON body, never HTML, so relaxing is safe here.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Floor so a session already near expiry does not drive a tight renewal loop.
    private static readonly TimeSpan MinRenew = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, string> SidecarLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = PlaybackLanguages.English,
        ["rus"] = PlaybackLanguages.Russian,
        ["geo"] = PlaybackLanguages.Georgian,
        ["kat"] = PlaybackLanguages.Georgian
    };

    // Uncompressed P-256 point 0x04 || X || Y as lowercase hex, the shape the player sends as its
    // "point". No shared secret is derived: native mode authenticates the ticket, not the media.
    public static string PublicPointHex(ECDiffieHellman keypair)
    {
        var q = keypair.ExportParameters(false).Q;

        var point = new byte[65];
        point[0] = 0x04;
        CopyField(q.X!, point, 1);
        CopyField(q.Y!, point, 33);

        return Convert.ToHexStringLower(point);
    }

    public static string TicketHeaderJson(string code, string pointHex, string? previousId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("asset", code);
            writer.WriteString("point", pointHex);
            writer.WriteString("id", previousId ?? string.Empty);
            writer.WriteString("mode", NativeMode);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SessionBodyJson(string ticket)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("ticket", ticket);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string? ParseTicket(string json)
    {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.TryGetProperty("ticket", out var ticket)
               && ticket.ValueKind == JsonValueKind.String
            ? ticket.GetString()
            : null;
    }

    public static VideoDbSession ParseSession(
        string json,
        string code,
        string quality,
        string point,
        IReadOnlyDictionary<string, string> headers,
        TimeSpan renewLead)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var video = root.GetProperty("video").GetString()
                    ?? throw new InvalidOperationException("videodb session carried no asset id.");

        if (!string.Equals(video, code, StringComparison.Ordinal))
            throw new InvalidOperationException($"videodb session answered for {video}, not {code}.");

        var id = root.GetProperty("id").GetString()
                 ?? throw new InvalidOperationException("videodb session carried no id.");

        var master = root.GetProperty("master").GetString()
                     ?? throw new InvalidOperationException("videodb session carried no master.");

        var renewIn = RenewInFrom(
            root.GetProperty("expires").GetInt64(),
            root.GetProperty("serverTime").GetInt64(),
            renewLead);

        return new VideoDbSession(
            video,
            id,
            quality,
            point,
            master,
            PlayUrl(master, quality),
            headers,
            ReadSidecarSubtitles(root),
            renewIn);
    }

    // The master is usually bare, but join with '&' when it already carries a query so a signed
    // master cannot turn into a double-'?' url the stream host rejects.
    public static string PlayUrl(string master, string quality)
    {
        var separator = master.Contains('?') ? '&' : '?';

        return $"{master}{separator}quality={quality}&format=.m3u8";
    }

    public static string QualityListUrl(string master)
    {
        return $"{master}{(master.Contains('?') ? '&' : '?')}quality=list";
    }

    // Server fields only. The device clock drifts on the emulator and is never consulted — not for
    // cert validity and not for renewal timing.
    public static TimeSpan RenewInFrom(long expiresUnixSeconds, long serverTimeMs, TimeSpan lead)
    {
        var lifetime = TimeSpan.FromMilliseconds(expiresUnixSeconds * 1000 - serverTimeMs);
        var renew = lifetime - lead;

        return renew < MinRenew ? MinRenew : renew;
    }

    private static List<PlaybackSubtitle> ReadSidecarSubtitles(JsonElement root)
    {
        if (!root.TryGetProperty("sidecars", out var sidecars) || sidecars.ValueKind != JsonValueKind.Object)
            return [];

        var parsed = new List<PlaybackSubtitle>();

        foreach (var sidecar in sidecars.EnumerateObject())
        {
            var match = SidecarSubtitleRegex().Match(sidecar.Name);
            var url = sidecar.Value.ValueKind == JsonValueKind.String ? sidecar.Value.GetString() : null;

            if (!match.Success || string.IsNullOrEmpty(url)) continue;
            if (!SidecarLanguages.TryGetValue(match.Groups["lang"].Value, out var language)) continue;

            parsed.Add(new PlaybackSubtitle(
                PlaybackLanguages.Name(language)!,
                language,
                WithFormatHint(url, Path.GetExtension(sidecar.Name))));
        }

        return parsed;
    }

    // A sidecar url is signed and opaque, so nothing in it says it is WebVTT and the player would
    // drop it. The service's own player hints it the way it hints the master — a trailing
    // format=.vtt taken from the sidecar's name — so the url fetched is the one a browser fetches.
    private static string WithFormatHint(string url, string extension)
    {
        if (string.IsNullOrEmpty(extension)) return url;

        var separator = url.Contains('?') ? '&' : '?';

        return $"{url}{separator}format={extension}";
    }

    private static void CopyField(byte[] value, byte[] destination, int offset)
    {
        // Named-curve exports are already the field size (32); left-pad defensively so a trimmed
        // leading zero cannot shift the point.
        value.CopyTo(destination, offset + 32 - value.Length);
    }

    [GeneratedRegex(@"subtitle_(?<lang>[a-z]{3})", RegexOptions.IgnoreCase)]
    private static partial Regex SidecarSubtitleRegex();
}
