using System.Text.Json;
using Android.Content;
using Android.Util;
using CibMedia.Core.Infrastructure.Playback;
using CibMedia.Playback;

namespace CibMedia.AndroidTv.Platform;

// playback.json as the box sees it: one the updater wrote that this build accepts, else the one the
// apk shipped with.
internal static class PlaybackConfig
{
    private const string Name = "playback.json";

    public static PlaybackOptions Read(Context context)
    {
        var fetched = Fetched(context);
        var json = PlaybackDocument.Choose(fetched, Shipped(context));

        if (fetched is not null && !ReferenceEquals(json, fetched))
        {
            Log.Warn(
                "CibMedia",
                $"The updater's {Name} does not register under this build ({PlaybackDocument.Refusal(fetched)}); the shipped one is read until the manifest catches up.");
        }

        return JsonSerializer.Deserialize<PlaybackOptions>(json, JsonSerializerOptions.Web)
               ?? throw new InvalidOperationException($"{Name} is empty.");
    }

    // Written whole under another name and moved into place, so a download cut halfway through
    // cannot become the document the next launch reads. False when what arrived is not one.
    public static bool Write(Context context, string json)
    {
        var path = Path.Combine(context.FilesDir!.AbsolutePath, Name);

        if (Fetched(context) == json) return false;

        if (!PlaybackDocument.IsUsable(json)) return false;

        var pending = path + ".pending";

        System.IO.File.WriteAllText(pending, json);
        System.IO.File.Move(pending, path, overwrite: true);

        return true;
    }

    // Unreadable is treated as absent, so launch reads the shipped document and Write replaces the
    // file rather than failing on it: a launch that throws here never reaches the updater.
    private static string? Fetched(Context context)
    {
        var path = Path.Combine(context.FilesDir!.AbsolutePath, Name);

        try
        {
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn("CibMedia", $"The updater's {Name} could not be read and counts as absent: {exception.Message}");

            return null;
        }
    }

    private static string Shipped(Context context)
    {
        using var reader = new StreamReader(context.Assets!.Open(Name));

        return reader.ReadToEnd();
    }
}
