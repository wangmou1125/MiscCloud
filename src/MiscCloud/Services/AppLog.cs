using System.IO;

namespace MiscCloud.Services;

// 极简本地诊断日志：只写 %LOCALAPPDATA%\MiscCloud\logs\app.log，绝不联网或上报。
// 所有写操作都吞掉异常，日志系统本身不能成为启动失败的来源。

/// <summary>线程安全的小型本地日志，单个文件超过 512 KB 时轮转到 app.log.old。</summary>
internal static class AppLog
{
    // UI 线程/后台轮询都会写日志；锁住单个 File.AppendAllText 调用即可避免行交错。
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

    /// <summary>给界面提示用的日志绝对路径（不创建、不读取）。</summary>
    public static string PathForDisplay => FilePath;

    // 三个级别只是前缀区分；日志不包含歌词正文或账号信息。
    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? exception = null)
        => Write("ERROR", exception is null ? message : $"{message}: {exception.GetType().Name}: {exception.Message}");

    // ISO 样式本地时间 + 毫秒偏移，便于把播放状态和外部日志对齐。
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
