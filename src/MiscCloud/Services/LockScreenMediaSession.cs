using System.Windows.Threading;
using Windows.Media;
using Windows.Storage.Streams;

namespace MiscCloud.Services;

/// <summary>
/// A companion System Media Transport Controls session owned by MiscCloud.
///
/// Windows 11 shows the lock-screen media card for a Playing session and drops
/// a paused card after a short timeout (about five seconds). While NetEase is
/// paused we mirror it as a Paused proxy (so the button is the correct Play
/// glyph). On the lock screen a short Playing pulse wakes the card, then the
/// proxy returns to Paused and periodically re-pulses before that timeout so
/// the card remains available until playback resumes. All button presses are
/// forwarded to the real NetEase session.
/// </summary>
public sealed class LockScreenMediaSession : IDisposable
{
    private readonly SystemMediaTransportControls _controls;
    private readonly Dispatcher _dispatcher;
    private bool _active;
    private bool _disposed;
    private string? _lastTrackKey;
    private byte[]? _lastCover;
    private InMemoryRandomAccessStream? _thumbnailStream;
    private int _thumbnailGeneration;

    private bool _locked;
    private bool _signalAsPlaying;
    private CancellationTokenSource? _presenceLoop;
    private SmtcSnapshot? _lastSnapshot;

    private static readonly TimeSpan WakeHold = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan PresenceSpacing = TimeSpan.FromMilliseconds(2500);

    public event Action<SmtcAction>? ActionRequested;

