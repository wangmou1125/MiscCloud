using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MiscCloud.Services;

/// <summary>Finds, launches or brings NetEase Cloud Music to the foreground.</summary>
public static class NetEaseLauncher
{
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static bool IsRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("cloudmusic");
            var any = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Restore an existing window, otherwise let NetEase's single-instance handler surface it.</summary>
    public static bool OpenOrActivate()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("cloudmusic"))
            {
                using (process)
                {
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    ShowWindowAsync(handle, SW_RESTORE);
                    SetForegroundWindow(handle);
                    return true;
                }
            }

            var path = FindExecutablePath();
            var fileName = path is not null && File.Exists(path) ? path : "cloudmusic.exe";
            Process.Start(new ProcessStartInfo(fileName) { UseShellExecute = true });
            AppLog.Info($"已请求启动网易云音乐：{fileName}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开网易云音乐失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string? FindExecutablePath()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("cloudmusic"))
            {
                using (process)
                {
                    var path = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
            }
        }
        catch
        {
            // Fall through to the registry.
        }

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\cloudmusic.exe");
                    var value = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(value)) return value.Trim('"');
                }
                catch
                {
                    // Try the next registry view.
                }
            }
        }
        return null;
    }
}
