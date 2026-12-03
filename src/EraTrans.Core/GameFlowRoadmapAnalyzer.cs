using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EraTrans.Core.WriteBack;

namespace EraTrans.Core;

/// <summary>
/// Player-oriented translation priority stages for an ERA game.
/// </summary>
public enum TranslationRoadmapStage
{
    /// <summary>Core system CSV glossaries (Abl, Talent, Item, Train, Exp, etc.).</summary>
    CoreTerms = 1,

    /// <summary>Boot, title, opening, save/load, and main hub ERB scripts.</summary>
    BootAndHub = 2,

    /// <summary>Core gameplay loop (status, commands, turn-end, ablup, shop sub-menus).</summary>
    CoreGameplay = 3,

    /// <summary>Remaining content: character CSVs, dialogues (KOJO), commands, events, skills.</summary>
    ContentAndCharacters = 4
}

/// <summary>
/// Roadmap metadata attached to one dictionary file.
/// </summary>
public sealed record TranslationRoadmapEntry(
    DictionaryEditorFile File,
    TranslationRoadmapStage Stage,
    int HopDepth,
    string Reason);

/// <summary>
/// One top-level stage group rendered in the sidebar's "按汉化顺序" tree mode.
/// </summary>
public sealed record TranslationRoadmapStageGroup(
    TranslationRoadmapStage Stage,
    string Title,
    string Description,
    DictionaryFileTreeFolder Folder);

/// <summary>
/// Result of analyzing an ERA game's execution flow and grouping its dictionary files
/// into a four-step translation roadmap.
/// </summary>
public sealed record TranslationRoadmapResult(
    IReadOnlyList<TranslationRoadmapStageGroup> Stages,
    IReadOnlyDictionary<string, TranslationRoadmapEntry> EntriesByFullPath,
    bool UsedGameSourceAnalysis,
    double ElapsedMilliseconds);

/// <summary>
/// Pure-C# static Emuera lifecycle and call-graph analyzer that orders dictionary files by
/// when a player first encounters them in game, grouping them into four actionable stages:
/// <list type="number">
/// <item>核心术语基础 (system CSVs)</item>
/// <item>开机与主界面 (Stage 1/2 entry ERBs)</item>
/// <item>核心玩法循环 (Stage 3 loop &amp; shop sub-menus)</item>
/// <item>海量内容与角色 (character CSVs, dialogues, commands, remaining scripts — compacted by folder)</item>
/// </list>
/// Strictly read-only on <c>gameDirectory</c>; falls back to path heuristics when source ERBs are unavailable.
/// </summary>
public static class GameFlowRoadmapAnalyzer
{
    private static readonly string[] Stage1Hooks =
    [
        "SYSTEM_TITLE", "EVENTFIRST", "EVENTLOAD", "TITLE_LOADGAME", "SYSTEM_LOADEND"
    ];

    private static readonly string[] Stage2CoreHooks =
    [
        "EVENTSHOP", "SHOW_SHOP", "EVENTBUY"
    ];

    private static readonly string[] Stage2HubDispatchHooks =
    [
        "USERSHOP"
    ];

    private static readonly string[] Stage3Hooks =
    [
        "EVENTTRAIN", "SHOW_STATUS", "SHOW_USERCOM", "USERCOM",
        "EVENTCOM", "EVENTCOMEND", "EVENTEND", "EVENTTURNEND",
        "SHOW_JUEL", "SHOW_ABLUP_SELECT", "USERABLUP"
    ];

    private static readonly string[] CoreSystemCsvPriority =
    [
        "GAMEBASE", "ABL", "TALENT", "EXP", "ITEM", "TRAIN",
        "BASE", "PALAM", "MARK", "EQUIP", "TEQUIP", "STAIN",
        "EX", "SOURCE", "JUEL", "DAY", "_REPLACE", "RELATION",
        "STR", "TSTR", "SAVESTR", "CSTR", "FLAG", "TFLAG", "CFLAG"
    ];

    private static readonly Dictionary<string, int> CoreSystemCsvRank = BuildCsvRankMap();

    private static readonly Regex FuncDefRegex = new(
        @"^\s*@([^\s,;(]+)",
        RegexOptions.Compiled);

