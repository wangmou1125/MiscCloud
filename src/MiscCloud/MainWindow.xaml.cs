using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Deskband11Lib.Core;
using Microsoft.Win32;
using Deskband11Lib.Wpf;
using MiscCloud.Services;

// MainWindow.xaml.cs
// 任务栏播控主窗口：把 SMTC 快照同步到界面，维护歌词时钟，处理媒体命令和外观状态。
// 真正的任务栏嵌入/重建由 TaskbarContentHost 负责；本文件只管理内容和交互。

namespace MiscCloud;

/// <summary>
/// The taskbar-resident surface. Its lifetime is coordinated by App: the
/// Deskband11Lib host may ask for a fresh MainWindow after Explorer restarts,
/// a monitor is removed, or the system DPI changes.
/// </summary>
public partial class MainWindow : Window
{
    private readonly SmtcService _smtc;
    private readonly LyricsService _lyrics;
    private readonly TaskbarContentHost _host;
    private readonly DispatcherTimer _feedbackTimer;
    private readonly DispatcherTimer _lyricTicker;
    private readonly Storyboard _equalizerStoryboard;

    // ---- 运行时状态 ----
    // _lockScreen 是镜像到锁屏媒体卡片的代理会话；_loopCancellation 控制后台轮询循环。
    // _commandPending / _emptyActionBusy 用来串行化用户操作，避免重复提交媒体命令。
    private LockScreenMediaSession? _lockScreen;
    private CancellationTokenSource? _loopCancellation;
    private SmtcSnapshot _snapshot = new();
    private bool _commandPending;
    private bool _emptyActionBusy;
    private bool _isClosed;
    private bool _runtimeStopped;
    private bool _equalizerRunning;
    private string? _lastRenderedTrackKey;
    private byte[]? _lastRenderedCover;
    private string? _feedbackText;
    private CancellationTokenSource? _lyricsCancellation;
    private LyricsDocument? _lyricsDocument;
    private string? _lyricsTrackKey;
    private int _currentLyricIndex = int.MinValue;

    // ---- 歌词时钟 ----
    // _clockBase 是 _clockAnchor 这一刻的播放位置。没有精确位置时按真实经过时间外推；
    // 有 SMTC 时间轴或 elog 位置时，每个快照都会重新锚定，因此点击歌词跳转也能立即跟上。
    private string? _clockTrackKey;
    private TimeSpan _clockBase;
    private DateTimeOffset _clockAnchor;
    private bool _clockPlaying;

    public event EventHandler? HelpRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? TrayVisibilityToggleRequested;
    public event EventHandler? TaskbarRecreationRequired;
    public event Action<SmtcSnapshot>? SnapshotChanged;

    /// <summary>
    /// 构造任务栏界面并建立定时器、锁屏代理和任务栏宿主。
    /// 锁屏代理必须在窗口被重设父级前取得普通顶层 HWND，故先于 _host 创建。
    /// </summary>
    public MainWindow(SmtcService smtc, LyricsService lyrics)
    {
        _smtc = smtc;
        _lyrics = lyrics;
        InitializeComponent();
        ApplySystemPalette();

        // Must be obtained before Deskband11Lib reparents the window under the taskbar:
        // the SMTC interop factory requires a normal top-level HWND.
        try
        {
            var windowHandle = new WindowInteropHelper(this).EnsureHandle();
            _lockScreen = new LockScreenMediaSession(windowHandle);
            _lockScreen.ActionRequested += OnLockScreenAction;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"初始化锁屏媒体会话失败：{ex.GetType().Name}: {ex.Message}");
            _lockScreen = null;
        }

