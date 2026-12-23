using Microsoft.Win32;

namespace MiscCloud.Services;

/// <summary>
/// 管理当前用户的 HKCU 开机自启动项（Run 值 MiscCloud，附加 --autostart）。
/// 不写 HKLM，也不需要管理员权限。
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MiscCloud";

    /// <summary>只把 Run 项的非空值视为已启用，不主动验证该路径是否仍存在。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 写入或删除 Run 值。启用时始终使用当前进程的绝对路径并用引号包住，
    /// 避免带空格的安装路径（例如自定义安装目录）被拆分；失败只返回 false 并记日志。
    /// </summary>
    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;
            if (enabled)
            {
                var executable = Environment.ProcessPath;
                if (string.IsNullOrEmpty(executable)) return false;
                key.SetValue(ValueName, $"\"{executable}\" --autostart");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"更新开机自启动设置失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
