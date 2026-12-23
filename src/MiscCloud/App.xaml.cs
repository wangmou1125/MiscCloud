using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Deskband11Lib.Wpf;
using MiscCloud.Services;

namespace MiscCloud;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\MiscCloud.Taskbar.SingleInstance";

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private SmtcService? _smtc;
    private LyricsService? _lyrics;
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;
    private HelpWindow? _helpWindow;
    private bool _isExiting;
    private bool _isRecreating;
    private bool _showHelpOnStartup;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await StartCoreAsync(e);
        }
        catch (Exception ex)
        {
            AppLog.Error("启动失败", ex);
            MessageBox.Show("MiscCloud 启动失败。\n\n请确认系统为 Windows 11 24H2 或更高版本，并查看日志：\n" + AppLog.PathForDisplay,
                "MiscCloud", MessageBoxButton.OK, MessageBoxImage.Warning);
            ExitApplication();
        }
    }

    private async Task StartCoreAsync(StartupEventArgs e)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        {
            MessageBox.Show("MiscCloud 任务栏播控需要 Windows 11 24H2（版本 26100）或更高版本。", "MiscCloud",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("未处理的进程异常", args.ExceptionObject as Exception);

        _smtc = new SmtcService();
        _lyrics = new LyricsService();
        _showHelpOnStartup = e.Args.Any(argument => string.Equals(argument, "--show-help", StringComparison.OrdinalIgnoreCase));
        _tray = new TrayIconService();
        _tray.OpenNetEaseRequested += (_, _) => NetEaseLauncher.OpenOrActivate();
        _tray.HelpRequested += (_, _) => ShowHelp();
        _tray.RefreshRequested += async (_, _) =>
        {
            if (_mainWindow is not null) await _mainWindow.ReconnectAsync();
        };
        _tray.ShowInstallFolderRequested += (_, _) => ShowInstallFolder();
        _tray.ExitRequested += (_, _) => ExitApplication();
        _tray.TrayVisibilityChanged += OnTrayVisibilityChanged;

        AppLog.Info("MiscCloud 启动");
        await CreateMainWindowAsync();
        if (_showHelpOnStartup && !_isExiting) ShowHelp();
    }

    private async Task CreateMainWindowAsync()
    {
        if (_smtc is null || _lyrics is null || _isExiting) return;

        var window = new MainWindow(_smtc, _lyrics);
        window.HelpRequested += OnHelpRequested;
        window.ExitRequested += OnExitRequested;
        window.SnapshotChanged += OnSnapshotChanged;
        window.TaskbarRecreationRequired += OnTaskbarRecreationRequired;
        window.TrayVisibilityToggleRequested += OnTrayVisibilityToggleRequested;
        _mainWindow = window;
        window.SetTrayIconHidden(_tray?.IsHidden ?? false);

        try
        {
            await window.PrepareTaskbarContentAsync();
            if (_isExiting)
            {
                window.Close();
                return;
            }
            window.Show();
            AppLog.Info("任务栏播控已挂载并显示");
        }
        catch (Exception ex)
        {
            window.TaskbarRecreationRequired -= OnTaskbarRecreationRequired;
            window.SnapshotChanged -= OnSnapshotChanged;
            if (ReferenceEquals(_mainWindow, window)) _mainWindow = null;
            AppLog.Error("无法挂载到任务栏", ex);
            try { window.Close(); } catch { }
            MessageBox.Show("无法把播控嵌入 Windows 任务栏。\n\n请确认系统为 Windows 11 24H2 或更高版本，并查看日志：\n" + AppLog.PathForDisplay,
                "MiscCloud", MessageBoxButton.OK, MessageBoxImage.Warning);
            ExitApplication();
        }
    }

    private void OnSnapshotChanged(SmtcSnapshot snapshot) => _tray?.UpdateFromSnapshot(snapshot);

    private async void OnTaskbarRecreationRequired(object? sender, EventArgs e)
    {
        if (_isExiting || _isRecreating || sender is not MainWindow oldWindow) return;
        _isRecreating = true;
        try
        {
            oldWindow.TaskbarRecreationRequired -= OnTaskbarRecreationRequired;
            oldWindow.TrayVisibilityToggleRequested -= OnTrayVisibilityToggleRequested;
            oldWindow.HelpRequested -= OnHelpRequested;
            oldWindow.ExitRequested -= OnExitRequested;
            oldWindow.SnapshotChanged -= OnSnapshotChanged;

            _mainWindow = null;
            oldWindow.DetachForRecreation();

            // Give Explorer time to finish rebuilding the taskbar before attaching again.
            await Task.Delay(1000);
            await CreateMainWindowAsync();

            if (oldWindow.IsWindowAlive()) oldWindow.Close();
        }
        catch (Exception ex)
        {
            AppLog.Error("重建任务栏播控失败", ex);
        }
        finally
        {
            _isRecreating = false;
        }
    }

    private void OnHelpRequested(object? sender, EventArgs e) => ShowHelp();

    private void ShowInstallFolder()
    {
        try
        {
            var executable = Environment.ProcessPath;
            var directory = string.IsNullOrEmpty(executable)
                ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
                : Path.GetDirectoryName(executable);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                directory = AppContext.BaseDirectory;
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开安装文件夹失败：{ex.GetType().Name}: {ex.Message}");
            MessageBox.Show("无法打开安装文件夹。\n\n" + ex.Message, "MiscCloud", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnExitRequested(object? sender, EventArgs e) => ExitApplication();

    private void OnTrayVisibilityChanged(object? sender, EventArgs e)
        => _mainWindow?.SetTrayIconHidden(_tray?.IsHidden ?? false);

    private void OnTrayVisibilityToggleRequested(object? sender, EventArgs e)
    {
        if (_tray is null) return;
        _tray.SetHidden(!_tray.IsHidden);
    }

    private void ShowHelp()
    {
        if (_smtc is null || _isExiting) return;
        if (_helpWindow is { IsLoaded: true })
        {
            _helpWindow.Topmost = true;
            _helpWindow.Activate();
            return;
        }

        var window = new HelpWindow(_smtc);
        _helpWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_helpWindow, window)) _helpWindow = null;
        };
        window.Show();
        window.Activate();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("UI 线程未处理异常", e.Exception);
        e.Handled = true;
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;
        try
        {
            _helpWindow?.Close();
            _helpWindow = null;
            if (_mainWindow is not null)
            {
                _mainWindow.SnapshotChanged -= OnSnapshotChanged;
                _mainWindow.TaskbarRecreationRequired -= OnTaskbarRecreationRequired;
                _mainWindow.TrayVisibilityToggleRequested -= OnTrayVisibilityToggleRequested;
                _mainWindow.HelpRequested -= OnHelpRequested;
                _mainWindow.ExitRequested -= OnExitRequested;
                if (!_mainWindow.IsWindowAlive()) { /* already gone */ }
                _mainWindow.Close();
                _mainWindow = null;
            }
            _tray?.Dispose();
            _tray = null;
            _smtc?.Dispose();
            _smtc = null;
            _lyrics?.Dispose();
            _lyrics = null;
            AppLog.Info("MiscCloud 已退出");
            if (_ownsMutex)
            {
                _instanceMutex?.ReleaseMutex();
                _ownsMutex = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("退出清理出错", ex);
        }
        finally
        {
            Shutdown(0);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ExitApplication();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _smtc?.Dispose();
        _lyrics?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
