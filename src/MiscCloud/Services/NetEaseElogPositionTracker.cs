using System.IO;
using System.Globalization;
using System.Text;

namespace MiscCloud.Services;

/// <summary>
/// Recovers NetEase Cloud Music's actual playback position from its local
/// cloudmusic.elog playback events. Win32 NetEase's SMTC session exposes no
/// timeline, so this is the only local source for the real position (including
/// lyric-line seeks). The elog file is byte-substitution encoded; the mapping
/// below restores UTF-8 text. If the file is unavailable this tracker simply
/// reports false and the caller falls back to the estimated clock.
/// </summary>
public sealed class NetEaseElogPositionTracker
{
    private readonly string _path;
    private readonly byte[] _decodeTable = BuildDecodeTable();
    private readonly byte _encodedNewline;
    private long _offset = -1;
    private byte[] _pending = Array.Empty<byte>();

    private bool _hasState;
    private bool _playing;
    private bool _ended;
    private double _anchorSeconds;
    private long _anchorTickMs;
    private string? _songId;
    private bool _anchoredSinceSwitch;
    private bool _warned;

    public NetEaseElogPositionTracker()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetEase", "CloudMusic", "cloudmusic.elog"))
    {
    }

    public NetEaseElogPositionTracker(string path)
    {
        _path = path;
        _encodedNewline = FindEncodedNewline();
    }

    public bool IsAvailable
    {
        get
        {
            try { return File.Exists(_path); } catch { return false; }
        }
    }

    /// <summary>
    /// Reads newly appended elog data and returns the current playback position
    /// at the given system uptime tick. Returns false until a playback anchor has
    /// been observed (or after the track has ended / the client exited).
    /// </summary>
    public bool TryGetPosition(long nowTickMs, out TimeSpan position)
    {
        position = TimeSpan.Zero;
        if (!ReadNewData()) return false;
        if (!_hasState || _ended) return false;

        var seconds = _anchorSeconds;
        if (_playing)
        {
            var elapsed = (nowTickMs - _anchorTickMs) / 1000.0;
            if (elapsed < 0) elapsed = 0;
            seconds += elapsed;
        }
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return false;

        position = TimeSpan.FromSeconds(seconds);
        return true;
    }

