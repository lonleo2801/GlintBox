using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using GlintBox.App.Helpers;
using GlintBox.Core.Runtime;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class AppUpdateDialog : FluentWindow
{
    private readonly GlintBoxController _controller;
    private readonly AppReleaseInfo _release;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public string? DownloadedInstallerPath { get; private set; }

    public AppUpdateDialog(GlintBoxController controller, AppReleaseInfo release)
    {
        _controller = controller;
        _release = release;
        InitializeComponent();
        ThemeCoordinator.AttachGlassBackdrop(this);

        var curVer = AppUpdaterService.GetCurrentAppVersion();
        HeadlineText.Text = $"发现新版本 v{release.Version}";
        MetaText.Text = release.PublishedAt.HasValue
            ? $"发布时间: {release.PublishedAt.Value.LocalDateTime:yyyy-MM-dd HH:mm} · {release.Name}"
            : release.Name;

        CurrentVersionBadge.Text = $"当前 v{curVer}";
        TargetVersionBadge.Text = $"最新 v{release.Version}";
        SizeBadgeText.Text = release.AssetSizeBytes > 0
            ? $"安装包体积: {ByteFormatHelper.FormatBytes(release.AssetSizeBytes)}"
            : release.AssetName;

        NotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? "该版本包含稳定性改进与功能更新（发布者未填写详细更新日志）。"
            : release.ReleaseNotes.Trim();

        ViewGithubBtn.IsEnabled = !string.IsNullOrWhiteSpace(release.HtmlUrl);
    }

    private async void OnStartUpdate(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;
        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();

        InstallUpdateBtn.IsEnabled = false;
        CancelBtn.Content = "取消下载";
        DownloadProgressBar.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = _release.AssetSizeBytes <= 0;
        ProgressStatusText.Foreground = (System.Windows.Media.Brush)FindResource("InfoBrush");
        ProgressStatusText.Text = "正在连接 GitHub 下载安装包...";

        var progress = new Progress<(long Downloaded, long Total)>(p =>
        {
            if (p.Total > 0)
            {
                DownloadProgressBar.IsIndeterminate = false;
                var pct = Math.Clamp(p.Downloaded * 100.0 / p.Total, 0, 100);
                DownloadProgressBar.Value = pct;
                ProgressStatusText.Text = $"正在下载: {ByteFormatHelper.FormatBytes(p.Downloaded)} / {ByteFormatHelper.FormatBytes(p.Total)} ({pct:F0}%)";
            }
            else
            {
                DownloadProgressBar.IsIndeterminate = true;
                ProgressStatusText.Text = $"正在下载: {ByteFormatHelper.FormatBytes(p.Downloaded)}";
            }
        });

        try
        {
            var path = await _controller.AppUpdater.DownloadInstallerAsync(
                _release,
                _controller.IsConnected,
                _controller.IsConnected ? _controller.State.MixedPort : null,
                progress,
                _downloadCts.Token);

            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 100;
            ProgressStatusText.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            ProgressStatusText.Text = "下载并校验完成，正在启动覆盖安装并重启 GlintBox...";

            DownloadedInstallerPath = path;
            _isDownloading = false;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            _isDownloading = false;
            InstallUpdateBtn.IsEnabled = true;
            CancelBtn.Content = "稍后再说";
            DownloadProgressBar.Visibility = Visibility.Collapsed;
            ProgressStatusText.Text = "已取消下载。";
        }
        catch (Exception ex)
        {
            _isDownloading = false;
            InstallUpdateBtn.IsEnabled = true;
            CancelBtn.Content = "稍后再说";
            DownloadProgressBar.Visibility = Visibility.Collapsed;
            ProgressStatusText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            ProgressStatusText.Text = $"下载或校验失败: {ex.Message}";
        }
    }

    private void OnViewOnGitHub(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_release.HtmlUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_release.HtmlUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }

        DialogResult = false;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        base.OnClosing(e);
    }
}
