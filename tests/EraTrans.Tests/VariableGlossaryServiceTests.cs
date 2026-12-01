using System.Text;
using System.Text.Json;
using EraTrans.Core;
using EraTrans.Core.VisibleText;
using Xunit;

namespace EraTrans.Tests;

public sealed class VariableGlossaryServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "EraTrans.GlossaryTests." + Guid.NewGuid().ToString("N"));

    public VariableGlossaryServiceTests()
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
    public void SyncFromGameDirectory_ExtractsOnlyVisibleKanaEntriesAndPreservesExistingTranslations()
    {
        string gameDir = Path.Combine(_tempRoot, "TestGame");
        string csvDir = Path.Combine(gameDir, "CSV");
        string outputRoot = Path.Combine(_tempRoot, "Output");
        string isolatedGlobal = Path.Combine(_tempRoot, "global-glossary.json");
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(
            Path.Combine(csvDir, "Item.csv"),
            """
            ; comment
            0,ローター,100
            1,酒,200
            2,アナルビーズ,300 ; inline comment
            """,
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(csvDir, "Talent.csv"),
            """
            0,処女
            1,恋慕
            2,キス未経験
            3,プライド高い
            """,
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(csvDir, "Flag.csv"),
            """
            0,休憩フラグ
            1,システム設定
            """,
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(csvDir, "Str.csv"),
            """
            0,トイレ
            """,
            Encoding.UTF8);

        EraTransOutputLayout layout = EraTransOutputLayout.Create(outputRoot, gameDir, ExtractionMode.Lexer);
        var service = new VariableGlossaryService();

        VariableGlossaryDocument first = service.SyncFromGameDirectory(layout, userGlobalGlossaryPath: isolatedGlobal);

        Assert.Equal(4, first.Entries.Count);
        Assert.Contains(first.Entries, e => e.Table == "ITEM" && e.Original == "ローター");
        Assert.Contains(first.Entries, e => e.Table == "ITEM" && e.Original == "アナルビーズ");
        Assert.Contains(first.Entries, e => e.Table == "TALENT" && e.Original == "キス未経験");
        Assert.Contains(first.Entries, e => e.Table == "TALENT" && e.Original == "プライド高い");
        // Built-in universal glossary automatically prefills known entries.
        Assert.Equal("自尊心强", first.Entries.Single(e => e.Original == "プライド高い").Translation);
        Assert.Equal("无接吻经验", first.Entries.Single(e => e.Original == "キス未経験").Translation);
        // Pure kanji, internal flags, and STR.csv must not be extracted.
        Assert.DoesNotContain(first.Entries, e => e.Original is "酒" or "処女" or "恋慕" or "休憩フラグ" or "トイレ");

        // User edits a term and saves.
        VariableGlossaryEntry[] edited = first.Entries
            .Select(e => e.Original == "プライド高い" ? e with { Translation = "高傲" } : e)
            .ToArray();
        service.Save(layout, first with { Entries = edited });

        // Re-syncing preserves existing user translation and never overwrites it with built-in default.
        VariableGlossaryDocument second = service.SyncFromGameDirectory(layout, userGlobalGlossaryPath: isolatedGlobal);
        Assert.Equal("高傲", second.Entries.Single(e => e.Original == "プライド高い").Translation);
        Assert.True(File.Exists(VariableGlossaryService.GetGlossaryPath(layout)));
    }

    [Fact]
    public void BuiltinAndUserGlobalGlossary_RespectPrecedenceAndApplyOnlyToEmptyEntries()
    {
        Assert.NotEmpty(BuiltinVariableGlossary.BuiltinEntries);
        Assert.True(BuiltinVariableGlossary.TryResolveBuiltin("TALENT", "ツンデレ", out string tsundere));
        Assert.Equal("傲娇", tsundere);
        // Cross-table fallback resolves ITEM term even when queried under TRAIN.
        Assert.True(BuiltinVariableGlossary.TryResolveBuiltin("TRAIN", "アイマスク", out string mask));
        Assert.Equal("眼罩", mask);

        string gameDir = Path.Combine(_tempRoot, "GlobalTestGame");
        string outputRoot = Path.Combine(_tempRoot, "GlobalTestOutput");
        string globalPath = Path.Combine(_tempRoot, "user-global.json");
        Directory.CreateDirectory(gameDir);
        EraTransOutputLayout layout = EraTransOutputLayout.Create(outputRoot, gameDir, ExtractionMode.Lexer);

        int merged = BuiltinVariableGlossary.MergeIntoUserGlobal(
            [new VariableGlossaryEntry("ITEM", "エプロン", "小围裙")],
            globalPath);
        Assert.Equal(1, merged);

        var service = new VariableGlossaryService();
        service.Save(
            layout,
            new VariableGlossaryDocument(
                VariableGlossaryService.CurrentVersion,
                [
                    new VariableGlossaryEntry("ITEM", "エプロン", ""),
                    new VariableGlossaryEntry("TALENT", "ツンデレ", "自定义傲娇"),
                    new VariableGlossaryEntry("ITEM", "アイマスク", "")
                ]));

        (VariableGlossaryDocument updated, int filled) = service.ApplyDefaultGlossary(layout, globalPath);

        Assert.Equal(2, filled);
        // User global override wins over built-in "围裙".
        Assert.Equal("小围裙", updated.Entries.Single(e => e.Original == "エプロン").Translation);
        // Built-in fills empty entry.
        Assert.Equal("眼罩", updated.Entries.Single(e => e.Original == "アイマスク").Translation);
        // Existing workspace translation is never overwritten.
        Assert.Equal("自定义傲娇", updated.Entries.Single(e => e.Original == "ツンデレ").Translation);
    }

    [Fact]
    public void PreReplaceSafeTerms_ReplacesKatakanaNounsSafelyWithoutCorruptingPlaceholdersOrBoundaries()
    {
        var glossary = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["バイ"] = "双性恋",
            ["アイマスク"] = "眼罩",
            ["マジックポーション"] = "魔法药水",
            ["ポーション"] = "药水",
            ["キスする"] = "接吻",
            ["プライド高い"] = "自尊心强"
        };

        // 1. Longer katakana term wins over shorter substring; placeholders are untouched;
        //    hiragana verbs/phrases are NOT hard-replaced.
        string input = "[[P0]]はマジックポーションとアイマスクを使い、キスする。";
        string replaced = VariableGlossaryService.PreReplaceSafeTerms(input, glossary);
        Assert.Equal("[[P0]]は魔法药水と眼罩を使い、キスする。", replaced);

        // 2. Katakana word boundary prevents partial-word replacement inside longer katakana words.
        string boundaryInput = "ハイポーションとテキストを使う。";
        string boundaryReplaced = VariableGlossaryService.PreReplaceSafeTerms(boundaryInput, glossary);
        Assert.Equal(boundaryInput, boundaryReplaced);

        // 3. Short 2-char terms and hiragana phrases are never marked safe for pre-replacement.
        Assert.False(VariableGlossaryService.IsSafeForPreReplacement("バイ", "双性恋"));
        Assert.False(VariableGlossaryService.IsSafeForPreReplacement("キスする", "接吻"));
        Assert.False(VariableGlossaryService.IsSafeForPreReplacement("プライド高い", "自尊心强"));
        Assert.True(VariableGlossaryService.IsSafeForPreReplacement("アイマスク", "眼罩"));
    }

    [Theory]
    [InlineData("CSV/Item.json", true)]
    [InlineData(@"CSV\Talent.json", true)]
    [InlineData("CSV/Flag.json", true)]
    [InlineData("CSV/Cflag.json", true)]
    [InlineData("CSV/Str.json", false)]
    [InlineData("CSV/Chara001.json", false)]
    [InlineData("ERB/SOURCE.json", false)]
    public void IsManagedVariableCsvDictionary_ShieldsOnlyVariableTables(string relativePath, bool expected)
    {
        Assert.Equal(expected, VariableGlossaryService.IsManagedVariableCsvDictionary(relativePath));
    }

    [Fact]
    public async Task TranslateWindowAsync_InjectsOnlyMatchedGlossaryTermsAlongsidePlaceholderMasking()
    {
        var glossary = new[]
        {
            new VariableGlossaryEntry("ITEM", "ローター", "跳蛋"),
            new VariableGlossaryEntry("TRAIN", "キス", "接吻"),
            new VariableGlossaryEntry("TALENT", "プライド高い", "自尊心强"),
            new VariableGlossaryEntry("ITEM", "オナホール", "")
        };

        var fakeClient = new RecordingClient("""{"1":"使用了跳蛋([[P0]])"}""");
        var service = new AiTranslationService(fakeClient);
        var profile = new AiProviderProfile
        {
            Id = "test",
            Name = "Test",
            BaseUrl = "https://example.invalid/v1",
            ApiKey = "sk-test",
            Model = "gpt-test"
        };
        var window = new TranslationWindow(
            "@USE_ITEM",
            1,
            [
                new WindowLine(1, "k1", "ローターを使った({SOURCE:恭順})", "@USE_ITEM", true, false, 0, false, null)
            ]);

        WindowTranslationOutcome outcome = await service.TranslateWindowAsync(
            profile,
            window,
            reasoning: null,
            glossary: glossary);

        using JsonDocument sent = JsonDocument.Parse(fakeClient.LastUserPrompt);
        JsonElement glossaryElement = sent.RootElement.GetProperty("glossary");
        Assert.Equal("跳蛋", glossaryElement.GetProperty("ローター").GetString());
        Assert.False(glossaryElement.TryGetProperty("キス", out _));
        Assert.False(glossaryElement.TryGetProperty("プライド高い", out _));
        Assert.False(glossaryElement.TryGetProperty("オナホール", out _));

        // Safe katakana noun is pre-replaced in the sent line text as well.
        string sentLineText = sent.RootElement.GetProperty("lines")[0].GetProperty("text").GetString()!;
        Assert.Equal("跳蛋を使った([[P0]])", sentLineText);

        // Placeholder masking still protects {SOURCE:恭順}.
        Assert.DoesNotContain("{SOURCE:恭順}", fakeClient.LastUserPrompt, StringComparison.Ordinal);
        Assert.Equal("使用了跳蛋({SOURCE:恭順})", Assert.Single(outcome.Translations).Translation);
    }

    private sealed class RecordingClient(string response) : IAiChatCompletionClient
    {
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<string> CompleteAsync(
            AiProviderProfile profile,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            LastUserPrompt = userPrompt;
            return Task.FromResult(response);
        }
    }
}