        _host = new TaskbarContentHost(this, Root, new TaskbarContentHostOptions
        {
            PreferredWidth = 560,
            // Fill the taskbar's thickness; the capsule inside is inset on all sides.
            PreferredHeight = double.MaxValue,
            Placement = TaskbarContentPlacement.BeforeNotificationArea,
            LayoutRefreshInterval = TimeSpan.FromMilliseconds(500),
            LayoutAnimationDuration = 320,
            AnimateLayoutChanges = true,
            ManualSlotPriority = 100,
        });
        _host.TaskbarWindowRecreationRequired += (_, _) =>
            Dispatcher.BeginInvoke(() => TaskbarRecreationRequired?.Invoke(this, EventArgs.Empty));
        _host.TaskbarEdgeChanged += (_, _) =>
            AppLog.Info($"任务栏位置已更新：{_host.TaskbarEdge}，垂直={_host.IsTaskbarVertical}");

        // 播放命令失败时显示 2.5 秒反馈徽标，随后恢复均衡器/歌词的常态显示。
        _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _feedbackTimer.Tick += (_, _) =>
        {
            _feedbackTimer.Stop();
            _feedbackText = null;
            if (!_isClosed) UpdatePlaybackChrome(_snapshot.IsPlaying);
        };

        // 歌词定位本身是 O(log n) 二分查找；只有行号变化才会真正改 UI。
        _lyricTicker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _lyricTicker.Tick += (_, _) =>
        {
            if (!_isClosed) RenderCurrentLyric();
        };

