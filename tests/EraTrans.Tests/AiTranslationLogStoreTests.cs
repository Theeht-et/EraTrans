using EraTrans.Core;
using Xunit;

namespace EraTrans.Tests;

public sealed class AiTranslationLogStoreTests
{
    [Fact]
    public void SaveAndLoad_UpdatesTheSameRecordAndReturnsNewestFirst()
    {
        using var temporary = new TemporaryDirectory();
        var store = new AiTranslationLogStore(temporary.Path);
        var first = new AiTranslationLogEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            ProviderName = "Test provider",
            Model = "test-model",
            Endpoint = "https://example.com/v1/chat/completions",
            SystemPrompt = "system",
            UserPrompt = "user",
            RequestJson = """{"model":"test-model"}""",
            Status = AiTranslationLogStatus.InProgress
        };
        var second = new AiTranslationLogEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = DateTimeOffset.UtcNow,
            ProviderName = "Test provider",
            Model = "test-model-2",
            Status = AiTranslationLogStatus.Succeeded
        };

        store.Save(first);
        first.Status = AiTranslationLogStatus.Failed;
        first.RawResponse = "raw reply";
        first.ErrorMessage = "parse failure";
        first.CompletedAtUtc = DateTimeOffset.UtcNow;
        first.DurationMilliseconds = 123;
        store.Save(first);
        store.Save(second);

        IReadOnlyList<AiTranslationLogEntry> loaded = store.LoadAll();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(second.Id, loaded[0].Id);

        AiTranslationLogEntry updated = loaded.Single(entry => entry.Id == first.Id);
        Assert.Equal(AiTranslationLogStatus.Failed, updated.Status);
        Assert.Equal("raw reply", updated.RawResponse);
        Assert.Equal("parse failure", updated.ErrorMessage);
        Assert.Equal(123, updated.DurationMilliseconds);
        string path = Directory.GetFiles(temporary.Path, "*.json")
            .Single(file => Path.GetFileName(file).Contains(first.Id, StringComparison.Ordinal));
        Assert.Contains("\"failed\"", File.ReadAllText(path));
    }

    [Fact]
    public void DeleteAll_RemovesSavedRecords()
    {
        using var temporary = new TemporaryDirectory();
        var store = new AiTranslationLogStore(temporary.Path);
        store.Save(new AiTranslationLogEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = DateTimeOffset.UtcNow,
            ProviderName = "Test",
            Model = "model"
        });

        store.DeleteAll();

        Assert.Empty(store.LoadAll());
        Assert.Empty(Directory.GetFiles(temporary.Path));
    }

    [Fact]
    public void LoadAll_SkipsOneCorruptedFileWithoutLosingOtherRecords()
    {
        using var temporary = new TemporaryDirectory();
        var store = new AiTranslationLogStore(temporary.Path);
        store.Save(new AiTranslationLogEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = DateTimeOffset.UtcNow,
            ProviderName = "Valid",
            Model = "model"
        });
        File.WriteAllText(Path.Combine(temporary.Path, "corrupted.json"), "{invalid");

        AiTranslationLogEntry loaded = Assert.Single(store.LoadAll());
        Assert.Equal("Valid", loaded.ProviderName);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "EraTransTranslationLogs",
            Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    [Fact]
    public void MatchesEntry_FindsByEntryKeysAndLegacyMaskedTextFallback()
    {
        var modern = new AiTranslationLogEntry
        {
            EntryKeys = ["文本ERB\\A00001", "文本ERB\\A00002"],
            UserPrompt = "{}"
        };
        Assert.True(modern.MatchesEntry("文本ERB\\A00002", "anything"));
        Assert.False(modern.MatchesEntry("文本ERB\\A99999", "not-present"));

        var legacy = new AiTranslationLogEntry
        {
            UserPrompt = "{\"lines\":[{\"id\":\"1_ab\",\"text\":\"[[P0]]は笑った。\"}]}"
        };
        Assert.True(legacy.MatchesEntry("文本ERB\\A00003", "%CALLNAME:TARGET%は笑った。"));
        Assert.False(legacy.MatchesEntry("文本ERB\\A00003", "完全に別の文"));
    }

    [Fact]
    public void SaveAndLoad_PreservesReasoningContent_AndReadsLegacyLogsWithoutField()
    {
        using var temporary = new TemporaryDirectory();
        var store = new AiTranslationLogStore(temporary.Path);
        var entry = new AiTranslationLogEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = DateTimeOffset.UtcNow,
            ProviderName = "DeepSeek",
            Model = "deepseek-reasoner",
            RawResponse = """{"1":"译文"}""",
            ReasoningContent = "先确认人名译法，再翻译对话。",
            Status = AiTranslationLogStatus.Succeeded
        };
        store.Save(entry);

        string legacyId = Guid.NewGuid().ToString("N");
        File.WriteAllText(
            Path.Combine(temporary.Path, $"20250101T000000000Z_{legacyId}.json"),
            $$"""{"Id":"{{legacyId}}","StartedAtUtc":"2025-01-01T00:00:00+00:00","ProviderName":"Legacy","Model":"m","RawResponse":"ok","Status":"succeeded"}""");

        IReadOnlyList<AiTranslationLogEntry> loaded = store.LoadAll();
        Assert.Equal(2, loaded.Count);
        Assert.Equal("先确认人名译法，再翻译对话。", loaded.Single(e => e.Id == entry.Id).ReasoningContent);
        Assert.Null(loaded.Single(e => e.Id == legacyId).ReasoningContent);
    }
}
