using System.Text;
using EraTrans.Core;
using Xunit;

namespace EraTrans.Tests;

public sealed class GameFlowRoadmapAnalyzerTests
{
    [Fact]
    public void Analyze_SeparatesSystemCsvFromCharacterCsv_AndIsolatesStagesAcrossBegin()
    {
        string root = Path.Combine(Path.GetTempPath(), "EraTrans_Roadmap_" + Guid.NewGuid().ToString("N"));
        try
        {
            string gameDir = Path.Combine(root, "game");
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB", "口上"));
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB", "DEBUG"));

            // Stage 1 -> BEGIN SHOP (must NOT leak SHOP/TRAIN into Stage 1 depth)
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "TITLE.ERB"),
                "@SYSTEM_TITLE\nCALL OPENING_SCENE\nCALL DEBUG_MENU\nBEGIN SHOP\nRETURN\n",
                new UTF8Encoding(true));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "OPENING.ERB"),
                "@OPENING_SCENE\nPRINTL ようこそ\nRETURN\n",
                new UTF8Encoding(true));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "DEBUG", "DEBUG.ERB"),
                "@DEBUG_MENU\nPRINTL デバッグ\nRETURN\n",
                new UTF8Encoding(true));

            // Stage 2 -> USERSHOP dispatches sub-feature (should go to Step 3) and BEGIN TRAIN
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "SHOP.ERB"),
                "@SHOW_SHOP\nPRINTL メインメニュー\nRETURN\n@USERSHOP\nCALL CASINO_MINIGAME\nBEGIN TRAIN\nRETURN\n",
                new UTF8Encoding(true));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "CASINO.ERB"),
                "@CASINO_MINIGAME\nPRINTL カジノ\nRETURN\n",
                new UTF8Encoding(true));

            // Stage 3 -> Core gameplay loop + dialogue call (KOJO must stay in Step 4)
            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "USERCOM.ERB"),
                "@SHOW_USERCOM\nCALL KOJO_K1_HELLO\nPRINTL コマンド\nRETURN\n",
                new UTF8Encoding(true));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "口上", "EVENT_K01.ERB"),
                "@KOJO_K1_HELLO\nPRINTL おはよう\nRETURN\n",
                new UTF8Encoding(true));

            var dictFiles = new[]
            {
                MakeDictFile("CSV/Abl.json"),
                MakeDictFile("CSV/Talent.json"),
                MakeDictFile("CSV/Chara/Chara001.json"),
                MakeDictFile("ERB/TITLE.json"),
                MakeDictFile("ERB/OPENING.json"),
                MakeDictFile("ERB/SHOP.json"),
                MakeDictFile("ERB/CASINO.json"),
                MakeDictFile("ERB/USERCOM.json"),
                MakeDictFile("ERB/DEBUG/DEBUG.json"),
                MakeDictFile("ERB/口上/EVENT_K01.json")
            };

            TranslationRoadmapResult result = GameFlowRoadmapAnalyzer.Analyze(dictFiles, gameDir, Encoding.UTF8);

            Assert.True(result.UsedGameSourceAnalysis);
            Assert.Equal(4, result.Stages.Count);

            // Step 1: Core system CSVs only (no Chara001)
            TranslationRoadmapStageGroup step1 = result.Stages[0];
            Assert.Equal(TranslationRoadmapStage.CoreTerms, step1.Stage);
            Assert.Equal(["CSV/Abl.json", "CSV/Talent.json"], step1.Folder.Files.Select(f => f.RelativePath).ToArray());

            // Step 2: Boot & Main Hub (TITLE, SHOP at depth 0; OPENING at depth 1; NO DEBUG, NO CASINO, NO USERCOM)
            TranslationRoadmapStageGroup step2 = result.Stages[1];
            Assert.Equal(TranslationRoadmapStage.BootAndHub, step2.Stage);
            string[] step2Paths = step2.Folder.Files.Select(f => f.RelativePath).ToArray();
            Assert.Contains("ERB/TITLE.json", step2Paths);
            Assert.Contains("ERB/SHOP.json", step2Paths);
            Assert.Contains("ERB/OPENING.json", step2Paths);
            Assert.DoesNotContain("ERB/CASINO.json", step2Paths);
            Assert.DoesNotContain("ERB/USERCOM.json", step2Paths);
            Assert.DoesNotContain("ERB/DEBUG/DEBUG.json", step2Paths);

            // Step 3: Core Gameplay Loop (USERCOM + USERSHOP sub-menu CASINO; NO KOJO)
            TranslationRoadmapStageGroup step3 = result.Stages[2];
            Assert.Equal(TranslationRoadmapStage.CoreGameplay, step3.Stage);
            string[] step3Paths = step3.Folder.Files.Select(f => f.RelativePath).ToArray();
            Assert.Contains("ERB/USERCOM.json", step3Paths);
            Assert.Contains("ERB/CASINO.json", step3Paths);
            Assert.DoesNotContain("ERB/口上/EVENT_K01.json", step3Paths);

            // Step 4: Content & Characters preserves compacted folder tree
            TranslationRoadmapStageGroup step4 = result.Stages[3];
            Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, step4.Stage);
            Assert.NotEmpty(step4.Folder.Folders);
            Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, result.EntriesByFullPath["/dict/CSV/Chara/Chara001.json"].Stage);
            Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, result.EntriesByFullPath["/dict/ERB/DEBUG/DEBUG.json"].Stage);
            Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, result.EntriesByFullPath["/dict/ERB/口上/EVENT_K01.json"].Stage);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void Analyze_WithoutGameDirectory_FallsBackToPathHeuristics()
    {
        var dictFiles = new[]
        {
            MakeDictFile("CSV/Item.json"),
            MakeDictFile("CSV/Chara/Chara002.json"),
            MakeDictFile("ERB/TITLE.json"),
            MakeDictFile("ERB/SHOP.json"),
            MakeDictFile("ERB/USERCOM.json"),
            MakeDictFile("ERB/COMF/COMF001.json")
        };

        TranslationRoadmapResult result = GameFlowRoadmapAnalyzer.Analyze(dictFiles, gameDirectory: null);

        Assert.False(result.UsedGameSourceAnalysis);
        Assert.Equal(TranslationRoadmapStage.CoreTerms, result.EntriesByFullPath["/dict/CSV/Item.json"].Stage);
        Assert.Equal(TranslationRoadmapStage.BootAndHub, result.EntriesByFullPath["/dict/ERB/TITLE.json"].Stage);
        Assert.Equal(TranslationRoadmapStage.BootAndHub, result.EntriesByFullPath["/dict/ERB/SHOP.json"].Stage);
        Assert.Equal(TranslationRoadmapStage.CoreGameplay, result.EntriesByFullPath["/dict/ERB/USERCOM.json"].Stage);
        Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, result.EntriesByFullPath["/dict/CSV/Chara/Chara002.json"].Stage);
        Assert.Equal(TranslationRoadmapStage.ContentAndCharacters, result.EntriesByFullPath["/dict/ERB/COMF/COMF001.json"].Stage);
    }

    private static DictionaryEditorFile MakeDictFile(string relativePath) =>
        new("/dict/" + relativePath, relativePath);
}