    public LockScreenMediaSession(IntPtr windowHandle)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _controls = SystemMediaTransportControlsInterop.GetForWindow(windowHandle);
        _controls.ButtonPressed += OnButtonPressed;
    }

    public bool IsActive => _active;

    /// <summary>Called by the window's session-switch handler after Windows locks.</summary>
    public void OnSessionLocked()
    {
        if (_disposed) return;
        _locked = true;
        if (_lastSnapshot is not { HasTrack: true } snapshot) return;

        if (snapshot.IsPlaying)
        {
            // Become the lock-screen session immediately, so LockApp never has to
            // switch from NetEase's card to our proxy when the user next pauses.
            _signalAsPlaying = true;
            ShowPaused(snapshot, signalAsPlaying: true);
        }
        else if (_presenceLoop is null)
        {
            StartLockedPresence(snapshot);
        }
    }

    /// <summary>Called after the user returns to the desktop.</summary>
    public void OnSessionUnlocked()
    {
        if (_disposed) return;
        _locked = false;
        CancelPresenceLoop();
        if (_lastSnapshot is { HasTrack: true, IsPlaying: false } snapshot)
            ShowPaused(snapshot, signalAsPlaying: false);
        else
            Hide();
    }

    public void Update(SmtcSnapshot snapshot)
    {
        if (_disposed) return;
        _lastSnapshot = snapshot;

        if (!snapshot.HasTrack)
        {
            CancelPresenceLoop();
            Hide();
            return;
        }

        if (snapshot.IsPlaying)
        {
            CancelPresenceLoop();

            if (_locked)
            {
                // Keep this proxy as the lock-screen session for the whole locked
                // period. Hiding it here made the lock screen re-select NetEase's
                // own session after every Play/Pause click; after a few clicks that
                // handoff could leave the media controls missing until the next lock.
                _signalAsPlaying = true;
                ShowPaused(snapshot, signalAsPlaying: true);
            }
            else
            {
                Hide();
            }
            return;
        }

        if (_locked)
        {
            if (_presenceLoop is null)
            {
                StartLockedPresence(snapshot);
                return;
            }

            ShowPaused(snapshot, _signalAsPlaying);
            return;
        }

        CancelPresenceLoop();
        ShowPaused(snapshot, signalAsPlaying: false);
    }

    private void StartLockedPresence(SmtcSnapshot snapshot)
    {
        CancelPresenceLoop();
        _presenceLoop = new CancellationTokenSource();

        // Windows needs to actually observe Playing for a moment to build the
        // lock-screen media card. A same-turn Playing→Paused pulse was too short
        // and led to the card never appearing while paused. Keep this wake hold.
        _signalAsPlaying = true;
        ShowPaused(snapshot, signalAsPlaying: true);
        AppLog.Info("锁屏桥接：以 Playing 唤起锁屏媒体卡片（约 1.2 秒后切回 Paused）");
        _ = RunLockedPresenceAsync(_presenceLoop.Token);
    }

    /// <summary>
    /// Deliver Playing then immediately Paused in the same dispatch turn.
    /// Windows sees the state change (which wakes the lock-screen card and stops
    /// its paused-card timeout), but LockApp gets no frame to draw the Pause glyph.
    /// </summary>
    private void PulsePlaying(SmtcSnapshot snapshot)
    {
        _signalAsPlaying = true;
        ShowPaused(snapshot, signalAsPlaying: true);
        _signalAsPlaying = false;
        ShowPaused(snapshot, signalAsPlaying: false);
    }

    private async Task RunLockedPresenceAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(WakeHold, token);
            if (token.IsCancellationRequested || !_locked
                || _lastSnapshot is not { HasTrack: true, IsPlaying: false })
                return;

            _signalAsPlaying = false;
            ShowPaused(_lastSnapshot, signalAsPlaying: false);
            AppLog.Info("锁屏桥接：切回 Paused（实心播放三角）；随后以不可见状态刷新保持锁屏卡片");

            while (!token.IsCancellationRequested && _locked)
            {
                await Task.Delay(PresenceSpacing, token);
                if (token.IsCancellationRequested) break;
                if (_lastSnapshot is not { HasTrack: true, IsPlaying: false }) break;

                PulsePlaying(_lastSnapshot);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"锁屏常驻刷新失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void CancelPresenceLoop()
    {
        var loop = _presenceLoop;
        _presenceLoop = null;
        _signalAsPlaying = false;
        if (loop is null) return;
        try { loop.Cancel(); } catch (ObjectDisposedException) { }
        loop.Dispose();
    }

    private void ShowPaused(SmtcSnapshot snapshot, bool signalAsPlaying)
    {
        try
        {
            var wasActive = _active;
            _controls.IsEnabled = true;
            _active = true;

            _controls.IsNextEnabled = snapshot.CanNext;
            _controls.IsPreviousEnabled = snapshot.CanPrevious;
            _controls.IsStopEnabled = false;
            _controls.IsFastForwardEnabled = false;
            _controls.IsRewindEnabled = false;
            _controls.IsRecordEnabled = false;
            _controls.IsChannelUpEnabled = false;
            _controls.IsChannelDownEnabled = false;

            var changed = !wasActive
                || !string.Equals(_lastTrackKey, snapshot.TrackKey, StringComparison.Ordinal)
                || !ReferenceEquals(_lastCover, snapshot.CoverBytes);
            if (changed)
            {
                _lastTrackKey = snapshot.TrackKey;
                _lastCover = snapshot.CoverBytes;
                _thumbnailGeneration++;

                var updater = _controls.DisplayUpdater;
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = snapshot.Title;
                updater.MusicProperties.Artist = snapshot.Artist;
                updater.MusicProperties.AlbumTitle = snapshot.AlbumTitle;

                if (snapshot.CoverBytes is { Length: > 0 } cover)
                {
                    _ = ApplyThumbnailAsync(cover, snapshot.TrackKey, _thumbnailGeneration);
                }
                else
                {
                    ClearThumbnail();
                }

                updater.Update();
            }

            // The visible state drives the glyph: Playing shows the Pause glyph,
            // Paused shows the Play glyph. The lock-screen keepalive briefly
            // switches to Playing (for the system's visibility check) and then
            // switches back to Paused so the button is drawn as Play.
            var status = signalAsPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
            if (_controls.PlaybackStatus != status)
                _controls.PlaybackStatus = status;

            // These flags must be set after PlaybackStatus: Windows normalizes
            // them against the reported state.
            if (signalAsPlaying)
            {
                _controls.IsPlayEnabled = false;
                _controls.IsPauseEnabled = true;
            }
            else
            {
                _controls.IsPlayEnabled = true;
                _controls.IsPauseEnabled = false;
            }

            if (!wasActive)
                AppLog.Info($"锁屏桥接：暂停中发布媒体会话「{snapshot.Title} — {snapshot.Artist}」");
        }
        catch (Exception ex)
        {
            _active = false;
            AppLog.Warn($"锁屏桥接更新失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task ApplyThumbnailAsync(byte[] bytes, string trackKey, int generation)
    {
        InMemoryRandomAccessStream? stream = null;
        try
        {
            stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
            writer.Dispose();

            // Called from the UI thread, so this continuation is back on the UI thread.
            if (_disposed || !_active || generation != _thumbnailGeneration
                || !string.Equals(_lastTrackKey, trackKey, StringComparison.Ordinal))
            {
                stream.Dispose();
                return;
            }

            stream.Seek(0);
            _controls.DisplayUpdater.Thumbnail = RandomAccessStreamReference.CreateFromStream(stream);
            var previous = _thumbnailStream;
            _thumbnailStream = stream;
            stream = null;
            previous?.Dispose();
            _controls.DisplayUpdater.Update();
        }
        catch (Exception ex)
        {
            stream?.Dispose();
            AppLog.Warn($"锁屏桥接缩略图失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ClearThumbnail()
    {
        _controls.DisplayUpdater.Thumbnail = null;
        _thumbnailStream?.Dispose();
        _thumbnailStream = null;
    }

    private void Hide()
    {
        if (!_active) return;
        _active = false;
        _thumbnailGeneration++;
        try
        {
            _controls.IsEnabled = false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"锁屏桥接关闭失败：{ex.GetType().Name}: {ex.Message}");
        }

        _lastTrackKey = null;
        _lastCover = null;
        _thumbnailStream?.Dispose();
        _thumbnailStream = null;
        AppLog.Info("锁屏桥接：恢复使用网易云音乐自己的媒体会话");
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (_disposed) return;
        SmtcAction? action = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => SmtcAction.PlayPause,
            SystemMediaTransportControlsButton.Pause => SmtcAction.PlayPause,
            SystemMediaTransportControlsButton.Next => SmtcAction.Next,
            SystemMediaTransportControlsButton.Previous => SmtcAction.Previous,
            _ => null,
        };
        if (action is { } requested) ActionRequested?.Invoke(requested);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controls.ButtonPressed -= OnButtonPressed;
        CancelPresenceLoop();
        Hide();
    }
}
