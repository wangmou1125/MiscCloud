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

    // NetEase's built-in SMTC does not report a timeline. This local clock advances the
    // lyrics from the moment playback was observed; the SMTC timeline wins when present.
    private string? _clockTrackKey;
    private TimeSpan _clockBase;
    private DateTimeOffset _clockAnchor;
    private bool _clockPlaying;

    public event EventHandler? HelpRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? TrayVisibilityToggleRequested;
    public event EventHandler? TaskbarRecreationRequired;
    public event Action<SmtcSnapshot>? SnapshotChanged;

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

        _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _feedbackTimer.Tick += (_, _) =>
        {
            _feedbackTimer.Stop();
            _feedbackText = null;
            if (!_isClosed) UpdatePlaybackChrome(_snapshot.IsPlaying);
        };

        _lyricTicker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _lyricTicker.Tick += (_, _) =>
        {
            if (!_isClosed) RenderCurrentLyric();
        };

        _equalizerStoryboard = BuildEqualizerStoryboard();
        Loaded += OnLoaded;
    }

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

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_isClosed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosed) ApplySystemPalette();
        }));
    }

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

    private void OnLockScreenAction(SmtcAction action)
    {
        if (_isClosed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosed) _ = RunCommandAsync(action);
        }));
    }

    private void UpdateTrackText()
    {
        ArtistText.Text = _snapshot.HasTrack ? _snapshot.Artist : string.Empty;
    }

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

    private TimeSpan EstimatePosition(DateTimeOffset now)
    {
        var position = _clockBase;
        if (_clockPlaying) position += now - _clockAnchor;
        return position < TimeSpan.Zero ? TimeSpan.Zero : position;
    }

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

    private void CancelLyricsLoad()
    {
        _lyricsCancellation?.Cancel();
        _lyricsCancellation?.Dispose();
        _lyricsCancellation = null;
    }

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

    private void SetLyricsPanelVisible(bool visible)
    {
        LyricPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        LyricColumn.Width = visible ? new GridLength(1.15, GridUnitType.Star) : new GridLength(0);
    }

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

    private void SetEmptyAction(string text, bool visible)
    {
        EmptyActionText.Text = text;
        EmptyActionButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EmptyActionButton.IsEnabled = visible && !_emptyActionBusy;
        AutomationProperties.SetName(EmptyActionButton, text);
    }

    private void UpdateControlAvailability()
    {
        var has = _snapshot.HasTrack && !_commandPending;
        PrevButton.IsEnabled = has && _snapshot.CanPrevious;
        NextButton.IsEnabled = has && _snapshot.CanNext;
        PlayPauseButton.IsEnabled = has && _snapshot.CanTogglePlayPause;
    }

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

    private void ClearCover()
    {
        _lastRenderedTrackKey = null;
        _lastRenderedCover = null;
        CoverBrush.ImageSource = null;
    }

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

    private async void Previous_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.Previous);

    private async void Next_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.Next);

    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await RunCommandAsync(SmtcAction.PlayPause);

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

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        StopRuntime();
        base.OnClosed(e);
    }
}
