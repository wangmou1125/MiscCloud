using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MiscCloud.Services;

/// <summary>
/// 查找、启动网易云音乐，或把已有主窗口恢复到前台。
/// 只做进程/窗口/注册表层面的定位，不注入进程，也不读取账号信息。
/// </summary>
public static class NetEaseLauncher
{
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    // 恢复最小化窗口后还需要 SetForegroundWindow；两者失败都直接退回启动新实例/无操作。
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>只按进程名 cloudmusic 判断（网易云没有可用的稳定官方法 API 入口）。</summary>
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

    /// <summary>
    /// 找到带主窗口的已有进程就恢复并前置；否则通过 App Paths 注册表或 PATH 启动 cloudmusic.exe。
    /// 返回 false 只表示调用层面失败，最终结果仍以实际进程/窗口状态为准。
    /// </summary>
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

    // 先尝试从正在运行的进程取 MainModule，再查 HKLM/HKCU 的 App Paths（32/64 位视图）。
    // 只返回路径，不保证存在；调用方会再检查 File.Exists 后回退到 PATH 里的 cloudmusic.exe。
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
