using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace EraTrans.Core;

/// <summary>
/// Provides the embedded universal ERA variable glossary bundled with EraTrans,
/// plus optional user-level global overrides stored under
/// <c>Config/global-variable-glossary.json</c>.
///
/// Lookup precedence:
/// 1. User global glossary (<c>Table + Original</c>, then <c>Original</c>)
/// 2. Built-in universal glossary (<c>Table + Original</c>, then <c>Original</c>)
/// </summary>
public static class BuiltinVariableGlossary
{
    private const string EmbeddedResourceSuffix = "builtin-variable-glossary.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<GlossaryLookup> BuiltinCache = new(LoadEmbeddedLookup);

    public static IReadOnlyList<VariableGlossaryEntry> BuiltinEntries => BuiltinCache.Value.Entries;

    public static bool TryResolveBuiltin(string table, string original, out string translation) =>
        BuiltinCache.Value.TryResolve(table, original, out translation);

    /// <summary>
    /// Resolves a default translation using user global overrides first, then the
    /// built-in universal glossary.
    /// </summary>
    public static bool TryResolveDefault(
        string table,
        string original,
        out string translation,
        string? userGlobalPath = null)
    {
        GlossaryLookup userLookup = LoadUserGlobalLookup(userGlobalPath);
        if (userLookup.TryResolve(table, original, out translation))
        {
            return true;
        }

        return BuiltinCache.Value.TryResolve(table, original, out translation);
    }

    internal static GlossaryLookup LoadCombinedDefaultLookup(string? userGlobalPath = null)
    {
        GlossaryLookup userLookup = LoadUserGlobalLookup(userGlobalPath);
        return new GlossaryLookup(
            BuiltinCache.Value.Entries,
            userLookup.Entries);
    }

    /// <summary>
    /// Loads the user-level global glossary from <c>Config/global-variable-glossary.json</c>
    /// (returns empty if the file does not exist or cannot be parsed).
    /// </summary>
    public static IReadOnlyList<VariableGlossaryEntry> LoadUserGlobalEntries(string? userGlobalPath = null) =>
        LoadUserGlobalLookup(userGlobalPath).Entries;

    /// <summary>
    /// Merges translated entries from a workspace into the user-level global glossary
    /// so future games automatically inherit the user's preferred terminology.
    /// Returns the number of entries added or updated.
    /// </summary>
    public static int MergeIntoUserGlobal(
        IEnumerable<VariableGlossaryEntry> entries,
        string? userGlobalPath = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        string path = string.IsNullOrWhiteSpace(userGlobalPath)
            ? EraTransPaths.GlobalVariableGlossaryFilePath
            : userGlobalPath;

        var merged = new Dictionary<(string Table, string Original), VariableGlossaryEntry>();
        foreach (VariableGlossaryEntry existing in LoadUserGlobalEntries(path))
        {
            merged[(existing.Table, existing.Original)] = existing;
        }

        int changed = 0;
        foreach (VariableGlossaryEntry entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Table) ||
                string.IsNullOrWhiteSpace(entry.Original) ||
                string.IsNullOrWhiteSpace(entry.Translation))
            {
                continue;
            }

            var normalized = new VariableGlossaryEntry(
                entry.Table.Trim().ToUpperInvariant(),
                entry.Original.Trim(),
                entry.Translation.Trim());
            var key = (normalized.Table, normalized.Original);

