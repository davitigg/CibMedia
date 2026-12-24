using _Microsoft.Android.Resource.Designer;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Util;
using Android.Views;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.UI;
using Bumptech.Glide;
using CibMedia.Core.Abstractions;
using CibMedia.Core.Common;
using CibMedia.Core.Playback;
using CibMedia.Core.Presentation.Playback;
using CibMedia.AndroidTv.App;
using CibMedia.AndroidTv.Design;
using CibMedia.AndroidTv.Platform;
using CibMedia.AndroidTv.Playback;
using Microsoft.Extensions.DependencyInjection;

namespace CibMedia.AndroidTv.Activities;

// Its own Activity: playback needs its own window flags, theme and back-stack behaviour.
[Activity(
    Theme = "@style/Theme.CibMedia.Playback",
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class PlaybackActivity : Activity
{
    // What run.ps1 filters logcat on.
    private const string LogTag = "CibMedia";

    private static readonly TimeSpan AutoCloseDelay = TimeSpan.FromSeconds(3);

    // Below this a session says nothing about where the user is in a title: a brief accidental
    // stop must not overwrite real progress, and seeking to the end must not roll it forward.
    private static readonly TimeSpan MinimumSessionForProgress = TimeSpan.FromMinutes(2);

    // A recovery is only worth doing while reloads keep playing: a lapsed session recovers and
    // advances far past this, a stream broken for another reason reloads to the same spot. Once a
    // reload buys less than this, the stream is treated as exhausted, not merely out of session.
    private const long RecoveryProgressFloorMs = 2000;

    private PlaybackArgs? _args;
    private IPlaybackPreferences? _preferences;

    // The dubs to start in, best first, shared by the progressive pick and ExoPlayer's own
    // choice within an HLS stream.
    private IReadOnlyList<string> _languages = [];
    private bool _onScreen;
    private DateTimeOffset? _playbackStartedAt;
    private IExoPlayer? _player;
    private PlayerView? _playerView;
    private bool _progressSaved;
    private ImageButton? _providerButton;
    private ImageButton? _streamsButton;

    // Kept so returning from the background replays it rather than resolving again.
    private PlayableStream? _stream;

    // The subtitle picked on the stream now playing, and whether the player now up has been given
    // it. Kept for one reason: the player is released every time the box leaves the screen, and
    // Media3's own record of the pick goes with it.
    private SubtitleChoice? _subtitle;
    private bool _subtitleApplied;

    // Labels that failed this sitting, so a fallback tries each of a provider's streams once.
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    // A remote command can arrive while the one before it is still resolving.
    private readonly CancellationScope _resolving = new(CancellationToken.None);

    // The live grant for a session stream, and the one-at-a-time scope its renewal loop runs under:
    // a recovery cancels and restarts the renewal loop through it.
    private PlaybackSession? _liveSession;
    private readonly CancellationScope _sessionScope = new(CancellationToken.None);

    // Whether the current stream's handshake gave up, which leaves no player; a pending handshake
    // leaves none either, and must not be mistaken for one to try again.
    private bool _sessionOpenFailed;

    // The position the last recovery reloaded from, so one that buys no progress is not tried again
    // forever. -1 until the current stream's first recovery.
    private long _recoveredFrom = -1;

    // The title's length as this player last knew it: a recovery reload reads as unknown until its
    // playlists load, and leaving then must still save the sitting.
    private long _knownDurationMs;

    private PlaybackTitleView? _titleView;

    private static IPlaybackSessions Sessions => AppServices.Provider.GetRequiredService<IPlaybackSessions>();

    protected override void AttachBaseContext(Context? @base)
    {
        base.AttachBaseContext(ScaledContext.Wrap(@base));
    }

    // Back closes the controls first and the player only once they are closed.
    public override void OnBackPressed()
    {
        if (_playerView?.IsControllerFullyVisible == true)
        {
            _playerView.HideController();
            return;
        }

        Close();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        AppServices.Initialise(this);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        // A browsed session leaves ~90MB of posters in Glide's native cache, which the decoder
        // then competes with on a 1GB box. Nothing here is a poster.
        Glide.Get(this).ClearMemory();

        _args = PlaybackArgs.ReadFrom(Intent);

        if (_args is null)
        {
            Finish();
            return;
        }

        _preferences = AppServices.Provider.GetRequiredService<IPlaybackPreferences>();
        _languages = LanguageOrder.Of(_preferences.PreferredLanguage, DeviceLanguages.Codes(this));

        SetContentView(BuildContent(_args));

        _ = StartAsync(_args);
    }

    // SingleTask, so a second command while the player is up arrives here rather than as another
    // Activity: without this the Intent is dropped and the box goes on playing what it already
    // had. Nothing is torn down here — StartAsync commits only once it has a stream to switch to.
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);

        if (PlaybackArgs.ReadFrom(intent) is not { } args) return;

        Intent = intent;

        _ = StartAsync(args);
    }

    // The player is held only while on screen: these boxes have one hardware decoder between
    // every app.
    protected override void OnStart()
    {
        base.OnStart();

        _onScreen = true;
        StartPlayerIfReady();
    }

    protected override void OnStop()
    {
        _onScreen = false;

        SaveProgress();

        // Read off the player that is about to go: OnStart builds a new one, and Media3's own
        // record of the pick does not outlive the player that was asked for it.
        _subtitle = CurrentSubtitle();
        ReleasePlayer();

        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _resolving.Dispose();
        _sessionScope.Dispose();

        base.OnDestroy();
    }

    private FrameLayout BuildContent(PlaybackArgs args)
    {
        _playerView = new PlayerView(this);
        _playerView.SetShowSubtitleButton(true);

        // Each is inserted at the head of the bar, so Streams, added second, sits left of Provider.
        _providerButton = ControllerButton.AddTo(
            _playerView,
            ResourceConstant.Drawable.ic_provider,
            ResourceConstant.String.action_provider,
            () => _ = ChangeProviderAsync());
        _streamsButton = ControllerButton.AddTo(
            _playerView,
            ResourceConstant.Drawable.ic_playlist_play,
            ResourceConstant.String.action_streams,
            () => _ = ChangeStreamAsync());

        // Media3's buffering spinner defaults to never shown, and only the show_buffering XML
        // attribute moves it, which a PlayerView built in code cannot carry.
        _playerView.SetShowBuffering(PlayerView.ShowBufferingWhenPlaying);

        // Black rather than the app background: letterbox bars are screen edge, and the shutter
        // matches so nothing about the frame changes as playback starts or stops.
        _playerView.SetBackgroundColor(Color.Black);
        _playerView.SetShutterBackgroundColor(Color.Black);

        _titleView = new PlaybackTitleView(this, args.Heading);
        _playerView.SetControllerVisibilityListener(
            new ControllerVisibilityListener(
                visibility => _titleView.Follow(visibility, _playerView.IsControllerFullyVisible)));

        var root = new FrameLayout(this);
        root.AddView(
            _playerView,
            new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent));
        root.AddView(_titleView, PlaybackTitleView.Placement());

        return root;
    }

    // Resolves before it commits, so a command that turns out to have nothing behind it costs
    // the viewer nothing: whatever is playing is only torn down once there is a stream to put
    // in its place.
    private async Task StartAsync(PlaybackArgs args)
    {
        var resolving = await _resolving.NextAsync().ConfigureAwait(true);

        Load<PlayableStream> resolved;
        try
        {
            resolved = await Load
                .RunAsync(
                    ct => AppServices.Provider.GetRequiredService<IStreamProvider>()
                        .ResolveAsync(args.Target, ct),
                    resolving)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Checked rather than left to the token: a superseded resolve runs to completion and would
        // otherwise start the stream the viewer just replaced.
        if (resolving.IsCancellationRequested) return;

        if (resolved is not Load<PlayableStream>.Ready { Value: { } stream })
        {
            Refuse((resolved as Load<PlayableStream>.Failed)?.Error);
            return;
        }

        SaveProgress();
        ReleasePlayer();

        _args = args;
        _playbackStartedAt = null;
        _progressSaved = false;
        _failed.Clear();

        if (_titleView is not null) _titleView.Text = args.Heading;

        // The details page's choice, else the Settings default, else the first the API offered.
        var provider = args.Provider ?? _preferences?.DefaultProvider;

        SetStream(
            stream.ChooseProvider(provider).PreferLanguages(_languages)
                with { ResumePositionMs = args.ResumePositionMs });

        StartPlayerIfReady();
    }

    private void Refuse(AppError? error)
    {
        var message = error?.Kind switch
        {
            AppErrorKind.NotFound => ResourceConstant.String.playback_not_available,
            AppErrorKind.Rejected => ResourceConstant.String.playback_rejected,
            AppErrorKind.Server => ResourceConstant.String.playback_server,
            AppErrorKind.Offline => ResourceConstant.String.playback_offline,
            AppErrorKind.Timeout => ResourceConstant.String.playback_timeout,
            _ => ResourceConstant.String.playback_failed
        };

        Toasts.Show(this, message, ToastLength.Long);

        // A refused switch leaves the running stream alone: only a first command with nothing
        // behind it has an empty screen to close.
        if (_player is null) Finish();
    }

    // Every place that replaces the stream goes through here. A list still open was about the
    // stream before this one: a fallback can land while it shows.
    private void SetStream(PlayableStream stream)
    {
        _stream = stream;

        // Another stream carries its own tracks, named its own way, and a pick made against the
        // one before it means nothing against this one.
        _subtitle = null;
        _recoveredFrom = -1;

        ControllerMenu.Dismiss();
    }

    // Both lists open even with one entry: a button that comes and goes reads as a fault.
    private async Task ChangeProviderAsync()
    {
        if (_stream is not { } stream || _playerView is null || _providerButton is null) return;

        var names = stream.ProviderNames;
        var current = stream.ProviderIndex;

        var picked = await ControllerMenu.ChooseAsync(_playerView, _providerButton, names, current).ConfigureAwait(true);

        if (picked is not { } index) return;

        if (index == current)
        {
            RetryFailedOpen();
            return;
        }

        // The tried labels belong to the provider being left; another provider's streams have
        // earned none of them.
        _failed.Clear();

        Replace(stream.ChooseProvider(names[index]).PreferLanguages(_languages));
    }

    // Every stream of the provider by the API's name for it: a dub and quality, a server, a channel.
    private async Task ChangeStreamAsync()
    {
        if (_stream is not { } stream || _playerView is null || _streamsButton is null) return;

        var labels = stream.Source.Streams.Select(entry => entry.Label).ToList();
        var current = stream.StreamIndex;

        var picked = await ControllerMenu.ChooseAsync(_playerView, _streamsButton, labels, current).ConfigureAwait(true);

        if (picked is not { } index) return;

        if (index == current)
            RetryFailedOpen();
        else
            Replace(stream.ChooseStream(labels[index]));
    }

    // Picking what is already playing changes nothing, but a session that failed to open leaves no
    // player, and picking it again is how it is tried again. It is the same stream, so it is started
    // rather than replaced, and the subtitle the viewer had on it still stands.
    private void RetryFailedOpen()
    {
        if (!_sessionOpenFailed) return;

        _failed.Clear();
        StartPlayerIfReady();
    }

    // ExoPlayer has no notion of the same title from another file, so a switch is a new media
    // item started where the old one was. Progress is saved first: the session clock restarts
    // with the player, and a long sitting must not be lost to a switch. A stream that starts at
    // once reaches the view before the old player is released: clearing the view hides the
    // controls, and Media3 moves focus to Play whenever it shows them again. A session stream has
    // no player until its handshake answers, so the view is cleared instead of left holding, and
    // taking keys for, a released one; its controls come back on Play.
    private void Replace(PlayableStream next)
    {
        if (IsFinishing) return;

        SaveProgress();

        var previous = Detach();

        SetStream(next with { ResumePositionMs = _stream?.ResumePositionMs ?? next.ResumePositionMs });
        StartPlayerIfReady();

        if (_player is null && _playerView is not null) _playerView.Player = null;

        previous?.Release();
    }

    // Resolving and coming on screen arrive in either order; whichever lands second starts it.
    private void StartPlayerIfReady()
    {
        if (!_onScreen || _player is not null || _stream is null) return;

        _sessionOpenFailed = false;

        if (Sessions.Owns(_stream.Current.Url))
            _ = RunSessionAsync(_stream);
        else
            StartPlayer(_stream);
    }

    // A session stream plays from a grant minted on the box, not from its url. Open it off the UI
    // thread, build the player from what it grants, then keep it live until the player goes away.
    // Mirrors StartAsync's supersede discipline: a later start cancels this one's token.
    private async Task RunSessionAsync(PlayableStream stream)
    {
        var token = await _sessionScope.NextAsync().ConfigureAwait(true);

        PlaybackSession session;
        try
        {
            session = await Sessions.OpenAsync(stream.Current.Url, token).ConfigureAwait(true);
        }
        // HttpClient's own timeout is a cancellation too, but one this token never asked for.
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            if (token.IsCancellationRequested) return;

            _sessionOpenFailed = true;
            HandleStreamFailed(resolvable: true);
            return;
        }

        // A teardown or switch during the handshake already moved on.
        if (token.IsCancellationRequested || _player is not null || _stream != stream) return;

        _liveSession = session;
        StartPlayer(session.PlayUrl, isHls: true, session.Headers, session.Subtitles, stream.ResumePositionMs);

        _ = RenewLoopAsync(session, token);
    }

    // Renew on the server's schedule, one chain under one token, without touching the player: what it
    // loads after prepare hangs off the session, which a renewal keeps alive. Measured on the API 28
    // emulator, one load plays 42 min across three renewals, a far seek and a late subtitle pick,
    // while a reload costs the Mi Box 5.3 s of black and silence. RenewIn is a server delta, never
    // the device clock (emulator-clock-TLS trap).
    private async Task RenewLoopAsync(PlaybackSession session, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(session.RenewIn, token).ConfigureAwait(true);
                if (token.IsCancellationRequested || _player is null) return;

                session = await Sessions.RenewAsync(session, token).ConfigureAwait(true);
                if (token.IsCancellationRequested || _player is null) return;

                _liveSession = session;
            }
        }
        // Whatever a superseded renewal throws belongs to a loop that has already been replaced.
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        // The session then lapses at the segment layer, and OnPlaybackFailed recovers it from there.
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Session renewal failed; the session lapses into the recovery path: {Brief(exception)}");
        }
    }

    private enum SessionRecovery
    {
        Reloaded,
        Failed,
        Superseded
    }

    // A session stream's segments 403 once its session lapses, which reaches here as a resolvable IO
    // error. Renew where the host still knows the session and open afresh where it does not (only
    // renewals before expiry have been observed), then reload where the player stopped, rather than
    // spend the provider's fallback on a stream that is not dead. Cancels the proactive loop and
    // restarts it from the recovered grant.
    private async Task<SessionRecovery> RecoverSessionAsync(PlaybackSession live, PlayableStream stream)
    {
        var token = await _sessionScope.NextAsync().ConfigureAwait(true);

        PlaybackSession? recovered = null;

        try
        {
            recovered = await Sessions.RenewAsync(live, token).ConfigureAwait(true);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return SessionRecovery.Superseded;
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Session renewal during recovery failed, opening afresh: {Brief(exception)}");
        }

        if (recovered is null)
        {
            try
            {
                recovered = await Sessions.OpenAsync(stream.Current.Url, token).ConfigureAwait(true);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return SessionRecovery.Superseded;
            }
            catch (Exception exception)
            {
                Log.Warn(LogTag, $"A fresh session failed too: {Brief(exception)}");

                return SessionRecovery.Failed;
            }
        }

        if (token.IsCancellationRequested || _player is null || _stream != stream) return SessionRecovery.Superseded;

        _liveSession = recovered;
        ReloadAt(recovered);
        _ = RenewLoopAsync(recovered, token);

        return SessionRecovery.Reloaded;
    }

    // Swap a recovered grant's url into the player at the current position. The data source already
    // carries the session headers, which no grant changes, so only the item moves.
    private void ReloadAt(PlaybackSession session)
    {
        if (_player is not { } player) return;

        var position = player.CurrentPosition;
        if (player.Duration > 0) _knownDurationMs = player.Duration;

        // Read before the item goes: OnTracksChanged hands the new one this pick, and the last OnStop's
        // would bring back a choice the viewer has since changed.
        _subtitle = CurrentSubtitle();
        _subtitleApplied = false;
        player.SetMediaItem(BuildMediaItem(session.PlayUrl, isHls: true, session.Subtitles), position > 0 ? position : 0);
        player.Prepare();
    }

    private void StartPlayer(PlayableStream stream)
    {
        StartPlayer(
            stream.Current.Url,
            stream.Current.IsHls,
            stream.Source.Headers,
            stream.Source.Subtitles,
            stream.ResumePositionMs);
    }

    private void StartPlayer(
        string url,
        bool isHls,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyList<Subtitle> subtitles,
        long resumePositionMs
    )
    {
        // The descriptor's headers are authoritative: several CDNs 403 ExoPlayer's default
        // user-agent. Accept is added because ExoPlayer's data source sends none, and at least one
        // CDN treats its absence as a bot signal and serves a bogus 200 in place of the manifest.
        var requestHeaders = new Dictionary<string, string>(headers);
        requestHeaders.TryAdd("Accept", "*/*");

        var http = new DefaultHttpDataSource.Factory().SetDefaultRequestProperties(requestHeaders);

        // Over the HTTP one because a session's master can arrive as a data: url.
        var dataSource = new DefaultDataSource.Factory(this, http);

        // The streaming defaults, for every url. ExoPlayer takes a data: one for a file on the box and
        // would let its buffer run down to a second before loading more: a stall every 50 s, measured.
        var loadControl = new DefaultLoadControl.Builder()
            .SetBufferDurationsMs(
                DefaultLoadControl.DefaultMinBufferMs,
                DefaultLoadControl.DefaultMaxBufferMs,
                DefaultLoadControl.DefaultBufferForPlaybackMs,
                DefaultLoadControl.DefaultBufferForPlaybackAfterRebufferMs)!
            .Build();

        _player = new ExoPlayerBuilder(this)
            .SetLoadControl(loadControl)!
            .SetMediaSourceFactory(new DefaultMediaSourceFactory(new PngWrappedDataSourceFactory(dataSource)))!
            .Build();

        _player!.AddListener(new PlayerEventListener(OnPlaybackEnded, OnPlaybackFailed, OnTracksChanged));

        _subtitleApplied = false;

        // The order the progressive pick used, so an HLS stream's Auto lands on the same dub
        // when its playlist has it. Subtitles wait to be picked from the CC menu: a playlist can
        // carry its own text track flagged default, and ExoPlayer would show it unasked.
        _player.TrackSelectionParameters = _player.TrackSelectionParameters!
            .BuildUpon()!
            .SetPreferredAudioLanguages([.. _languages])!
            .SetTrackTypeDisabled(C.TrackTypeText, true)!
            .Build()!;

        _playerView!.Player = _player;

        _player.SetMediaItem(BuildMediaItem(url, isHls, subtitles));

        if (resumePositionMs > 0) _player.SeekTo(resumePositionMs);

        _player.Prepare();
        _player.PlayWhenReady = true;

        _progressSaved = false;
        _playbackStartedAt = DateTimeOffset.UtcNow;
        _knownDurationMs = 0;
    }

    private static MediaItem BuildMediaItem(string url, bool isHls, IReadOnlyList<Subtitle> subtitles)
    {
        return new MediaItem.Builder()
            .SetUri(url)!
            .SetMimeType(isHls ? MimeTypes.ApplicationM3u8 : null)!
            .SetSubtitleConfigurations(SubtitleTracks.For(subtitles))!
            .Build()!;
    }

    // The viewer's pick as it stands. A pick no player has been given yet, with no player up or before
    // its tracks load, is still the viewer's, and the player cannot show it.
    private SubtitleChoice? CurrentSubtitle()
    {
        return _player is not null && (_subtitle is null || _subtitleApplied) ? SubtitleChoice.Of(_player) : _subtitle;
    }

    // The first chance to hand a new player the pick the last one was carrying: a track can only
    // be overridden once the player has read it. Applied once, because setting the parameters
    // announces the very change this answers.
    private void OnTracksChanged(Tracks? tracks)
    {
        if (_subtitleApplied || _subtitle is null || _player is not { } player) return;

        _subtitleApplied = _subtitle.ApplyTo(player, tracks);
    }

    // Saved before the player is released: OnStop runs after Finish, and by then there is no
    // player to read the position off. SaveProgress is guarded against running twice.
    private void Close()
    {
        SaveProgress();

        ReleasePlayer();
        Finish();
    }

    // Saving starts here rather than in OnStop: a finished episode's save costs a catalog
    // round-trip to find the next one, and OnStop races the details page underneath coming
    // back into view.
    private async void OnPlaybackEnded()
    {
        SaveProgress();

        await Task.Delay(AutoCloseDelay).ConfigureAwait(true);

        if (!IsFinishing) Close();
    }

    // ExoPlayer stops on an error and stays stopped on a frozen frame.
    private async void OnPlaybackFailed(PlaybackException? error)
    {
        Log.Error(LogTag, $"Playback failed: {error?.ErrorCodeName} ({error?.ErrorCode}) {error?.Message}{Describe(error?.Cause)}");

        // Off ExoPlayer's own callback before the player is touched: it is still dispatching to
        // its listeners, and both paths below release it.
        await Task.Yield();

        if (IsFinishing) return;

        var resolvable = LooksResolvable(error);

        // A session stream failing resolvably is usually its session lapsing, not the stream dying:
        // recover and reload before spending a within-provider fallback it does not have — but only
        // while reloads keep playing. A stream broken for another reason reloads to the same spot,
        // so once a recovery buys no progress it is treated as exhausted and falls back like any other.
        if (resolvable && _liveSession is { } live && _stream is { } current && Sessions.Owns(current.Current.Url))
        {
            var position = _player?.CurrentPosition ?? 0;

            if (_recoveredFrom >= 0 && position <= _recoveredFrom + RecoveryProgressFloorMs)
            {
                Log.Warn(LogTag, "Session stream failed again with no progress since its last recovery; treating it as exhausted.");
            }
            else
            {
                var recovery = await RecoverSessionAsync(live, current).ConfigureAwait(true);

                // Back, Home or a switch took over while it ran, and owns the screen now.
                if (recovery == SessionRecovery.Superseded || IsFinishing) return;

                if (recovery == SessionRecovery.Reloaded)
                {
                    _recoveredFrom = position;

                    return;
                }
            }
        }

        HandleStreamFailed(resolvable);
    }

    // The error code says only that a status was bad: this adds which, from where, and the edge's
    // headers, where cf-mitigated marks a Cloudflare challenge. A WAF block and an origin 403 still
    // print alike; a block is the one that keeps failing with no progress.
    private static string Describe(Java.Lang.Throwable? cause)
    {
        if (cause is not HttpDataSourceInvalidResponseCodeException refused)
            return cause is null ? "" : $": {cause.GetType().Name}: {cause.Message}";

        var url = refused.DataSpec?.Uri;

        return $": HTTP {refused.ResponseCode} from {url?.Host}{url?.Path}"
               + $" (server {Header(refused, "server")}, cf-ray {Header(refused, "cf-ray")}, cf-mitigated {Header(refused, "cf-mitigated")})";
    }

    // The whole exception, a reply body included, is logged where it was thrown (events 3011 and
    // 3012). The activity's lines say what it decided, so one capped line of the cause is enough.
    private static string Brief(Exception exception)
    {
        var message = exception.Message;
        var lineEnd = message.IndexOfAny(['\r', '\n']);
        if (lineEnd >= 0) message = message[..lineEnd];

        return $"{exception.GetType().Name}: {(message.Length <= 160 ? message : message[..160])}";
    }

    // The binding hands Java's Map<String, List<String>> over untyped, and servers vary the case.
    private static string Header(HttpDataSourceInvalidResponseCodeException refused, string name)
    {
        if (refused.HeaderFields is null) return "-";

        foreach (System.Collections.DictionaryEntry header in refused.HeaderFields)
        {
            if (string.Equals(header.Key?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                return header.Value?.ToString() ?? "-";
        }

        return "-";
    }

    // The provider's other streams, each once, then — out of them — the one thing said about it, with
    // another provider one Provider-press away. Reused by the session-open-failure path.
    private void HandleStreamFailed(bool resolvable)
    {
        if (_stream is not { } playing) return;

        if (resolvable)
        {
            _failed.Add(playing.Current.Label);

            if (playing.NextFallback(_failed) is { } fallback)
            {
                Replace(fallback);
                Toasts.Show(
                    this,
                    Strings.Format(this, ResourceConstant.String.playback_switched, fallback.Current.Label),
                    ToastLength.Short);

                return;
            }
        }

        Toasts.Show(
            this,
            Strings.Format(this, ResourceConstant.String.playback_provider_failed, playing.Source.Provider),
            ToastLength.Long);

        // One provider has nothing left to try, but another may still play this. The controls stay
        // shown, over the stopped frame or over black when a session never opened, so Provider is
        // one press away; closing would throw away a source the viewer never got to choose.
        if (playing.Providers.Count > 1)
        {
            _playerView?.ShowController();
            return;
        }

        if (!IsFinishing) Close();
    }

    // ExoPlayer's 2000s are input/output and 3000s content parsing, which is what a stream that
    // has gone bad looks like. Decoder, renderer and DRM failures start at 4000 and would fail
    // identically on another of the provider's streams.
    private static bool LooksResolvable(PlaybackException? error)
    {
        return error?.ErrorCode is >= 2000 and < 4000;
    }

    // A livestream is nothing to come back to, and a liveball url is nothing the rail could
    // hold, so neither leaves an entry.
    private void SaveProgress()
    {
        if (_progressSaved || _player is null || _args is null || _playbackStartedAt is null) return;
        if (_stream is not { IsLive: false }) return;
        if (DateTimeOffset.UtcNow - _playbackStartedAt.Value < MinimumSessionForProgress) return;

        var duration = _player.Duration > 0 ? _player.Duration : _knownDurationMs;
        var position = _player.CurrentPosition;

        if (duration <= 0) return;
        if (_args.ToProgress(position, duration) is not { } progress) return;

        _progressSaved = true;

        _ = AppServices.Provider.GetRequiredService<WatchHistoryRecorder>().RecordAsync(progress, default);
    }

    private void ReleasePlayer()
    {
        ControllerMenu.Dismiss();

        if (Detach() is not { } player) return;

        if (_playerView is not null) _playerView.Player = null;

        player.Release();
    }

    // Takes the player off the Activity, leaving the view's reference for its caller to deal
    // with. The position is kept so the next start, a replacement or OnStart, resumes there;
    // a livestream has no there.
    private IExoPlayer? Detach()
    {
        // The player going away ends any renewal tied to it; a switch to another session stream
        // re-arms it in the next StartPlayerIfReady.
        _liveSession = null;
        _ = _sessionScope.NextAsync();

        if (_player is not { } player) return null;

        if (_stream is { IsLive: false } && player.CurrentPosition > 0)
            _stream = _stream with { ResumePositionMs = player.CurrentPosition };

        _player = null;

        return player;
    }
}
