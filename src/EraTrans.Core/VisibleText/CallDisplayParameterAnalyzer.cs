using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace EraTrans.Core.VisibleText;

/// <summary>
/// Safe display-only string parameter positions for one Emuera procedure function.
/// </summary>
public sealed class SafeCallParameters
{
    public SafeCallParameters(IReadOnlySet<int> safeIndices, bool variadicAllArgs = false)
    {
        SafeIndices = safeIndices ?? throw new ArgumentNullException(nameof(safeIndices));
        VariadicAllArgs = variadicAllArgs;
    }

    /// <summary>0-based argument indices proven to flow only to visible display sinks.</summary>
    public IReadOnlySet<int> SafeIndices { get; }

    /// <summary>
    /// True when an unparameterized function accesses <c>ARGS:VAR</c> dynamically and every
    /// <c>ARGS</c> reference in its body is proven display-only.
    /// </summary>
    public bool VariadicAllArgs { get; }

    public bool IsSafeArgumentIndex(int index) =>
        index >= 0 && (VariadicAllArgs || SafeIndices.Contains(index));
}

/// <summary>
/// Cross-file map of procedure functions (case-insensitive) to their safe display-only string
/// parameter positions, produced by <see cref="CallDisplayParameterAnalyzer"/>.
/// </summary>
public sealed class SafeCallSignatureMap
{
    private readonly Dictionary<string, SafeCallParameters> _functions;

    public static SafeCallSignatureMap Empty { get; } =
        new(new Dictionary<string, SafeCallParameters>(StringComparer.OrdinalIgnoreCase));

    public SafeCallSignatureMap(Dictionary<string, SafeCallParameters> functions)
    {
        ArgumentNullException.ThrowIfNull(functions);
        _functions = functions;
    }

    public int SafeFunctionCount => _functions.Count;

    public IReadOnlyDictionary<string, SafeCallParameters> Functions => _functions;

    public bool TryGetSafeParameters(string functionName, [NotNullWhen(true)] out SafeCallParameters? parameters)
    {
        if (string.IsNullOrEmpty(functionName))
        {
            parameters = null;
            return false;
        }

        return _functions.TryGetValue(functionName, out parameters);
    }
}

/// <summary>
/// Conservative static data-flow analyzer that scans all ERB function definitions in a game
/// and identifies string parameters whose values only flow to visible display output
/// (<c>PRINT*</c>, <c>HTML_PRINT</c>, <c>PRINTBUTTON</c> label, or another already-proven
/// safe display wrapper) without ever participating in logic, lookup, evaluation, or global
/// state mutation.
/// </summary>
public static class CallDisplayParameterAnalyzer
{
    private const int MaxLocalPropagationPasses = 3;
    private const int MaxInterproceduralRounds = 4;

    private static readonly Regex FuncDefRegex = new(
        @"^@([A-Za-z0-9_\u3040-\u30FF\u4E00-\u9FFF]+)\s*(?:\(([^)]*)\))?",
        RegexOptions.Compiled);

    private static readonly Regex DimsDeclRegex = new(
        @"^#DIMS\b\s*(?:(?:DYNAMIC|CONST|SAVEDATA|CHARADATA|GLOBAL|REF)\s+)*(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PrintCommandRegex = new(
        @"^(PRINT[A-Z0-9_]*|HTML_PRINT|PRINTSINGLE[A-Z0-9_]*|PRINTBUTTON[A-Z0-9_]*|PRINTPLAIN[A-Z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PrintButtonArgsRegex = new(
        @"^PRINTBUTTON[A-Z]*\s+(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ConditionalRegex = new(
        @"^(IF|ELSEIF|SIF|WHILE)\s+(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NonEmptyStringLiteralRegex = new(
        @"""[^""]+""",
        RegexOptions.Compiled);

