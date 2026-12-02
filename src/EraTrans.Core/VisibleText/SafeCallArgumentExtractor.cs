namespace EraTrans.Core.VisibleText;

/// <summary>
/// Extracts top-level string literals (<c>"..."</c> and <c>@"..."</c>) from <c>CALL</c> /
/// <c>TRYCALL</c> / <c>TRYCCALL</c> / <c>JUMP</c> / <c>TRYJUMP</c> argument positions proven
/// display-only by <see cref="CallDisplayParameterAnalyzer"/>.
/// <para>
/// Runs alongside <see cref="ErbVisibleTextLexer"/> without modifying the prototype-verified
/// core lexer, respects Emuera preprocessor directives (<c>[SKIPSTART]</c>, <c>[IF ...]</c>),
/// and restricts extraction to parenthesis depth 0 so nested lookup calls (e.g.
/// <c>GETNUM(EXP, "V経験")</c>) inside a concatenation expression are never touched.
/// </para>
/// </summary>
public static class SafeCallArgumentExtractor
{
    public static List<VisibleTextEntry> ExtractFile(
        string relativePath,
        string text,
        IReadOnlyCollection<string>? macros,
        SafeCallSignatureMap safeCallSignatures,
        IReadOnlyList<VisibleTextEntry>? existingEntries = null,
        VisibleTextDiagnostics? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(safeCallSignatures);

        var extracted = new List<VisibleTextEntry>();
        if (safeCallSignatures.SafeFunctionCount == 0 || text.Length == 0)
        {
            return extracted;
        }

        string normalizedRelativePath = relativePath.Replace('\\', '/');
        var macroSet = macros is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(macros, StringComparer.OrdinalIgnoreCase);

        var existingSpans = new HashSet<(int Line, int Start, int End)>();
        if (existingEntries is not null)
        {
            foreach (VisibleTextEntry entry in existingEntries)
            {
                existingSpans.Add((entry.Line, entry.Span.Start, entry.Span.End));
            }
        }

        List<(string Line, int Start)> lines = ErbVisibleTextLexer.SplitLines(text);
        var pp = new PreprocessorState(macroSet);

        for (int li = 0; li < lines.Count; li++)
        {
            string line = lines[li].Line;
            int lineStart = lines[li].Start;

            int p = 0;
            while (p < line.Length && char.IsWhiteSpace(line[p]))
            {
                p++;
            }

            if (p >= line.Length)
            {
                continue;
            }

            if (TryConsumePreprocessor(line, p, pp))
            {
                continue;
            }

            if (pp.Disabled)
            {
                continue;
            }

            char first = line[p];
            if (first is ';' or '$' or '#' or '@')
            {
                continue;
            }

            int tokenEnd = p;
            while (tokenEnd < line.Length && (char.IsLetter(line[tokenEnd]) || line[tokenEnd] == '_'))
            {
                tokenEnd++;
            }

            if (tokenEnd == p)
            {
                continue;
            }

            string keyword = line.Substring(p, tokenEnd - p).ToUpperInvariant();
            if (keyword is not ("CALL" or "TRYCALL" or "TRYCCALL" or "JUMP" or "TRYJUMP"))
            {
                continue;
            }

            ExtractCallLine(
                line,
                keyword,
                tokenEnd,
                li + 1,
                lineStart,
                normalizedRelativePath,
                safeCallSignatures,
                existingSpans,
                extracted,
                diagnostics);
        }

        return extracted;
    }

