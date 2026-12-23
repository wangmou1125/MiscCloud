using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace MiscCloud.Services;

/// <summary>
/// Reads and controls the NetEase Cloud Music session exposed by the Windows
/// System Media Transport Controls (SMTC). All access is through the public
/// Windows.Media.Control API: no cookies, private APIs, memory reading or injection.
/// </summary>
public sealed class SmtcService : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private SmtcSnapshot? _lastGood;
    private string? _cachedTrackKey;
    private byte[]? _cachedCover;
    private string? _lastLogSignature;
    private int _consecutiveFailures;
    private bool _disposed;
    private readonly NetEaseElogPositionTracker _elogPosition = new();

    public async Task<SmtcSnapshot> PollAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await PollCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Throw away the cached manager and ask Windows for a fresh one.</summary>
    public async Task<SmtcSnapshot> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _manager = null;
            _lastGood = null;
            _lastLogSignature = null;
            _consecutiveFailures = 0;
            _cachedTrackKey = null;
            _cachedCover = null;
            return await PollCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SmtcSnapshot> PollCoreAsync()
    {
        var now = DateTimeOffset.Now;
        var nowTick = Environment.TickCount64;

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return new SmtcSnapshot
            {
                State = SmtcState.Unsupported,
                Detail = "Windows 10 1809 or later is required.",
                ObservedAt = now,
            };
        }

        try
        {
            _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
            var session = FindNetEaseSession(_manager);
            var running = NetEaseLauncher.IsRunning();

            if (session is null)
            {
                _cachedTrackKey = null;
                _cachedCover = null;
                _consecutiveFailures = 0;
                var idle = new SmtcSnapshot
                {
                    State = SmtcState.NoSession,
                    NetEaseProcessRunning = running,
                    ObservedAt = now,
                };
                _lastGood = idle;
                LogIfChanged(idle);
                return idle;
            }

            var media = await session.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
            var playback = session.GetPlaybackInfo();
            var status = playback.PlaybackStatus;

            if (status == PlaybackStatus.Closed)
            {
                _cachedTrackKey = null;
                _cachedCover = null;
                var closed = new SmtcSnapshot
                {
                    State = SmtcState.NoSession,
                    NetEaseProcessRunning = running,
                    ObservedAt = now,
                };
                _lastGood = closed;
                LogIfChanged(closed);
                return closed;
            }

            var title = (media.Title ?? string.Empty).Trim();
            var artist = (media.Artist ?? string.Empty).Trim();
            var album = (media.AlbumTitle ?? string.Empty).Trim();
            var state = status == PlaybackStatus.Playing ? SmtcState.Playing : SmtcState.Paused;
            if (title.Length == 0 && state == SmtcState.Paused)
            {
                _cachedTrackKey = null;
                _cachedCover = null;
                var empty = new SmtcSnapshot
                {
                    State = SmtcState.NoSession,
                    NetEaseProcessRunning = running,
                    ObservedAt = now,
                };
                _lastGood = empty;
                LogIfChanged(empty);
                return empty;
            }

            var controls = playback.Controls;
            var trackKey = $"{session.SourceAppUserModelId}\u001f{title}\u001f{artist}\u001f{album}";
            var trackChanged = !string.Equals(trackKey, _cachedTrackKey, StringComparison.Ordinal);
            if (trackChanged)
            {
                _cachedTrackKey = trackKey;
                _cachedCover = null;
            }

            // NetEase can update title/artist slightly before the thumbnail on a track change.
            // Re-read the tiny thumbnail each poll and only replace the cached bytes when they
            // actually change, so the widget never gets stuck with the previous track's cover.
            var cover = await TryReadCoverAsync(media).ConfigureAwait(false);
            if (cover is not null && (_cachedCover is null || !cover.AsSpan().SequenceEqual(_cachedCover)))
                _cachedCover = cover;

            var (hasTimeline, position, duration) = ReadTimeline(session);
            var hasElogPosition = false;
            var elogPosition = TimeSpan.Zero;
            if (!hasTimeline)
            {
                try { hasElogPosition = _elogPosition.TryGetPosition(nowTick, out elogPosition); }
                catch { hasElogPosition = false; }
            }
            _consecutiveFailures = 0;

            var snapshot = new SmtcSnapshot
            {
                State = state,
                Title = title.Length > 0 ? title : "未知歌曲",
                Artist = artist.Length > 0 ? artist : "未知歌手",
                AlbumTitle = album,
                TrackKey = trackKey,
                CanPlay = controls.IsPlayEnabled,
                CanPause = controls.IsPauseEnabled,
                CanNext = controls.IsNextEnabled,
                CanPrevious = controls.IsPreviousEnabled,
                HasTimeline = hasTimeline,
                Position = position,
                Duration = duration,
                HasElogPosition = hasElogPosition,
                ElogPosition = elogPosition,
                CoverBytes = _cachedCover,
                NetEaseProcessRunning = running,
                ObservedAt = now,
            };

            _lastGood = snapshot;
            LogIfChanged(snapshot);
            return snapshot;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HandleFailure(ex);
        }
    }

    private SmtcSnapshot HandleFailure(Exception ex)
    {
        _consecutiveFailures++;
        if (_consecutiveFailures == 1)
            AppLog.Warn($"读取 Windows 媒体会话失败：{ex.GetType().Name}: {ex.Message}");

        if (_consecutiveFailures >= 3 || _lastGood is null)
        {
            _consecutiveFailures = 0;
            var error = new SmtcSnapshot
            {
                State = SmtcState.Error,
                Detail = ex.Message,
                NetEaseProcessRunning = NetEaseLauncher.IsRunning(),
                ObservedAt = DateTimeOffset.Now,
            };
            _lastGood = error;
            LogIfChanged(error);
            return error;
        }

        return _lastGood with
        {
            ObservedAt = DateTimeOffset.Now,
            NetEaseProcessRunning = NetEaseLauncher.IsRunning(),
        };
    }

    public async Task<SmtcCommandResult> SendAsync(SmtcAction action, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_manager is null)
                return new SmtcCommandResult(false, "no-session");

            var session = FindNetEaseSession(_manager);
            if (session is null)
                return new SmtcCommandResult(false, "no-session");

            bool ok;
            try
            {
                var playback = session.GetPlaybackInfo();
                ok = action switch
                {
                    SmtcAction.PlayPause when playback.PlaybackStatus == PlaybackStatus.Playing => await session.TryPauseAsync(),
                    SmtcAction.PlayPause => await session.TryPlayAsync(),
                    SmtcAction.Next => await session.TrySkipNextAsync(),
                    SmtcAction.Previous => await session.TrySkipPreviousAsync(),
                    _ => false,
                };

                // Some players expose toggle but reject the explicit verb. Try the
                // conventional toggle as a fallback, as Windows' own media flyout does.
                if (!ok && action == SmtcAction.PlayPause)
                    ok = await session.TryTogglePlayPauseAsync();
                if (!ok && action == SmtcAction.Next)
                    ok = await session.TrySkipNextAsync();
                if (!ok && action == SmtcAction.Previous)
                    ok = await session.TrySkipPreviousAsync();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                AppLog.Warn($"SMTC {action} 失败：{ex.GetType().Name}: {ex.Message}");
                return new SmtcCommandResult(false, "error");
            }

            AppLog.Info($"SMTC {action}: {ok}");
            if (ok)
                await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            return new SmtcCommandResult(ok, ok ? null : "rejected");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn($"SMTC {action} 异常：{ex.GetType().Name}: {ex.Message}");
            return new SmtcCommandResult(false, "error");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static GlobalSystemMediaTransportControlsSession? FindNetEaseSession(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        foreach (var session in manager.GetSessions())
        {
            var id = session.SourceAppUserModelId ?? string.Empty;
            if (id.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
                || id.Contains("netease", StringComparison.OrdinalIgnoreCase)
                || id.Contains("网易云音乐", StringComparison.Ordinal))
                return session;
        }
        return null;
    }

    private static async Task<byte[]?> TryReadCoverAsync(GlobalSystemMediaTransportControlsSessionMediaProperties media)
    {
        try
        {
            var reference = media.Thumbnail;
            if (reference is null) return null;

            using var stream = await reference.OpenReadAsync();
            var length = stream.Size;
            if (length == 0 || length > 4 * 1024 * 1024) return null;

            using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)length);
            var bytes = new byte[length];
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取封面失败：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static (bool HasTimeline, TimeSpan Position, TimeSpan Duration) ReadTimeline(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var timeline = session.GetTimelineProperties();
            var duration = timeline.EndTime - timeline.StartTime;
            if (duration > TimeSpan.Zero)
            {
                var position = timeline.Position - timeline.StartTime;
                if (position < TimeSpan.Zero) position = TimeSpan.Zero;
                if (position > duration) position = duration;
                return (true, position, duration);
            }
        }
        catch
        {
            // NetEase's built-in SMTC currently does not publish a usable timeline.
            // Missing timeline data is a normal state, not an error.
        }
        return (false, TimeSpan.Zero, TimeSpan.Zero);
    }

    private void LogIfChanged(SmtcSnapshot snapshot)
    {
        var signature = string.Join("|",
            snapshot.State, snapshot.Title, snapshot.Artist,
            snapshot.CanPlay, snapshot.CanPause, snapshot.CanNext, snapshot.CanPrevious,
            snapshot.CoverBytes?.Length ?? 0, snapshot.HasTimeline, snapshot.Detail ?? "");
        if (string.Equals(signature, _lastLogSignature, StringComparison.Ordinal)) return;
        _lastLogSignature = signature;

        if (snapshot.HasTrack)
            AppLog.Info($"SMTC {snapshot.State}：{snapshot.Title} — {snapshot.Artist}；封面 {snapshot.CoverBytes?.Length ?? 0} B；上一首={snapshot.CanPrevious} 下一首={snapshot.CanNext}；时间轴={snapshot.HasTimeline}");
        else
            AppLog.Info($"SMTC {snapshot.State}" + (snapshot.Detail is null ? "" : $"：{snapshot.Detail}") + (snapshot.State == SmtcState.NoSession ? $"；网易云进程运行={snapshot.NetEaseProcessRunning}" : ""));
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SmtcService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }
}
