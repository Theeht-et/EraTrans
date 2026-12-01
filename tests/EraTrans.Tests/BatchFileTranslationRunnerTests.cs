using System.Text;
using System.Text.Json;
using EraTrans.Core;
using Xunit;

namespace EraTrans.Tests;

public sealed class BatchFileTranslationRunnerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "EraTrans.BatchRunnerTests." + Guid.NewGuid().ToString("N"));

    public BatchFileTranslationRunnerTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_TranslatesMultipleFiles_AutoSavesAndSkipsAlreadyTranslated()
    {
        string dictDir = Path.Combine(_tempRoot, "字典");
        string gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(Path.Combine(dictDir, "ERB"));
        Directory.CreateDirectory(gameDir);

        string fileA = WriteDictionary(Path.Combine(dictDir, "ERB", "A.json"),
            ("文本ERB\\A.00001", "こんにちは", "", 0),
            ("文本ERB\\A.00002", "ありがとう", "谢谢", 1));
        string fileB = WriteDictionary(Path.Combine(dictDir, "ERB", "B.json"),
            ("文本ERB\\B.00001", "さようなら", "再见", 1));
        string fileC = WriteDictionary(Path.Combine(dictDir, "ERB", "C.json"),
            ("文本ERB\\C.00001", "おはよう", "", 0));

        var files = new[]
        {
            new DictionaryEditorFile(fileA, @"ERB\A.json"),
            new DictionaryEditorFile(fileB, @"ERB\B.json"),
            new DictionaryEditorFile(fileC, @"ERB\C.json")
        };

        var runner = new BatchFileTranslationRunner(new AiTranslationService(new EchoTranslateClient()));
        var options = new BatchFileTranslationOptions(
            dictDir,
            gameDir,
            EnableSemanticGrouping: true,
            FallbackToFixedBatchesWhenGroupingUnavailable: true,
            AutoSaveEachFile: true);

        BatchFileTranslationSummary summary = await runner.RunAsync(CreateProfile(), files, options);

        Assert.False(summary.Cancelled);
        Assert.False(summary.AbortedByFatalError);
        Assert.Equal(2, summary.CompletedFileCount);
        Assert.Equal(1, summary.SkippedFileCount);
        Assert.Equal(2, summary.TotalAppliedLines);

        // Verify persisted on disk without touching already-translated entry.
        var editor = new DictionaryEditorService();
        DictionaryEditorDocument loadedA = editor.Load(fileA);
        Assert.Equal("译:こんにちは", loadedA.Entries[0].Translation);
        Assert.Equal(1, loadedA.Entries[0].Stage);
        Assert.Equal("谢谢", loadedA.Entries[1].Translation);

        DictionaryEditorDocument loadedC = editor.Load(fileC);
        Assert.Equal("译:おはよう", loadedC.Entries[0].Translation);
    }

    [Fact]
    public async Task RunAsync_IsolatesPerFileFailureAndContinuesRemainingFiles()
    {
        string dictDir = Path.Combine(_tempRoot, "字典");
        string gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(Path.Combine(dictDir, "ERB"));
        Directory.CreateDirectory(gameDir);

        string fileFail = WriteDictionary(Path.Combine(dictDir, "ERB", "Fail.json"),
            ("文本ERB\\Fail.00001", "FAIL_ME", "", 0));
        string fileOk = WriteDictionary(Path.Combine(dictDir, "ERB", "Ok.json"),
            ("文本ERB\\Ok.00001", "大丈夫", "", 0));

        var files = new[]
        {
            new DictionaryEditorFile(fileFail, @"ERB\Fail.json"),
            new DictionaryEditorFile(fileOk, @"ERB\Ok.json")
        };

        var runner = new BatchFileTranslationRunner(new AiTranslationService(new EchoTranslateClient(failOnSubstring: "FAIL_ME")));
        var options = new BatchFileTranslationOptions(dictDir, gameDir, EnableSemanticGrouping: false);

        BatchFileTranslationSummary summary = await runner.RunAsync(CreateProfile(), files, options);

        Assert.Equal(1, summary.FailedFileCount);
        Assert.Equal(1, summary.CompletedFileCount);
        Assert.Equal(BatchFileItemStatus.Failed, summary.Files[0].Status);
        Assert.Equal(BatchFileItemStatus.Completed, summary.Files[1].Status);
    }

    [Fact]
    public async Task RunAsync_OnCancellation_PreservesAlreadySavedFiles()
    {
        string dictDir = Path.Combine(_tempRoot, "字典");
        string gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(Path.Combine(dictDir, "ERB"));
        Directory.CreateDirectory(gameDir);

        string file1 = WriteDictionary(Path.Combine(dictDir, "ERB", "One.json"),
            ("文本ERB\\One.00001", "最初", "", 0));
        string file2 = WriteDictionary(Path.Combine(dictDir, "ERB", "Two.json"),
            ("文本ERB\\Two.00001", "次", "", 0));

        using var cts = new CancellationTokenSource();
        var client = new EchoTranslateClient(onAfterFirstCall: () => cts.Cancel());
        var runner = new BatchFileTranslationRunner(new AiTranslationService(client));
        var options = new BatchFileTranslationOptions(
            dictDir,
            gameDir,
            EnableSemanticGrouping: false,
            AutoSaveEachFile: true,
            Concurrency: 1);

        BatchFileTranslationSummary summary = await runner.RunAsync(
            CreateProfile(),
            [new DictionaryEditorFile(file1, @"ERB\One.json"), new DictionaryEditorFile(file2, @"ERB\Two.json")],
            options,
            cancellationToken: cts.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(BatchFileItemStatus.Completed, summary.Files[0].Status);
        Assert.True(summary.Files[0].Saved);
        Assert.Equal(BatchFileItemStatus.Cancelled, summary.Files[1].Status);

        var editor = new DictionaryEditorService();
        Assert.Equal("译:最初", editor.Load(file1).Entries[0].Translation);
        Assert.Equal(string.Empty, editor.Load(file2).Entries[0].Translation);
    }

    [Fact]
    public async Task RunAsync_TranslatesSmallFilesConcurrently_RespectingGlobalConcurrencyCap()
    {
        string dictDir = Path.Combine(_tempRoot, "字典");
        string gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(Path.Combine(dictDir, "ERB"));
        Directory.CreateDirectory(gameDir);

        var files = new List<DictionaryEditorFile>();
        for (int i = 0; i < 6; i++)
        {
            string path = WriteDictionary(
                Path.Combine(dictDir, "ERB", $"Small_{i}.json"),
                ($"文本ERB\\Small_{i}.00001", $"セリフ{i}", "", 0));
            files.Add(new DictionaryEditorFile(path, $@"ERB\Small_{i}.json"));
        }

        var client = new EchoTranslateClient(delayMs: 60);
        var runner = new BatchFileTranslationRunner(new AiTranslationService(client));
        var options = new BatchFileTranslationOptions(
            dictDir,
            gameDir,
            EnableSemanticGrouping: false,
            AutoSaveEachFile: true,
            Concurrency: 3);

        BatchFileTranslationSummary summary = await runner.RunAsync(CreateProfile(), files, options);

        Assert.Equal(6, summary.CompletedFileCount);
        Assert.Equal(6, summary.TotalAppliedLines);
        Assert.True(client.MaxInFlight >= 2, $"Expected cross-file concurrency >= 2, got {client.MaxInFlight}");
        Assert.True(client.MaxInFlight <= 3, $"Expected concurrency cap <= 3, got {client.MaxInFlight}");
    }

    private static AiProviderProfile CreateProfile() => new()
    {
        Id = "test",
        Name = "Test",
        BaseUrl = "https://example.invalid/v1",
        ApiKey = "sk-test",
        Model = "gpt-test"
    };

    private static string WriteDictionary(
        string path,
        params (string Key, string Original, string Translation, int Stage)[] entries)
    {
        var items = entries.Select(e => new
        {
            key = e.Key,
            original = e.Original,
            translation = e.Translation,
            stage = e.Stage,
            context = ""
        });
        File.WriteAllText(path, JsonSerializer.Serialize(items), Encoding.UTF8);
        return path;
    }

    private sealed class EchoTranslateClient(
        string? failOnSubstring = null,
        Action? onAfterFirstCall = null,
        int delayMs = 0) : IAiChatCompletionClient
    {
        private int _calls;
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<string> CompleteAsync(
            AiProviderProfile profile,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int current = Interlocked.Increment(ref _inFlight);
            UpdateMaxInFlight(current);
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }

                if (!string.IsNullOrEmpty(failOnSubstring) &&
                    userPrompt.Contains(failOnSubstring, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("模拟接口异常");
                }

                using JsonDocument doc = JsonDocument.Parse(userPrompt);
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonElement line in doc.RootElement.GetProperty("lines").EnumerateArray())
                {
                    if (line.GetProperty("do").GetInt32() != 1)
                        continue;
                    string id = line.GetProperty("id").GetString()!;
                    string text = line.GetProperty("text").GetString()!;
                    result[id] = "译:" + text;
                }

                if (Interlocked.Increment(ref _calls) == 1)
                {
                    onAfterFirstCall?.Invoke();
                }

                return JsonSerializer.Serialize(result);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void UpdateMaxInFlight(int candidate)
        {
            while (true)
            {
                int observed = Volatile.Read(ref _maxInFlight);
                if (candidate <= observed)
                    return;
                if (Interlocked.CompareExchange(ref _maxInFlight, candidate, observed) == observed)
                    return;
            }
        }
    }
}
