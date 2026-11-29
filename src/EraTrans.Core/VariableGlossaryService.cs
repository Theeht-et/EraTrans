using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using EraTrans.Core.WriteBack;

namespace EraTrans.Core;

public sealed record VariableGlossaryEntry(
    string Table,
    string Original,
    string Translation);

public sealed record VariableGlossaryDocument(
    int Version,
    IReadOnlyList<VariableGlossaryEntry> Entries);

/// <summary>
/// Manages the workspace-level variable/terminology glossary stored under
/// <c>辅助数据/variable-glossary.json</c> (strictly separate from the 5-field main
/// dictionary JSON contract). Only player-visible CSV variable tables with kana
/// characters are extracted; internal flag tables and pure-kanji/ASCII entries
/// are skipped automatically.
/// </summary>
public sealed class VariableGlossaryService
{
    public const string GlossaryFileName = "variable-glossary.json";
    public const int CurrentVersion = 1;

    private static readonly Regex PlaceholderSpanRegex = new(
        @"\[\[\s*[Pp]\d+\s*\]\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> VisibleVariableCsvTables =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["item"] = "ITEM",
            ["train"] = "TRAIN",
            ["talent"] = "TALENT",
            ["abl"] = "ABL",
            ["exp"] = "EXP",
            ["palam"] = "PALAM",
            ["base"] = "BASE",
            ["source"] = "SOURCE",
            ["mark"] = "MARK",
            ["ex"] = "EX",
            ["equip"] = "EQUIP",
            ["stain"] = "STAIN"
        };

    private static readonly HashSet<string> InternalFlagCsvTables =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "flag",
            "cflag",
            "tflag",
            "tequip",
            "cstr"
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    static VariableGlossaryService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string GetGlossaryPath(EraTransOutputLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Path.Combine(layout.AiContextDirectory, GlossaryFileName);
    }

    public static bool ContainsKana(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u309F') ||
                (ch >= '\u30A0' && ch <= '\u30FF'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true for dictionary files corresponding to CSV variable definition
    /// tables (both visible variable tables managed in the glossary center and
    /// internal flag tables) so the main text editor can shield them from accidental
    /// direct editing or bulk translation. Does NOT shield <c>CSV/Str.json</c> or
    /// character CSVs (<c>CSV/Chara*.json</c>).
    /// </summary>
    public static bool IsManagedVariableCsvDictionary(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !segments[0].Equals("CSV", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string stem = Path.GetFileNameWithoutExtension(segments[^1]);
        return VisibleVariableCsvTables.ContainsKey(stem) || InternalFlagCsvTables.Contains(stem);
    }

    public VariableGlossaryDocument Load(EraTransOutputLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string path = GetGlossaryPath(layout);
        if (!File.Exists(path))
        {
            return new VariableGlossaryDocument(CurrentVersion, Array.Empty<VariableGlossaryEntry>());
        }

        string json = File.ReadAllText(path, Encoding.UTF8);
        VariableGlossaryDocument? loaded = JsonSerializer.Deserialize<VariableGlossaryDocument>(json, JsonOptions);
        if (loaded?.Entries is null)
        {
            return new VariableGlossaryDocument(CurrentVersion, Array.Empty<VariableGlossaryEntry>());
        }

        return new VariableGlossaryDocument(
            loaded.Version <= 0 ? CurrentVersion : loaded.Version,
            loaded.Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Table) && !string.IsNullOrWhiteSpace(e.Original))
                .Select(e => new VariableGlossaryEntry(
                    e.Table.Trim().ToUpperInvariant(),
                    e.Original.Trim(),
                    (e.Translation ?? string.Empty).Trim()))
                .ToArray());
    }

    public void Save(EraTransOutputLayout layout, VariableGlossaryDocument document)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(document);

        string path = GetGlossaryPath(layout);
        string json = JsonSerializer.Serialize(document, JsonOptions);
        AtomicFileWriter.WriteAllText(path, json);
    }

