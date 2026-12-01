using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EraTrans.Core;

namespace EraTrans.App;

public partial class BatchFileTranslationWindow : Window
{
    private sealed class BatchFileRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private int _pendingCount;
        private int _translatedCount;
        private int _activeCount;
        private string _runStatusText;

        public BatchFileRow(DictionaryEditorFile file, DictionaryFileProgress progress)
        {
            File = file;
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

        public int PendingCount
        {
            get => _pendingCount;
            set
            {
                if (_pendingCount == value) return;
                _pendingCount = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PendingCount)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressDisplay)));
            }
        }

        public int TranslatedCount
        {
            get => _translatedCount;
            set
            {
                if (_translatedCount == value) return;
                _translatedCount = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TranslatedCount)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressDisplay)));
            }
        }

        public string ProgressDisplay =>
            _activeCount == 0 ? "无需翻译" : $"{_translatedCount:N0} / {_activeCount:N0}";

        public string RunStatusText
        {
            get => _runStatusText;
            set
            {
                if (string.Equals(_runStatusText, value, StringComparison.Ordinal)) return;
                _runStatusText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunStatusText)));
            }
        }
    }

    private readonly AiProviderProfile _profile;
    private readonly string _dictionaryDirectory;
    private readonly string _gameDirectory;
    private readonly EraTransUserSettings _settings;
    private readonly AiTranslationService _translationService;
    private readonly IReadOnlyList<VariableGlossaryEntry> _glossary;
    private readonly ObservableCollection<BatchFileRow> _rows = new();
    private readonly Dictionary<string, BatchFileRow> _rowsByFullPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICollectionView _rowsView;
    private CancellationTokenSource? _runCts;
    private bool _isRunning;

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

        int concurrency = Math.Clamp(
            _settings.TranslationConcurrency,
            EraTransUserSettings.MinimumTranslationConcurrency,
            EraTransUserSettings.MaximumTranslationConcurrency);
        ProviderSummaryTextBlock.Text =
            $"当前服务：{_profile.Name} / {_profile.Model} · 并发 {concurrency} · 单窗上限 {_settings.WindowMaxLines} 行";

        foreach (DictionaryEditorFile file in files)
        {
            DictionaryFileProgress progress = progressByFullPath.TryGetValue(file.FullPath, out DictionaryFileProgress? existing)
                ? existing
                : DictionaryProgressScanner.ScanFile(file);
            var row = new BatchFileRow(file, progress);
            row.PropertyChanged += Row_PropertyChanged;
            _rows.Add(row);
            _rowsByFullPath[file.FullPath] = row;
        }

        _rowsView = CollectionViewSource.GetDefaultView(_rows);
        _rowsView.Filter = FilterRow;
        FilesDataGrid.ItemsSource = _rowsView;
        StatusFilterComboBox.SelectedIndex = 0;
        UpdateSelectionSummary();
    }

    public bool HasAnySavedChanges { get; private set; }
    public string? SelectedFileToNavigate { get; private set; }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BatchFileRow.IsSelected))
        {
            UpdateSelectionSummary();
        }
    }

    private bool FilterRow(object item)
    {
        if (item is not BatchFileRow row)
            return false;

        string tag = (StatusFilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "incomplete";
        if (tag == "incomplete" && row.PendingCount <= 0)
            return false;
        if (tag == "selected" && !row.IsSelected)
            return false;

        string keyword = SearchTextBox?.Text.Trim() ?? string.Empty;
        if (keyword.Length == 0)
            return true;

        return row.RelativePath.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               row.RunStatusText.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSelectionSummary()
    {
        BatchFileRow[] selected = _rows.Where(r => r.IsSelected && r.PendingCount > 0).ToArray();
        int totalPending = selected.Sum(r => r.PendingCount);
        SelectionSummaryTextBlock.Text = $"已选 {selected.Length:N0} 个文件 · 共 {totalPending:N0} 条待翻译";
        if (!_isRunning)
        {
            StartButton.IsEnabled = selected.Length > 0;
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _rowsView?.Refresh();
    }

    private void StatusFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _rowsView?.Refresh();
    }

    private void SelectAllIncomplete_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        foreach (BatchFileRow row in _rows)
            row.IsSelected = row.PendingCount > 0;
        UpdateSelectionSummary();
    }

    private void SelectErbOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        foreach (BatchFileRow row in _rows)
        {
            string normalized = row.RelativePath.Replace('\\', '/');
            row.IsSelected = row.PendingCount > 0 &&
                             normalized.StartsWith("ERB/", StringComparison.OrdinalIgnoreCase);
        }
        UpdateSelectionSummary();
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        foreach (BatchFileRow row in _rowsView.OfType<BatchFileRow>())
        {
            if (row.PendingCount > 0)
                row.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        foreach (BatchFileRow row in _rows)
            row.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void FilesDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_isRunning)
            return;

        if (FilesDataGrid.SelectedItem is BatchFileRow row)
        {
            SelectedFileToNavigate = row.RelativePath;
            Close();
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            return;

        BatchFileRow[] targets = _rows
            .Where(r => r.IsSelected && r.PendingCount > 0)
            .ToArray();
        if (targets.Length == 0)
        {
            MessageBox.Show(this, "请先勾选至少一个包含待翻译词条的文件。", "没有可翻译文件",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int totalPendingLines = targets.Sum(r => r.PendingCount);
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"即将批量翻译 {targets.Length:N0} 个文件（共 {totalPendingLines:N0} 条待翻译词条）。\n" +
            (AutoSaveCheckBox.IsChecked == true
                ? "每完成一个文件将自动保存，可随时取消并支持断点续翻。"
                : "未勾选自动保存，翻译结果将不会写入磁盘。"),
            "确认多文件批量翻译",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        foreach (BatchFileRow row in targets)
            row.RunStatusText = "排队中";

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

        var runner = new BatchFileTranslationRunner(_translationService);
        var progress = new Progress<BatchFileProgressUpdate>(update =>
        {
            if (_rowsByFullPath.TryGetValue(update.FullPath, out BatchFileRow? row))
            {
                row.RunStatusText = update.Message ?? update.Status.ToString();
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
            }

            double fileProgress = update.TotalRequests > 0
                ? (double)update.CompletedRequests / update.TotalRequests
                : (update.Status is BatchFileItemStatus.Completed or BatchFileItemStatus.Skipped or BatchFileItemStatus.Failed ? 1.0 : 0.0);
            OverallProgressBar.Value = Math.Min(targets.Length, update.FileIndex + fileProgress);
            RunStatusTextBlock.Text =
                $"[{update.FileIndex + 1}/{update.TotalFiles}] {update.RelativePath} · {update.Message}";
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
                    headline + "\n\n可双击列表中的失败或部分完成文件直接跳转查看，或下次点击「全选未完成」继续补翻。",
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
            UpdateSelectionSummary();
            _rowsView.Refresh();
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
        StartButton.IsEnabled = !running;
        CancelRunButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelRunButton.IsEnabled = running;
        SelectAllIncompleteButton.IsEnabled = !running;
        SelectErbOnlyButton.IsEnabled = !running;
        SelectVisibleButton.IsEnabled = !running;
        ClearSelectionButton.IsEnabled = !running;
        AutoSaveCheckBox.IsEnabled = !running;
        FallbackFixedBatchCheckBox.IsEnabled = !running;
        FilesDataGrid.IsReadOnly = running;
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
