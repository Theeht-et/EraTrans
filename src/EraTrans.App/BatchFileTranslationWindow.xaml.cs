using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EraTrans.Core;

namespace EraTrans.App;

public partial class BatchFileTranslationWindow : Window
{
    private const int SearchDebounceMilliseconds = 180;
    private const string RootFolderLabel = "(根目录)";

    private interface IBatchSelectableRow : INotifyPropertyChanged
    {
        bool? SelectionState { get; }
        bool IsThreeState { get; }
        bool CanSelect { get; }
        bool IsAnySelected { get; }
        string DisplayPath { get; }
        string SearchKey { get; }
        string FileCountDisplay { get; }
        int PendingCount { get; }
        string ProgressDisplay { get; }
        string RunStatusText { get; }
    }

    private sealed class BatchFileRow : IBatchSelectableRow
    {
        private bool _isSelected;
        private int _pendingCount;
        private int _translatedCount;
        private readonly int _activeCount;
        private string _runStatusText;

        public BatchFileRow(DictionaryEditorFile file, DictionaryFileProgress progress, string folderKey)
        {
            File = file;
            FolderKey = folderKey;
            SearchKey = file.RelativePath;
            _pendingCount = progress.PendingCount;
            _translatedCount = progress.TranslatedCount;
            _activeCount = progress.ActiveCount;
            _isSelected = progress.PendingCount > 0;
            _runStatusText = progress.PendingCount == 0 ? "已完成" : "等待中";
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public DictionaryEditorFile File { get; }
        public string FullPath => File.FullPath;
        public string RelativePath => File.RelativePath;
        public string FolderKey { get; }
        public string DisplayPath => RelativePath;
        public string SearchKey { get; }
        public string FileCountDisplay => string.Empty;
        public bool IsThreeState => false;
        public bool CanSelect => _pendingCount > 0;
        public bool IsAnySelected => _isSelected && _pendingCount > 0;
        public int ActiveCount => _activeCount;
        public BatchFileItemStatus? LastBatchStatus { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                bool normalized = value && _pendingCount > 0;
                if (_isSelected == normalized)
                    return;
                _isSelected = normalized;
                OnPropertyChanged(nameof(IsSelected));
                OnPropertyChanged(nameof(SelectionState));
                OnPropertyChanged(nameof(IsAnySelected));
            }
        }

        public bool? SelectionState => IsSelected;

