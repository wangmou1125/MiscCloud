namespace MiscCloud.Services;

/// <summary>一次 UI 可见的播放状态枚举；Connecting 是尚未完成首次轮询时的初始态。</summary>
public enum SmtcState
{
    Connecting,
    Playing,
    Paused,
    NoSession,
    Unsupported,
    Error,
}

/// <summary>任务栏和锁屏按钮可发出的三种媒体命令。</summary>
public enum SmtcAction
{
    PlayPause,
    Next,
    Previous,
}

/// <summary>
/// 在一次 SMTC 轮询中读到的不可变快照。它还会携带可由 elog 补充的真实播放位置
/// （HasElogPosition/ElogPosition）以及供 UI 使用的观测时间。
/// </summary>
public sealed record SmtcSnapshot
{
    public SmtcState State { get; init; } = SmtcState.Connecting;
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string AlbumTitle { get; init; } = "";
    public string TrackKey { get; init; } = "";
    // 能力位原样来自 SMTC，用于禁用不可用按钮；CanTogglePlayPause 允许播放或暂停任一可用。
    public bool CanPlay { get; init; }
    public bool CanPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }
    // 以下为 SMTC 自带时间轴：当前网易云通常为 false/0。
    public bool HasTimeline { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    // 网易云日志（cloudmusic.elog）给出的真实位置，和 SMTC 时间轴分开保留。
    public bool HasElogPosition { get; init; }
    public TimeSpan ElogPosition { get; init; }
    // 同一曲目内封面可跨轮询复用；Detail 只在错误/不支持等状态带说明。
    public byte[]? CoverBytes { get; init; }
    public string? Detail { get; init; }
    public bool NetEaseProcessRunning { get; init; }
    // 生成本快照时的本地时间，是歌词时钟的基准（轮询等待延迟不会混入播放时长）。
    public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.Now;

    // HasTrack 不区分 Playing/Paused；IsPlaying 只认 Playing。
    public bool HasTrack => State is SmtcState.Playing or SmtcState.Paused;
    public bool IsPlaying => State == SmtcState.Playing;
    public bool CanTogglePlayPause => CanPlay || CanPause;
}

/// <summary>播放控制调用的结果：Error 为 null 表示已提交，rejected 表示播放器没有接受。</summary>
public readonly record struct SmtcCommandResult(bool Success, string? Error = null);
