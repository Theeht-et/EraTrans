using EraTrans.Core;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EraTrans.App;

public partial class DictionaryEditorControl
{
    private bool _isRoadmapViewMode;
    private bool _roadmapHookRegistered;
    private bool _applyingRoadmapTree;
    private TranslationRoadmapResult? _cachedRoadmap;
    private string _cachedRoadmapGameDirectory = string.Empty;
    private int _cachedRoadmapSourceCount;

    private void DictionaryEditorControl_RoadmapLoaded(object sender, RoutedEventArgs e)
    {
        if (!_roadmapHookRegistered && DictionaryFilesTreeView is not null)
        {
            DependencyPropertyDescriptor
                .FromProperty(ItemsControl.ItemsSourceProperty, typeof(TreeView))?
                .AddValueChanged(DictionaryFilesTreeView, OnDictionaryTreeItemsSourceChanged);
            _roadmapHookRegistered = true;
        }

        UpdateSidebarViewModeButtons();
    }

    private void DictionaryEditorControl_RoadmapUnloaded(object sender, RoutedEventArgs e)
    {
        if (_roadmapHookRegistered && DictionaryFilesTreeView is not null)
        {
            DependencyPropertyDescriptor
                .FromProperty(ItemsControl.ItemsSourceProperty, typeof(TreeView))?
                .RemoveValueChanged(DictionaryFilesTreeView, OnDictionaryTreeItemsSourceChanged);
            _roadmapHookRegistered = false;
        }
    }