    private bool ReadNewData()
    {
        try
        {
            if (!File.Exists(_path))
            {
                ResetReading();
                return false;
            }

            var length = new FileInfo(_path).Length;
            if (_offset < 0 || length < _offset)
            {
                ResetReading();
                _offset = 0;
                _pending = Array.Empty<byte>();
            }

            if (length == _offset) return true;

            var count = checked((int)Math.Min(length - _offset, int.MaxValue - 64));
            if (count <= 0) return true;

            var buffer = new byte[count];
            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
            {
                stream.Seek(_offset, SeekOrigin.Begin);
                var read = 0;
                while (read < count)
                {
                    var n = stream.Read(buffer, read, count - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != count) Array.Resize(ref buffer, read);
            }

            _offset += buffer.Length;
            ProcessEncodedBytes(buffer);
            return true;
        }
        catch (Exception ex)
        {
            if (!_warned)
            {
                _warned = true;
                AppLog.Warn($"读取网易云播放进度日志失败：{ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
    }

    private void ResetReading()
    {
        _offset = -1;
        _pending = Array.Empty<byte>();
        _hasState = false;
        _playing = false;
        _ended = false;
        _anchorSeconds = 0;
        _anchorTickMs = 0;
        _songId = null;
        _anchoredSinceSwitch = false;
    }

    private void ProcessEncodedBytes(byte[] chunk)
    {
        var combined = _pending.Length == 0 ? chunk : Concat(_pending, chunk);
        var cut = Array.LastIndexOf(combined, _encodedNewline);
        if (cut < 0)
        {
            _pending = combined;
            return;
        }

        var complete = new byte[cut + 1];
        Buffer.BlockCopy(combined, 0, complete, 0, complete.Length);
        var rest = new byte[combined.Length - complete.Length];
        Buffer.BlockCopy(combined, complete.Length, rest, 0, rest.Length);
        _pending = rest;
        ProcessDecodedText(Decode(complete));
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    private string Decode(byte[] bytes)
    {
        var mapped = new byte[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) mapped[i] = _decodeTable[bytes[i]];
        return Encoding.UTF8.GetString(mapped);
    }

    private void ProcessDecodedText(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            ProcessLine(line);
        }
    }

    private void ProcessLine(string line)
    {
        if (!line.Contains("【playing】", StringComparison.Ordinal) && !line.Contains("【app】", StringComparison.Ordinal))
            return;

        if (!TryReadTick(line, out var tick)) return;

        if (line.Contains("exitApp", StringComparison.Ordinal))
        {
            ResetReading();
            return;
        }
        if (!line.Contains("【playing】", StringComparison.Ordinal)) return;

        if (line.Contains("native播放state", StringComparison.Ordinal))
        {
            var state = ReadIntAfter(line, "\"native播放state\",");
            if (state is not (1 or 2)) return;
            if (!_hasState) return;

            if (_playing) AdvanceTo(tick);
            _playing = state == 1;
            _anchorTickMs = tick;
            _anchoredSinceSwitch = true;
            return;
        }

        if (line.Contains("setPlayingPosition", StringComparison.Ordinal))
        {
            var value = ReadDoubleAfter(line, "\"setPlayingPosition\",");
            if (value is null) return;
            _anchorSeconds = value.Value;
            _anchorTickMs = tick;
            _hasState = true;
            _ended = false;
            _anchoredSinceSwitch = true;
            return;
        }

        if (line.Contains("native播放资源load完成，开始播放", StringComparison.Ordinal))
        {
            var songId = ReadSongId(line);
            var sameSongReload = _hasState && _songId is not null && songId == _songId
                && !_ended && _anchoredSinceSwitch;
            if (!sameSongReload)
            {
                _anchorSeconds = 0;
                _anchorTickMs = tick;
                _songId = songId;
                _anchoredSinceSwitch = false;
            }
            _hasState = true;
            _playing = true;
            _ended = false;
            return;
        }

        if (line.Contains("native播放结束", StringComparison.Ordinal))
        {
            _ended = true;
            _playing = false;
        }
    }

    private void AdvanceTo(long tick)
    {
        var elapsed = (tick - _anchorTickMs) / 1000.0;
        if (elapsed > 0) _anchorSeconds += elapsed;
        _anchorTickMs = tick;
    }

    private static bool TryReadTick(string line, out long tick)
    {
        tick = 0;
        if (line.Length < 4 || line[0] != '[') return false;
        var close = line.IndexOf(']');
        if (close <= 1) return false;
        var parts = line.Substring(1, close - 1).Split(':');
        return parts.Length >= 4 && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out tick);
    }

    private static int? ReadIntAfter(string line, string marker)
    {
        var index = line.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return null;
        index += marker.Length;
        var start = index;
        while (index < line.Length && (line[index] == '-' || char.IsDigit(line[index]))) index++;
        if (index == start) return null;
        return int.TryParse(line.AsSpan(start, index - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? ReadDoubleAfter(string line, string marker)
    {
        var index = line.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return null;
        index += marker.Length;
        var start = index;
        while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == '-')) index++;
        if (index == start) return null;
        return double.TryParse(line.AsSpan(start, index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static string? ReadSongId(string line)
    {
        const string marker = "\"songId\":\"";
        var index = line.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return null;
        index += marker.Length;
        var start = index;
        while (index < line.Length && char.IsDigit(line[index])) index++;
        return index > start ? line.Substring(start, index - start) : null;
    }

    private static byte FindEncodedNewline()
    {
        var table = BuildDecodeTable();
        for (var b = 0; b < table.Length; b++)
            if (table[b] == (byte)'\n') return (byte)b;
        return (byte)'\n';
    }

    private static byte[] BuildDecodeTable()
    {
        var table = new byte[256];
        for (var b = 0; b < 256; b++)
        {
            var high = b >> 4;
            var low = b & 0x0F;
            var hexDigit = (high ^ ((low + 8) % 16)) % 16;
            table[b] = (byte)((hexDigit * 16 + (b >> 6) * 4 + ((~high) & 3)) & 0xFF);
        }
        return table;
    }
}
