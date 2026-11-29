using System.Text.Json;
using CibMedia.Playback;
using Microsoft.Extensions.DependencyInjection;

namespace CibMedia.Core.Infrastructure.Playback;

// A fetched document is kept only if the registration the next launch runs accepts it. Anything
// weaker leaves a box that starts, reads what was written, and throws before it draws a screen —
// with no way left to send it a correction.
public static class PlaybackDocument
{
    public static bool IsUsable(string json)
    {
        return Refusal(json) is null;
    }

    // Why that registration would refuse the document, naming the field where it can; null when it
    // would not.
    public static string? Refusal(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<PlaybackOptions>(json, JsonSerializerOptions.Web) is not { } options)
            {
                return "the document is empty.";
            }

            new ServiceCollection().AddPlayback(options);

            return null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return exception.Message;
        }
    }

    // The updater proved the fetched document against the build that fetched it, and an upgrade
    // replaces that build: a field the new one requires would stop it at launch, before its updater
    // could write a document that carries the field. So launch proves it again.
    public static string Choose(string? fetched, string shipped)
    {
        return fetched is not null && IsUsable(fetched) ? fetched : shipped;
    }
}
