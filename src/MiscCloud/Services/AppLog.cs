using System.IO;

namespace MiscCloud.Services;

/// <summary>Small local diagnostic log. No network, no telemetry.</summary>
internal static class AppLog
{
    private static readonly object Sync = new();
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiscCloud", "logs");
    private static readonly string FilePath = Path.Combine(Folder, "app.log");

    static AppLog()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var info = new FileInfo(FilePath);
            if (info.Exists && info.Length > 512 * 1024)
                File.Move(FilePath, FilePath + ".old", overwrite: true);
        }
        catch
        {
            // Logging must never prevent the taskbar widget from running.
        }
    }

    public static string PathForDisplay => FilePath;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? exception = null)
        => Write("ERROR", exception is null ? message : $"{message}: {exception.GetType().Name}: {exception.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Ignore disk-full / locked-log situations.
        }
    }
}
