using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MiscCloud.Services;

namespace MiscCloud;

/// <summary>
/// 非模态帮助窗口：说明如何在网易云音乐中开启 SMTC，并可立即重新检测会话。
/// 它只持有 SmtcService 用于 ReconnectAsync，不修改任何播放设置。
/// </summary>
public partial class HelpWindow : Window
{
    // Windows 11 的 DWM 属性名：20 = DWMWA_USE_IMMERSIVE_DARK_MODE，用于深色标题栏。
    private const int DwmwaUseImmersiveDarkMode = 20;
    private readonly SmtcService _smtc;
    // 防止双击“重新检测”并发发起多次会话重建。
    private bool _rechecking;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public HelpWindow(SmtcService smtc)
    {
        _smtc = smtc;
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
    }

    // 标题栏深色仅是外观增强；DWM 调用失败时窗口仍然可读可用。
    private void EnableDarkTitleBar()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var enabled = 1;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch
        {
            // The instructions remain readable even if the title bar stays light.
        }
    }

    // 打开网易云后不自动关闭帮助，用户还要回来点“重新检测”；
    // 取消 Topmost 后可让音乐客户端的设置页压在帮助窗口上方。
    private void OpenMusicButton_Click(object sender, RoutedEventArgs e)
    {
        if (NetEaseLauncher.OpenOrActivate())
        {
            // Keep the instructions available: the window now has its own taskbar button.
            // Dropping Topmost lets the music app's settings come in front while the guide stays open.
            Topmost = false;
            StatusText.Text = "已打开网易云音乐。按上面的步骤开启 SMTC，然后点「我已开启，重新检测」。";
            StatusText.Visibility = Visibility.Visible;
            return;
        }

        StatusText.Text = "没能打开网易云音乐，请从开始菜单手动打开它。";
        StatusText.Visibility = Visibility.Visible;
    }

    /// <summary>重新创建 SMTC 会话管理器；若已拿到曲目则说明 SMTC 生效，直接关闭帮助。</summary>
    private async void RecheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rechecking) return;
        _rechecking = true;
        RecheckButton.IsEnabled = false;
        OpenMusicButton.IsEnabled = false;
        StatusText.Text = "正在重新检测…";
        StatusText.Visibility = Visibility.Visible;

        try
        {
            var snapshot = await _smtc.ReconnectAsync();
            if (snapshot.HasTrack)
            {
                Close();
                return;
            }

            StatusText.Text = snapshot.State == SmtcState.Error
                ? "暂时无法读取 Windows 系统媒体会话，请稍后再试。"
                : "还没有收到网易云音乐的播放信息。请确认已勾选 SMTC，并在网易云音乐中播放一首歌。";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"帮助窗口重新检测失败：{ex.GetType().Name}: {ex.Message}");
            StatusText.Text = "重新检测没有成功，请稍后再试。";
        }
        finally
        {
            _rechecking = false;
            RecheckButton.IsEnabled = true;
            OpenMusicButton.IsEnabled = true;
        }
    }
}