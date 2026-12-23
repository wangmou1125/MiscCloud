namespace MiscCloud.Services;

public enum SmtcState
{
    Connecting,
    Playing,
    Paused,
    NoSession,
    Unsupported,
    Error,
}

public enum SmtcAction
{
    PlayPause,
    Next,
    Previous,
}

/// <summary>Immutable view of what the Windows system media session told us.</summary>
public sealed record SmtcSnapshot
{
    public SmtcState State { get; init; } = SmtcState.Connecting;
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string AlbumTitle { get; init; } = "";
    public string TrackKey { get; init; } = "";
    public bool CanPlay { get; init; }
    public bool CanPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }
    public bool HasTimeline { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public bool HasElogPosition { get; init; }
    public TimeSpan ElogPosition { get; init; }
    public byte[]? CoverBytes { get; init; }
    public string? Detail { get; init; }
    public bool NetEaseProcessRunning { get; init; }
    public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.Now;

    public bool HasTrack => State is SmtcState.Playing or SmtcState.Paused;
    public bool IsPlaying => State == SmtcState.Playing;
    public bool CanTogglePlayPause => CanPlay || CanPause;
}

public readonly record struct SmtcCommandResult(bool Success, string? Error = null);