    private static void ExtractCallLine(
        string line,
        string keyword,
        int tokenEnd,
        int lineNumber,
        int lineStart,
        string relativePath,
        SafeCallSignatureMap safeCallSignatures,
        HashSet<(int Line, int Start, int End)> seenSpans,
        List<VisibleTextEntry> result,
        VisibleTextDiagnostics? diagnostics)
    {
        int codeEnd = FindLineCommentStart(line);
        int i = tokenEnd;
        while (i < codeEnd && char.IsWhiteSpace(line[i]))
        {
            i++;
        }

        if (i >= codeEnd)
        {
            return;
        }

        int nameStart = i;
        while (i < codeEnd && !char.IsWhiteSpace(line[i]) && line[i] != '(' && line[i] != ',')
        {
            i++;
        }

        if (i == nameStart)
        {
            return;
        }

        string callee = line.Substring(nameStart, i - nameStart);
        if (!safeCallSignatures.TryGetSafeParameters(callee, out SafeCallParameters? safeParams))
        {
            return;
        }

        while (i < codeEnd && char.IsWhiteSpace(line[i]))
        {
            i++;
        }

        if (i >= codeEnd)
        {
            return;
        }

        int argsStart;
        int argsEnd;
        if (line[i] == '(')
        {
            argsStart = i + 1;
            int closeParen = FindMatchingCloseParen(line, i, codeEnd);
            if (closeParen < 0)
            {
                return;
            }

            argsEnd = closeParen;
        }
        else if (line[i] == ',')
        {
            argsStart = i + 1;
            argsEnd = codeEnd;
        }
        else
        {
            return;
        }

        if (argsStart >= argsEnd)
        {
            return;
        }

        string command = $"{keyword} {callee}";
        int argIndex = 0;
        int argStart = argsStart;
        bool inQuotes = false;
        int depth = 0;

        for (int pos = argsStart; pos <= argsEnd; pos++)
        {
            bool atEnd = pos == argsEnd;
            if (!atEnd)
            {
                char c = line[pos];
                if (c == '"' && (pos == argsStart || line[pos - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (inQuotes)
                {
                    continue;
                }

                if (c is '(' or '[' or '{')
                {
                    depth++;
                    continue;
                }

                if (c is ')' or ']' or '}')
                {
                    if (depth > 0)
                    {
                        depth--;
                    }

                    continue;
                }

                if (c != ',' || depth != 0)
                {
                    continue;
                }
            }

            if (safeParams.IsSafeArgumentIndex(argIndex))
            {
                ExtractTopLevelLiterals(
                    line,
                    argStart,
                    pos,
                    lineNumber,
                    lineStart,
                    command,
                    relativePath,
                    seenSpans,
                    result,
                    diagnostics);
            }

            argIndex++;
            argStart = pos + 1;
        }
    }

    private static void ExtractTopLevelLiterals(
        string line,
        int start,
        int end,
        int lineNumber,
        int lineStart,
        string command,
        string relativePath,
        HashSet<(int Line, int Start, int End)> seenSpans,
        List<VisibleTextEntry> result,
        VisibleTextDiagnostics? diagnostics)
    {
        int depth = 0;
        int i = start;
        var candidates = new List<(bool IsForm, int ContentStart, int ContentEnd)>();

        while (i < end)
        {
            char c = line[i];
            if (c is '(' or '[' or '{')
            {
                depth++;
                i++;
                continue;
            }

            if (c is ')' or ']' or '}')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            bool isForm = false;
            int quotePos = -1;
            if (c == '@' && i + 1 < end && line[i + 1] == '"')
            {
                isForm = true;
                quotePos = i + 1;
            }
            else if (c == '"')
            {
                quotePos = i;
            }

            if (quotePos < 0)
            {
                i++;
                continue;
            }

            int closeQuote = FindClosingQuote(line, quotePos, end);
            if (closeQuote < 0)
            {
                return;
            }

            if (depth == 0 && closeQuote > quotePos + 1)
            {
                candidates.Add((isForm, quotePos + 1, closeQuote));
            }

            i = closeQuote + 1;
        }

        foreach ((bool isForm, int contentStart, int contentEnd) in candidates)
        {
            int trimmedStart = contentStart;
            int trimmedEnd = contentEnd;
            while (trimmedStart < trimmedEnd && char.IsWhiteSpace(line[trimmedStart]))
            {
                trimmedStart++;
            }

            while (trimmedEnd > trimmedStart && char.IsWhiteSpace(line[trimmedEnd - 1]))
            {
                trimmedEnd--;
            }

            if (trimmedStart >= trimmedEnd)
            {
                continue;
            }

            string template = line.Substring(trimmedStart, trimmedEnd - trimmedStart);
            List<VisibleTextSpan> parts;

            if (isForm)
            {
                parts = SplitFormLiteralParts(line, trimmedStart, trimmedEnd, lineStart);
                bool hasWorthwhilePart = false;
                foreach (VisibleTextSpan part in parts)
                {
                    int localStart = part.Start - lineStart;
                    if (IsWorth(line.Substring(localStart, part.Length)))
                    {
                        hasWorthwhilePart = true;
                        break;
                    }
                }

                if (!hasWorthwhilePart)
                {
                    continue;
                }
            }
            else
            {
                if (!IsWorth(template))
                {
                    continue;
                }

                parts = new List<VisibleTextSpan> { new(lineStart + trimmedStart, lineStart + trimmedEnd) };
            }

            var absSpan = new VisibleTextSpan(lineStart + trimmedStart, lineStart + trimmedEnd);
            if (!seenSpans.Add((lineNumber, absSpan.Start, absSpan.End)))
            {
                continue;
            }

            result.Add(new VisibleTextEntry(
                relativePath,
                lineNumber,
                command,
                "call_arg",
                template,
                parts,
                absSpan));

            if (diagnostics is not null)
            {
                diagnostics.SafeCallArgEntries++;
            }
        }
    }

    private static List<VisibleTextSpan> SplitFormLiteralParts(string line, int start, int end, int lineStart)
    {
        var parts = new List<VisibleTextSpan>();
        int segStart = start;
        int i = start;

        while (i < end)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < end)
            {
                if (line[i + 1] == '@')
                {
                    if (i > segStart)
                    {
                        parts.Add(new VisibleTextSpan(lineStart + segStart, lineStart + i));
                    }

                    int close = line.IndexOf(@"\@", i + 2, end - (i + 2), StringComparison.Ordinal);
                    i = close >= 0 ? close + 2 : end;
                    segStart = i;
                    continue;
                }

                i += 2;
                continue;
            }

            if (c == '%')
            {
                int close = line.IndexOf('%', i + 1, end - (i + 1));
                if (close > i)
                {
                    if (i > segStart)
                    {
                        parts.Add(new VisibleTextSpan(lineStart + segStart, lineStart + i));
                    }

                    i = close + 1;
                    segStart = i;
                    continue;
                }
            }
            else if (c == '{')
            {
                int close = line.IndexOf('}', i + 1, end - (i + 1));
                if (close > i)
                {
                    if (i > segStart)
                    {
                        parts.Add(new VisibleTextSpan(lineStart + segStart, lineStart + i));
                    }

                    i = close + 1;
                    segStart = i;
                    continue;
                }
            }

            i++;
        }

        if (end > segStart)
        {
            parts.Add(new VisibleTextSpan(lineStart + segStart, lineStart + end));
        }

        return parts;
    }

    private static int FindClosingQuote(string line, int openQuote, int end)
    {
        for (int i = openQuote + 1; i < end; i++)
        {
            if (line[i] == '\\' && i + 1 < end)
            {
                i++;
                continue;
            }

            if (line[i] == '"')
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindLineCommentStart(string line)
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
                return i;
            }
        }

        return line.Length;
    }