    /// <summary>
    /// Scans the read-only original game directory's <c>CSV/</c> folder for
    /// player-visible variable tables, keeps only kana-containing names, merges
    /// with any existing saved translations (and auto-prefills empty entries from
    /// user global overrides and the built-in universal ERA glossary), and persists
    /// <c>variable-glossary.json</c>.
    /// </summary>
    public VariableGlossaryDocument SyncFromGameDirectory(
        EraTransOutputLayout layout,
        Encoding? fallbackEncoding = null,
        string? userGlobalGlossaryPath = null)
    {
        ArgumentNullException.ThrowIfNull(layout);

        VariableGlossaryDocument existing = Load(layout);
        var existingByTableAndOriginal = new Dictionary<(string Table, string Original), string>();
        var existingByOriginal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (VariableGlossaryEntry entry in existing.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Translation))
            {
                continue;
            }

            existingByTableAndOriginal[(entry.Table, entry.Original)] = entry.Translation;
            existingByOriginal.TryAdd(entry.Original, entry.Translation);
        }

        BuiltinVariableGlossary.GlossaryLookup defaultLookup =
            BuiltinVariableGlossary.LoadCombinedDefaultLookup(userGlobalGlossaryPath);

        Encoding encoding = fallbackEncoding ?? Encoding.GetEncoding(932);
        var discovered = new Dictionary<(string Table, string Original), VariableGlossaryEntry>();

        string? csvDirectory = FindCsvDirectory(layout.GameDirectory);
        if (csvDirectory is not null)
        {
            foreach (string csvFile in Directory.EnumerateFiles(csvDirectory, "*", SearchOption.AllDirectories))
            {
                if (!Path.GetExtension(csvFile).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(csvFile);
                if (!VisibleVariableCsvTables.TryGetValue(stem, out string? tableName))
                {
                    continue;
                }

                string content = ReadCsvTextSafe(csvFile, encoding);
                foreach (string rawLine in content.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith(';'))
                    {
                        continue;
                    }

                    int commaIndex = line.IndexOf(',');
                    if (commaIndex <= 0)
                    {
                        continue;
                    }

                    string idPart = line[..commaIndex].Trim();
                    if (!int.TryParse(idPart, out _))
                    {
                        continue;
                    }

                    string rest = line[(commaIndex + 1)..];
                    int nextComma = rest.IndexOf(',');
                    string namePart = (nextComma >= 0 ? rest[..nextComma] : rest).Trim();
                    int commentIdx = namePart.IndexOf(';');
                    if (commentIdx >= 0)
                    {
                        namePart = namePart[..commentIdx].Trim();
                    }

                    if (namePart.Length == 0 || !ContainsKana(namePart))
                    {
                        continue;
                    }

                    var key = (tableName, namePart);
                    if (discovered.ContainsKey(key))
                    {
                        continue;
                    }

                    string translation;
                    if (existingByTableAndOriginal.TryGetValue(key, out string? exact))
                    {
                        translation = exact;
                    }
                    else if (existingByOriginal.TryGetValue(namePart, out string? byOrig))
                    {
                        translation = byOrig;
                    }
                    else if (defaultLookup.TryResolve(tableName, namePart, out string defaultTr))
                    {
                        translation = defaultTr;
                    }
                    else
                    {
                        translation = string.Empty;
                    }

                    discovered[key] = new VariableGlossaryEntry(tableName, namePart, translation);
                }
            }
        }

        // Preserve any previously translated entries even if temporarily absent from a scan.
        foreach (VariableGlossaryEntry entry in existing.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Translation))
            {
                continue;
            }

            var key = (entry.Table, entry.Original);
            discovered.TryAdd(key, entry);
        }

        VariableGlossaryEntry[] ordered = discovered.Values
            .OrderBy(e => e.Table, StringComparer.Ordinal)
            .ThenBy(e => e.Original, StringComparer.Ordinal)
            .ToArray();

        var result = new VariableGlossaryDocument(CurrentVersion, ordered);
        Save(layout, result);
        return result;
    }

    /// <summary>
    /// Fills only currently empty entries in the workspace glossary using user global
    /// overrides and the built-in universal glossary. Existing user translations are
    /// never overwritten.
    /// </summary>
    public (VariableGlossaryDocument Document, int FilledCount) ApplyDefaultGlossary(
        EraTransOutputLayout layout,
        string? userGlobalGlossaryPath = null)
    {
        ArgumentNullException.ThrowIfNull(layout);

        VariableGlossaryDocument current = Load(layout);
        if (current.Entries.Count == 0)
        {
            return (current, 0);
        }

        BuiltinVariableGlossary.GlossaryLookup lookup =
            BuiltinVariableGlossary.LoadCombinedDefaultLookup(userGlobalGlossaryPath);

        int filled = 0;
        var updated = new List<VariableGlossaryEntry>(current.Entries.Count);
        foreach (VariableGlossaryEntry entry in current.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Translation) &&
                lookup.TryResolve(entry.Table, entry.Original, out string defaultTr))
            {
                updated.Add(entry with { Translation = defaultTr });
                filled++;
            }
            else
            {
                updated.Add(entry);
            }
        }

        if (filled == 0)
        {
            return (current, 0);
        }

        var next = new VariableGlossaryDocument(CurrentVersion, updated);
        Save(layout, next);
        return (next, filled);
    }

    /// <summary>
    /// Selects only glossary entries that have a non-empty translation and appear in
    /// at least one line of the current batch, keeping prompt token usage minimal.
    /// </summary>
    public static IReadOnlyDictionary<string, string> MatchForTexts(
        IEnumerable<string> texts,
        IReadOnlyList<VariableGlossaryEntry>? entries,
        int maxTerms = 40)
    {
        if (entries is null || entries.Count == 0 || maxTerms <= 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        string[] nonEmptyTexts = texts
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();
        if (nonEmptyTexts.Length == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var candidates = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Original) && !string.IsNullOrWhiteSpace(e.Translation))
            .GroupBy(e => e.Original, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(e => e.Original.Length)
            .ThenBy(e => e.Original, StringComparer.Ordinal);

        var matched = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (VariableGlossaryEntry entry in candidates)
        {
            if (matched.Count >= maxTerms)
            {
                break;
            }

            foreach (string text in nonEmptyTexts)
            {
                if (text.Contains(entry.Original, StringComparison.Ordinal))
                {
                    matched[entry.Original] = entry.Translation;
                    break;
                }
            }
        }

        return matched;
    }

    /// <summary>
    /// Returns true if a glossary term is a standalone, unambiguous katakana loanword
    /// noun (length >= 3, at least 2 katakana characters, no hiragana) that can be
    /// safely pre-replaced into Chinese in already-masked prose before sending to AI
    /// without corrupting Japanese grammar or composite words.
    /// </summary>
    public static bool IsSafeForPreReplacement(string? original, string? translation)
    {
        if (string.IsNullOrWhiteSpace(original) ||
            string.IsNullOrWhiteSpace(translation) ||
            original.Length < 3 ||
            string.Equals(original, translation, StringComparison.Ordinal))
        {
            return false;
        }

        int katakanaCount = 0;
        foreach (char ch in original)
        {
            if (IsKatakana(ch))
            {
                katakanaCount++;
                continue;
            }

            if (char.IsAsciiLetterOrDigit(ch) ||
                (ch >= '\uFF21' && ch <= '\uFF3A') ||
                (ch >= '\uFF41' && ch <= '\uFF5A') ||
                (ch >= '\uFF10' && ch <= '\uFF19') ||
                ch is '・' or '－' or '-')
            {
                continue;
            }

            // Hiragana, kanji verbs/phrases, or punctuation stay in the glossary prompt
            // rather than being hard-substituted into Japanese syntax.
            return false;
        }

        return katakanaCount >= 2;
    }

    /// <summary>
    /// Replaces high-confidence katakana noun terms with their Chinese glossary
    /// translations inside already-masked text while strictly skipping <c>[[P...]]</c>
    /// placeholders and enforcing katakana word boundaries so shorter terms never
    /// split longer katakana words.
    /// </summary>
    public static string PreReplaceSafeTerms(
        string maskedText,
        IReadOnlyDictionary<string, string>? matchedGlossary)
    {
        if (string.IsNullOrEmpty(maskedText) || matchedGlossary is null || matchedGlossary.Count == 0)
        {
            return maskedText;
        }

        KeyValuePair<string, string>[] safeTerms = matchedGlossary
            .Where(pair => IsSafeForPreReplacement(pair.Key, pair.Value))
            .OrderByDescending(pair => pair.Key.Length)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (safeTerms.Length == 0)
        {
            return maskedText;
        }

        string current = maskedText;
        foreach ((string original, string translation) in safeTerms)
        {
            if (!current.Contains(original, StringComparison.Ordinal))
            {
                continue;
            }

            current = ReplaceRespectingPlaceholdersAndKatakanaBoundaries(current, original, translation);
        }

        return current;
    }

    /// <summary>
    /// Applies <see cref="PreReplaceSafeTerms"/> across all lines of an already-masked
    /// translation window.
    /// </summary>
    public static TranslationWindow ApplySafePreReplacement(
        TranslationWindow maskedWindow,
        IReadOnlyDictionary<string, string>? matchedGlossary)
    {
        ArgumentNullException.ThrowIfNull(maskedWindow);
        if (matchedGlossary is null || matchedGlossary.Count == 0)
        {
            return maskedWindow;
        }

        bool changed = false;
        var updatedLines = new List<WindowLine>(maskedWindow.Lines.Count);
        foreach (WindowLine line in maskedWindow.Lines)
        {
            string replaced = PreReplaceSafeTerms(line.Text, matchedGlossary);
            if (!string.Equals(replaced, line.Text, StringComparison.Ordinal))
            {
                changed = true;
                updatedLines.Add(line with { Text = replaced });
            }
            else
            {
                updatedLines.Add(line);
            }
        }

        return changed ? maskedWindow with { Lines = updatedLines } : maskedWindow;
    }

    private static string ReplaceRespectingPlaceholdersAndKatakanaBoundaries(
        string text,
        string target,
        string replacement)
    {
        List<(int Start, int End)> protectedSpans = [];
        foreach (Match match in PlaceholderSpanRegex.Matches(text))
        {
            protectedSpans.Add((match.Index, match.Index + match.Length));
        }

        var builder = new StringBuilder(text.Length);
        int cursor = 0;
        int searchFrom = 0;

        while (searchFrom < text.Length)
        {
            int found = text.IndexOf(target, searchFrom, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            int foundEnd = found + target.Length;
            bool overlapsProtected = false;
            foreach ((int pStart, int pEnd) in protectedSpans)
            {
                if (found < pEnd && foundEnd > pStart)
                {
                    overlapsProtected = true;
                    break;
                }
            }

            bool leftBlocked = found > 0 && IsKatakana(text[found - 1]);
            bool rightBlocked = foundEnd < text.Length && IsKatakana(text[foundEnd]);

            if (overlapsProtected || leftBlocked || rightBlocked)
            {
                searchFrom = found + 1;
                continue;
            }

            builder.Append(text, cursor, found - cursor);
            builder.Append(replacement);
            cursor = foundEnd;
            searchFrom = foundEnd;
        }

        if (cursor == 0)
        {
            return text;
        }

        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    private static bool IsKatakana(char ch) =>
        (ch >= '\u30A0' && ch <= '\u30FF') || ch == '\u30FC';

    private static string? FindCsvDirectory(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return null;
        }

        string direct = Path.Combine(gameDirectory, "CSV");
        if (Directory.Exists(direct))
        {
            return direct;
        }

        foreach (string subDir in Directory.EnumerateDirectories(gameDirectory))
        {
            if (Path.GetFileName(subDir).Equals("CSV", StringComparison.OrdinalIgnoreCase))
            {
                return subDir;
            }
        }

        return null;
    }

    private static string ReadCsvTextSafe(string path, Encoding fallbackEncoding)
    {
        try
        {
            return GameFileText.Read(path, fallbackEncoding).Text;
        }
        catch
        {
            byte[] raw = File.ReadAllBytes(path);
            try
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(raw);
            }
            catch
            {
                return fallbackEncoding.GetString(raw);
            }
        }
    }
}
