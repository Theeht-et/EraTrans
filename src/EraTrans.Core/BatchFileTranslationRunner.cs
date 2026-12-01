using System.Collections.Concurrent;

namespace EraTrans.Core;

public enum BatchFileItemStatus
{
    Pending,
    Running,
    Completed,
    Partial,
    Skipped,
    Failed,
    Cancelled
}

public sealed record BatchFileTranslationOptions(
    string DictionaryDirectory,
    string GameDirectory,
    bool EnableSemanticGrouping = true,
    bool FallbackToFixedBatchesWhenGroupingUnavailable = true,
    bool AutoSaveEachFile = true,
    int WindowMaxCharacters = EraTransUserSettings.DefaultWindowCharacters,
    int WindowMaxLines = EraTransUserSettings.DefaultWindowLines,
    int Concurrency = EraTransUserSettings.DefaultTranslationConcurrency,
    int FixedBatchSize = 12,
    int MaxConsecutiveFatalErrors = 3);

public sealed record BatchFileProgressUpdate(
    int FileIndex,
    int TotalFiles,
    string FullPath,
    string RelativePath,
    BatchFileItemStatus Status,
    int CompletedRequests,
    int TotalRequests,
    int AppliedLines,
    int PendingLines,
    int FailedRequests,
    string? Message = null);

public sealed record BatchFileOutcome(
    string FullPath,
    string RelativePath,
    BatchFileItemStatus Status,
    int PendingLines,
    int AppliedLines,
    int SkippedLines,
    int FailedRequests,
    int UnresolvedLines,
    bool Saved,
    string? ErrorMessage = null);

public sealed record BatchFileTranslationSummary(
    IReadOnlyList<BatchFileOutcome> Files,
    bool Cancelled,
    bool AbortedByFatalError,
    string? FatalErrorMessage = null)
{
    public int CompletedFileCount => Files.Count(f => f.Status == BatchFileItemStatus.Completed);
    public int PartialFileCount => Files.Count(f => f.Status == BatchFileItemStatus.Partial);
    public int SkippedFileCount => Files.Count(f => f.Status == BatchFileItemStatus.Skipped);
    public int FailedFileCount => Files.Count(f => f.Status == BatchFileItemStatus.Failed);
    public int TotalAppliedLines => Files.Sum(f => f.AppliedLines);
    public int TotalUnresolvedLines => Files.Sum(f => f.UnresolvedLines);
}

/// <summary>
/// Executes multi-file batch AI translation using a global concurrency pool across
/// multiple active files so small files saturate all configured concurrency slots
/// without ever exceeding the provider concurrency cap. Each file auto-saves
/// immediately when finished for clean pause/cancel and resume.
/// </summary>
public sealed class BatchFileTranslationRunner
{
    private const string BatchFunctionName = "@batch";

    private readonly AiTranslationService _translationService;
    private readonly DictionaryEditorService _editorService;
    private readonly ErbTranslationGroupingService _groupingService;
    private readonly SequentialTranslationPlanner _windowPlanner;

    public BatchFileTranslationRunner(
        AiTranslationService translationService,
        DictionaryEditorService? editorService = null,
        ErbTranslationGroupingService? groupingService = null,
        SequentialTranslationPlanner? windowPlanner = null)
    {
        ArgumentNullException.ThrowIfNull(translationService);
        _translationService = translationService;
        _editorService = editorService ?? new DictionaryEditorService();
        _groupingService = groupingService ?? new ErbTranslationGroupingService();
        _windowPlanner = windowPlanner ?? new SequentialTranslationPlanner();
    }