            if (!merged.TryGetValue(key, out VariableGlossaryEntry? current) ||
                !string.Equals(current.Translation, normalized.Translation, StringComparison.Ordinal))
            {
                merged[key] = normalized;
                changed++;
            }
        }

        if (changed == 0)
        {
            return 0;
        }

        VariableGlossaryEntry[] ordered = merged.Values
            .OrderBy(e => e.Table, StringComparer.Ordinal)
            .ThenBy(e => e.Original, StringComparer.Ordinal)
            .ToArray();

        string json = JsonSerializer.Serialize(
            new VariableGlossaryDocument(VariableGlossaryService.CurrentVersion, ordered),
            JsonOptions);
        AtomicFileWriter.WriteAllText(path, json);
        return changed;
    }

    private static GlossaryLookup LoadEmbeddedLookup()
    {
        Assembly assembly = typeof(BuiltinVariableGlossary).Assembly;
        string? resourceName = assembly
            .GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(EmbeddedResourceSuffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
        {
            return GlossaryLookup.Empty;
        }

        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return GlossaryLookup.Empty;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        string json = reader.ReadToEnd();
        return ParseLookup(json);
    }

    private static GlossaryLookup LoadUserGlobalLookup(string? userGlobalPath)
    {
        string path = string.IsNullOrWhiteSpace(userGlobalPath)
            ? EraTransPaths.GlobalVariableGlossaryFilePath
            : userGlobalPath;
        if (!File.Exists(path))
        {
            return GlossaryLookup.Empty;
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return ParseLookup(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return GlossaryLookup.Empty;
        }
    }

    private static GlossaryLookup ParseLookup(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return GlossaryLookup.Empty;
        }

        VariableGlossaryDocument? doc = JsonSerializer.Deserialize<VariableGlossaryDocument>(json, JsonOptions);
        if (doc?.Entries is null || doc.Entries.Count == 0)
        {
            return GlossaryLookup.Empty;
        }

        VariableGlossaryEntry[] normalized = doc.Entries
            .Where(e =>
                !string.IsNullOrWhiteSpace(e.Table) &&
                !string.IsNullOrWhiteSpace(e.Original) &&
                !string.IsNullOrWhiteSpace(e.Translation))
            .Select(e => new VariableGlossaryEntry(
                e.Table.Trim().ToUpperInvariant(),
                e.Original.Trim(),
                e.Translation.Trim()))
            .ToArray();

        return new GlossaryLookup(normalized);
    }

    internal sealed class GlossaryLookup
    {
        public static readonly GlossaryLookup Empty = new(Array.Empty<VariableGlossaryEntry>());

        private readonly Dictionary<(string Table, string Original), string> _byTableAndOriginal = new();
        private readonly Dictionary<string, string> _byOriginal = new(StringComparer.Ordinal);

        public GlossaryLookup(params IReadOnlyList<VariableGlossaryEntry>[] layers)
        {
            var all = new List<VariableGlossaryEntry>();
            // Later layers override earlier layers (e.g. user global overrides built-in).
            foreach (IReadOnlyList<VariableGlossaryEntry> layer in layers)
            {
                foreach (VariableGlossaryEntry entry in layer)
                {
                    if (string.IsNullOrWhiteSpace(entry.Table) ||
                        string.IsNullOrWhiteSpace(entry.Original) ||
                        string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        continue;
                    }

                    string table = entry.Table.Trim().ToUpperInvariant();
                    string original = entry.Original.Trim();
                    string translation = entry.Translation.Trim();
                    _byTableAndOriginal[(table, original)] = translation;
                    _byOriginal[original] = translation;
                    all.Add(new VariableGlossaryEntry(table, original, translation));
                }
            }

            Entries = all;
        }

        public IReadOnlyList<VariableGlossaryEntry> Entries { get; }

        public bool TryResolve(string table, string original, out string translation)
        {
            translation = string.Empty;
            if (string.IsNullOrWhiteSpace(original))
            {
                return false;
            }

            string normOriginal = original.Trim();
            if (!string.IsNullOrWhiteSpace(table))
            {
                string normTable = table.Trim().ToUpperInvariant();
                if (_byTableAndOriginal.TryGetValue((normTable, normOriginal), out string? exact))
                {
                    translation = exact;
                    return true;
                }
            }

            if (_byOriginal.TryGetValue(normOriginal, out string? fallback))
            {
                translation = fallback;
                return true;
            }

            return false;
        }
    }
}