    private static readonly Regex AssignmentRegex = new(
        @"^([A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF]+)(?::[A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF]+)?\s*(\'?=|\+=)\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CallLineRegex = new(
        @"^(CALL|TRYCALL|TRYCCALL|JUMP|TRYJUMP)\s+([A-Za-z0-9_\u3040-\u30FF\u4E00-\u9FFF]+)\s*(?:\((.*)\)\s*|,\s*(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DangerousFuncRegex = new(
        @"\b(EVALUATE|GETNUM|FINDCHARA|GETCHARA|EXISTCSV|GET_CITYNUMBER|CSVNAME|CSVCALLNAME|" +
        @"STRCOUNT|STRFIND|STRFINDU|SPLIT|REPLACE|REGEXPMATCH|TOINT|ISNUMERIC|GETCOLOR|COLOR_FROMNAME)\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex VarSizeRegex = new(
        @"\bVARSIZE\s*\(\s*""[^""]*""\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitArgsIndexRegex = new(
        @"\bARGS:(\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BareArgsRegex = new(
        @"\bARGS(?![A-Z0-9_:])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DynamicArgsRegex = new(
        @"\bARGS:(?!\d+\b)[A-Z_]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnyArgsRegex = new(
        @"\bARGS(?::[A-Z0-9_]+)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed class FunctionRecord
    {
        public string NameUpper { get; init; } = string.Empty;
        public List<(string NameUpper, int Index)> Params { get; } = new();
        public HashSet<string> StringLocals { get; } = new(StringComparer.Ordinal) { "LOCALS" };
        public List<string> BodyLines { get; } = new();
        public bool IsExpressionFunction { get; set; }
        public bool IsDuplicate { get; set; }
    }

    public static SafeCallSignatureMap Analyze(IEnumerable<string> erbFileTexts)
    {
        ArgumentNullException.ThrowIfNull(erbFileTexts);

        var functions = new Dictionary<string, FunctionRecord>(StringComparer.Ordinal);
        foreach (string text in erbFileTexts)
        {
            if (!string.IsNullOrEmpty(text))
            {
                CollectFunctions(text, functions);
            }
        }

        if (functions.Count == 0)
        {
            return SafeCallSignatureMap.Empty;
        }

        var safeMap = new Dictionary<string, (HashSet<int> Indices, bool VariadicAll)>(StringComparer.Ordinal);

        for (int round = 0; round < MaxInterproceduralRounds; round++)
        {
            bool changed = false;

            foreach (FunctionRecord func in functions.Values)
            {
                if (func.IsDuplicate || func.IsExpressionFunction || func.BodyLines.Count == 0)
                {
                    continue;
                }

                safeMap.TryGetValue(func.NameUpper, out var current);
                HashSet<int> indices = current.Indices ?? new HashSet<int>();
                bool variadicAll = current.VariadicAll;

                if (func.Params.Count > 0)
                {
                    var baseArrayCache = new Dictionary<string, bool>(StringComparer.Ordinal);
                    foreach ((string paramUpper, int paramIndex) in func.Params)
                    {
                        if (indices.Contains(paramIndex))
                        {
                            continue;
                        }

                        int colonIdx = paramUpper.IndexOf(':');
                        string baseName = colonIdx >= 0 ? paramUpper[..colonIdx] : paramUpper;
                        bool isStringParam = func.StringLocals.Contains(baseName) ||
                                             string.Equals(baseName, "ARGS", StringComparison.Ordinal);
                        if (!isStringParam)
                        {
                            continue;
                        }

                        if (colonIdx >= 0)
                        {
                            var exactPatterns = new List<Regex> { BuildExactIdentifierRegex(paramUpper) };
                            if (string.Equals(paramUpper, "ARGS:0", StringComparison.Ordinal))
                            {
                                exactPatterns.Add(BuildExactIdentifierRegex("ARGS"));
                            }

                            if (IsParameterSafe(func, exactPatterns, safeMap))
                            {
                                indices.Add(paramIndex);
                                changed = true;
                            }
                            else
                            {
                                if (!baseArrayCache.TryGetValue(baseName, out bool baseSafe))
                                {
                                    Regex dynPattern = BuildArrayIdentifierRegex(baseName);
                                    baseSafe = IsParameterSafe(func, new[] { dynPattern }, safeMap);
                                    baseArrayCache[baseName] = baseSafe;
                                }

                                if (baseSafe)
                                {
                                    indices.Add(paramIndex);
                                    changed = true;
                                }
                            }
                        }
                        else
                        {
                            Regex exactPattern = BuildExactIdentifierRegex(paramUpper);
                            if (IsParameterSafe(func, new[] { exactPattern }, safeMap))
                            {
                                indices.Add(paramIndex);
                                changed = true;
                            }
                        }
                    }
                }
                else
                {
                    string bodyUpper = string.Join('\n', func.BodyLines).ToUpperInvariant();
                    bool hasDynamicArgs = DynamicArgsRegex.IsMatch(bodyUpper);

                    if (!hasDynamicArgs)
                    {
                        var explicitIndices = new SortedSet<int>();
                        foreach (Match m in ExplicitArgsIndexRegex.Matches(bodyUpper))
                        {
                            if (int.TryParse(m.Groups[1].Value, out int argIdx))
                            {
                                explicitIndices.Add(argIdx);
                            }
                        }

                        if (BareArgsRegex.IsMatch(bodyUpper))
                        {
                            explicitIndices.Add(0);
                        }

                        foreach (int argIdx in explicitIndices)
                        {
                            if (indices.Contains(argIdx))
                            {
                                continue;
                            }

                            var patterns = new List<Regex> { BuildExactIdentifierRegex($"ARGS:{argIdx}") };
                            if (argIdx == 0)
                            {
                                patterns.Add(BuildExactIdentifierRegex("ARGS"));
                            }

                            if (IsParameterSafe(func, patterns, safeMap))
                            {
                                indices.Add(argIdx);
                                changed = true;
                            }
                        }
                    }
                    else if (!variadicAll && IsParameterSafe(func, new[] { AnyArgsRegex }, safeMap))
                    {
                        variadicAll = true;
                        changed = true;
                    }
                }

                if (indices.Count > 0 || variadicAll)
                {
                    safeMap[func.NameUpper] = (indices, variadicAll);
                }
            }

            if (!changed)
            {
                break;
            }
        }

        if (safeMap.Count == 0)
        {
            return SafeCallSignatureMap.Empty;
        }

        var result = new Dictionary<string, SafeCallParameters>(safeMap.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string name, var entry) in safeMap)
        {
            result[name] = new SafeCallParameters(entry.Indices, entry.VariadicAll);
        }

        return new SafeCallSignatureMap(result);
    }