    public async Task<BatchFileTranslationSummary> RunAsync(
        AiProviderProfile profile,
        IReadOnlyList<DictionaryEditorFile> files,
        BatchFileTranslationOptions options,
        IReadOnlyList<VariableGlossaryEntry>? glossary = null,
        IProgress<BatchFileProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        AiProviderProfileValidator.Validate(profile);

        if (files.Count == 0)
        {
            return new BatchFileTranslationSummary(Array.Empty<BatchFileOutcome>(), Cancelled: false, AbortedByFatalError: false);
        }

        int concurrency = Math.Max(1, options.Concurrency);
        int fileWorkerCount = Math.Min(concurrency, files.Count);

        var outcomes = new BatchFileOutcome?[files.Count];
        using var requestSlots = new SemaphoreSlim(concurrency, concurrency);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        object runGate = new();
        bool abortedByFatal = false;
        string? fatalErrorMessage = null;
        int consecutiveFatalFailures = 0;
        int nextFileIndex = -1;

        async Task FileWorkerAsync()
        {
            while (true)
            {
                int fileIndex = Interlocked.Increment(ref nextFileIndex);
                if (fileIndex >= files.Count)
                    break;

                DictionaryEditorFile file = files[fileIndex];
                if (cancellationToken.IsCancellationRequested)
                {
                    outcomes[fileIndex] = new BatchFileOutcome(
                        file.FullPath, file.RelativePath, BatchFileItemStatus.Cancelled,
                        0, 0, 0, 0, 0, Saved: false, ErrorMessage: "已取消");
                    progress?.Report(new BatchFileProgressUpdate(
                        fileIndex, files.Count, file.FullPath, file.RelativePath,
                        BatchFileItemStatus.Cancelled, 0, 0, 0, 0, 0, "已取消"));
                    continue;
                }

                bool alreadyAborted;
                lock (runGate)
                {
                    alreadyAborted = abortedByFatal;
                }

                if (alreadyAborted)
                {
                    outcomes[fileIndex] = new BatchFileOutcome(
                        file.FullPath, file.RelativePath, BatchFileItemStatus.Skipped,
                        0, 0, 0, 0, 0, Saved: false, ErrorMessage: "因连续致命接口错误已中止");
                    progress?.Report(new BatchFileProgressUpdate(
                        fileIndex, files.Count, file.FullPath, file.RelativePath,
                        BatchFileItemStatus.Skipped, 0, 0, 0, 0, 0, "因接口错误已跳过"));
                    continue;
                }

                BatchFileOutcome outcome = await TranslateSingleFileAsync(
                    profile,
                    file,
                    fileIndex,
                    files.Count,
                    options,
                    glossary,
                    progress,
                    requestSlots,
                    concurrency,
                    cancellationToken,
                    runCts.Token);
                outcomes[fileIndex] = outcome;

                if (outcome.Status == BatchFileItemStatus.Cancelled)
                    continue;

                bool shouldAbortNow = false;
                lock (runGate)
                {
                    if (outcome.Status == BatchFileItemStatus.Failed &&
                        IsFatalProviderError(outcome.ErrorMessage))
                    {
                        if (!abortedByFatal)
                        {
                            abortedByFatal = true;
                            fatalErrorMessage = outcome.ErrorMessage;
                            shouldAbortNow = true;
                        }
                    }
                    else if (outcome.AppliedLines > 0)
                    {
                        consecutiveFatalFailures = 0;
                    }
                    else if (outcome.Status == BatchFileItemStatus.Failed)
                    {
                        consecutiveFatalFailures++;
                        if (options.MaxConsecutiveFatalErrors > 0 &&
                            consecutiveFatalFailures >= options.MaxConsecutiveFatalErrors &&
                            !abortedByFatal)
                        {
                            abortedByFatal = true;
                            fatalErrorMessage = $"连续 {consecutiveFatalFailures} 个文件全部失败，已自动中止批量队列。最近错误：{outcome.ErrorMessage}";
                            shouldAbortNow = true;
                        }
                    }
                }

                if (shouldAbortNow)
                {
                    runCts.Cancel();
                }
            }
        }

        Task[] fileWorkers = Enumerable.Range(0, fileWorkerCount)
            .Select(_ => FileWorkerAsync())
            .ToArray();
        await Task.WhenAll(fileWorkers);

        BatchFileOutcome[] finalOutcomes = outcomes
            .Select((outcome, idx) => outcome ?? new BatchFileOutcome(
                files[idx].FullPath, files[idx].RelativePath, BatchFileItemStatus.Skipped,
                0, 0, 0, 0, 0, Saved: false, ErrorMessage: "未执行"))
            .ToArray();

        bool cancelled = cancellationToken.IsCancellationRequested ||
                         finalOutcomes.Any(f => f.Status == BatchFileItemStatus.Cancelled);

        return new BatchFileTranslationSummary(finalOutcomes, cancelled, abortedByFatal, fatalErrorMessage);
    }