        public int PendingCount
        {
            get => _pendingCount;
            set
            {
                if (_pendingCount == value)
                    return;
                _pendingCount = value;
                if (_pendingCount <= 0 && _isSelected)
                {
                    _isSelected = false;
                    OnPropertyChanged(nameof(IsSelected));
                    OnPropertyChanged(nameof(SelectionState));
                    OnPropertyChanged(nameof(IsAnySelected));
                }
                OnPropertyChanged(nameof(PendingCount));
                OnPropertyChanged(nameof(CanSelect));
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public int TranslatedCount
        {
            get => _translatedCount;
            set
            {
                if (_translatedCount == value)
                    return;
                _translatedCount = value;
                OnPropertyChanged(nameof(TranslatedCount));
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public string ProgressDisplay =>
            _activeCount == 0 ? "无需翻译" : $"{_translatedCount:N0} / {_activeCount:N0}";

        public string RunStatusText
        {
            get => _runStatusText;
            set
            {
                if (string.Equals(_runStatusText, value, StringComparison.Ordinal))
                    return;
                _runStatusText = value;
                OnPropertyChanged(nameof(RunStatusText));
            }
        }

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class BatchFolderRow : IBatchSelectableRow
    {
        private bool? _selectionState;
        private int _pendingCount;
        private int _translatedCount;
        private int _activeCount;
        private int _incompleteFiles;
        private string _runStatusText = "等待中";

        public BatchFolderRow(string folderKey, IReadOnlyList<BatchFileRow> files)
        {
            FolderKey = folderKey;
            Files = files;
            RefreshFromFiles();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string FolderKey { get; }
        public IReadOnlyList<BatchFileRow> Files { get; }
        public string DisplayPath => FolderKey;
        public string SearchKey => FolderKey;
        public bool IsThreeState => true;
        public bool CanSelect => _pendingCount > 0;
        public bool? SelectionState => _selectionState;
        public bool IsAnySelected => _selectionState != false && _pendingCount > 0;
        public int PendingCount => _pendingCount;
        public string FileCountDisplay => $"{_incompleteFiles:N0} / {Files.Count:N0}";
        public string ProgressDisplay =>
            _activeCount == 0 ? "无需翻译" : $"{_translatedCount:N0} / {_activeCount:N0}";
        public string RunStatusText => _runStatusText;

        public void RefreshFromFiles()
        {
            int pending = 0;
            int translated = 0;
            int active = 0;
            int incompleteFiles = 0;
            int selectableFiles = 0;
            int selectedFiles = 0;
            int runningFiles = 0;
            int completedBatchFiles = 0;
            int partialBatchFiles = 0;
            int failedBatchFiles = 0;
            int cancelledBatchFiles = 0;

            foreach (BatchFileRow file in Files)
            {
                pending += file.PendingCount;
                translated += file.TranslatedCount;
                active += file.ActiveCount;
                if (file.PendingCount > 0)
                {
                    incompleteFiles++;
                    selectableFiles++;
                    if (file.IsSelected)
                        selectedFiles++;
                }

                switch (file.LastBatchStatus)
                {
                    case BatchFileItemStatus.Running:
                        runningFiles++;
                        break;
                    case BatchFileItemStatus.Completed:
                        completedBatchFiles++;
                        break;
                    case BatchFileItemStatus.Partial:
                        partialBatchFiles++;
                        break;
                    case BatchFileItemStatus.Failed:
                        failedBatchFiles++;
                        break;
                    case BatchFileItemStatus.Cancelled:
                        cancelledBatchFiles++;
                        break;
                }
            }

            bool? nextState = selectableFiles == 0 || selectedFiles == 0
                ? false
                : (selectedFiles == selectableFiles ? true : null);

            string nextStatus;
            if (runningFiles > 0)
            {
                nextStatus = $"翻译中（并发 {runningFiles} 个 · 已完 {completedBatchFiles}）";
            }
            else if (failedBatchFiles > 0 || partialBatchFiles > 0)
            {
                nextStatus = $"完成 {completedBatchFiles} · 部分 {partialBatchFiles} · 失败 {failedBatchFiles}";
            }
            else if (cancelledBatchFiles > 0)
            {
                nextStatus = $"已取消（已完成 {completedBatchFiles} 个）";
            }
            else if (completedBatchFiles > 0 && pending == 0)
            {
                nextStatus = "已完成";
            }
            else if (pending == 0)
            {
                nextStatus = "已完成";
            }
            else
            {
                nextStatus = "等待中";
            }

            bool changedStats = _pendingCount != pending ||
                                _translatedCount != translated ||
                                _activeCount != active ||
                                _incompleteFiles != incompleteFiles;
            bool changedSel = _selectionState != nextState;
            bool changedStatus = !string.Equals(_runStatusText, nextStatus, StringComparison.Ordinal);

            _pendingCount = pending;
            _translatedCount = translated;
            _activeCount = active;
            _incompleteFiles = incompleteFiles;
            _selectionState = nextState;
            _runStatusText = nextStatus;

            if (changedSel)
            {
                OnPropertyChanged(nameof(SelectionState));
                OnPropertyChanged(nameof(IsAnySelected));
            }
            if (changedStats)
            {
                OnPropertyChanged(nameof(PendingCount));
                OnPropertyChanged(nameof(CanSelect));
                OnPropertyChanged(nameof(FileCountDisplay));
                OnPropertyChanged(nameof(ProgressDisplay));
            }
            if (changedStatus)
            {
                OnPropertyChanged(nameof(RunStatusText));
            }
        }

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private readonly AiProviderProfile _profile;
    private readonly string _dictionaryDirectory;
    private readonly string _gameDirectory;
    private readonly EraTransUserSettings _settings;
    private readonly AiTranslationService _translationService;
    private readonly IReadOnlyList<VariableGlossaryEntry> _glossary;
    private readonly ObservableCollection<BatchFileRow> _fileRows = new();
    private readonly ObservableCollection<BatchFolderRow> _folderRows = new();
    private readonly Dictionary<string, BatchFileRow> _fileRowsByFullPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BatchFolderRow> _folderRowsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICollectionView _fileRowsView;
    private readonly ICollectionView _folderRowsView;
    private readonly DispatcherTimer _searchDebounceTimer;

    private CancellationTokenSource? _runCts;
    private bool _isRunning;
    private bool _isFolderView = true;
    private string? _activeFolderScope;
    private string _activeSearchKeyword = string.Empty;
    private bool _suppressSelectionRefresh;

    // Drag-paint & shift-range selection state
    private bool _isDragSelecting;
    private bool _dragTargetChecked;
    private IBatchSelectableRow? _dragAnchorRow;
    private IBatchSelectableRow? _lastDragRow;
    private IBatchSelectableRow? _lastClickedRow;
    private bool _lastClickedCheckedState;
    private bool _hadPreClickSnapshot;
    private IBatchSelectableRow? _preClickRow;
    private bool[]? _preClickFileStates;

    public BatchFileTranslationWindow(
        AiProviderProfile profile,
        string dictionaryDirectory,
        string gameDirectory,
        IReadOnlyList<DictionaryEditorFile> files,
        IReadOnlyDictionary<string, DictionaryFileProgress> progressByFullPath,
        EraTransUserSettings settings,
        AiTranslationService translationService,
        IReadOnlyList<VariableGlossaryEntry> glossary)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(progressByFullPath);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(translationService);
        ArgumentNullException.ThrowIfNull(glossary);

        _profile = profile;
        _dictionaryDirectory = dictionaryDirectory;
        _gameDirectory = gameDirectory;
        _settings = settings;
        _translationService = translationService;
        _glossary = glossary;

        InitializeComponent();

        _searchDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(SearchDebounceMilliseconds)
        };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        int concurrency = Math.Clamp(
            _settings.TranslationConcurrency,
            EraTransUserSettings.MinimumTranslationConcurrency,
            EraTransUserSettings.MaximumTranslationConcurrency);
        ProviderSummaryTextBlock.Text =
            $"当前服务：{_profile.Name} / {_profile.Model} · 跨文件全局并发 {concurrency} · 单窗上限 {_settings.WindowMaxLines} 行";

        var filesByFolder = new Dictionary<string, List<BatchFileRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEditorFile file in files)
        {
            DictionaryFileProgress progress = progressByFullPath.TryGetValue(file.FullPath, out DictionaryFileProgress? existing)
                ? existing
                : DictionaryProgressScanner.ScanFile(file);
            string folderKey = GetFolderKey(file.RelativePath);
            var row = new BatchFileRow(file, progress, folderKey);
            _fileRows.Add(row);
            _fileRowsByFullPath[file.FullPath] = row;

            if (!filesByFolder.TryGetValue(folderKey, out List<BatchFileRow>? folderList))
            {
                folderList = new List<BatchFileRow>();
                filesByFolder[folderKey] = folderList;
            }
            folderList.Add(row);
        }

        foreach (KeyValuePair<string, List<BatchFileRow>> pair in filesByFolder
            .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var folderRow = new BatchFolderRow(pair.Key, pair.Value);
            _folderRows.Add(folderRow);
            _folderRowsByKey[pair.Key] = folderRow;
        }

        _fileRowsView = CollectionViewSource.GetDefaultView(_fileRows);
        _fileRowsView.Filter = FilterRow;
        _folderRowsView = CollectionViewSource.GetDefaultView(_folderRows);
        _folderRowsView.Filter = FilterRow;

        StatusFilterComboBox.SelectedIndex = 1; // 默认「未完成」
        ApplyViewMode(isFolderView: true);
        UpdateSelectionSummary();
    }

    public bool HasAnySavedChanges { get; private set; }
    public string? SelectedFileToNavigate { get; private set; }

    private static string GetFolderKey(string relativePath)
    {
        string? dir = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrWhiteSpace(dir))
            return RootFolderLabel;
        return dir.Replace('/', '\\');
    }

    private ICollectionView CurrentView => _isFolderView ? _folderRowsView : _fileRowsView;

    private void ApplyViewMode(bool isFolderView)
    {
        _isFolderView = isFolderView;
        _lastClickedRow = null;
        EndDragSelection();

        FolderViewButton.Style = (Style)FindResource(isFolderView ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        FileViewButton.Style = (Style)FindResource(isFolderView ? "SecondaryButtonStyle" : "PrimaryButtonStyle");

        PathColumn.Header = isFolderView ? "文件夹" : "字典文件";
        FileCountColumn.Visibility = isFolderView ? Visibility.Visible : Visibility.Collapsed;

        UpdateFolderScopeBanner();
        ItemsDataGrid.ItemsSource = CurrentView;
        CurrentView.Refresh();
    }

    private void UpdateFolderScopeBanner()
    {
        bool showBanner = !_isFolderView && !string.IsNullOrWhiteSpace(_activeFolderScope);
        FolderScopeBanner.Visibility = showBanner ? Visibility.Visible : Visibility.Collapsed;
        if (showBanner)
        {
            FolderScopeTextBlock.Text = $"当前目录：{_activeFolderScope}（仅显示该目录内文件，勾选状态与全局同步）";
        }
    }

    private bool FilterRow(object item)
    {
        if (item is not IBatchSelectableRow row)
            return false;

        if (!_isFolderView &&
            !string.IsNullOrWhiteSpace(_activeFolderScope) &&
            item is BatchFileRow fileRow &&
            !string.Equals(fileRow.FolderKey, _activeFolderScope, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string tag = (StatusFilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "incomplete";
        switch (tag)
        {
            case "incomplete":
                if (row.PendingCount <= 0)
                    return false;
                break;
            case "completed":
                if (row.PendingCount > 0)
                    return false;
                break;
            case "selected":
                if (!row.IsAnySelected)
                    return false;
                break;
        }

        if (_activeSearchKeyword.Length == 0)
            return true;

        return row.SearchKey.Contains(_activeSearchKeyword, StringComparison.OrdinalIgnoreCase) ||
               row.RunStatusText.Contains(_activeSearchKeyword, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSelectionSummary()
    {
        int selectedFileCount = 0;
        int totalPending = 0;
        var selectedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (BatchFileRow file in _fileRows)
        {
            if (file.IsSelected && file.PendingCount > 0)
            {
                selectedFileCount++;
                totalPending += file.PendingCount;
                selectedFolders.Add(file.FolderKey);
            }
        }

        SelectionSummaryTextBlock.Text =
            $"已选 {selectedFolders.Count:N0} 个目录 / {selectedFileCount:N0} 个文件 · 共 {totalPending:N0} 条待翻译";
        if (!_isRunning)
        {
            StartButton.IsEnabled = selectedFileCount > 0;
        }
    }

    private void RefreshAllFolderStates()
    {
        foreach (BatchFolderRow folder in _folderRows)
        {
            folder.RefreshFromFiles();
        }
    }

    private void ApplyRowChecked(IBatchSelectableRow row, bool isChecked, bool deferSummaryAndFolderSync)
    {
        if (!row.CanSelect)
            return;

        if (row is BatchFileRow fileRow)
        {
            fileRow.IsSelected = isChecked;
            if (!deferSummaryAndFolderSync &&
                _folderRowsByKey.TryGetValue(fileRow.FolderKey, out BatchFolderRow? folder))
            {
                folder.RefreshFromFiles();
            }
        }
        else if (row is BatchFolderRow folderRow)
        {
            foreach (BatchFileRow child in folderRow.Files)
            {
                if (child.PendingCount > 0)
                    child.IsSelected = isChecked;
            }
            folderRow.RefreshFromFiles();
        }

        if (!deferSummaryAndFolderSync)
        {
            UpdateSelectionSummary();
            RefreshSelectedFilterIfActive();
        }
    }

    private void RefreshSelectedFilterIfActive()
    {
        string tag = (StatusFilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "incomplete";
        if (tag == "selected" && !_suppressSelectionRefresh)
        {
            CurrentView.Refresh();
        }
    }

    private void FolderViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isFolderView)
            return;
        ApplyViewMode(isFolderView: true);
    }

    private void FileViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isFolderView)
            return;
        ApplyViewMode(isFolderView: false);
    }

    private void ClearFolderScopeButton_Click(object sender, RoutedEventArgs e)
    {
        _activeFolderScope = null;
        UpdateFolderScopeBanner();
        CurrentView.Refresh();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        string nextKeyword = SearchTextBox.Text.Trim();
        if (string.Equals(_activeSearchKeyword, nextKeyword, StringComparison.Ordinal))
            return;

        _activeSearchKeyword = nextKeyword;
        CurrentView.Refresh();
    }

    private void StatusFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ItemsDataGrid is null)
            return;
        CurrentView.Refresh();
    }

    private void SelectAllIncomplete_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        _suppressSelectionRefresh = true;
        try
        {
            foreach (BatchFileRow row in _fileRows)
                row.IsSelected = row.PendingCount > 0;
            RefreshAllFolderStates();
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }
        UpdateSelectionSummary();
        RefreshSelectedFilterIfActive();
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        _suppressSelectionRefresh = true;
        try
        {
            foreach (IBatchSelectableRow row in CurrentView.OfType<IBatchSelectableRow>().ToArray())
            {
                ApplyRowChecked(row, isChecked: true, deferSummaryAndFolderSync: true);
            }
            RefreshAllFolderStates();
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }
        UpdateSelectionSummary();
        RefreshSelectedFilterIfActive();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        _suppressSelectionRefresh = true;
        try
        {
            foreach (BatchFileRow row in _fileRows)
                row.IsSelected = false;
            RefreshAllFolderStates();
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }
        UpdateSelectionSummary();
        RefreshSelectedFilterIfActive();
    }

    private void ItemsDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRunning)
            return;

        DataGridRow? visualRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (visualRow?.Item is not IBatchSelectableRow clickedRow)
            return;

        if (e.ClickCount == 2)
        {
            EndDragSelection();
            RestorePreClickSnapshotIfMatching(clickedRow);
            HandleRowOpenAction(clickedRow);
            e.Handled = true;
            return;
        }

        if (!clickedRow.CanSelect)
            return;

        // Snapshot before click-1 so a double-click can cleanly restore the original state.
        CapturePreClickSnapshot(clickedRow);

        bool targetState = clickedRow.SelectionState != true;

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _lastClickedRow is not null)
        {
            ApplyShiftRangeSelection(_lastClickedRow, clickedRow, _lastClickedCheckedState);
            _lastClickedRow = clickedRow;
            return;
        }