    private static void CollectFunctions(string text, Dictionary<string, FunctionRecord> functions)
    {
        FunctionRecord? current = null;
        int pos = 0;

        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            int nextPos = lineEnd < 0 ? text.Length : lineEnd + 1;
            int rawEnd = lineEnd < 0 ? text.Length : lineEnd;
            if (rawEnd > pos && text[rawEnd - 1] == '\r')
            {
                rawEnd--;
            }

            string rawLine = text.Substring(pos, rawEnd - pos);
            pos = nextPos;

            string clean = StripLineComment(rawLine).Trim();
            if (clean.Length == 0)
            {
                continue;
            }

            if (clean[0] == '@')
            {
                Match defMatch = FuncDefRegex.Match(clean);
                if (!defMatch.Success)
                {
                    current = null;
                    continue;
                }

                string nameUpper = defMatch.Groups[1].Value.ToUpperInvariant();
                if (functions.TryGetValue(nameUpper, out FunctionRecord? existing))
                {
                    existing.IsDuplicate = true;
                    current = null;
                    continue;
                }

                var record = new FunctionRecord { NameUpper = nameUpper };
                if (defMatch.Groups[2].Success && !string.IsNullOrWhiteSpace(defMatch.Groups[2].Value))
                {
                    List<string> rawParams = SplitTopLevelArgs(defMatch.Groups[2].Value);
                    for (int i = 0; i < rawParams.Count; i++)
                    {
                        string p = rawParams[i];
                        int eq = p.IndexOf('=');
                        if (eq >= 0)
                        {
                            p = p[..eq];
                        }

                        p = p.Trim();
                        if (p.StartsWith("REF ", StringComparison.OrdinalIgnoreCase) ||
                            p.StartsWith("REF\t", StringComparison.OrdinalIgnoreCase))
                        {
                            p = p[3..].Trim();
                        }

                        if (p.Length > 0)
                        {
                            record.Params.Add((p.ToUpperInvariant(), i));
                        }
                    }
                }

                functions[nameUpper] = record;
                current = record;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (clean[0] == '#')
            {
                if (clean.StartsWith("#FUNCTION", StringComparison.OrdinalIgnoreCase))
                {
                    current.IsExpressionFunction = true;
                }
                else
                {
                    Match dimsMatch = DimsDeclRegex.Match(clean);
                    if (dimsMatch.Success)
                    {
                        foreach (string declPart in SplitTopLevelArgs(dimsMatch.Groups[1].Value))
                        {
                            string varName = declPart;
                            int eq = varName.IndexOf('=');
                            if (eq >= 0)
                            {
                                varName = varName[..eq];
                            }

                            varName = varName.Trim();
                            if (varName.Length > 0 && !IsAllDigits(varName))
                            {
                                current.StringLocals.Add(varName.ToUpperInvariant());
                            }
                        }
                    }
                }

                continue;
            }

            current.BodyLines.Add(clean);
        }
    }