    private void DirectoryViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isTranslating || !_isRoadmapViewMode)
        {
            return;
        }

        _isRoadmapViewMode = false;
        UpdateSidebarViewModeButtons();
        if (_allDictionaryFiles.Count > 0)
        {
            ApplyFileTreeFilters();
        }
    }

    private void RoadmapViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isTranslating || _isRoadmapViewMode)
        {
            return;
        }

        _isRoadmapViewMode = true;
        UpdateSidebarViewModeButtons();
        if (_allDictionaryFiles.Count > 0)
        {
            ApplyFileTreeFilters();
        }
    }

    private void ResetRoadmapCache()
    {
        _cachedRoadmap = null;
        _cachedRoadmapGameDirectory = string.Empty;
        _cachedRoadmapSourceCount = 0;
        UpdateRoadmapGuideBanner();
    }

    private void UpdateSidebarViewModeButtons()
    {
        if (DirectoryViewModeButton is null || RoadmapViewModeButton is null)
        {
            return;
        }

        var primaryStyle = TryFindResource("PrimaryButtonStyle") as Style;
        var secondaryStyle = TryFindResource("SecondaryButtonStyle") as Style;

        DirectoryViewModeButton.Style = _isRoadmapViewMode ? secondaryStyle : primaryStyle;
        RoadmapViewModeButton.Style = _isRoadmapViewMode ? primaryStyle : secondaryStyle;
        UpdateRoadmapGuideBanner();
    }

    private void UpdateRoadmapGuideBanner()
    {
        if (RoadmapGuideBanner is null || RoadmapGuideTextBlock is null)
        {
            return;
        }

        if (!_isRoadmapViewMode)
        {
            RoadmapGuideBanner.Visibility = Visibility.Collapsed;
            return;
        }

        RoadmapGuideBanner.Visibility = Visibility.Visible;
        if (_cachedRoadmap is { UsedGameSourceAnalysis: false })
        {
            RoadmapGuideTextBlock.Text = "未关联原游戏 ERB，当前按常见文件名启发式排序（先翻 ①、② 步）。";
        }
        else
        {
            RoadmapGuideTextBlock.Text = "按游戏运行流程分层：先翻完 ①、② 步即可看到中文标题与主界面。";
        }
    }

    private void OnDictionaryTreeItemsSourceChanged(object? sender, EventArgs e)
    {
        if (_applyingRoadmapTree || DictionaryFilesTreeView is null)
        {
            return;
        }

        if (DictionaryFilesTreeView.ItemsSource is null)
        {
            ResetRoadmapCache();
            return;
        }

        if (!_isRoadmapViewMode || _allDictionaryFiles.Count == 0)
        {
            return;
        }

        // Preserve the exact filtered file set computed by ApplyFileTreeFilters().
        var visibleFiles = new List<DictionaryEditorFile>(_fileTreeNodes.Count);
        foreach (FileTreeNodeViewModel node in _fileTreeNodes.Values)
        {
            if (node.File is not null)
            {
                visibleFiles.Add(node.File);
            }
        }

        bool isFiltering = !string.IsNullOrWhiteSpace(FileTreeSearchTextBox?.Text) ||
                           !string.Equals(SelectedFileTreeStatusTag, "all", StringComparison.Ordinal);
        bool expandAll = isFiltering && visibleFiles.Count <= FileTreeAutoExpandFileLimit;

        _applyingRoadmapTree = true;
        try
        {
            BuildRoadmapTree(visibleFiles, expandAll);
        }
        finally
        {
            _applyingRoadmapTree = false;
        }
    }

    private TranslationRoadmapResult EnsureRoadmapAnalyzed()
    {
        string currentGameDir = _gameDirectory ?? string.Empty;
        if (_cachedRoadmap is not null &&
            _cachedRoadmapSourceCount == _allDictionaryFiles.Count &&
            string.Equals(_cachedRoadmapGameDirectory, currentGameDir, StringComparison.OrdinalIgnoreCase))
        {
            return _cachedRoadmap;
        }

        _cachedRoadmap = GameFlowRoadmapAnalyzer.Analyze(
            _allDictionaryFiles,
            string.IsNullOrWhiteSpace(currentGameDir) ? null : currentGameDir,
            _settings.ToParserOptions().FileEncoding);
        _cachedRoadmapGameDirectory = currentGameDir;
        _cachedRoadmapSourceCount = _allDictionaryFiles.Count;
        UpdateRoadmapGuideBanner();
        return _cachedRoadmap;
    }

    private void BuildRoadmapTree(IReadOnlyList<DictionaryEditorFile> visibleFiles, bool expandAll)
    {
        TranslationRoadmapResult roadmap = EnsureRoadmapAnalyzed();
        var visibleSet = new HashSet<string>(visibleFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEditorFile file in visibleFiles)
        {
            visibleSet.Add(file.FullPath);
        }

        _fileTreeNodes.Clear();
        bool hasProgress = _progressByFullPath.Count > 0;
        var rootNodes = new List<FileTreeNodeViewModel>(roadmap.Stages.Count);

        foreach (TranslationRoadmapStageGroup stageGroup in roadmap.Stages)
        {
            DictionaryFileTreeFolder filteredFolder = FilterFolderToVisibleSet(stageGroup.Folder, visibleSet);
            if (filteredFolder.Files.Count == 0 && filteredFolder.Folders.Count == 0)
            {
                continue;
            }

            bool expandStage = expandAll ||
                               stageGroup.Stage is TranslationRoadmapStage.CoreTerms or TranslationRoadmapStage.BootAndHub;

            var childList = new List<FileTreeNodeViewModel>(filteredFolder.Folders.Count + filteredFolder.Files.Count);
            var stageNode = new FileTreeNodeViewModel(
                displayName: stageGroup.Title,
                toolTipText: stageGroup.Description,
                statusBrush: StatusPendingScanBrush,
                isFolder: true,
                parent: null,
                children: childList,
                folder: filteredFolder,
                isExpanded: expandStage);

            List<FileTreeNodeViewModel> builtChildren = BuildRoadmapNodeChildren(
                filteredFolder,
                stageNode,
                expandAll,
                hasProgress,
                roadmap.EntriesByFullPath,
                out FolderProgressAccumulator stageProgress);
            childList.AddRange(builtChildren);

            if (hasProgress)
            {
                DictionaryFolderProgress folderProgress = stageProgress.ToFolderProgress();
                stageNode.StatusBrush = GetStatusBrush(folderProgress.Status);
                stageNode.ToolTipText = $"{stageGroup.Description}\n{FormatFolderToolTip(filteredFolder, folderProgress)}";
            }

            rootNodes.Add(stageNode);
        }

        _treeRootNodes = rootNodes;
        DictionaryFilesTreeView.ItemsSource = _treeRootNodes;
    }

    private List<FileTreeNodeViewModel> BuildRoadmapNodeChildren(
        DictionaryFileTreeFolder folder,
        FileTreeNodeViewModel parent,
        bool expandAll,
        bool hasProgress,
        IReadOnlyDictionary<string, TranslationRoadmapEntry> entriesByFullPath,
        out FolderProgressAccumulator totalProgress)
    {
        var nodes = new List<FileTreeNodeViewModel>(folder.Folders.Count + folder.Files.Count);
        FolderProgressAccumulator acc = default;

        foreach (DictionaryFileTreeFolder subFolder in folder.Folders)
        {
            var childList = new List<FileTreeNodeViewModel>(subFolder.Folders.Count + subFolder.Files.Count);
            var folderNode = new FileTreeNodeViewModel(
                displayName: subFolder.DisplayName,
                toolTipText: subFolder.FullRelativePath,
                statusBrush: StatusPendingScanBrush,
                isFolder: true,
                parent: parent,
                children: childList,
                folder: subFolder,
                isExpanded: expandAll);

            List<FileTreeNodeViewModel> builtChildren = BuildRoadmapNodeChildren(
                subFolder,
                folderNode,
                expandAll,
                hasProgress,
                entriesByFullPath,
                out FolderProgressAccumulator subProgress);
            childList.AddRange(builtChildren);

            if (hasProgress)
            {
                DictionaryFolderProgress folderProgress = subProgress.ToFolderProgress();
                folderNode.StatusBrush = GetStatusBrush(folderProgress.Status);
                folderNode.ToolTipText = FormatFolderToolTip(subFolder, folderProgress);
            }

            acc = acc.Add(subProgress);
            nodes.Add(folderNode);
        }

        foreach (DictionaryEditorFile file in folder.Files)
        {
            string fileName = Path.GetFileName(
                file.RelativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
            Brush statusBrush = StatusPendingScanBrush;
            string toolTip = file.RelativePath;
            if (hasProgress && _progressByFullPath.TryGetValue(file.FullPath, out DictionaryFileProgress? fileProgress))
            {
                statusBrush = GetStatusBrush(fileProgress.Status);
                toolTip = FormatFileToolTip(file, fileProgress);
                acc = acc.Add(FolderProgressAccumulator.FromFile(fileProgress));
            }
            else
            {
                acc = acc.Add(FolderProgressAccumulator.UnscannedFile);
            }

            if (entriesByFullPath.TryGetValue(file.FullPath, out TranslationRoadmapEntry? roadmapEntry) &&
                !string.IsNullOrWhiteSpace(roadmapEntry.Reason))
            {
                toolTip = $"{toolTip}\n推荐来源：{roadmapEntry.Reason}";
            }

            var fileNode = new FileTreeNodeViewModel(
                displayName: fileName,
                toolTipText: toolTip,
                statusBrush: statusBrush,
                isFolder: false,
                parent: parent,
                children: Array.Empty<FileTreeNodeViewModel>(),
                file: file);

            _fileTreeNodes[file.FullPath] = fileNode;
            nodes.Add(fileNode);
        }

        totalProgress = acc;
        return nodes;
    }

    private static DictionaryFileTreeFolder FilterFolderToVisibleSet(
        DictionaryFileTreeFolder folder,
        HashSet<string> visibleFullPaths)
    {
        var keptFiles = new List<DictionaryEditorFile>();
        foreach (DictionaryEditorFile file in folder.Files)
        {
            if (visibleFullPaths.Contains(file.FullPath))
            {
                keptFiles.Add(file);
            }
        }

        var keptFolders = new List<DictionaryFileTreeFolder>();
        foreach (DictionaryFileTreeFolder sub in folder.Folders)
        {
            DictionaryFileTreeFolder filteredSub = FilterFolderToVisibleSet(sub, visibleFullPaths);
            if (filteredSub.Files.Count > 0 || filteredSub.Folders.Count > 0)
            {
                keptFolders.Add(filteredSub);
            }
        }

        return new DictionaryFileTreeFolder(
            folder.DisplayName,
            folder.FullRelativePath,
            keptFolders,
            keptFiles);
    }
}
