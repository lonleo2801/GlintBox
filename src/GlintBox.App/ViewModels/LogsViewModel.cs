using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class LogsViewModel : ObservableObject
{
    private const int MaxVisibleLogs = 800;
    private readonly GlintBoxController _controller;
    private readonly ConcurrentQueue<LogEntryItem> _pendingLogs = new();
    private readonly DispatcherTimer _flushTimer;

    [ObservableProperty] private bool _showDebug;
    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showWarn = true;
    [ObservableProperty] private bool _showError = true;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<LogEntryItem> FilteredLogs { get; } = new();

    public event Action? BatchAppended;

    public LogsViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.LogAdded += item => _pendingLogs.Enqueue(item);

        var disp = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _flushTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => DrainPendingLogs(), disp);
        _flushTimer.Start();

        RebuildList();
    }

    partial void OnShowDebugChanged(bool value) => RebuildList();
    partial void OnShowInfoChanged(bool value) => RebuildList();
    partial void OnShowWarnChanged(bool value) => RebuildList();
    partial void OnShowErrorChanged(bool value) => RebuildList();
    partial void OnSearchTextChanged(string value) => RebuildList();

    private void DrainPendingLogs()
    {
        if (_pendingLogs.IsEmpty) return;

        var addedAny = false;
        while (_pendingLogs.TryDequeue(out var item))
        {
            if (MatchesFilter(item))
            {
                FilteredLogs.Add(item);
                addedAny = true;
            }
        }

        while (FilteredLogs.Count > MaxVisibleLogs)
        {
            FilteredLogs.RemoveAt(0);
        }

        if (addedAny)
        {
            BatchAppended?.Invoke();
        }
    }

    private void RebuildList()
    {
        FilteredLogs.Clear();
        var matched = _controller.GetLogsSnapshot()
            .Where(MatchesFilter)
            .TakeLast(MaxVisibleLogs);
        foreach (var item in matched)
        {
            FilteredLogs.Add(item);
        }
    }

    private bool MatchesFilter(LogEntryItem item)
    {
        var levelOk = item.Level switch
        {
            GlintLogLevel.Debug => ShowDebug,
            GlintLogLevel.Info => ShowInfo,
            GlintLogLevel.Warn => ShowWarn,
            GlintLogLevel.Error => ShowError,
            _ => true
        };
        if (!levelOk) return false;

        var q = SearchText?.Trim();
        if (string.IsNullOrEmpty(q)) return true;

        return item.Message.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Source.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void ClearLogs()
    {
        while (_pendingLogs.TryDequeue(out _)) { }
        _controller.ClearLogs();
        FilteredLogs.Clear();
        StatusMessage = "已清空日志";
    }

    [RelayCommand]
    private void CopyRedactedLogs()
    {
        var text = LogRedactor.FormatRedactedLogBundle(_controller.GetLogsSnapshot(), _controller.State);
        Clipboard.SetText(text);
        StatusMessage = "已复制脱敏日志到剪贴板（已隐藏 UUID / 密码 / 节点地址）";
    }

    [RelayCommand]
    private void ExportRedactedLogs()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "日志文件|*.log;*.txt",
            FileName = $"GlintBox-Redacted-{DateTime.Now:yyyyMMdd-HHmmss}.log"
        };
        if (dlg.ShowDialog() == true)
        {
            var text = LogRedactor.FormatRedactedLogBundle(_controller.GetLogsSnapshot(), _controller.State);
            File.WriteAllText(dlg.FileName, text);
            StatusMessage = $"已导出脱敏排障日志: {dlg.FileName}";
        }
    }
}
