using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CibMedia.Playback.Providers.VideoDb;

// A grant serves one master per quality, each holding a single variant over the same audio groups
// and the same segment cuts. Joined into one master they are an ordinary adaptive stream.
internal static partial class VideoDbQualities
{
    private const string VariantTag = "#EXT-X-STREAM-INF:";

    public static IReadOnlyList<string> ReadLabels(string json)
    {
        var labels = JsonSerializer.Deserialize<string[]>(json) ?? [];

        return [.. labels.Where(label => label is not null && LabelRegex().IsMatch(label))];
    }

    // Null when no master carries a variant.
    public static string? Join(IReadOnlyList<string> masters)
    {
        var joined = masters.FirstOrDefault(master => ReadVariants(master).Any());
        if (joined is null) return null;

        var rest = masters.Where(master => master != joined).SelectMany(ReadVariants);

        return string.Join('\n', [joined.TrimEnd(), .. rest]) + "\n";
    }

    // The joined master exists nowhere to be fetched from, so it travels in its own url.
    public static string ToDataUrl(string master)
    {
        return $"data:application/vnd.apple.mpegurl;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(master))}";
    }

    private static IEnumerable<string> ReadVariants(string master)
    {
        var lines = master.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var index = 0; index + 1 < lines.Length; index++)
            if (lines[index].StartsWith(VariantTag, StringComparison.Ordinal) && !lines[index + 1].StartsWith('#'))
                yield return $"{lines[index]}\n{lines[index + 1]}";
    }

    [GeneratedRegex(@"\A[1-9]\d{0,4}p\z")]
    private static partial Regex LabelRegex();
}