        // 均衡器动画只构建一次，播放/暂停/反馈显示时再启停，避免重置相位。
        _equalizerStoryboard = BuildEqualizerStoryboard();
        Loaded += OnLoaded;
    }

    /// <summary>等待任务栏布局稳定后，把窗口作为子窗口挂到通知区域左侧。</summary>
    public async Task PrepareTaskbarContentAsync()
    {
        await _host.AttachWhenLayoutReadyAsync();
    }

    /// <summary>
    /// The transparent taskbar surface takes its contrast colours from Windows' taskbar theme.
    /// Light taskbar: graphite type/icons; dark taskbar: near-white type/icons.
    /// </summary>
    private void ApplySystemPalette()
    {
        bool light = true;
        var forcedTheme = Environment.GetEnvironmentVariable("MISSCLOUD_THEME");
        if (string.Equals(forcedTheme, "dark", StringComparison.OrdinalIgnoreCase))
        {
            light = false;
        }
        else if (!string.Equals(forcedTheme, "light", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (personalize?.GetValue("SystemUsesLightTheme") is int value) light = value != 0;
            }
            catch
            {
                // Keep the light palette if the theme key cannot be read.
            }
        }

        var primary = light ? Color.FromRgb(17, 21, 27) : Color.FromRgb(243, 244, 248);
        var secondary = light ? Color.FromRgb(59, 65, 80) : Color.FromRgb(169, 173, 190);
        Resources["PrimaryTextBrush"] = FrozenBrush(primary);
        Resources["SecondaryTextBrush"] = FrozenBrush(secondary);
        Resources["ControlHoverBrush"] = FrozenBrush(light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255));
        Resources["ControlPressedBrush"] = FrozenBrush(light ? Color.FromArgb(48, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255));
        Resources["FocusOutlineBrush"] = FrozenBrush(light ? Color.FromArgb(140, 17, 21, 27) : Color.FromArgb(179, 255, 255, 255));
        Resources["TrackHoverBrush"] = FrozenBrush(light ? Color.FromArgb(20, 0, 0, 0) : Color.FromArgb(18, 255, 255, 255));
        Resources["EqualizerBrush"] = FrozenBrush(light ? Color.FromRgb(214, 28, 57) : Color.FromRgb(255, 104, 122));
    }

    // 冻结画刷可以在 UI 线程之外安全共享，并减少 WPF 的变更通知开销。
    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // 系统主题/强调色变化可能来自其他线程，统一切回 UI 线程后重新取任务栏浅色/深色主题。
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_isClosed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosed) ApplySystemPalette();
        }));
    }

    // 锁屏/解锁时同步锁屏代理会话。SessionSwitch 是全局 .NET 事件，
    // 这里只派发到 UI 线程，所有 SystemMediaTransportControls 调用都在该线程完成。
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_isClosed) return;
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _ = Dispatcher.BeginInvoke(new Action(() => _lockScreen?.OnSessionLocked()));
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock
                 or SessionSwitchReason.SessionLogoff
                 or SessionSwitchReason.ConsoleDisconnect
                 or SessionSwitchReason.RemoteDisconnect)
        {
            _ = Dispatcher.BeginInvoke(new Action(() => _lockScreen?.OnSessionUnlocked()));
        }
    }

    // 挂载后只初始化一次：订阅系统事件、启动歌词 ticker，并启动 SMTC 轮询循环。
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loopCancellation is not null || _isClosed) return;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        ApplySystemPalette();
        _lyricTicker.Start();

        _loopCancellation = new CancellationTokenSource();
        _ = PollLoopAsync(_loopCancellation.Token);

    }

    /// <summary>
    /// 后台轮询循环。播放时 400 ms 一次，空闲时 800 ms 一次；
    /// 每次快照都通过 Dispatcher 切回 UI 线程再应用（读取到的对象来自 WinRT 线程池）。
    /// </summary>
    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            SmtcSnapshot snapshot;
            try
            {
                snapshot = await _smtc.PollAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Error("媒体会话轮询失败", ex);
                snapshot = new SmtcSnapshot { State = SmtcState.Error, Detail = ex.Message };
            }

            if (cancellationToken.IsCancellationRequested) break;

            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!_isClosed) ApplySnapshot(snapshot);
                });
            }
            catch (TaskCanceledException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }

            try
            {
                await Task.Delay(snapshot.HasTrack ? 400 : 800, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// 所有可视状态都通过这里更新：播放器/空状态、标题、封面、按钮字形、歌词、锁屏代理。
    /// 调用方保证在 UI 线程执行。
    /// </summary>
    private void ApplySnapshot(SmtcSnapshot snapshot)
    {
        if (_isClosed) return;
        _snapshot = snapshot;
        UpdatePlaybackClock(snapshot);
        UpdateLyricsForSnapshot(snapshot);

        if (snapshot.HasTrack)
        {
            PlayerView.Visibility = Visibility.Visible;
            EmptyView.Visibility = Visibility.Collapsed;
            TitleText.Text = snapshot.Title;
            UpdateTrackText();
            UpdateCover(snapshot);
            TrackHitButton.ToolTip = $"{snapshot.Title} — {snapshot.Artist}\n点击打开网易云音乐";

            var playing = snapshot.IsPlaying;
            PlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            PauseGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
            PlayPauseButton.ToolTip = playing ? "暂停" : "播放";
            AutomationProperties.SetName(PlayPauseButton, playing ? "暂停" : "播放");
            UpdatePlaybackChrome(playing);
        }
        else
        {
            PlayerView.Visibility = Visibility.Collapsed;
            EmptyView.Visibility = Visibility.Visible;
            ClearCover();
            _feedbackTimer.Stop();
            _feedbackText = null;
            UpdatePlaybackChrome(false);
            ConfigureEmptyState(snapshot);
        }

        _lockScreen?.Update(snapshot);
        UpdateControlAvailability();
        SnapshotChanged?.Invoke(snapshot);
    }

    // 锁屏按钮回调来自系统；切回 UI 线程后复用普通播控命令路径。
    private void OnLockScreenAction(SmtcAction action)
    {
        if (_isClosed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosed) _ = RunCommandAsync(action);
        }));
    }

    // 歌手文本单独更新，避免每次快照都重建标题文本的绑定/可访问性信息。
    private void UpdateTrackText()
    {
        ArtistText.Text = _snapshot.HasTrack ? _snapshot.Artist : string.Empty;
    }

    /// <summary>
    /// 选择歌词位置来源，优先级：SMTC 时间轴 &gt; elog 真实位置 &gt; 本地线性外推。
    /// 精确来源每次都会重置锚点；只有估算模式才根据播放/暂停状态手动停走。
    /// </summary>
    private void UpdatePlaybackClock(SmtcSnapshot snapshot)
    {
        var now = snapshot.ObservedAt;
        if (!snapshot.HasTrack)
        {
            _clockTrackKey = null;
            _clockBase = TimeSpan.Zero;
            _clockAnchor = now;
            _clockPlaying = false;
            return;
        }

        // NetEase SMTC has no timeline. Prefer the real position recovered from
        // cloudmusic.elog (it follows lyric-line seeks too), then WMP-style SMTC
        // timeline if a future client publishes one, and only otherwise extrapolate.
        var hasAccuratePosition = snapshot.HasTimeline || snapshot.HasElogPosition;
        var accuratePosition = snapshot.HasTimeline ? snapshot.Position : snapshot.ElogPosition;

        if (!string.Equals(_clockTrackKey, snapshot.TrackKey, StringComparison.Ordinal))
        {
            _clockTrackKey = snapshot.TrackKey;
            _clockBase = hasAccuratePosition ? accuratePosition : TimeSpan.Zero;
            _clockAnchor = now;
            _clockPlaying = snapshot.IsPlaying;
            return;
        }

        if (hasAccuratePosition)
        {
            _clockBase = accuratePosition;
            _clockAnchor = now;
        }
        else if (_clockPlaying && !snapshot.IsPlaying)
        {
            _clockBase = EstimatePosition(now);
            _clockAnchor = now;
        }
        else if (!_clockPlaying && snapshot.IsPlaying)
        {
            _clockAnchor = now;
        }
        _clockPlaying = snapshot.IsPlaying;
    }

    /// <summary>按当前播放状态，从最近锚点线性推算歌词位置；负值钳到零。</summary>
    private TimeSpan EstimatePosition(DateTimeOffset now)
    {
        var position = _clockBase;
        if (_clockPlaying) position += now - _clockAnchor;
        return position < TimeSpan.Zero ? TimeSpan.Zero : position;
    }

    /// <summary>
    /// 换歌时取消除旧查询，并异步加载匹配歌词；TrackKey 相同则直接复用当前文档。
    /// 取消令牌可以防止较慢的旧请求在换歌后才返回并污染界面。
    /// </summary>
    private void UpdateLyricsForSnapshot(SmtcSnapshot snapshot)
    {
        if (!snapshot.HasTrack)
        {
            CancelLyricsLoad();
            _lyricsTrackKey = null;
            _lyricsDocument = null;
            _currentLyricIndex = int.MinValue;
            SetLyricsPanelVisible(false);
            return;
        }

        if (string.Equals(_lyricsTrackKey, snapshot.TrackKey, StringComparison.Ordinal)) return;

        _lyricsTrackKey = snapshot.TrackKey;
        _lyricsDocument = null;
        _currentLyricIndex = int.MinValue;
        CancelLyricsLoad();
        var cancellation = new CancellationTokenSource();
        _lyricsCancellation = cancellation;

        SetLyricsPanelVisible(true);
        LyricNowText.Text = "歌词加载中…";
        LyricNowText.ToolTip = null;
        LyricNextText.Text = string.Empty;

        _ = LoadLyricsAsync(snapshot.Title, snapshot.Artist, snapshot.TrackKey, cancellation.Token);
    }

    // 取消并释放当前歌词查询；释放后调用方需要把 _lyricsCancellation 设为 null。
    private void CancelLyricsLoad()
    {
        _lyricsCancellation?.Cancel();
        _lyricsCancellation?.Dispose();
        _lyricsCancellation = null;
    }

    /// <summary>后台加载歌词文档，回到 UI 线程前再次检查取消/当前曲目，避免竞态。</summary>
    private async Task LoadLyricsAsync(string title, string artist, string trackKey, CancellationToken cancellationToken)
    {
        try
        {
            var document = await _lyrics.GetAsync(title, artist, trackKey, cancellationToken).ConfigureAwait(false);
            if (_isClosed || cancellationToken.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isClosed || cancellationToken.IsCancellationRequested) return;
                if (!string.Equals(_lyricsTrackKey, trackKey, StringComparison.Ordinal)) return;
                _lyricsDocument = document;
                _currentLyricIndex = int.MinValue;
                if (!document.HasSyncedLyrics)
                {
                    SetLyricsPanelVisible(false);
                    return;
                }
                SetLyricsPanelVisible(true);
                RenderCurrentLyric(force: true);
            });
        }
        catch (OperationCanceledException)
        {
            // The track changed while the lookup was in flight.
        }
        catch (Exception ex)
        {
            AppLog.Warn($"歌词加载失败（{title} — {artist}）：{ex.GetType().Name}: {ex.Message}");
            if (_isClosed) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_isClosed && string.Equals(_lyricsTrackKey, trackKey, StringComparison.Ordinal))
                    SetLyricsPanelVisible(false);
            });
        }
    }

    // 无同步歌词时让歌词列宽度归零，把空间还给曲目列；同时隐藏整个面板。
    private void SetLyricsPanelVisible(bool visible)
    {
        LyricPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        LyricColumn.Width = visible ? new GridLength(1.15, GridUnitType.Star) : new GridLength(0);
    }

    /// <summary>
    /// 用当前估算/精确位置匹配 LRC 当前句并更新“当前 / 下一句”。
    /// 位置按时长取模（安全循环），并提前 140 ms 切换，抵消 ticker 轮询带来的感知延迟。
    /// </summary>
    private void RenderCurrentLyric(bool force = false)
    {
        var document = _lyricsDocument;
        if (_isClosed || document is null || document.Lines.Count == 0 || !_snapshot.HasTrack) return;

        var position = EstimatePosition(DateTimeOffset.Now);
        if (document.Duration is { } duration && duration.TotalSeconds > 5)
            position = TimeSpan.FromTicks(position.Ticks % duration.Ticks);
        position += TimeSpan.FromMilliseconds(140);

        var index = FindLyricLine(document.Lines, position);
        if (!force && index == _currentLyricIndex) return;
        _currentLyricIndex = index;

        // Before the first timestamp the song is still in its intro: show a music
        // note instead of falsely claiming the first lyric is being sung right now.
        string nowText;
        string nextText;
        string tooltip;
        if (index < 0)
        {
            nowText = "♪";
            nextText = document.Lines[0].Text;
            tooltip = $"前奏\n下一句：{nextText}";
        }
        else
        {
            nowText = document.Lines[index].Text;
            nextText = index + 1 < document.Lines.Count ? document.Lines[index + 1].Text : string.Empty;
            tooltip = nextText.Length > 0 ? $"{nowText}\n下一句：{nextText}" : nowText;
        }

        LyricNowText.Text = nowText;
        LyricNextText.Text = nextText;
        LyricNowText.ToolTip = tooltip;

        if (!force && SystemParameters.ClientAreaAnimation)
        {
            var fade = new DoubleAnimation { From = 0.35, To = 1.0, Duration = TimeSpan.FromMilliseconds(240) };
            LyricNowText.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        else if (force)
        {
            LyricNowText.BeginAnimation(UIElement.OpacityProperty, null);
        }
    }

    /// <summary>在按时间升序排列的歌词里做二分查找，返回最后一条 Time &lt;= position 的下标（没有则 -1）。</summary>
    private static int FindLyricLine(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        var low = 0;
        var high = lines.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (lines[middle].Time <= position)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }
        return result;
    }

    // 操作失败的短提示经由 LiveRegion 主动通知屏幕阅读器；计时结束后恢复均衡器。
    private void ShowFeedback(string text)
    {
        _feedbackText = text;
        FeedbackBadgeText.Text = text;
        FeedbackBadge.ToolTip = text;
        AutomationProperties.SetName(FeedbackBadgeText, text);
        _feedbackTimer.Stop();
        _feedbackTimer.Start();
        UpdatePlaybackChrome(_snapshot.IsPlaying);

        // WPF raises no live-region event automatically for a changed TextBlock.
        var peer = UIElementAutomationPeer.FromElement(FeedbackBadgeText)
                   ?? new FrameworkElementAutomationPeer(FeedbackBadgeText);
        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>没有可播控曲目时，根据“无会话/无进程/错误/不支持”选择差异化引导文案与动作。</summary>
    private void ConfigureEmptyState(SmtcSnapshot snapshot)
    {
        var running = snapshot.NetEaseProcessRunning;
        switch (snapshot.State)
        {
            case SmtcState.NoSession when running:
                EmptyTitleText.Text = "未收到网易云音乐的播放信息";
                EmptySubtitleText.Text = "播放歌曲，并确认已开启 SMTC";
                SetEmptyAction("开启方法", visible: true);
                break;
            case SmtcState.NoSession:
                EmptyTitleText.Text = "网易云音乐未在播放";
                EmptySubtitleText.Text = "打开客户端，播放任意歌曲";
                SetEmptyAction("打开网易云音乐", visible: true);
                break;
            case SmtcState.Error:
                EmptyTitleText.Text = "系统媒体会话暂不可用";
                EmptySubtitleText.Text = "点击重试，或查看本地日志";
                SetEmptyAction("重试", visible: true);
                break;
            case SmtcState.Unsupported:
                EmptyTitleText.Text = "此播控需要 Windows 11";
                EmptySubtitleText.Text = "请在高版本 Windows 11 上使用";
                SetEmptyAction(string.Empty, visible: false);
                break;
            case SmtcState.Connecting:
            default:
                EmptyTitleText.Text = "正在连接网易云音乐…";
                EmptySubtitleText.Text = "通过 Windows 系统媒体会话读取播放信息";
                SetEmptyAction(string.Empty, visible: false);
                break;
        }
    }

    // 空状态右下的操作按钮；文案和自动化名称一起更新，保证 UI Automation 可读。
    private void SetEmptyAction(string text, bool visible)
    {
        EmptyActionText.Text = text;
        EmptyActionButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EmptyActionButton.IsEnabled = visible && !_emptyActionBusy;
        AutomationProperties.SetName(EmptyActionButton, text);
    }

    // 仅当有曲目且没有待处理命令时，才按 SMTC 报告的能力启用按钮。
    private void UpdateControlAvailability()
    {
        var has = _snapshot.HasTrack && !_commandPending;
        PrevButton.IsEnabled = has && _snapshot.CanPrevious;
        NextButton.IsEnabled = has && _snapshot.CanNext;
        PlayPauseButton.IsEnabled = has && _snapshot.CanTogglePlayPause;
    }

    // 封面引用经常被新快照复用；只有 TrackKey 或字节数组引用变化才重新解码位图。
    private void UpdateCover(SmtcSnapshot snapshot)
    {
        if (string.Equals(_lastRenderedTrackKey, snapshot.TrackKey, StringComparison.Ordinal)
            && ReferenceEquals(_lastRenderedCover, snapshot.CoverBytes))
            return;

        _lastRenderedTrackKey = snapshot.TrackKey;
        _lastRenderedCover = snapshot.CoverBytes;
        CoverBrush.ImageSource = snapshot.CoverBytes is { Length: > 0 }
            ? TryCreateBitmap(snapshot.CoverBytes)
            : null;
    }

    // 曲目消失时同时丢掉缓存引用，避免下次同曲目错误命中旧图。
    private void ClearCover()
    {
        _lastRenderedTrackKey = null;
        _lastRenderedCover = null;
        CoverBrush.ImageSource = null;
    }

    // 在内存流上 OnLoad 解码并冻结，避免依赖已经关闭的流；坏图只记录警告而非崩溃。
    private static BitmapImage? TryCreateBitmap(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"封面图片解码失败：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // 三根竖条用不同时长/延迟的正弦缩放循环，构成“活着”的律动感。
    private Storyboard BuildEqualizerStoryboard()
    {
        var storyboard = new Storyboard();
        var specs = new (ScaleTransform Scale, double From, double To, double Millis, double Begin)[]
        {
            (EqScale1, 0.36, 1.0, 420, 0),
            (EqScale2, 0.62, 1.0, 520, 60),
            (EqScale3, 0.28, 0.96, 610, 140),
        };

        foreach (var spec in specs)
        {
            var animation = new DoubleAnimation
            {
                From = spec.From,
                To = spec.To,
                BeginTime = TimeSpan.FromMilliseconds(spec.Begin),
                Duration = TimeSpan.FromMilliseconds(spec.Millis),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(animation, spec.Scale);
            Storyboard.SetTargetProperty(animation, new PropertyPath(ScaleTransform.ScaleYProperty));
            storyboard.Children.Add(animation);
        }
        return storyboard;
    }

    /// <summary>统一切换均衡器/反馈徽标的可见性，并按播放状态启动或停止动画。</summary>
    private void UpdatePlaybackChrome(bool playing)
    {
        var hasFeedback = _feedbackText is not null;
        EqualizerPanel.Visibility = hasFeedback ? Visibility.Collapsed : Visibility.Visible;
        FeedbackBadge.Visibility = hasFeedback ? Visibility.Visible : Visibility.Collapsed;

        // A paused track keeps the bars as a quiet, motionless cue; it must not claim to be playing.
        EqualizerPanel.Opacity = playing ? 1.0 : 0.28;
        EqualizerPanel.ToolTip = playing ? "正在播放" : "已暂停";
        AutomationProperties.SetName(EqualizerPanel, playing ? "正在播放" : "已暂停");

        var animate = playing && !hasFeedback && SystemParameters.ClientAreaAnimation;
        if (animate && !_equalizerRunning)
        {
            _equalizerStoryboard.Begin(this, isControllable: true);
            _equalizerRunning = true;
        }
        else if (!animate && _equalizerRunning)
        {
            _equalizerStoryboard.Stop(this);
            _equalizerRunning = false;
        }
    }

    // 三个媒体按钮都走同一个串行命令入口，_commandPending 防止连续重入。
    private async void Previous_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.Previous);

    private async void Next_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.Next);

    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.PlayPause);

    /// <summary>发送媒体命令并立即轮询刷新界面；命令失败时展示短反馈。</summary>
    private async Task RunCommandAsync(SmtcAction action)
    {
        if (_commandPending || _isClosed || !_snapshot.HasTrack) return;
        _commandPending = true;
        UpdateControlAvailability();
        try
        {
            var result = await _smtc.SendAsync(action);
            var fresh = await _smtc.PollAsync();
            if (_isClosed) return;

            _commandPending = false;
            if (!result.Success)
            {
                ShowFeedback(result.Error == "rejected"
                    ? "网易云音乐没有响应这次操作"
                    : "播放控制暂时不可用");
            }
            ApplySnapshot(fresh);
        }
        catch (OperationCanceledException)
        {
            // Closing the widget.
        }
        catch (Exception ex)
        {
            AppLog.Error($"播放控制失败（{action}）", ex);
            if (!_isClosed)
            {
                _commandPending = false;
                ShowFeedback("播控操作失败，请重试");
            }
        }
        finally
        {
            _commandPending = false;
            if (!_isClosed) UpdateControlAvailability();
        }
    }

    /// <summary>丢弃旧的 SMTC manager 并重建会话；托盘/右键菜单和空状态“重试”共用。</summary>
    public async Task ReconnectAsync()
    {
        if (_emptyActionBusy || _isClosed) return;
        _emptyActionBusy = true;
        EmptyActionButton.IsEnabled = false;
        try
        {
            var snapshot = await _smtc.ReconnectAsync();
            if (!_isClosed) ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"重新连接媒体会话失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _emptyActionBusy = false;
            if (!_isClosed) EmptyActionButton.IsEnabled = EmptyActionButton.Visibility == Visibility.Visible;
        }
    }

    // 空状态按钮的含义由当前状态决定：错误重试 / 未开启 SMTC 看帮助 / 未启动网易云时启动它。
    private async void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;

        switch (_snapshot.State)
        {
            case SmtcState.Error:
                await ReconnectAsync();
                break;
            case SmtcState.NoSession when _snapshot.NetEaseProcessRunning:
                HelpRequested?.Invoke(this, EventArgs.Empty);
                break;
            case SmtcState.NoSession:
                if (NetEaseLauncher.OpenOrActivate())
                {
                    EmptySubtitleText.Text = "启动后请播放一首歌";
                    EmptyActionButton.IsEnabled = false;
                }
                else
                {
                    MessageBox.Show("没能打开网易云音乐。\n\n请从开始菜单手动启动客户端，或确认已安装网易云音乐。",
                        "MiscCloud", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                break;
        }
    }

    // 右键菜单与可点击区域只负责提升对应的事件，由 App 统一协调其他窗口。
    private void OpenTrack_Click(object sender, RoutedEventArgs e)
        => NetEaseLauncher.OpenOrActivate();

    private void MenuOpen_Click(object sender, RoutedEventArgs e) => NetEaseLauncher.OpenOrActivate();

    private void MenuReconnect_Click(object sender, RoutedEventArgs e) => _ = ReconnectAsync();

    private void MenuHelp_Click(object sender, RoutedEventArgs e) => HelpRequested?.Invoke(this, EventArgs.Empty);

    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke(this, EventArgs.Empty);

    private void MenuToggleTrayIcon_Click(object sender, RoutedEventArgs e)
        => TrayVisibilityToggleRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Keeps the taskbar menu label in sync with the notification-area visibility.</summary>
    public void SetTrayIconHidden(bool hidden)
    {
        TrayVisibilityMenuItem.Header = hidden ? "显示托盘图标" : "隐藏托盘图标";
    }

    // 任务栏变窄时逐级收起次要信息：先隐藏封面之外的元数据/操作边距，再隐藏歌手与说明文案。
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var showMeta = width >= 385;
        MetaPanel.Visibility = showMeta ? Visibility.Visible : Visibility.Collapsed;
        ControlPanel.Margin = new Thickness(0, 0, showMeta ? 7 : 1, 0);
        ArtistText.Visibility = width >= 300 ? Visibility.Visible : Visibility.Collapsed;
        EmptySubtitleText.Visibility = width >= 350 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Stop the hosted content before the taskbar window is rebuilt.</summary>
    public void DetachForRecreation()
    {
        _isClosed = true;
        StopRuntime();
    }

    /// <summary>幂等释放事件订阅、定时器、取消令牌、锁屏代理和任务栏宿主，保留 WPF 控件本身。</summary>
    private void StopRuntime()
    {
        if (_runtimeStopped) return;
        _runtimeStopped = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _lockScreen?.ActionRequested -= OnLockScreenAction;
        _lockScreen?.Dispose();
        _lockScreen = null;
        _lyricTicker.Stop();
        _lyricsCancellation?.Cancel();
        _lyricsCancellation?.Dispose();
        _lyricsCancellation = null;
        _loopCancellation?.Cancel();
        _loopCancellation?.Dispose();
        _loopCancellation = null;
        _feedbackTimer.Stop();
        if (_equalizerRunning)
        {
            _equalizerStoryboard.Stop(this);
            _equalizerRunning = false;
        }
        _host.Dispose();
    }

    // 窗口被外部关闭（包括任务栏重建）时兜底清理；StopRuntime 可以安全重复调用。
    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        StopRuntime();
        base.OnClosed(e);
    }
}