        _isDragSelecting = true;
        _dragTargetChecked = targetState;
        _dragAnchorRow = clickedRow;
        _lastDragRow = clickedRow;
        _lastClickedRow = clickedRow;
        _lastClickedCheckedState = targetState;

        ApplyRowChecked(clickedRow, targetState, deferSummaryAndFolderSync: true);
        if (clickedRow is BatchFileRow f && _folderRowsByKey.TryGetValue(f.FolderKey, out BatchFolderRow? folder))
        {
            folder.RefreshFromFiles();
        }
        UpdateSelectionSummary();
    }

    private void ItemsDataGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragSelecting || _isRunning)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDragSelection();
            return;
        }

        DependencyObject? hit = ItemsDataGrid.InputHitTest(e.GetPosition(ItemsDataGrid)) as DependencyObject;
        DataGridRow? visualRow = FindVisualParent<DataGridRow>(hit);
        if (visualRow?.Item is not IBatchSelectableRow hoveredRow || ReferenceEquals(hoveredRow, _lastDragRow))
            return;

        _lastDragRow = hoveredRow;
        if (_dragAnchorRow is not null)
        {
            ApplyShiftRangeSelection(_dragAnchorRow, hoveredRow, _dragTargetChecked, deferSummary: true);
        }
        else
        {
            ApplyRowChecked(hoveredRow, _dragTargetChecked, deferSummaryAndFolderSync: true);
        }
    }

    private void ItemsDataGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragSelecting)
        {
            EndDragSelection();
        }
    }

    private void ItemsDataGrid_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragSelecting)
        {
            EndDragSelection();
        }
    }

    private void EndDragSelection()
    {
        if (!_isDragSelecting)
            return;

        _isDragSelecting = false;
        _dragAnchorRow = null;
        _lastDragRow = null;
        RefreshAllFolderStates();
        UpdateSelectionSummary();
        RefreshSelectedFilterIfActive();
    }

    private void ApplyShiftRangeSelection(
        IBatchSelectableRow startRow,
        IBatchSelectableRow endRow,
        bool targetState,
        bool deferSummary = false)
    {
        List<IBatchSelectableRow> visible = CurrentView.OfType<IBatchSelectableRow>().ToList();
        int startIndex = visible.IndexOf(startRow);
        int endIndex = visible.IndexOf(endRow);
        if (startIndex < 0 || endIndex < 0)
            return;

        int from = Math.Min(startIndex, endIndex);
        int to = Math.Max(startIndex, endIndex);

        _suppressSelectionRefresh = true;
        try
        {
            for (int i = from; i <= to; i++)
            {
                ApplyRowChecked(visible[i], targetState, deferSummaryAndFolderSync: true);
            }
            if (!deferSummary)
            {
                RefreshAllFolderStates();
            }
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }

        if (!deferSummary)
        {
            UpdateSelectionSummary();
            RefreshSelectedFilterIfActive();
        }
    }

    private void CapturePreClickSnapshot(IBatchSelectableRow row)
    {
        _preClickRow = row;
        _hadPreClickSnapshot = true;
        if (row is BatchFileRow fileRow)
        {
            _preClickFileStates = [fileRow.IsSelected];
        }
        else if (row is BatchFolderRow folderRow)
        {
            _preClickFileStates = folderRow.Files.Select(f => f.IsSelected).ToArray();
        }
        else
        {
            _preClickFileStates = null;
        }
    }

    private void RestorePreClickSnapshotIfMatching(IBatchSelectableRow row)
    {
        if (!_hadPreClickSnapshot || !ReferenceEquals(_preClickRow, row) || _preClickFileStates is null)
            return;

        _hadPreClickSnapshot = false;
        if (row is BatchFileRow fileRow && _preClickFileStates.Length == 1)
        {
            fileRow.IsSelected = _preClickFileStates[0];
            if (_folderRowsByKey.TryGetValue(fileRow.FolderKey, out BatchFolderRow? folder))
                folder.RefreshFromFiles();
        }
        else if (row is BatchFolderRow folderRow && _preClickFileStates.Length == folderRow.Files.Count)
        {
            for (int i = 0; i < folderRow.Files.Count; i++)
                folderRow.Files[i].IsSelected = _preClickFileStates[i];
            folderRow.RefreshFromFiles();
        }
        UpdateSelectionSummary();
    }

    private void ItemsDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isRunning)
            return;

        if (e.Key == Key.Space)
        {
            IBatchSelectableRow[] selected = ItemsDataGrid.SelectedItems
                .OfType<IBatchSelectableRow>()
                .Where(r => r.CanSelect)
                .ToArray();
            if (selected.Length == 0)
                return;

            bool targetState = selected.Any(r => r.SelectionState != true);
            _suppressSelectionRefresh = true;
            try
            {
                foreach (IBatchSelectableRow row in selected)
                    ApplyRowChecked(row, targetState, deferSummaryAndFolderSync: true);
                RefreshAllFolderStates();
            }
            finally
            {
                _suppressSelectionRefresh = false;
            }
            UpdateSelectionSummary();
            RefreshSelectedFilterIfActive();
            e.Handled = true;
        }
    }

    private void ItemsContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        IBatchSelectableRow? active = ItemsDataGrid.SelectedItem as IBatchSelectableRow;
        OpenItemActionMenuItem.IsEnabled = !_isRunning && active is not null;
        OpenItemActionMenuItem.Header = active is BatchFolderRow
            ? "查看该目录文件"
            : "在主编辑器中打开";
    }

    private void OpenItemActionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            return;

        if (ItemsDataGrid.SelectedItem is IBatchSelectableRow row)
        {
            HandleRowOpenAction(row);
        }
    }

    private void HandleRowOpenAction(IBatchSelectableRow row)
    {
        if (row is BatchFolderRow folderRow)
        {
            _activeFolderScope = folderRow.FolderKey;
            ApplyViewMode(isFolderView: false);
        }
        else if (row is BatchFileRow fileRow)
        {
            SelectedFileToNavigate = fileRow.RelativePath;
            Close();
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match)
                return match;

            child = child is Visual
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }

        return null;
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            return;

        BatchFileRow[] targets = _fileRows
            .Where(r => r.IsSelected && r.PendingCount > 0)
            .ToArray();
        if (targets.Length == 0)
        {
            MessageBox.Show(this, "请先勾选至少一个包含待翻译词条的文件夹或文件。", "没有可翻译文件",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int totalPendingLines = targets.Sum(r => r.PendingCount);
        int folderCount = targets.Select(r => r.FolderKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"即将批量翻译 {folderCount:N0} 个目录中的 {targets.Length:N0} 个文件（共 {totalPendingLines:N0} 条待翻译词条）。\n" +
            (AutoSaveCheckBox.IsChecked == true
                ? "多个文件将共享全局并发池并行翻译，每完成一个文件自动保存，可随时取消并支持断点续翻。"
                : "未勾选自动保存，翻译结果将不会写入磁盘。"),
            "确认多文件批量翻译",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        foreach (BatchFileRow row in targets)
        {
            row.LastBatchStatus = BatchFileItemStatus.Pending;
            row.RunStatusText = "排队中";
        }
        RefreshAllFolderStates();

        var options = new BatchFileTranslationOptions(
            DictionaryDirectory: _dictionaryDirectory,
            GameDirectory: _gameDirectory,
            EnableSemanticGrouping: _settings.EnableErbSemanticGroupingTranslation,
            FallbackToFixedBatchesWhenGroupingUnavailable: FallbackFixedBatchCheckBox.IsChecked == true,
            AutoSaveEachFile: AutoSaveCheckBox.IsChecked == true,
            WindowMaxCharacters: _settings.WindowMaxCharacters,
            WindowMaxLines: _settings.WindowMaxLines,
            Concurrency: _settings.TranslationConcurrency);

        using var cts = new CancellationTokenSource();
        _runCts = cts;
        SetRunningState(true);
        OverallProgressBar.Maximum = Math.Max(1, targets.Length);
        OverallProgressBar.Value = 0;
        RunStatusTextBlock.Text = $"开始批量翻译：共 {targets.Length:N0} 个文件，{totalPendingLines:N0} 条待翻词条…";

        var fileProgressFractions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var activeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int finishedFiles = 0;

        var runner = new BatchFileTranslationRunner(_translationService);
        var progress = new Progress<BatchFileProgressUpdate>(update =>
        {
            if (_fileRowsByFullPath.TryGetValue(update.FullPath, out BatchFileRow? row))
            {
                bool wasFinished = row.LastBatchStatus is BatchFileItemStatus.Completed
                    or BatchFileItemStatus.Partial
                    or BatchFileItemStatus.Failed
                    or BatchFileItemStatus.Skipped
                    or BatchFileItemStatus.Cancelled;

                row.LastBatchStatus = update.Status;
                row.RunStatusText = update.Message ?? update.Status.ToString();

                bool isNowFinished = update.Status is BatchFileItemStatus.Completed
                    or BatchFileItemStatus.Partial
                    or BatchFileItemStatus.Failed
                    or BatchFileItemStatus.Skipped
                    or BatchFileItemStatus.Cancelled;

                if (update.Status == BatchFileItemStatus.Running)
                {
                    activeFiles.Add(update.FullPath);
                }
                else if (isNowFinished)
                {
                    activeFiles.Remove(update.FullPath);
                    if (!wasFinished)
                        finishedFiles++;
                }

                if (update.Status is BatchFileItemStatus.Completed or BatchFileItemStatus.Partial or BatchFileItemStatus.Cancelled)
                {
                    if (update.AppliedLines > 0)
                    {
                        row.TranslatedCount += update.AppliedLines;
                        row.PendingCount = Math.Max(0, row.PendingCount - update.AppliedLines);
                    }
                    if (update.Status == BatchFileItemStatus.Completed)
                    {
                        row.IsSelected = false;
                    }
                }

                if (_folderRowsByKey.TryGetValue(row.FolderKey, out BatchFolderRow? folder))
                {
                    folder.RefreshFromFiles();
                }
            }

            double fraction = update.Status is BatchFileItemStatus.Completed
                or BatchFileItemStatus.Partial
                or BatchFileItemStatus.Skipped
                or BatchFileItemStatus.Failed
                or BatchFileItemStatus.Cancelled
                ? 1.0
                : (update.TotalRequests > 0 ? Math.Clamp((double)update.CompletedRequests / update.TotalRequests, 0.0, 0.99) : 0.0);

            fileProgressFractions[update.FullPath] = fraction;
            OverallProgressBar.Value = Math.Min(targets.Length, fileProgressFractions.Values.Sum());

            RunStatusTextBlock.Text =
                $"已完成 {finishedFiles}/{targets.Length} 文件 · 并发进行中 {activeFiles.Count} 个 · 最新：{update.RelativePath}（{update.Message}）";
        });

        try
        {
            BatchFileTranslationSummary summary = await Task.Run(() =>
                runner.RunAsync(
                    _profile,
                    targets.Select(r => r.File).ToArray(),
                    options,
                    _glossary,
                    progress,
                    cts.Token));

            if (summary.Files.Any(f => f.Saved))
            {
                HasAnySavedChanges = true;
            }

            OverallProgressBar.Value = targets.Length;
            string headline = summary.Cancelled
                ? $"批量翻译已取消：完成 {summary.CompletedFileCount} 个，部分完成 {summary.PartialFileCount} 个，共回填 {summary.TotalAppliedLines:N0} 行（已保存文件下次可断点续翻）。"
                : summary.AbortedByFatalError
                    ? $"批量翻译因接口错误自动中止：完成 {summary.CompletedFileCount} 个，失败 {summary.FailedFileCount} 个，共回填 {summary.TotalAppliedLines:N0} 行。"
                    : $"批量翻译完成：成功 {summary.CompletedFileCount} 个，部分完成 {summary.PartialFileCount} 个，失败 {summary.FailedFileCount} 个，共回填 {summary.TotalAppliedLines:N0} 行。";
            RunStatusTextBlock.Text = headline;

            if (summary.AbortedByFatalError && !string.IsNullOrWhiteSpace(summary.FatalErrorMessage))
            {
                MessageBox.Show(this, summary.FatalErrorMessage, "批量翻译已中止",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (summary.FailedFileCount > 0 || summary.PartialFileCount > 0)
            {
                MessageBox.Show(
                    this,
                    headline + "\n\n可切到「按文件」视图双击失败或部分完成文件直接跳转查看，或下次点「全选未完成」继续补翻。",
                    "多文件批量翻译结果",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            RunStatusTextBlock.Text = "批量翻译异常中断：" + ex.Message;
            MessageBox.Show(this, ex.Message, "批量翻译失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _runCts = null;
            SetRunningState(false);
            RefreshAllFolderStates();
            UpdateSelectionSummary();
            CurrentView.Refresh();
        }
    }

    private void CancelRunButton_Click(object sender, RoutedEventArgs e)
    {
        _runCts?.Cancel();
        RunStatusTextBlock.Text = "正在取消批量翻译，等待当前进行中的请求结束并保存已完成内容…";
    }

    private void SetRunningState(bool running)
    {
        _isRunning = running;
        EndDragSelection();
        StartButton.IsEnabled = !running;
        CancelRunButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelRunButton.IsEnabled = running;
        SelectAllIncompleteButton.IsEnabled = !running;
        SelectVisibleButton.IsEnabled = !running;
        ClearSelectionButton.IsEnabled = !running;
        AutoSaveCheckBox.IsEnabled = !running;
        FallbackFixedBatchCheckBox.IsEnabled = !running;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isRunning)
        {
            MessageBox.Show(this, "多文件批量翻译正在进行中，请先点击「取消批量翻译」并等待当前请求结束后再关闭。",
                "任务进行中", MessageBoxButton.OK, MessageBoxImage.Information);
            e.Cancel = true;
        }
    }
}