    private async Task<BatchFileOutcome> TranslateSingleFileAsync(
        AiProviderProfile profile,
        DictionaryEditorFile file,
        int fileIndex,
        int totalFiles,
        BatchFileTranslationOptions options,
        IReadOnlyList<VariableGlossaryEntry>? glossary,
        IProgress<BatchFileProgressUpdate>? progress,
        SemaphoreSlim globalRequestSlots,
        int maxConcurrency,
        CancellationToken userCancellationToken,
        CancellationToken linkedToken)
    {
        DictionaryEditorDocument document;
        try
        {
            document = _editorService.Load(file.FullPath);
        }
        catch (Exception ex)
        {
            var failed = new BatchFileOutcome(
                file.FullPath, file.RelativePath, BatchFileItemStatus.Failed,
                0, 0, 0, 1, 0, Saved: false, ErrorMessage: "读取字典失败：" + ex.Message);
            progress?.Report(new BatchFileProgressUpdate(
                fileIndex, totalFiles, file.FullPath, file.RelativePath,
                BatchFileItemStatus.Failed, 0, 0, 0, 0, 1, failed.ErrorMessage));
            return failed;
        }

        DictionaryEditorEntry[] pendingEntries = document.Entries
            .Where(IsPendingTranslation)
            .ToArray();

        if (pendingEntries.Length == 0)
        {
            var skipped = new BatchFileOutcome(
                file.FullPath, file.RelativePath, BatchFileItemStatus.Skipped,
                0, 0, 0, 0, 0, Saved: false, ErrorMessage: "无待翻译词条");
            progress?.Report(new BatchFileProgressUpdate(
                fileIndex, totalFiles, file.FullPath, file.RelativePath,
                BatchFileItemStatus.Skipped, 0, 0, 0, 0, 0, "已完成，跳过"));
            return skipped;
        }

        IReadOnlyList<TranslationWindow>? windows = BuildWindowsForFile(
            file, document, pendingEntries, options, out string? planError);
        if (windows is null || windows.Count == 0)
        {
            string reason = planError ?? "无法生成翻译窗口。";
            var failed = new BatchFileOutcome(
                file.FullPath, file.RelativePath, BatchFileItemStatus.Failed,
                pendingEntries.Length, 0, 0, 1, pendingEntries.Length, Saved: false, ErrorMessage: reason);
            progress?.Report(new BatchFileProgressUpdate(
                fileIndex, totalFiles, file.FullPath, file.RelativePath,
                BatchFileItemStatus.Failed, 0, 0, 0, pendingEntries.Length, 1, reason));
            return failed;
        }

        progress?.Report(new BatchFileProgressUpdate(
            fileIndex, totalFiles, file.FullPath, file.RelativePath,
            BatchFileItemStatus.Running, 0, windows.Count, 0, pendingEntries.Length, 0,
            $"正在翻译（0/{windows.Count} 窗）"));

        Dictionary<int, DictionaryEditorEntry> entriesByIndex = document.Entries.ToDictionary(e => e.Index);
        int windowWorkerCount = Math.Clamp(maxConcurrency, 1, Math.Max(1, windows.Count));
        var queue = new ConcurrentQueue<TranslationWindow>(windows);
        object syncGate = new();

        int completedRequests = 0;
        int appliedLines = 0;
        int skippedLines = 0;
        int failedRequests = 0;
        int unresolvedLines = 0;
        string? lastError = null;
        bool wasCancelled = false;

        async Task WindowWorkerAsync()
        {
            while (queue.TryDequeue(out TranslationWindow? window))
            {
                linkedToken.ThrowIfCancellationRequested();

                WindowTranslationOutcome? outcome = null;
                await globalRequestSlots.WaitAsync(linkedToken);
                try
                {
                    outcome = await _translationService.TranslateWindowAsync(
                        profile, window, reasoning: null, glossary, linkedToken);
                    lock (syncGate)
                    {
                        appliedLines += ApplyWindowResults(outcome, entriesByIndex, ref skippedLines);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (syncGate)
                    {
                        failedRequests++;
                        unresolvedLines += window.TargetCount;
                        lastError = ex.Message;
                    }
                }
                finally
                {
                    globalRequestSlots.Release();
                }

                if (outcome is not null && outcome.MissingIds.Count > 0)
                {
                    WindowTranslationOutcome? retryOutcome = null;
                    await globalRequestSlots.WaitAsync(linkedToken);
                    try
                    {
                        retryOutcome = await _translationService.RetryWindowInSessionAsync(
                            profile, window, outcome, reasoning: null, glossary, linkedToken);
                        lock (syncGate)
                        {
                            appliedLines += ApplyWindowResults(retryOutcome, entriesByIndex, ref skippedLines);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lock (syncGate)
                        {
                            failedRequests++;
                            lastError = ex.Message;
                        }
                    }
                    finally
                    {
                        globalRequestSlots.Release();
                    }

                    int remaining = retryOutcome?.MissingIds.Count ?? outcome.MissingIds.Count;
                    if (remaining > 0)
                    {
                        lock (syncGate)
                        {
                            unresolvedLines += remaining;
                        }
                    }
                }

                int snapCompleted;
                int snapApplied;
                int snapFailed;
                lock (syncGate)
                {
                    completedRequests++;
                    snapCompleted = completedRequests;
                    snapApplied = appliedLines;
                    snapFailed = failedRequests;
                }

                progress?.Report(new BatchFileProgressUpdate(
                    fileIndex, totalFiles, file.FullPath, file.RelativePath,
                    BatchFileItemStatus.Running, snapCompleted, windows.Count,
                    snapApplied, pendingEntries.Length, snapFailed,
                    $"正在翻译（{snapCompleted}/{windows.Count} 窗 · 已回填 {snapApplied} 行）"));
            }
        }

        try
        {
            Task[] workers = Enumerable.Range(0, windowWorkerCount)
                .Select(_ => WindowWorkerAsync())
                .ToArray();
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }

        bool saved = false;
        if (options.AutoSaveEachFile && document.IsDirty)
        {
            try
            {
                document.Save();
                saved = true;
            }
            catch (Exception ex)
            {
                lastError = "保存字典失败：" + ex.Message;
            }
        }

        BatchFileItemStatus finalStatus;
        if (wasCancelled)
        {
            finalStatus = userCancellationToken.IsCancellationRequested
                ? BatchFileItemStatus.Cancelled
                : (appliedLines > 0 ? BatchFileItemStatus.Partial : BatchFileItemStatus.Skipped);
        }
        else if (appliedLines == 0 && (failedRequests > 0 || unresolvedLines > 0))
        {
            finalStatus = BatchFileItemStatus.Failed;
        }
        else if (failedRequests > 0 || unresolvedLines > 0)
        {
            finalStatus = BatchFileItemStatus.Partial;
        }
        else
        {
            finalStatus = BatchFileItemStatus.Completed;
        }

        string statusSummary = finalStatus switch
        {
            BatchFileItemStatus.Completed => $"已完成（回填 {appliedLines} 行{(saved ? "，已保存" : "")}）",
            BatchFileItemStatus.Partial => $"部分完成（回填 {appliedLines} 行，未通过 {unresolvedLines} 行{(saved ? "，已保存" : "")}）",
            BatchFileItemStatus.Cancelled => $"已取消（已回填 {appliedLines} 行{(saved ? "，已保存" : "")}）",
            BatchFileItemStatus.Skipped => "因致命接口错误已中止",
            _ => lastError ?? "翻译失败"
        };

        progress?.Report(new BatchFileProgressUpdate(
            fileIndex, totalFiles, file.FullPath, file.RelativePath,
            finalStatus, completedRequests, windows.Count,
            appliedLines, pendingEntries.Length, failedRequests, statusSummary));

        return new BatchFileOutcome(
            file.FullPath,
            file.RelativePath,
            finalStatus,
            pendingEntries.Length,
            appliedLines,
            skippedLines,
            failedRequests,
            unresolvedLines,
            saved,
            finalStatus is BatchFileItemStatus.Failed or BatchFileItemStatus.Partial ? lastError : null);
    }

    private IReadOnlyList<TranslationWindow>? BuildWindowsForFile(
        DictionaryEditorFile file,
        DictionaryEditorDocument document,
        DictionaryEditorEntry[] pendingEntries,
        BatchFileTranslationOptions options,
        out string? error)
    {
        error = null;
        int maxChars = Math.Clamp(
            options.WindowMaxCharacters,
            EraTransUserSettings.MinimumWindowCharacters,
            EraTransUserSettings.MaximumWindowCharacters);
        int maxLines = Math.Clamp(
            options.WindowMaxLines,
            EraTransUserSettings.MinimumWindowLines,
            EraTransUserSettings.MaximumWindowLines);

        if (options.EnableSemanticGrouping &&
            _groupingService.TryLoad(
                options.DictionaryDirectory,
                file.FullPath,
                document.Entries.ToArray(),
                options.GameDirectory,
                out ErbTranslationGroupingIndex? groupingIndex,
                out _) &&
            groupingIndex is not null)
        {
            HashSet<string> targetKeys = pendingEntries
                .Select(e => e.Key)
                .ToHashSet(StringComparer.Ordinal);
            WindowSourceLine[] sources = document.Entries
                .Where(entry => entry.Key.StartsWith("文本", StringComparison.Ordinal))
                .OrderBy(entry => entry.Index)
                .Select(entry => new WindowSourceLine(
                    entry.Index,
                    entry.Key,
                    entry.Original,
                    targetKeys.Contains(entry.Key)))
                .ToArray();

            WindowPlan plan = _windowPlanner.Build(sources, groupingIndex, maxChars, maxLines);
            int scheduled = plan.Windows
                .SelectMany(w => w.Lines)
                .Where(l => l.Translate)
                .Select(l => l.Key)
                .Distinct(StringComparer.Ordinal)
                .Count();

            if (scheduled == pendingEntries.Length && plan.Windows.Count > 0)
            {
                return plan.Windows;
            }

            if (!options.FallbackToFixedBatchesWhenGroupingUnavailable)
            {
                error = "分组文件与字典不一致，已跳过。";
                return null;
            }
        }
        else if (options.EnableSemanticGrouping && !options.FallbackToFixedBatchesWhenGroupingUnavailable)
        {
            error = "缺少分组文件，未启用固定批次自动回退。";
            return null;
        }

        int batchSize = Math.Max(1, options.FixedBatchSize);
        return pendingEntries
            .Select((entry, position) => (entry, position))
            .GroupBy(item => item.position / batchSize)
            .Select(group => new TranslationWindow(
                BatchFunctionName,
                1,
                group.Select(item => new WindowLine(
                    item.entry.Index,
                    item.entry.Key,
                    item.entry.Original,
                    BatchFunctionName,
                    Translate: true,
                    Reference: false,
                    Join: 0,
                    InlineCondition: item.entry.Original.Contains("\\@", StringComparison.Ordinal),
                    AltGroup: null)).ToArray()))
            .ToArray();
    }

    private static bool IsPendingTranslation(DictionaryEditorEntry entry) =>
        entry.IsEditable &&
        entry.Stage == 0 &&
        string.IsNullOrWhiteSpace(entry.Translation) &&
        !string.IsNullOrWhiteSpace(entry.Original);

    private static int ApplyWindowResults(
        WindowTranslationOutcome outcome,
        IReadOnlyDictionary<int, DictionaryEditorEntry> entriesByIndex,
        ref int skipped)
    {
        int applied = 0;
        foreach (AiTranslationResult result in outcome.Translations)
        {
            if (!entriesByIndex.TryGetValue(result.Id, out DictionaryEditorEntry? entry))
                continue;

            if (entry.TryApplyAiTranslation(entry.Key, entry.Original, result.Translation))
                applied++;
            else
                skipped++;
        }

        return applied;
    }

    private static bool IsFatalProviderError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase);
    }
}
