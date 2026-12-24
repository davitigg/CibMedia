using System.Globalization;
using CibMedia.Core.Abstractions;
using CibMedia.Core.Common;
using CibMedia.Core.Playback;

namespace CibMedia.Core.Infrastructure.Playback;

// One port over every gateway that grants streams. A url finds its gateway by who owns it; a
// session has no url left to ask about, so its handle leads with the gateway that granted it.
public sealed class RoutedPlaybackSessions(params IReadOnlyList<IPlaybackSessions> gateways) : IPlaybackSessions
{
    public bool Owns(string url)
    {
        return gateways.Any(gateway => gateway.Owns(url));
    }

    public async Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
    {
        var index = gateways.FindIndex(gateway => gateway.Owns(url));
        if (index < 0) throw new ArgumentException("No gateway grants this url.", nameof(url));

        return Route(index, await gateways[index].OpenAsync(url, ct).ConfigureAwait(false));
    }

    public async Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
    {
        var parts = previous.Handle.Split('\n', 2);
        var index = int.Parse(parts[0], CultureInfo.InvariantCulture);

        return Route(
            index,
            await gateways[index].RenewAsync(previous with { Handle = parts[1] }, ct).ConfigureAwait(false));
    }

    private static PlaybackSession Route(int index, PlaybackSession session)
    {
        return session with { Handle = string.Create(CultureInfo.InvariantCulture, $"{index}\n{session.Handle}") };
    }
}
