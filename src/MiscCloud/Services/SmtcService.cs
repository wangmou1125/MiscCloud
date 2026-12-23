using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace MiscCloud.Services;

/// <summary>
/// 通过 Windows.Media.Control 的 SMTC 读取并控制网易云音乐。
/// 只使用公开的 WinRT API（不读 Cookie、不注入、不读内存）；
/// 因网易云不带时间轴，PollCore 会用 NetEaseElogPositionTracker 补充真实位置。
/// </summary>
public sealed class SmtcService : IDisposable
{
    // SMTC manager/session 不是线程安全的；Poll、重连和发命令都必须串行。
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    // _lastGood 用于偶发失败时保留上一帧；连续失败到阈值才向 UI 报告 Error。
    private SmtcSnapshot? _lastGood;
    private string? _cachedTrackKey;
    private byte[]? _cachedCover;
    // 只在状态签名变化时写日志，避免 400 ms 轮询刷屏。
    private string? _lastLogSignature;
    private int _consecutiveFailures;
    private bool _disposed;
    private readonly NetEaseElogPositionTracker _elogPosition = new();

    /// <summary>取得最新播放快照；调用由 _gate 串行化，取消时不会留下半个状态。</summary>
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

    /// <summary>丢弃缓存的 manager、封面和失败计数，重新向 Windows 请求会话管理器并立刻轮询一次。</summary>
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

    /// <summary>
    /// 单次轮询主体。顺序为：版本检查 → 找网易云会话 → 读媒体属性/播放信息 → 读封面 →
    /// 读时间轴（没有时读 elog）→ 构建快照 → 去重日志。时间戳取在最早的 await 之前，
    /// 这样之后的异步等待不会被误算进歌词播放位置。
    /// </summary>
    private async Task<SmtcSnapshot> PollCoreAsync()
    {
        var now = DateTimeOffset.Now;
        // elog 的高精度事件时间同样使用系统开机后的毫秒数；和 now 在同一时刻取样以对齐。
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
            // 用不可见分隔符拼出稳定 track key，既去重封面也作为歌词/时钟缓存键。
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
            // SMTC 时间轴可用时优先它；否则读 cloudmusic.elog（真实位置包括 seek）。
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

    // 第一次失败只记录警告并返回上一帧（把 ObservedAt 更新为当前时间），连续三次才报 Error。
    // 这样短暂的 COM 抖动不会让任务栏闪烁，但持续失败仍能给出可见反馈。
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

    /// <summary>
    /// 通过 SMTC 提交播放/暂停、上一首或下一首。优先使用明确的 Play/Pause 动词；
    /// 个别播放器只接受 Toggle，所以失败后再走对应回退。成功时短暂等待让会话状态稳定，
    /// 随后调用方的 PollAsync 会拿到新快照。
    /// </summary>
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

    // 按 SourceAppUserModelId 中的 cloudmusic / netease / 网易云音乐识别目标会话，
    // 不依赖中文标题等易变字段。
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

    // 每次轮询都重新读缩略图（很小），调用方按字节比较去重；
    // 上限 4 MB 防止异常引用耗尽内存，读失败只返回 null。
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

    /// <summary>
    /// 读 SMTC 的 StartTime/EndTime/Position：只有 EndTime &gt; StartTime 才算可用时间轴。
    /// 网易云当前始终为 0，因此通常返回 false；缺失视为正常情况而非异常。
    /// </summary>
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

    // 只在状态/曲目/能力/封面长度/时间轴可用性等签名变化时写日志。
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

    /// <summary>释放信号量；SmtcSnapshot 不可变，自身不需要锁。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }
}
