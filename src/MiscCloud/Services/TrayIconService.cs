using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MiscCloud.Services;

/// <summary>
/// 通知区域图标与右键菜单。WinForms NotifyIcon 在 WPF UI 线程创建；
/// 隐藏状态写入 HKCU\Software\MiscCloud（DWORD：TrayIconHidden）。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const string SettingsKeyPath = @"Software\MiscCloud";
    private const string TrayHiddenValueName = "TrayIconHidden";

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _autoStartItem;
    private bool _disposed;

    // 服务本身不直接操作其他窗口/服务，只通过事件交给 App 协调。
    public event EventHandler? OpenNetEaseRequested;
    public event EventHandler? RefreshRequested;
    public event EventHandler? ShowInstallFolderRequested;
    public event EventHandler? HelpRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? TrayVisibilityChanged;

    /// <summary>True while the user has hidden the notification-area icon.</summary>
    public bool IsHidden { get; private set; }

    /// <summary>创建通知图标和菜单；读取上次的隐藏偏好，菜单项顺序固定。</summary>
    public TrayIconService()
    {
        var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? string.Empty) ?? SystemIcons.Application;
        IsHidden = ReadHiddenSetting();
        if (IsHidden) AppLog.Info("托盘图标当前处于隐藏状态；可在任务栏播控右键选择“显示托盘图标”恢复");

        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            Checked = StartupManager.IsEnabled(),
        };
        _autoStartItem.Click += (_, _) => ToggleAutoStart();

        var openItem = new ToolStripMenuItem("打开网易云音乐");
        openItem.Click += (_, _) => OpenNetEaseRequested?.Invoke(this, EventArgs.Empty);

        var refreshItem = new ToolStripMenuItem("重新检测网易云音乐");
        refreshItem.Click += (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty);

        var installFolderItem = new ToolStripMenuItem("打开安装文件夹");
        installFolderItem.Click += (_, _) => ShowInstallFolderRequested?.Invoke(this, EventArgs.Empty);

        var helpItem = new ToolStripMenuItem("SMTC 开启方法…");
        helpItem.Click += (_, _) => HelpRequested?.Invoke(this, EventArgs.Empty);

        // 隐藏后只能通过任务栏播控的右键菜单恢复，因此菜单提示要写清恢复入口。
        var hideTrayItem = new ToolStripMenuItem("隐藏托盘图标")
        {
            ToolTipText = "隐藏后可在任务栏播控上右键选择“显示托盘图标”恢复",
        };
        hideTrayItem.Click += (_, _) => SetHidden(true);

        var exitItem = new ToolStripMenuItem("退出 MiscCloud");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _menu = new ContextMenuStrip();
        _menu.Items.Add(openItem);
        _menu.Items.Add(refreshItem);
        _menu.Items.Add(installFolderItem);
        _menu.Items.Add(helpItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autoStartItem);
        _menu.Items.Add(hideTrayItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = icon,
            Text = "MiscCloud · 网易云音乐任务栏播控",
            ContextMenuStrip = _menu,
            Visible = !IsHidden,
        };
        _notifyIcon.DoubleClick += (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把通知图标提示文字更新为“♪ 歌名 — 歌手”，截到 Vista 后的 63 字符上限。</summary>
    public void UpdateFromSnapshot(SmtcSnapshot snapshot)
    {
        if (_disposed) return;
        var text = snapshot.HasTrack
            ? $"♪ {snapshot.Title} — {snapshot.Artist}"
            : "MiscCloud · 网易云音乐任务栏播控";
        if (text.Length > 63) text = text[..62] + "…";
        _notifyIcon.Text = text;
    }

    /// <summary>隐藏或恢复通知图标，并持久化选择；随后由 App 同步任务栏菜单的标题。</summary>
    public void SetHidden(bool hidden)
    {
        if (_disposed || IsHidden == hidden) return;
        IsHidden = hidden;
        _notifyIcon.Visible = !hidden;
        WriteHiddenSetting(hidden);
        TrayVisibilityChanged?.Invoke(this, EventArgs.Empty);
        AppLog.Info(hidden
            ? "已隐藏托盘图标；可在任务栏播控上右键选择“显示托盘图标”恢复"
            : "已显示托盘图标");
    }

    // 注册表读取失败时默认显示图标（更安全，用户可以重新找到入口）。
    private static bool ReadHiddenSetting()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            return key?.GetValue(TrayHiddenValueName) is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    // 写入失败只记录日志；下次启动会退回默认显示，不会丢功能。
    private static void WriteHiddenSetting(bool hidden)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
            key?.SetValue(TrayHiddenValueName, hidden ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存托盘图标显示设置失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // 勾选状态以实际注册表结果为准；失败时用气泡提示并恢复菜单勾选。
    private void ToggleAutoStart()
    {
        var next = !StartupManager.IsEnabled();
        var ok = StartupManager.SetEnabled(next);
        _autoStartItem.Checked = ok ? next : StartupManager.IsEnabled();
        if (!ok)
        {
            _notifyIcon.BalloonTipTitle = "MiscCloud";
            _notifyIcon.BalloonTipText = "无法更新开机自启动设置，详情见本地日志。";
            _notifyIcon.BalloonTipIcon = ToolTipIcon.Warning;
            _notifyIcon.ShowBalloonTip(3000);
        }
    }

    /// <summary>从通知区域移除图标并释放 ContextMenuStrip；可安全重复调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }
}
