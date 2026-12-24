namespace CibMedia.Playback.Providers.BingeApi;

// Stands in for a server whose link has not been asked for: bingeapi-server://<title path>?label=<label>.
// It names the title rather than carrying the server's token, so it outlives the ticket that token
// belongs to.
internal static class BingeApiServerUri
{
    private const string Scheme = "bingeapi-server://";
    private const string LabelQuery = "?label=";

    public static string Mint(string path, string label)
    {
        return $"{Scheme}{path}{LabelQuery}{Uri.EscapeDataString(label)}";
    }

    public static bool IsServer(string? url)
    {
        return url is not null && url.StartsWith(Scheme, StringComparison.Ordinal);
    }

    public static (string Path, string Label) Parse(string url)
    {
        var query = url.IndexOf(LabelQuery, StringComparison.Ordinal);

        return query < 0
            ? throw new FormatException($"'{url}' names no bingeapi server.")
            : (url[Scheme.Length..query], Uri.UnescapeDataString(url[(query + LabelQuery.Length)..]));
    }
}
