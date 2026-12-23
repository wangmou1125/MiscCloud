using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Deskband11Lib.Wpf;
using MiscCloud.Services;

namespace MiscCloud;

/// <summary>
/// 应用入口与组合根：创建并持有 SMTC、歌词、托盘和窗口，
/// 协调单实例、任务栏重建、帮助窗口以及退出清理。
/// </summary>
public partial class App : Application
{
    // 当前登录会话内唯一的互斥体。用 Local\ 前缀保证只限制本机本会话的单实例。
    private const string InstanceMutexName = @"Local\MiscCloud.Taskbar.SingleInstance";

    // 生命周期所有者的引用。_ownsMutex 用于区分“本进程拥有锁”与“已有实例在运行”。
    private Mutex? _instanceMutex;

    private bool _ownsMutex;
    private SmtcService? _smtc;
    private LyricsService? _lyrics;
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;
    private HelpWindow? _helpWindow;
    // 退出/重建重入保护：Window 事件是异步的，可能和用户再次操作交错。
    private bool _isExiting;
    private bool _isRecreating;
    private bool _showHelpOnStartup;

    /// <summary>应用入口；所有启动异常都转成用户可读提示并写本地日志。</summary>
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

    /// <summary>
    /// 启动顺序固定为：版本检查 → 单实例互斥 → 异常处理 → 服务创建 → 事件接线 → 主窗口。
    /// 任一服务只在 UI 线程创建；其后台等待均使用 ConfigureAwait(false) 后切回 Dispatcher。
    /// </summary>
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
        // 等任务栏布局就绪后才挂载窗口，避免 Explorer 尚未创建任务栏时的空窗期。
        await CreateMainWindowAsync();
        if (_showHelpOnStartup && !_isExiting) ShowHelp();
    }

    /// <summary>创建主窗口、接入 App 级事件，并交给 TaskbarContentHost 完成真正的任务栏嵌入。</summary>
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

    /// <summary>
    /// Explorer 重建任务栏后，旧宿主会失效。先解耦旧窗口并等待布局稳定，
    /// 再创建新窗口；_isRecreating 防止同一轮重建重复触发。
    /// </summary>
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

    // 用“当前进程的可执行文件目录”定位安装位置，而不是写死路径；
    // 该快捷键是托盘上下文的等价入口。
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

    /// <summary>单例显示帮助窗口：窗口已加载时只前置，不重复创建。</summary>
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

    // 兜底吞掉 UI 线程异常并留日志，避免一次未处理异常直接带崩整个任务栏组件。
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("UI 线程未处理异常", e.Exception);
        e.Handled = true;
    }

    /// <summary>
    /// 幂等退出：解除事件订阅、关闭窗口和托盘/SMTC/歌词服务、释放互斥体，
    /// 最后调用 Shutdown。ShutdownMode=OnExplicitShutdown，不能依赖主窗口关闭自动退出。
    /// </summary>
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

    // 注销/关机前主动走同一套清理路径，避免托盘图标和单实例互斥体残留。
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ExitApplication();
        base.OnSessionEnding(e);
    }

    // OnExit 是最后一道保险：ExitApplication 已经清理时这些 Dispose 都是幂等的。
    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _smtc?.Dispose();
        _lyrics?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
