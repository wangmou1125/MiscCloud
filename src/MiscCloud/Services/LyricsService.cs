using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MiscCloud.Services;

public sealed record LyricLine(TimeSpan Time, string Text);

/// <summary>A resolved, timed lyric document for the current SMTC track.</summary>
public sealed class LyricsDocument
{
    public string TrackKey { get; init; } = "";
    public IReadOnlyList<LyricLine> Lines { get; init; } = Array.Empty<LyricLine>();
    public TimeSpan? Duration { get; init; }
    public string MatchedTitle { get; init; } = "";
    public string MatchedArtist { get; init; } = "";
    public long SongId { get; init; }
    public string? Error { get; init; }
    public bool HasSyncedLyrics => Lines.Count > 0;
}

/// <summary>
/// Looks up timed lyrics for the current track through NetEase Cloud Music's public,
/// unauthenticated search/lyric endpoints. Only the track title and artist are sent.
/// Results are cached in memory for this app session.
/// </summary>
public sealed class LyricsService : IDisposable
{
    private static readonly HttpClient Client = CreateClient();
    private static readonly Regex ArtistSplit = new(@"[/,、&;＋+]|\b(?:feat\.?|ft\.?|featuring|with)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TimeTag = new(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex OffsetTag = new(@"\[offset\s*:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CreditWord = new(@"作词|作曲|词曲|编曲|演唱|原唱|吉他|贝斯|混音|母带|制作人|监制|出品|发行|OP|SP|录音|和声|制作|策划|统筹|营销|企划|混音工程师|母带工程师|音乐统筹|音乐总监|音响总监|乐队统筹|艺术总监|小号|萨克斯|长号|小提琴|大提琴|键盘|钢琴|Program|Midi|录音师|混音师|母带师|Rap|说唱|配唱|监棚|伴唱|和音|人声", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] VersionMarkers = { "伴奏", "纯音乐", "instrumental", "karaoke", "消音", "现场", "live", "remix", "dj", "加速", "降速", "0.8x", "1.2x", "翻唱", "cover", "片段", "铃声" };

    private readonly Dictionary<string, LyricsDocument> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<LyricsDocument>> _inFlight = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _disposed;

    private sealed record Candidate(long Id, string Name, string[] Artists, long DurationMs);

    public async Task<LyricsDocument> GetAsync(string title, string artist, string trackKey, CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LyricsService));

        Task<LyricsDocument> task;
        lock (_sync)
        {
            if (_cache.TryGetValue(trackKey, out var cached)) return cached;
            if (!_inFlight.TryGetValue(trackKey, out task!))
            {
                task = FetchDocumentAsync(title, artist, trackKey);
                _inFlight[trackKey] = task;
                _ = task.ContinueWith(completed =>
                {
                    lock (_sync)
                    {
                        _inFlight.Remove(trackKey);
                        if (completed.Status == TaskStatus.RanToCompletion)
                        {
                            if (_cache.Count >= 160) _cache.Clear();
                            _cache[trackKey] = completed.Result;
                        }
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LyricsDocument> FetchDocumentAsync(string title, string artist, string trackKey)
    {
        try
        {
            var candidate = await FindCandidateAsync(title, artist).ConfigureAwait(false);
            if (candidate is null)
            {
                AppLog.Info($"歌词未找到匹配曲目：{title} — {artist}");
                return new LyricsDocument { TrackKey = trackKey, Error = "no-match" };
            }

            var rawLrc = await FetchLrcAsync(candidate.Id).ConfigureAwait(false);
            var lines = ParseLrc(rawLrc);
            var filtered = FilterCredits(lines);
            var artists = string.Join("/", candidate.Artists);
            var duration = candidate.DurationMs > 0 ? TimeSpan.FromMilliseconds(candidate.DurationMs) : (TimeSpan?)null;

            if (filtered.Count == 0)
            {
                AppLog.Info($"歌词为空：{title} — {artist} → {candidate.Name} / {artists}");
                return new LyricsDocument
                {
                    TrackKey = trackKey,
                    MatchedTitle = candidate.Name,
                    MatchedArtist = artists,
                    SongId = candidate.Id,
                    Duration = duration,
                    Error = "no-synced-lyrics",
                };
            }

            var first = filtered[0].Time;
            var firstText = $"{(int)first.TotalMinutes}:{first.Seconds:00}";
            AppLog.Info($"歌词已加载：{title} — {artist} → {candidate.Name} / {artists}；{filtered.Count} 行；首句时间 {firstText}");
            return new LyricsDocument
            {
                TrackKey = trackKey,
                Lines = filtered,
                Duration = duration,
                MatchedTitle = candidate.Name,
                MatchedArtist = artists,
                SongId = candidate.Id,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn($"获取歌词失败（{title} — {artist}）：{ex.GetType().Name}: {ex.Message}");
            return new LyricsDocument { TrackKey = trackKey, Error = ex.GetType().Name };
        }
    }

    private static async Task<Candidate?> FindCandidateAsync(string title, string artist)
    {
        var cleanArtist = artist.Contains("未知", StringComparison.Ordinal) ? string.Empty : artist;
        var candidates = await SearchAsync($"{title} {cleanArtist}".Trim()).ConfigureAwait(false);
        var best = PickBest(candidates, title, cleanArtist);
        if (best is not null) return best;

        // Some artist credits are long or use a featured artist spelling that hurts search.
        candidates = await SearchAsync(title).ConfigureAwait(false);
        return PickBest(candidates, title, cleanArtist);
    }

    private static async Task<IReadOnlyList<Candidate>> SearchAsync(string query)
    {
        var url = "https://music.163.com/api/search/get/web?s=" + Uri.EscapeDataString(query) + "&type=1&offset=0&limit=10";
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!TryGetSongs(json.RootElement, out var songs)) return Array.Empty<Candidate>();

        var result = new List<Candidate>();
        foreach (var song in songs.EnumerateArray())
        {
            try
            {
                if (!song.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id)) continue;
                var name = ReadString(song, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;

                var artists = new List<string>();
                if (song.TryGetProperty("artists", out var artistArray) && artistArray.ValueKind == JsonValueKind.Array)
                    ReadArtists(artistArray, artists);
                else if (song.TryGetProperty("ar", out artistArray) && artistArray.ValueKind == JsonValueKind.Array)
                    ReadArtists(artistArray, artists);

                long duration = 0;
                if (song.TryGetProperty("duration", out var d) && d.TryGetInt64(out var dm)) duration = dm;
                else if (song.TryGetProperty("dt", out d) && d.TryGetInt64(out dm)) duration = dm;

                result.Add(new Candidate(id, name, artists.ToArray(), duration));
            }
            catch (InvalidOperationException)
            {
                // Skip a malformed entry from an upstream response.
            }
        }
        return result;
    }

    private static bool TryGetSongs(JsonElement root, out JsonElement songs)
    {
        songs = default;
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("songs", out songs) && songs.ValueKind == JsonValueKind.Array)
            return true;
        if (root.TryGetProperty("songs", out songs) && songs.ValueKind == JsonValueKind.Array)
            return true;
        return false;
    }

    private static void ReadArtists(JsonElement array, List<string> names)
    {
        foreach (var a in array.EnumerateArray())
        {
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                var name = n.GetString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
        }
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static Candidate? PickBest(IReadOnlyList<Candidate> candidates, string title, string artist)
    {
        var normalizedTitle = Normalize(title);
        if (normalizedTitle.Length == 0) return null;

        var artistTokens = ArtistSplit.Split(artist)
            .Select(Normalize)
            .Where(token => token.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        Candidate? best = null;
        var bestScore = int.MinValue;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var normalizedCandidate = Normalize(candidate.Name);
            if (normalizedCandidate.Length == 0) continue;

            int titleScore;
            if (normalizedCandidate == normalizedTitle) titleScore = 120;
            else if (normalizedCandidate.Contains(normalizedTitle, StringComparison.Ordinal) || normalizedTitle.Contains(normalizedCandidate, StringComparison.Ordinal)) titleScore = 75;
            else
            {
                var similarity = Dice(normalizedTitle, normalizedCandidate);
                if (similarity < 0.58) continue;
                titleScore = (int)(similarity * 60);
            }

            var artistMatch = candidate.Artists.Any(a => artistTokens.Contains(Normalize(a)));
            var artistScore = artistMatch ? 50 : artistTokens.Count > 0 ? -10 : 0;

            var penalty = 0;
            var candidateLower = candidate.Name.ToLowerInvariant();
            var titleLower = title.ToLowerInvariant();
            foreach (var marker in VersionMarkers)
            {
                if (candidateLower.Contains(marker, StringComparison.Ordinal) && !titleLower.Contains(marker, StringComparison.Ordinal))
                    penalty += 45;
            }

            var score = titleScore + artistScore - penalty - (i / 2);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return bestScore >= 90 ? best : null;
    }

    private static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var form = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(form.Length);
        foreach (var ch in form)
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(ch);
        }
        return builder.ToString();
    }

    private static double Dice(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Length < 2 || b.Length < 2) return 0;

        var bigrams = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < a.Length - 1; i++)
        {
            var gram = a.Substring(i, 2);
            bigrams[gram] = bigrams.TryGetValue(gram, out var count) ? count + 1 : 1;
        }

        var overlap = 0;
        for (var i = 0; i < b.Length - 1; i++)
        {
            var gram = b.Substring(i, 2);
            if (bigrams.TryGetValue(gram, out var count) && count > 0)
            {
                overlap++;
                bigrams[gram] = count - 1;
            }
        }
        return 2.0 * overlap / (a.Length + b.Length - 2);
    }

    private static bool IsCreditLine(string text)
    {
        var colon = text.IndexOfAny(new[] { ':', '：' });
        if (colon <= 0) return false;
        var prefix = text[..colon].Trim();
        if (prefix.Length == 0 || prefix.Length > 24) return false;
        if (prefix is "词" or "曲" or "鼓") return true;
        return CreditWord.IsMatch(prefix);
    }

    /// <summary>
    /// Strip production credits. Most LRC files put them in a colon-formatted
    /// block before the first sung line (often for 10-20 seconds on live tracks).
    /// Once real lyrics start, only an explicit credit noun before a colon is removed.
    /// </summary>
    private static List<LyricLine> FilterCredits(IReadOnlyList<LyricLine> lines)
    {
        var filtered = new List<LyricLine>(lines.Count);
        var sawLyrics = false;
        foreach (var line in lines)
        {
            var text = line.Text.Trim();
            if (text.Length == 0) continue;

            if (IsCreditLine(text)) continue;

            if (!sawLyrics)
            {
                var colon = text.IndexOfAny(new[] { ':', '：' });
                if (colon >= 0)
                {
                    var prefix = text[..colon].Trim();
                    if (prefix.Length <= 20 && !prefix.Contains('，') && !prefix.Contains('。'))
                        continue;
                }
            }

            sawLyrics = true;
            filtered.Add(line with { Text = text });
        }

        // Defensive fallback: never hide all lyrics only because a file is unusually formatted.
        return filtered.Count > 0 ? filtered : lines.ToList();
    }

    private static async Task<string> FetchLrcAsync(long songId)
    {
        var url = $"https://music.163.com/api/song/lyric?id={songId}&lv=-1&tv=-1&rv=-1&kv=-1";
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
        if (json.RootElement.TryGetProperty("lrc", out var lrc)
            && lrc.ValueKind == JsonValueKind.Object
            && lrc.TryGetProperty("lyric", out var lyric)
            && lyric.ValueKind == JsonValueKind.String)
            return lyric.GetString() ?? string.Empty;
        return string.Empty;
    }

    /// <summary>Parse standard LRC timestamps (and the common [offset:ms] tag).</summary>
    internal static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(lrc)) return result;

        var offsetMs = 0;
        var offsetMatch = OffsetTag.Match(lrc);
        if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, out var parsedOffset)) offsetMs = parsedOffset;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var matches = TimeTag.Matches(line);
            if (matches.Count == 0) continue;

            var text = TimeTag.Replace(line, "").Trim();
            if (text.Length == 0) continue;

            foreach (Match match in matches)
            {
                if (!int.TryParse(match.Groups[1].Value, out var minutes) || !int.TryParse(match.Groups[2].Value, out var seconds))
                    continue;
                var fractionText = match.Groups[3].Value;
                var milliseconds = 0;
                if (fractionText.Length == 1) milliseconds = (fractionText[0] - '0') * 100;
                else if (fractionText.Length == 2) milliseconds = int.Parse(fractionText) * 10;
                else if (fractionText.Length == 3) milliseconds = int.Parse(fractionText);

                var timeMs = ((long)minutes * 60 + seconds) * 1000 + milliseconds - offsetMs;
                if (timeMs < 0) timeMs = 0;
                if (!seen.Add(timeMs + "\u001f" + text)) continue;
                result.Add(new LyricLine(TimeSpan.FromMilliseconds(timeMs), text));
            }
        }

        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            // These public endpoints do not need a session. Keeping the cookie
            // container off means any Set-Cookie response is never stored or replayed.
            UseCookies = false,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(16) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        return client;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            _cache.Clear();
            _inFlight.Clear();
        }
    }
}