    private static int FindMatchingCloseParen(string line, int openParenIndex, int end)
    {
        bool inQuotes = false;
        int depth = 0;
        for (int i = openParenIndex; i < end; i++)
        {
            char c = line[i];
            if (c == '"' && (i == openParenIndex || line[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }
        }

        return -1;
    }

    private static bool IsWorth(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int latin = 0;
        foreach (char c in text)
        {
            if ((c >= '\u3040' && c <= '\u30FF') ||
                (c >= '\uFF61' && c <= '\uFF9F') ||
                (c >= '\u4E00' && c <= '\u9FFF') ||
                (c >= '\u3400' && c <= '\u4DBF') ||
                c == '\u3005')
            {
                return true;
            }

            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                latin++;
            }
        }

        return latin >= 2;
    }

    private static bool TryConsumePreprocessor(string line, int p, PreprocessorState pp)
    {
        if (line[p] != '[')
        {
            return false;
        }

        int tokenEnd = p + 1;
        while (tokenEnd < line.Length && (char.IsLetterOrDigit(line[tokenEnd]) || line[tokenEnd] == '_'))
        {
            tokenEnd++;
        }

        if (tokenEnd == p + 1)
        {
            return false;
        }

        string token = line.Substring(p + 1, tokenEnd - p - 1).ToUpperInvariant();
        if (token is not ("SKIPSTART" or "SKIPEND" or "IF_DEBUG" or "IF_NDEBUG" or "IF" or "ELSEIF" or "ELSE" or "ENDIF"))
        {
            return false;
        }

        int argStart = tokenEnd;
        while (argStart < line.Length && char.IsWhiteSpace(line[argStart]))
        {
            argStart++;
        }

        int argEnd = argStart;
        while (argEnd < line.Length && line[argEnd] != ' ' && line[argEnd] != '\t' && line[argEnd] != ']')
        {
            argEnd++;
        }

        string arg = argEnd > argStart ? line.Substring(argStart, argEnd - argStart) : string.Empty;
        pp.Apply(token, arg);
        return true;
    }

    private sealed class PreprocessorState
    {
        private readonly HashSet<string> _macros;
        private bool _skip;
        private bool _done;
        private readonly Stack<bool> _disabledStack = new();
        private readonly Stack<bool> _doneStack = new();
        private readonly Stack<string> _matchStack = new();

        public PreprocessorState(HashSet<string> macros) => _macros = macros;

        public bool Disabled { get; private set; }

        public void Apply(string token, string arg)
        {
            switch (token)
            {
                case "SKIPSTART":
                    if (_skip) break;
                    _matchStack.Push("SKIPEND");
                    _disabledStack.Push(Disabled);
                    _doneStack.Push(_done);
                    _skip = true;
                    Disabled = true;
                    _done = false;
                    break;
                case "IF_DEBUG":
                    _matchStack.Push("ELSEIF");
                    _disabledStack.Push(Disabled);
                    _doneStack.Push(_done);
                    Disabled = true;
                    _done = false;
                    break;
                case "IF_NDEBUG":
                    _matchStack.Push("ELSEIF");
                    _disabledStack.Push(Disabled);
                    _doneStack.Push(_done);
                    Disabled = false;
                    _done = true;
                    break;
                case "IF":
                    _matchStack.Push("ELSEIF");
                    _disabledStack.Push(Disabled);
                    _doneStack.Push(_done);
                    Disabled = arg.Length == 0 || !_macros.Contains(arg);
                    _done = !Disabled;
                    break;
                case "ELSEIF":
                    if (_matchStack.Count == 0 || _matchStack.Pop() != "ELSEIF") break;
                    _matchStack.Push("ELSEIF");
                    Disabled = _done || arg.Length == 0 || !_macros.Contains(arg);
                    _done |= !Disabled;
                    break;
                case "ELSE":
                    if (_matchStack.Count == 0 || _matchStack.Pop() != "ELSEIF") break;
                    _matchStack.Push("ENDIF");
                    Disabled = _done;
                    _done = true;
                    break;
                case "SKIPEND":
                    if (_matchStack.Count == 0 || _matchStack.Pop() != "SKIPEND") break;
                    _skip = false;
                    Disabled = _disabledStack.Pop();
                    _done = _doneStack.Pop();
                    break;
                case "ENDIF":
                    if (_matchStack.Count == 0) break;
                    string expected = _matchStack.Pop();
                    if (expected != "ENDIF" && expected != "ELSEIF") break;
                    Disabled = _disabledStack.Pop();
                    _done = _doneStack.Pop();
                    break;
            }

            if (_skip)
            {
                Disabled = true;
            }
        }
    }
}
