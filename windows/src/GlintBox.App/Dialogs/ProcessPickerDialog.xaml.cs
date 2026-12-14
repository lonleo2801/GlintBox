using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using GlintBox.Core.Models;
using GlintBox.Core.Windows;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class ProcessPickerDialog : FluentWindow
{
    public sealed class SelectableProcessItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public ProcessEntry Entry { get; }
        public string Name => Entry.Name;
        public int Pid => Entry.Pid;
        public string ExecutablePath => Entry.ExecutablePath ?? string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public SelectableProcessItem(ProcessEntry entry, bool isSelected = false)
        {
            Entry = entry;
            _isSelected = isSelected;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private List<SelectableProcessItem> _allItems = new();
    private List<SelectableProcessItem> _filteredItems = new();
    private bool _isDragSelecting;
    private bool _dragTargetState;
    private int _lastDraggedIndex = -1;

    public List<ProcessEntry> SelectedProcesses { get; private set; } = new();
    public ProcessEntry? SelectedProcess => SelectedProcesses.FirstOrDefault();

    public ProcessPickerDialog()
    {
        InitializeComponent();
        GlintBox.App.Helpers.ThemeCoordinator.AttachGlassBackdrop(this);
        LoadProcesses();
    }

    private void LoadProcesses()
    {
        var previousSelectedKeys = _allItems
            .Where(i => i.IsSelected)
            .Select(BuildItemKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _allItems = ProcessInspector.GetRunningApplications()
            .Select(p =>
            {
                var item = new SelectableProcessItem(p);
                item.IsSelected = previousSelectedKeys.Contains(BuildItemKey(item));
                return item;
            })
            .ToList();

        ApplyFilter();
    }

    private static string BuildItemKey(SelectableProcessItem item) =>
        !string.IsNullOrWhiteSpace(item.ExecutablePath) ? item.ExecutablePath : $"{item.Name}#{item.Pid}";

    private void ApplyFilter()
    {
        var q = SearchBox.Text?.Trim() ?? string.Empty;
        _filteredItems = string.IsNullOrEmpty(q)
            ? _allItems.ToList()
            : _allItems.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (p.ExecutablePath?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        ProcessGrid.ItemsSource = _filteredItems;
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        var selectedCount = _allItems.Count(i => i.IsSelected);
        SelectionSummaryText.Text = $"已选 {selectedCount} 项（当前筛选 {_filteredItems.Count} 项）· 按住左键上下拖动可连选";
        ConfirmBtn.Content = selectedCount > 0 ? $"确认选择 ({selectedCount})" : "确认选择";
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void OnRefresh(object sender, RoutedEventArgs e) => LoadProcesses();

    private void OnSelectAllFiltered(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredItems)
        {
            item.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void OnInvertFiltered(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredItems)
        {
            item.IsSelected = !item.IsSelected;
        }
        UpdateSelectionSummary();
    }

    private void OnClearFiltered(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredItems)
        {
            item.IsSelected = false;
        }
        UpdateSelectionSummary();
    }

    private void OnGridPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dep) return;
        if (FindAncestor<DataGridColumnHeader>(dep) is not null ||
            FindAncestor<ScrollBar>(dep) is not null)
        {
            return;
        }

        var row = FindAncestor<DataGridRow>(dep);
        if (row?.Item is not SelectableProcessItem item) return;

        var idx = _filteredItems.IndexOf(item);
        if (idx < 0) return;

        ProcessGrid.SelectedItem = item;

        // Preserve double-click shortcut when clicking directly on an unselected row
        if (e.ClickCount >= 2 && _allItems.Count(i => i.IsSelected) <= 1)
        {
            item.IsSelected = true;
            UpdateSelectionSummary();
            return;
        }

        _dragTargetState = !item.IsSelected;
        item.IsSelected = _dragTargetState;
        _lastDraggedIndex = idx;
        _isDragSelecting = true;
        ProcessGrid.CaptureMouse();
        UpdateSelectionSummary();
        e.Handled = true;
    }

    private void OnGridPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragSelecting || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var pt = e.GetPosition(ProcessGrid);

        // Auto-scroll smoothly when dragging near top or bottom of viewport
        var scrollViewer = FindDescendant<ScrollViewer>(ProcessGrid);
        if (scrollViewer is not null)
        {
            if (pt.Y < 38)
            {
                scrollViewer.LineUp();
            }
            else if (pt.Y > ProcessGrid.ActualHeight - 28)
            {
                scrollViewer.LineDown();
            }
        }

        var hit = VisualTreeHelper.HitTest(ProcessGrid, pt);
        var row = hit?.VisualHit is not null ? FindAncestor<DataGridRow>(hit.VisualHit) : null;
        if (row?.Item is not SelectableProcessItem item) return;

        var idx = _filteredItems.IndexOf(item);
        if (idx < 0 || idx == _lastDraggedIndex) return;

        var from = Math.Min(_lastDraggedIndex, idx);
        var to = Math.Max(_lastDraggedIndex, idx);
        for (var i = from; i <= to; i++)
        {
            if (i >= 0 && i < _filteredItems.Count)
            {
                _filteredItems[i].IsSelected = _dragTargetState;
            }
        }
        _lastDraggedIndex = idx;
        UpdateSelectionSummary();
    }

    private void OnGridPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDragSelection();
    }

    private void OnGridLostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDragSelecting = false;
        _lastDraggedIndex = -1;
    }

    private void EndDragSelection()
    {
        if (_isDragSelecting)
        {
            _isDragSelecting = false;
            _lastDraggedIndex = -1;
            if (ProcessGrid.IsMouseCaptured)
            {
                ProcessGrid.ReleaseMouseCapture();
            }
        }
    }

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var checkedItems = _allItems.Where(i => i.IsSelected).ToList();
        if (checkedItems.Count <= 1 && ProcessGrid.SelectedItem is SelectableProcessItem entry)
        {
            SelectedProcesses = new List<ProcessEntry> { entry.Entry };
            DialogResult = true;
            Close();
        }
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        var checkedItems = _allItems.Where(i => i.IsSelected).Select(i => i.Entry).ToList();
        if (checkedItems.Count == 0 && ProcessGrid.SelectedItem is SelectableProcessItem highlighted)
        {
            checkedItems.Add(highlighted.Entry);
        }

        if (checkedItems.Count > 0)
        {
            SelectedProcesses = checkedItems;
            DialogResult = true;
            Close();
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T target) return target;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}