    private static readonly Regex StaticCallRegex = new(
        @"^\s*(?:TRYC?CALL|TRY?JUMP|CALL|JUMP)\s+([^\s,;(]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BeginRegex = new(
        @"^\s*BEGIN\s+([A-Za-z]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static TranslationRoadmapResult Analyze(
        IReadOnlyList<DictionaryEditorFile> dictionaryFiles,
        string? gameDirectory,
        Encoding? fallbackEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(dictionaryFiles);

        var sw = Stopwatch.StartNew();
        if (dictionaryFiles.Count == 0)
        {
            return new TranslationRoadmapResult(
                Array.Empty<TranslationRoadmapStageGroup>(),
                new Dictionary<string, TranslationRoadmapEntry>(StringComparer.OrdinalIgnoreCase),
                UsedGameSourceAnalysis: false,
                ElapsedMilliseconds: 0);
        }

        Encoding encoding = fallbackEncoding ?? Encoding.UTF8;
        Dictionary<string, (TranslationRoadmapStage Stage, int Depth, string Reason)>? erbClassification = null;
        bool usedGameSource = false;

        if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        {
            string? erbDir = FindSubdirectoryIgnoreCase(gameDirectory, "ERB");
            if (erbDir is not null)
            {
                erbClassification = AnalyzeErbCallGraph(gameDirectory, erbDir, encoding);
                usedGameSource = erbClassification.Count > 0;
            }
        }

        var entriesByFullPath = new Dictionary<string, TranslationRoadmapEntry>(
            dictionaryFiles.Count,
            StringComparer.OrdinalIgnoreCase);

        var stage1List = new List<(DictionaryEditorFile File, int Rank, string Reason)>();
        var stage2List = new List<(DictionaryEditorFile File, int Depth, string Reason)>();
        var stage3List = new List<(DictionaryEditorFile File, int Depth, string Reason)>();
        var stage4List = new List<DictionaryEditorFile>();

        foreach (DictionaryEditorFile file in dictionaryFiles)
        {
            string normalizedRel = file.RelativePath.Replace('\\', '/');
            string upperRel = normalizedRel.ToUpperInvariant();
            string stemUpper = StripJsonExtension(normalizedRel).ToUpperInvariant();

            if (upperRel.StartsWith("CSV/", StringComparison.Ordinal))
            {
                if (!IsCharacterCsvPath(upperRel) && TryGetSystemCsvRank(upperRel, out int rank))
                {
                    string reason = "全局系统词表 (CSV)";
                    stage1List.Add((file, rank, reason));
                    entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                        file, TranslationRoadmapStage.CoreTerms, 0, reason);
                }
                else
                {
                    string reason = IsCharacterCsvPath(upperRel) ? "角色档案数据 (CSV)" : "扩展数据表 (CSV)";
                    stage4List.Add(file);
                    entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                        file, TranslationRoadmapStage.ContentAndCharacters, 99, reason);
                }

                continue;
            }

            if (upperRel.StartsWith("ERB/", StringComparison.Ordinal))
            {
                if (IsNoiseOrContentErbPath(upperRel))
                {
                    string reason = upperRel.Contains("DEBUG", StringComparison.Ordinal) || upperRel.Contains("デバッグ", StringComparison.Ordinal)
                        ? "调试脚本（可按需跳过）"
                        : "角色口上/对话内容（按喜好自选）";
                    stage4List.Add(file);
                    entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                        file, TranslationRoadmapStage.ContentAndCharacters, 99, reason);
                    continue;
                }