    private static bool IsParameterSafe(
        FunctionRecord func,
        IReadOnlyList<Regex> targetPatterns,
        Dictionary<string, (HashSet<int> Indices, bool VariadicAll)> safeMap)
    {
        var trackedLocals = new HashSet<string>(StringComparer.Ordinal);
        var trackedLocalRegexes = new List<Regex>();
        bool seenSink = false;

        bool MentionsTracked(string lineUpper)
        {
            string scrubbed = VarSizeRegex.Replace(lineUpper, "0");
            for (int i = 0; i < targetPatterns.Count; i++)
            {
                if (targetPatterns[i].IsMatch(scrubbed))
                {
                    return true;
                }
            }

            for (int i = 0; i < trackedLocalRegexes.Count; i++)
            {
                if (trackedLocalRegexes[i].IsMatch(scrubbed))
                {
                    return true;
                }
            }

            return false;
        }

        for (int pass = 0; pass < MaxLocalPropagationPasses; pass++)
        {
            int previousCount = trackedLocals.Count;
            seenSink = false;

            foreach (string line in func.BodyLines)
            {
                string lineUpper = line.ToUpperInvariant();
                if (!MentionsTracked(lineUpper))
                {
                    continue;
                }

                if (DangerousFuncRegex.IsMatch(lineUpper))
                {
                    return false;
                }

                if (PrintCommandRegex.IsMatch(lineUpper))
                {
                    if (lineUpper.StartsWith("PRINTBUTTON", StringComparison.Ordinal))
                    {
                        Match pbMatch = PrintButtonArgsRegex.Match(line);
                        if (pbMatch.Success)
                        {
                            List<string> pbArgs = SplitTopLevelArgs(pbMatch.Groups[1].Value);
                            if (pbArgs.Count >= 2 && MentionsTracked(pbArgs[1].ToUpperInvariant()))
                            {
                                return false;
                            }
                        }
                    }

                    seenSink = true;
                    continue;
                }

                Match condMatch = ConditionalRegex.Match(lineUpper);
                if (condMatch.Success)
                {
                    if (NonEmptyStringLiteralRegex.IsMatch(condMatch.Groups[2].Value))
                    {
                        return false;
                    }

                    continue;
                }

                Match assignMatch = AssignmentRegex.Match(lineUpper);
                if (assignMatch.Success)
                {
                    string lhs = assignMatch.Groups[1].Value;
                    if (func.StringLocals.Contains(lhs))
                    {
                        if (trackedLocals.Add(lhs))
                        {
                            trackedLocalRegexes.Add(BuildArrayIdentifierRegex(lhs));
                        }

                        continue;
                    }

                    return false;
                }

                Match callMatch = CallLineRegex.Match(line);
                if (callMatch.Success)
                {
                    string calleeUpper = callMatch.Groups[2].Value.ToUpperInvariant();
                    if (safeMap.TryGetValue(calleeUpper, out var calleeSafe))
                    {
                        string argSlice = callMatch.Groups[3].Success
                            ? callMatch.Groups[3].Value
                            : callMatch.Groups[4].Value;
                        List<string> callArgs = SplitTopLevelArgs(argSlice);
                        bool allSafe = true;
                        for (int ai = 0; ai < callArgs.Count; ai++)
                        {
                            if (MentionsTracked(callArgs[ai].ToUpperInvariant()))
                            {
                                if (calleeSafe.VariadicAll || calleeSafe.Indices.Contains(ai))
                                {
                                    seenSink = true;
                                }
                                else
                                {
                                    allSafe = false;
                                    break;
                                }
                            }
                        }

                        if (allSafe)
                        {
                            continue;
                        }
                    }

                    return false;
                }

                return false;
            }

            if (trackedLocals.Count == previousCount)
            {
                break;
            }
        }

        return seenSink;
    }

    private static Regex BuildExactIdentifierRegex(string identifierUpper) =>
        new(
            @"(?<![A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF])" +
            Regex.Escape(identifierUpper) +
            @"(?![A-Z0-9_:\u3040-\u30FF\u4E00-\u9FFF])",
            RegexOptions.Compiled);

    private static Regex BuildArrayIdentifierRegex(string baseNameUpper) =>
        new(
            @"(?<![A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF])" +
            Regex.Escape(baseNameUpper) +
            @"(?::[A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF]+)?(?![A-Z0-9_\u3040-\u30FF\u4E00-\u9FFF])",
            RegexOptions.Compiled);

    internal static string StripLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (c == ';' && !inQuotes)
            {
                return line[..i];
            }
        }

        return line;
    }

    internal static List<string> SplitTopLevelArgs(string argText)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(argText))
        {
            return args;
        }

        bool inQuotes = false;
        int depth = 0;
        int start = 0;
        for (int i = 0; i < argText.Length; i++)
        {
            char c = argText[i];
            if (c == '"' && (i == 0 || argText[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (c is ')' or ']' or '}')
                {
                    if (depth > 0)
                    {
                        depth--;
                    }
                }
                else if (c == ',' && depth == 0)
                {
                    args.Add(argText[start..i].Trim());
                    start = i + 1;
                }
            }
        }

        args.Add(argText[start..].Trim());
        return args;
    }

    private static bool IsAllDigits(string text)
    {
        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
