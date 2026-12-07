using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using GlintBox.App.Dialogs;
using GlintBox.App.ViewModels;
using GlintBox.Core.Config;
using GlintBox.Core.Models;

namespace GlintBox.App.Views;

public partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnBrowseCore(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "sing-box 内核|sing-box.exe|可执行文件|*.exe",
            Title = "选择 sing-box.exe"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            ViewModel.CorePath = dlg.FileName;
        }
    }

    private void OnExportPlainBackup(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "GlintBox 备份|*.glintbox.json|JSON 文件|*.json",
            FileName = $"GlintBox-Backup-{DateTime.Now:yyyyMMdd}.glintbox.json"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            File.WriteAllText(dlg.FileName, ViewModel.ExportBackupJson(null));
            ViewModel.StatusMessage = $"已导出明文备份: {dlg.FileName}";
        }
    }

    private void OnExportEncryptedBackup(object sender, RoutedEventArgs e)
    {
        var pwdDlg = new InputPromptDialog("设置加密密码", "请输入用于 AES-256-GCM 加密备份的密码（请牢记，丢失无法找回）：", isPassword: true)
        {
            Owner = Window.GetWindow(this)
        };
        if (pwdDlg.ShowDialog() != true || string.IsNullOrEmpty(pwdDlg.ResultText)) return;

        var dlg = new SaveFileDialog
        {
            Filter = "GlintBox 加密备份|*.glintbox.json|JSON 文件|*.json",
            FileName = $"GlintBox-Encrypted-{DateTime.Now:yyyyMMdd}.glintbox.json"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            File.WriteAllText(dlg.FileName, ViewModel.ExportBackupJson(pwdDlg.ResultText));
            ViewModel.StatusMessage = $"已导出加密备份: {dlg.FileName}";
        }
    }

    private async void OnImportMergeBackup(object sender, RoutedEventArgs e) => await ImportBackupInternalAsync(BackupImportMode.Merge);
    private async void OnImportOverwriteBackup(object sender, RoutedEventArgs e) => await ImportBackupInternalAsync(BackupImportMode.Overwrite);

    private async Task ImportBackupInternalAsync(BackupImportMode mode)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "GlintBox 备份|*.glintbox.json;*.sparkbox.json;*.json|所有文件|*.*",
            Title = "选择备份文件"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        var content = File.ReadAllText(dlg.FileName);
        string? password = null;
        if (BackupService.IsEncryptedBackup(content))
        {
            var pwdDlg = new InputPromptDialog("输入解密密码", "该备份文件已加密，请输入密码：", isPassword: true)
            {
                Owner = Window.GetWindow(this)
            };
            if (pwdDlg.ShowDialog() != true) return;
            password = pwdDlg.ResultText;
        }

        try
        {
            await ViewModel.ImportBackupJsonAsync(content, mode, password);
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"导入失败: {ex.Message}";
        }
    }

    private void OnExportSingBoxJson(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "sing-box 配置|*.json",
            FileName = "config.json"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            File.WriteAllText(dlg.FileName, ViewModel.ExportStandardSingBoxJson());
            ViewModel.StatusMessage = $"已导出标准 sing-box config.json: {dlg.FileName}";
        }
    }
}