                if (erbClassification is not null &&
                    erbClassification.TryGetValue(stemUpper, out var match))
                {
                    if (match.Stage == TranslationRoadmapStage.BootAndHub)
                    {
                        stage2List.Add((file, match.Depth, match.Reason));
                    }
                    else if (match.Stage == TranslationRoadmapStage.CoreGameplay)
                    {
                        stage3List.Add((file, match.Depth, match.Reason));
                    }
                    else
                    {
                        stage4List.Add(file);
                    }

                    entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                        file, match.Stage, match.Depth, match.Reason);
                    continue;
                }

                if (!usedGameSource && TryClassifyByHeuristic(upperRel, out TranslationRoadmapStage heuristicStage, out int heuristicDepth, out string heuristicReason))
                {
                    if (heuristicStage == TranslationRoadmapStage.BootAndHub)
                    {
                        stage2List.Add((file, heuristicDepth, heuristicReason));
                    }
                    else
                    {
                        stage3List.Add((file, heuristicDepth, heuristicReason));
                    }

                    entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                        file, heuristicStage, heuristicDepth, heuristicReason);
                    continue;
                }
            }

            string fallbackReason = upperRel.StartsWith("ERB/", StringComparison.Ordinal)
                ? "分支剧情、指令或扩展模块"
                : "其他资源文件";
            stage4List.Add(file);
            entriesByFullPath[file.FullPath] = new TranslationRoadmapEntry(
                file, TranslationRoadmapStage.ContentAndCharacters, 99, fallbackReason);
        }

        DictionaryEditorFile[] stage1Files = stage1List
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.File)
            .ToArray();

        DictionaryEditorFile[] stage2Files = stage2List
            .OrderBy(item => item.Depth)
            .ThenBy(item => item.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.File)
            .ToArray();

        DictionaryEditorFile[] stage3Files = stage3List
            .OrderBy(item => item.Depth)
            .ThenBy(item => item.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.File)
            .ToArray();

        DictionaryFileTreeFolder stage4Tree = DictionaryFileTreeBuilder.Build(stage4List);

        var stages = new List<TranslationRoadmapStageGroup>(4);
        if (stage1Files.Length > 0)
        {
            stages.Add(new TranslationRoadmapStageGroup(
                TranslationRoadmapStage.CoreTerms,
                "① 核心术语基础",
                "全局系统 CSV 词表，先翻完可统一全游戏能力/素質/道具译名",
                new DictionaryFileTreeFolder(
                    "① 核心术语基础",
                    "① 核心术语基础（系统 CSV 词表）",
                    Array.Empty<DictionaryFileTreeFolder>(),
                    stage1Files)));
        }

        if (stage2Files.Length > 0)
        {
            stages.Add(new TranslationRoadmapStageGroup(
                TranslationRoadmapStage.BootAndHub,
                "② 开机与主界面",
                "标题、开局、读档与主菜单核心入口，翻完立即可见中文界面",
                new DictionaryFileTreeFolder(
                    "② 开机与主界面",
                    "② 开机与主界面（标题 / 开局 / 主菜单）",
                    Array.Empty<DictionaryFileTreeFolder>(),
                    stage2Files)));
        }

        if (stage3Files.Length > 0)
        {
            stages.Add(new TranslationRoadmapStageGroup(
                TranslationRoadmapStage.CoreGameplay,
                "③ 核心玩法循环",
                "状态栏、指令栏、回合结算与主菜单常用功能页面",
                new DictionaryFileTreeFolder(
                    "③ 核心玩法循环",
                    "③ 核心玩法循环（状态 / 指令 / 回合结算）",
                    Array.Empty<DictionaryFileTreeFolder>(),
                    stage3Files)));
        }

        if (stage4List.Count > 0)
        {
            stages.Add(new TranslationRoadmapStageGroup(
                TranslationRoadmapStage.ContentAndCharacters,
                "④ 海量内容与角色",
                "角色档案、角色口上、指令与分支事件（保留原目录折叠，按需挑翻）",
                new DictionaryFileTreeFolder(
                    "④ 海量内容与角色",
                    "④ 海量内容与角色（按原目录折叠）",
                    stage4Tree.Folders,
                    stage4Tree.Files)));
        }

        sw.Stop();
        return new TranslationRoadmapResult(
            stages,
            entriesByFullPath,
            usedGameSource,
            Math.Round(sw.Elapsed.TotalMilliseconds, 1));
    }

    private static Dictionary<string, (TranslationRoadmapStage Stage, int Depth, string Reason)> AnalyzeErbCallGraph(
        string gameRoot,
        string erbDir,
        Encoding fallbackEncoding)
    {
        var funcToStems = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var funcCalls = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        string[] erbFiles;
        try
        {
            erbFiles = Directory.GetFiles(erbDir, "*.erb", SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Dictionary<string, (TranslationRoadmapStage, int, string)>(StringComparer.Ordinal);
        }

        foreach (string filePath in erbFiles)
        {
            string rel = Path.GetRelativePath(gameRoot, filePath).Replace('\\', '/');
            string stemUpper = StripExtension(rel).ToUpperInvariant();

            string text;
            try
            {
                text = GameFileText.Read(filePath, fallbackEncoding).Text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                continue;
            }

            string? currentFunc = null;
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == ';')
                {
                    continue;
                }

                if (trimmed[0] == '@')
                {
                    Match defMatch = FuncDefRegex.Match(line);
                    if (defMatch.Success)
                    {
                        currentFunc = defMatch.Groups[1].Value.ToUpperInvariant();
                        if (!funcToStems.TryGetValue(currentFunc, out List<string>? stems))
                        {
                            stems = new List<string>(1);
                            funcToStems[currentFunc] = stems;
                        }

                        if (!stems.Contains(stemUpper))
                        {
                            stems.Add(stemUpper);
                        }
                    }

                    continue;
                }

                if (currentFunc is null)
                {
                    continue;
                }

                // BEGIN transitions between major Emuera phases; do not cross stage boundaries.
                if (BeginRegex.IsMatch(line))
                {
                    continue;
                }

                Match callMatch = StaticCallRegex.Match(line);
                if (callMatch.Success)
                {
                    string callee = callMatch.Groups[1].Value.ToUpperInvariant();
                    if (!funcCalls.TryGetValue(currentFunc, out HashSet<string>? callees))
                    {
                        callees = new HashSet<string>(StringComparer.Ordinal);
                        funcCalls[currentFunc] = callees;
                    }

                    callees.Add(callee);
                }
            }
        }

        var result = new Dictionary<string, (TranslationRoadmapStage Stage, int Depth, string Reason)>(StringComparer.Ordinal);

        void Record(
            Dictionary<string, (int Depth, string Origin)> bfsResult,
            int maxDepthForStage,
            TranslationRoadmapStage targetStage)
        {
            foreach ((string stem, (int depth, string origin)) in bfsResult)
            {
                if (depth > maxDepthForStage)
                {
                    continue;
                }

                if (result.ContainsKey(stem))
                {
                    continue;
                }

                string reason = depth == 0
                    ? $"核心入口 ({origin})"
                    : $"由 {origin} 调用 ({depth} 跳)";
                result[stem] = (targetStage, depth, reason);
            }
        }

        // Stage-isolated BFS (never leaks across BEGIN boundaries)
        Dictionary<string, (int Depth, string Origin)> s1 = RunIsolatedBfs(Stage1Hooks, maxDepth: 2, funcToStems, funcCalls);
        Dictionary<string, (int Depth, string Origin)> s2Core = RunIsolatedBfs(Stage2CoreHooks, maxDepth: 2, funcToStems, funcCalls);
        Dictionary<string, (int Depth, string Origin)> s2Dispatch = RunIsolatedBfs(Stage2HubDispatchHooks, maxDepth: 2, funcToStems, funcCalls);
        Dictionary<string, (int Depth, string Origin)> s3 = RunIsolatedBfs(Stage3Hooks, maxDepth: 2, funcToStems, funcCalls);

        // Step 2: Boot & Main Hub (Stage 1 depth<=1, Stage 2 core depth<=1, USERSHOP depth==0)
        Record(s1, maxDepthForStage: 1, TranslationRoadmapStage.BootAndHub);
        Record(s2Core, maxDepthForStage: 1, TranslationRoadmapStage.BootAndHub);
        Record(s2Dispatch, maxDepthForStage: 0, TranslationRoadmapStage.BootAndHub);

        // Step 3: Core Gameplay Loop (Stage 3 depth<=1, USERSHOP depth==1 sub-menus, then depth==2)
        Record(s3, maxDepthForStage: 1, TranslationRoadmapStage.CoreGameplay);
        Record(s2Dispatch, maxDepthForStage: 1, TranslationRoadmapStage.CoreGameplay);
        Record(s1, maxDepthForStage: 2, TranslationRoadmapStage.CoreGameplay);
        Record(s2Core, maxDepthForStage: 2, TranslationRoadmapStage.CoreGameplay);
        Record(s3, maxDepthForStage: 2, TranslationRoadmapStage.CoreGameplay);

        return result;
    }

    private static Dictionary<string, (int Depth, string Origin)> RunIsolatedBfs(
        IReadOnlyList<string> seedHooks,
        int maxDepth,
        Dictionary<string, List<string>> funcToStems,
        Dictionary<string, HashSet<string>> funcCalls)
    {
        var dist = new Dictionary<string, int>(StringComparer.Ordinal);
        var origin = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        foreach (string hook in seedHooks)
        {
            if (funcToStems.ContainsKey(hook) && dist.TryAdd(hook, 0))
            {
                origin[hook] = $"@{hook}";
                queue.Enqueue(hook);
            }
        }

        while (queue.Count > 0)
        {
            string u = queue.Dequeue();
            int d = dist[u];
            if (d >= maxDepth)
            {
                continue;
            }

            if (!funcCalls.TryGetValue(u, out HashSet<string>? neighbors))
            {
                continue;
            }

            foreach (string v in neighbors)
            {
                if (funcToStems.ContainsKey(v) && dist.TryAdd(v, d + 1))
                {
                    origin[v] = origin[u];
                    queue.Enqueue(v);
                }
            }
        }

        var stemMap = new Dictionary<string, (int Depth, string Origin)>(StringComparer.Ordinal);
        foreach ((string func, int d) in dist)
        {
            foreach (string stem in funcToStems[func])
            {
                if (!stemMap.TryGetValue(stem, out var existing) || d < existing.Depth)
                {
                    stemMap[stem] = (d, origin[func]);
                }
            }
        }

        return stemMap;
    }

    private static bool TryClassifyByHeuristic(
        string upperRelPath,
        out TranslationRoadmapStage stage,
        out int depth,
        out string reason)
    {
        string fileName = Path.GetFileNameWithoutExtension(upperRelPath);
        if (fileName is "TITLE" or "SYSTEM" or "NEWGAME" or "NEWLOOP" or "OPENING" or "SHOP" or "SAVELOAD" or "OPTION" or "CONFIG")
        {
            stage = TranslationRoadmapStage.BootAndHub;
            depth = fileName is "TITLE" or "SYSTEM" or "NEWGAME" or "SHOP" ? 0 : 1;
            reason = "按常见开机/主界面文件名启发式归类";
            return true;
        }

        if (fileName.StartsWith("USERCOM", StringComparison.Ordinal) ||
            fileName is "SHOW_STATUS" or "PRINT_STATE" or "INFO" or "EVENTTRAIN" or "BEFORETRAIN" or "AFTERTRA" or "EVENTTURNEND" or "TURNEND" or "ABL")
        {
            stage = TranslationRoadmapStage.CoreGameplay;
            depth = 1;
            reason = "按常见核心循环文件名启发式归类";
            return true;
        }

        stage = TranslationRoadmapStage.ContentAndCharacters;
        depth = 99;
        reason = string.Empty;
        return false;
    }

    private static bool TryGetSystemCsvRank(string upperRelPath, out int rank)
    {
        string fileNameNoExt = Path.GetFileNameWithoutExtension(upperRelPath);
        if (CoreSystemCsvRank.TryGetValue(fileNameNoExt, out rank))
        {
            return true;
        }

        // Top-level CSV directly under CSV/ (not in a character subfolder) is usually a system table.
        string afterCsv = upperRelPath.Length > 4 ? upperRelPath[4..] : string.Empty;
        if (!afterCsv.Contains('/'))
        {
            rank = CoreSystemCsvPriority.Length;
            return true;
        }

        rank = int.MaxValue;
        return false;
    }

    private static bool IsCharacterCsvPath(string upperRelPath)
    {
        string[] parts = upperRelPath.Split('/');
        string fileName = parts[^1];
        if (fileName.StartsWith("CHARA", StringComparison.Ordinal))
        {
            return true;
        }

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Contains("CHARA", StringComparison.Ordinal) ||
                parts[i].Contains("キャラ", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNoiseOrContentErbPath(string upperRelPath)
    {
        string[] parts = upperRelPath.Split('/');
        string fileName = parts[^1];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] is "DEBUG" or "デバッグ" or "口上" or "KOJO")
            {
                return true;
            }
        }

        return fileName.StartsWith("DEBUG", StringComparison.Ordinal) ||
               fileName.StartsWith("EVENT_K", StringComparison.Ordinal) ||
               fileName.StartsWith("KOJO_", StringComparison.Ordinal) ||
               fileName.StartsWith("M_KOJO_", StringComparison.Ordinal) ||
               upperRelPath.Contains("口上", StringComparison.Ordinal);
    }

    private static string? FindSubdirectoryIgnoreCase(string root, string targetName)
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                if (string.Equals(Path.GetFileName(dir), targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return dir;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static string StripJsonExtension(string relativePath) =>
        relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? relativePath[..^5]
            : relativePath;

    private static string StripExtension(string relativePath)
    {
        string ext = Path.GetExtension(relativePath);
        return ext.Length == 0 ? relativePath : relativePath[..^ext.Length];
    }

    private static Dictionary<string, int> BuildCsvRankMap()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < CoreSystemCsvPriority.Length; i++)
        {
            map[CoreSystemCsvPriority[i]] = i;
        }

        return map;
    }
}
