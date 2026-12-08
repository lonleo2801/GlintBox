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
    private readonly ConcurrentQueue<LogEntryItem> _pendingReconnectLogs = new();
    private readonly DispatcherTimer _flushTimer;

    [ObservableProperty] private bool _showDebug;
    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showWarn = true;
    [ObservableProperty] private bool _showError = true;
    [ObservableProperty] private bool _showReconnectOnly;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public bool IsNormalLogMode => !ShowReconnectOnly;

    public ObservableCollection<LogEntryItem> FilteredLogs { get; } = new();

    public event Action? BatchAppended;

    public LogsViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.LogAdded += item => _pendingLogs.Enqueue(item);
        _controller.ReconnectLogAdded += item => _pendingReconnectLogs.Enqueue(item);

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

    partial void OnShowReconnectOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNormalLogMode));
        RebuildList();
        StatusMessage = value
            ? $"当前显示运行以来的全部重连与触发原因日志（共 {FilteredLogs.Count} 条，不会随常规日志滚动或清空消失）"
            : string.Empty;
    }

    private void DrainPendingLogs()
    {
        var hasRegular = !_pendingLogs.IsEmpty;
        var hasReconnect = !_pendingReconnectLogs.IsEmpty;
        if (!hasRegular && !hasReconnect) return;

        var addedAny = false;
        while (_pendingLogs.TryDequeue(out var item))
        {
            if (!ShowReconnectOnly && MatchesFilter(item))
            {
                FilteredLogs.Add(item);
                addedAny = true;
            }
        }

        while (_pendingReconnectLogs.TryDequeue(out var rItem))
        {
            if (ShowReconnectOnly && MatchesSearch(rItem))
            {
                FilteredLogs.Add(rItem);
                addedAny = true;
            }
        }

        if (!ShowReconnectOnly)
        {
            while (FilteredLogs.Count > MaxVisibleLogs)
            {
                FilteredLogs.RemoveAt(0);
            }
        }

        if (addedAny)
        {
            if (ShowReconnectOnly)
            {
                StatusMessage = $"当前显示运行以来的全部重连与触发原因日志（共 {FilteredLogs.Count} 条，不会随常规日志滚动或清空消失）";
            }
            BatchAppended?.Invoke();
        }
    }

    private void RebuildList()
    {
        FilteredLogs.Clear();
        IEnumerable<LogEntryItem> matched = ShowReconnectOnly
            ? _controller.GetReconnectLogsSnapshot().Where(MatchesSearch)
            : _controller.GetLogsSnapshot().Where(MatchesFilter).TakeLast(MaxVisibleLogs);
        foreach (var item in matched)
        {
            FilteredLogs.Add(item);
        }
    }

    private bool MatchesSearch(LogEntryItem item)
    {
        var q = SearchText?.Trim();
        if (string.IsNullOrEmpty(q)) return true;

        return item.Message.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Source.Contains(q, StringComparison.OrdinalIgnoreCase);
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
        return levelOk && MatchesSearch(item);
    }

    [RelayCommand]
    private void ClearLogs()
    {
        while (_pendingLogs.TryDequeue(out _)) { }
        _controller.ClearLogs();
        if (ShowReconnectOnly)
        {
            StatusMessage = "已清空常规运行日志（运行以来的重连日志已持久保留，不会被清除）";
            return;
        }
        FilteredLogs.Clear();
        StatusMessage = "已清空常规运行日志（重连日志已独立保留）";
    }

    [RelayCommand]
    private void CopyRedactedLogs()
    {
        var sourceLogs = ShowReconnectOnly
            ? _controller.GetReconnectLogsSnapshot()
            : _controller.GetLogsSnapshot();
        var text = LogRedactor.FormatRedactedLogBundle(sourceLogs, _controller.State);
        Clipboard.SetText(text);
        StatusMessage = ShowReconnectOnly
            ? "已复制脱敏重连日志到剪贴板（已隐藏 UUID / 密码 / 节点地址）"
            : "已复制脱敏日志到剪贴板（已隐藏 UUID / 密码 / 节点地址）";
    }

    [RelayCommand]
    private void ExportRedactedLogs()
    {
        var prefix = ShowReconnectOnly ? "GlintBox-Reconnect" : "GlintBox-Redacted";
        var dlg = new SaveFileDialog
        {
            Filter = "日志文件|*.log;*.txt",
            FileName = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.log"
        };
        if (dlg.ShowDialog() == true)
        {
            var sourceLogs = ShowReconnectOnly
                ? _controller.GetReconnectLogsSnapshot()
                : _controller.GetLogsSnapshot();
            var text = LogRedactor.FormatRedactedLogBundle(sourceLogs, _controller.State);
            File.WriteAllText(dlg.FileName, text);
            StatusMessage = $"已导出脱敏排障日志: {dlg.FileName}";
        }
    }
}
