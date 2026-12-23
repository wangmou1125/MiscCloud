using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MiscCloud.Services;

namespace MiscCloud;

/// <summary>Short, non-modal instructions for enabling NetEase Cloud Music's SMTC toggle.</summary>
public partial class HelpWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private readonly SmtcService _smtc;
    private bool _rechecking;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public HelpWindow(SmtcService smtc)
    {
        _smtc = smtc;
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
    }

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