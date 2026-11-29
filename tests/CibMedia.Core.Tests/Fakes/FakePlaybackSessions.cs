using CibMedia.Core.Abstractions;
using CibMedia.Core.Playback;

namespace CibMedia.Core.Tests.Fakes;

// Fails each call with the next queued fault until none are left, then grants; counts the calls.
public sealed class FakePlaybackSessions(params Exception[] faults) : IPlaybackSessions
{
    public static readonly PlaybackSession Granted = new(
        "https://session.test/native/s/g?quality=start&format=.m3u8",
        new Dictionary<string, string>(),
        [],
        TimeSpan.FromMinutes(14),
        "handle");

    private readonly Queue<Exception> _faults = new(faults);

    public int Calls { get; private set; }

    public Action? OnCall { get; init; }

    public bool Owns(string url)
    {
        return true;
    }

    public Task<PlaybackSession> OpenAsync(string url, CancellationToken ct)
    {
        return Answer();
    }

    public Task<PlaybackSession> RenewAsync(PlaybackSession previous, CancellationToken ct)
    {
        return Answer();
    }

    private Task<PlaybackSession> Answer()
    {
        Calls++;
        OnCall?.Invoke();

        return _faults.TryDequeue(out var fault)
            ? Task.FromException<PlaybackSession>(fault)
            : Task.FromResult(Granted);
    }
}
