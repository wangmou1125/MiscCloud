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
    // 创建后归属 UI Dispatcher；所有 SMTC 属性、封面和按钮事件都在该线程上处理。
    private readonly SystemMediaTransportControls _controls;
    private readonly Dispatcher _dispatcher;
    private bool _active;
    private bool _disposed;
    private string? _lastTrackKey;
    private byte[]? _lastCover;
    private InMemoryRandomAccessStream? _thumbnailStream;
    private int _thumbnailGeneration;

    // ---- 锁屏状态机 ----
    // _locked: 当前在安全锁屏；_signalAsPlaying: 对外声称 Playing（为了唤起或保活卡片）；
    // _presenceLoop 只在一个锁屏暂停阶段存在，解锁、恢复播放或换歌都先取消它。
    private bool _locked;
    private bool _signalAsPlaying;
    private CancellationTokenSource? _presenceLoop;
    private SmtcSnapshot? _lastSnapshot;

    // Windows 要实际观察 Playing 一段时间才会建立锁屏卡片，所以首轮唤醒不是瞬时脉冲。
    private static readonly TimeSpan WakeHold = TimeSpan.FromMilliseconds(1200);
    // Paused 卡片约 5 秒会超时收起；早于超时的最后时刻再做一次同帧 Playing→Paused 刷新。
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

    /// <summary>
    /// 每个 SMTC 快照经 UI 线程送来：没有曲目则隐藏；播放中在锁屏保持代理；
    /// 锁屏暂停则启动或继续保活循环；桌面暂停只显示普通 paused 代理。
    /// </summary>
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

    // 进入锁屏暂停分支时调用：先以 Playing 维持 WakeHold 建卡，再切回 Paused 并进入保活脉冲循环。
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

    // 后台保活循环；每个 await 后都重新检查取消令牌、锁屏状态和最新快照，
    // 防止用户在等待期间恢复播放或解锁后还继续发状态。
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

    // 取消并释放保活循环，同时清掉“声称 Playing”的标记；对空值可重复调用。
    private void CancelPresenceLoop()
    {
        var loop = _presenceLoop;
        _presenceLoop = null;
        _signalAsPlaying = false;
        if (loop is null) return;
        try { loop.Cancel(); } catch (ObjectDisposedException) { }
        loop.Dispose();
    }

    /// <summary>
    /// 将代理会话更新为当前曲目并支持按钮。真正可见的状态由 signalAsPlaying 决定：
    /// true 时设置 Playing 以通过系统可见性检查，false 时显示 Paused 的实心播放三角。
    /// </summary>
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

    // 将封面字节写入内存流并设置为锁屏缩略图；generation 防止换歌后旧异步任务覆盖新封面。
    // 成功后保留内存流引用直到下一次替换或隐藏，因为系统可能异步读取它。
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

    // 清空缩略图并释放上一次的 InMemoryRandomAccessStream。
    private void ClearThumbnail()
    {
        _controls.DisplayUpdater.Thumbnail = null;
        _thumbnailStream?.Dispose();
        _thumbnailStream = null;
    }

    // 主动停用代理（IsEnabled=false）让系统回到网易云自己的 SMTC 会话，并释放缩略图。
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

    // 锁屏卡片上的播放/暂停都映射为单个 PlayPause，由播放器当前状态决定真实动作。
    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)    {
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

    /// <summary>退订系统按钮事件、取消保活并停用代理；SMTC interop 对象本身不由这里释放。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controls.ButtonPressed -= OnButtonPressed;
        CancelPresenceLoop();
        Hide();
    }
}
