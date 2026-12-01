using System.Text;
using EraTrans.Core;
using EraTrans.Core.VisibleText;
using EraTrans.Core.WriteBack;
using Xunit;

namespace EraTrans.Tests;

public sealed class SafeCallArgumentExtractionTests
{
    [Fact]
    public void Analyzer_DetectsDisplayFallenPartsCoreArg0_AndRejectsRuleTextArg1()
    {
        const string erb = """
@DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText = "", targetChara, minRuleValue = -1)
#DIMS displayText
#DIMS ruleText
#DIM targetChara
#DIM minRuleValue
#DIM ruleValue
#DIMS printText
ruleValue = EVALUATE(ruleText, targetChara)
IF minRuleValue >= 0
    printText = %displayText%({ruleValue}/{minRuleValue})
ELSE
    printText = %displayText%
ENDIF
PRINTFORM %printText%　
RETURN

@DISPLAY_FALLEN_PARTS(targetChara, ruleType, ruleName)
#DIM targetChara
#DIMS ruleType
#DIMS ruleName
#DIMS ruleText
ruleText = %ruleType%:%TOSTR(targetChara)%:%ruleName%
CALL DISPLAY_FALLEN_PARTS_CORE(ruleName, ruleText, targetChara, 1)
RETURN
""";

        SafeCallSignatureMap map = CallDisplayParameterAnalyzer.Analyze([erb]);

        Assert.True(map.TryGetSafeParameters("DISPLAY_FALLEN_PARTS_CORE", out SafeCallParameters? coreParams));
        Assert.NotNull(coreParams);
        Assert.True(coreParams.IsSafeArgumentIndex(0));
        Assert.False(coreParams.IsSafeArgumentIndex(1));

        Assert.False(map.TryGetSafeParameters("DISPLAY_FALLEN_PARTS", out _));
    }

    [Fact]
    public void Analyzer_DetectsColorPrintIndexedArrayParams_AndRejectsOptionArg()
    {
        const string erb = """
@COLOR_PRINT(オプション = "", テキスト:0, カラー:0, テキスト:1, カラー:1, テキスト:2, カラー:2)
#DIMS DYNAMIC テキスト, 3
#DIM DYNAMIC カラー, 3
#DIMS DYNAMIC オプション
FOR LOCAL, 0, VARSIZE("テキスト")
    SIF テキスト:LOCAL == ""
        BREAK
    SETCOLOR カラー:LOCAL
    PRINTFORM %テキスト:LOCAL%
NEXT
IF オプション == "L"
    PRINTL
ENDIF
RETURN
""";

        SafeCallSignatureMap map = CallDisplayParameterAnalyzer.Analyze([erb]);

        Assert.True(map.TryGetSafeParameters("COLOR_PRINT", out SafeCallParameters? p));
        Assert.NotNull(p);
        Assert.False(p.IsSafeArgumentIndex(0));
        Assert.True(p.IsSafeArgumentIndex(1));
        Assert.False(p.IsSafeArgumentIndex(2));
        Assert.True(p.IsSafeArgumentIndex(3));
        Assert.True(p.IsSafeArgumentIndex(5));
    }

    [Fact]
    public void Analyzer_DetectsAskYnAndAskMulti_AndRejectsUnsafePatterns()
    {
        const string erb = """
@ASK_YN(ARGS:0 = "はい", ARGS:1 = "いいえ")
PRINTBUTTON @"0[%ARGS:0%]", 0
PRINTL
PRINTBUTTON @"1[%ARGS:1%]", 1
PRINTL
RETURN

@ASK_MULTI(ARGS:0, ARGS:1, ARGS:2)
FOR LOCAL, 0, 3
    SIF ARGS:LOCAL == ""
        CONTINUE
    PRINTBUTTON @"[{LOCAL}] %ARGS:LOCAL%", LOCAL
    PRINTL
NEXT
RETURN

@UNSAFE_BUTTON_VALUE(ARGS:0)
PRINTBUTTON ARGS:0, ARGS:0
RETURN

@UNSAFE_GLOBAL_ARRAY(ARGS:0)
HELP_CONTENT_LINE:0 = %ARGS:0%
PRINTFORML %HELP_CONTENT_LINE:0%
RETURN

@UNSAFE_GETNUM(ARGS:0)
LOCAL = GETNUM(EXP, ARGS:0)
PRINTFORML %ARGS:0%
RETURN

@UNSAFE_EXPR_FUNC(ARGS:0)
#FUNCTIONS
PRINTFORML %ARGS:0%
RETURNF ARGS:0
""";

        SafeCallSignatureMap map = CallDisplayParameterAnalyzer.Analyze([erb]);

        Assert.True(map.TryGetSafeParameters("ASK_YN", out SafeCallParameters? yn));
        Assert.NotNull(yn);
        Assert.True(yn.IsSafeArgumentIndex(0));
        Assert.True(yn.IsSafeArgumentIndex(1));

        Assert.True(map.TryGetSafeParameters("ASK_MULTI", out SafeCallParameters? multi));
        Assert.NotNull(multi);
        Assert.True(multi.IsSafeArgumentIndex(0));
        Assert.True(multi.IsSafeArgumentIndex(1));
        Assert.True(multi.IsSafeArgumentIndex(2));

        Assert.False(map.TryGetSafeParameters("UNSAFE_BUTTON_VALUE", out _));
        Assert.False(map.TryGetSafeParameters("UNSAFE_GLOBAL_ARRAY", out _));
        Assert.False(map.TryGetSafeParameters("UNSAFE_GETNUM", out _));
        Assert.False(map.TryGetSafeParameters("UNSAFE_EXPR_FUNC", out _));
    }

    [Fact]
    public void Extractor_ExtractsConcatAndFormCallArgs_SkipsNestedFunctionCallLiterals_AndWritesBackAccurately()
    {
        const string defErb = """
@DISPLAY_FALLEN_PARTS_CORE(displayText, ruleText = "", targetChara, minRuleValue = -1)
#DIMS displayText
#DIMS ruleText
#DIM targetChara
#DIM minRuleValue
#DIM ruleValue
ruleValue = EVALUATE(ruleText, targetChara)
PRINTFORM %displayText%
RETURN

@COLOR_PRINT(オプション = "", テキスト:0, カラー:0)
#DIMS DYNAMIC テキスト, 1
#DIM DYNAMIC カラー, 1
#DIMS DYNAMIC オプション
FOR LOCAL, 0, VARSIZE("テキスト")
    SIF テキスト:LOCAL == ""
        BREAK
    PRINTFORM %テキスト:LOCAL%
NEXT
SIF オプション == "L"
    PRINTL
RETURN
""";

        const string callerErb =
            "@SHOW_ABL\n" +
            "CALL DISPLAY_FALLEN_PARTS_CORE(\"従順・欲望合計\", \"ABL:index:従順+ABL:index:欲望\", charaIndex, 6)\n" +
            "CALL DISPLAY_FALLEN_PARTS_CORE(\"異常経験\" + TOSTR(GETNUM(EXP, \"V経験\")) + \"以上\", \"EXP:index:V経験\", charaIndex, 10)\n" +
            "CALL COLOR_PRINT(\"L\", @\"%ANAME(対象)%の傾向設定を更新しました\", 0xFF0000)\n" +
            "CALL COLOR_PRINT, \"L\", \"設定完了\", 0xFFFFFF\n";

        SafeCallSignatureMap map = CallDisplayParameterAnalyzer.Analyze([defErb, callerErb]);
        List<VisibleTextEntry> entries = SafeCallArgumentExtractor.ExtractFile(
            "ERB/ABL.ERB",
            callerErb,
            macros: null,
            map);

        Assert.Equal(5, entries.Count);
        Assert.All(entries, e => Assert.Equal("call_arg", e.Kind));

        string[] templates = entries.Select(e => e.Template).ToArray();
        Assert.Equal(
            [
                "従順・欲望合計",
                "異常経験",
                "以上",
                "%ANAME(対象)%の傾向設定を更新しました",
                "設定完了"
            ],
            templates);

        Assert.DoesNotContain(templates, t => t.Contains("V経験", StringComparison.Ordinal));
        Assert.DoesNotContain(templates, t => t.Contains("ABL:index", StringComparison.Ordinal));

        var edits = new List<SpanEdit>
        {
            new("k0", new TextSpan(entries[0].Span.Start, entries[0].Span.End), entries[0].Template, "顺从与欲望合计"),
            new("k1", new TextSpan(entries[1].Span.Start, entries[1].Span.End), entries[1].Template, "异常经验"),
            new("k2", new TextSpan(entries[2].Span.Start, entries[2].Span.End), entries[2].Template, "以上"),
            new("k3", new TextSpan(entries[3].Span.Start, entries[3].Span.End), entries[3].Template, "%ANAME(対象)%的倾向设定已更新"),
            new("k4", new TextSpan(entries[4].Span.Start, entries[4].Span.End), entries[4].Template, "设定完成")
        };

        SpanApplyResult applied = SpanApplier.Apply(callerErb, edits);
        Assert.Equal(5, applied.AppliedCount);
        Assert.Equal(0, applied.SkippedCount);
        Assert.Contains("CALL DISPLAY_FALLEN_PARTS_CORE(\"顺从与欲望合计\", \"ABL:index:従順+ABL:index:欲望\", charaIndex, 6)", applied.Text);
        Assert.Contains("CALL DISPLAY_FALLEN_PARTS_CORE(\"异常经验\" + TOSTR(GETNUM(EXP, \"V経験\")) + \"以上\", \"EXP:index:V経験\", charaIndex, 10)", applied.Text);
        Assert.Contains("CALL COLOR_PRINT(\"L\", @\"%ANAME(対象)%的倾向设定已更新\", 0xFF0000)", applied.Text);
        Assert.Contains("CALL COLOR_PRINT, \"L\", \"设定完成\", 0xFFFFFF", applied.Text);
    }

    [Fact]
    public void Extractor_HonorsExtractSafeCallArgumentsSwitch_AndProtectsQuotesOnWriteBack()
    {
        string root = Path.Combine(Path.GetTempPath(), "EraTrans_SafeCall_" + Guid.NewGuid().ToString("N"));
        try
        {
            string gameDir = Path.Combine(root, "game");
            string dictDir = Path.Combine(root, "dict");
            string outputDir = Path.Combine(root, "out");
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "HELPER.ERB"),
                "@SHOW_MSG(msg)\n#DIMS msg\nPRINTFORML %msg%\nRETURN\n",
                new UTF8Encoding(true));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "MAIN.ERB"),
                "@MAIN\nCALL SHOW_MSG(\"こんにちは\")\n",
                new UTF8Encoding(true));

            var extractor = new VisibleTextExtractor();
            VisibleTextExtractionResult disabled = extractor.Extract(
                gameDir,
                Path.Combine(root, "dict_off"),
                "ERB",
                new EraParserOptions { ExtractSafeCallArguments = false });
            Assert.Equal(0, disabled.EntryCount);

            VisibleTextExtractionResult enabled = extractor.Extract(
                gameDir,
                dictDir,
                "ERB",
                new EraParserOptions { ExtractSafeCallArguments = true });
            Assert.Equal(1, enabled.EntryCount);
            Assert.Equal(1, enabled.Diagnostics.SafeCallFunctionsDetected);
            Assert.Equal(1, enabled.Diagnostics.SafeCallArgEntries);

            string mainDictPath = Path.Combine(dictDir, "ERB", "MAIN.json");
            string dictJson = File.ReadAllText(mainDictPath, Encoding.UTF8);
            string mutatedJson = dictJson
                .Replace("\"translation\": \"\"", "\"translation\": \"你好\\\"坏引号\"", StringComparison.Ordinal)
                .Replace("\"stage\": 0", "\"stage\": 1", StringComparison.Ordinal);
            File.WriteAllText(mainDictPath, mutatedJson, new UTF8Encoding(false));

            var applier = new TranslationApplier();
            TranslationApplyResult applyResult = applier.Apply(
                gameDir,
                dictDir,
                outputDir,
                new EraParserOptions { ExtractionMode = ExtractionMode.Lexer });

            string writtenMain = File.ReadAllText(Path.Combine(outputDir, "ERB", "MAIN.ERB"), Encoding.UTF8);
            Assert.Contains("CALL SHOW_MSG(\"こんにちは\")", writtenMain);
            Assert.Contains(applyResult.Warnings, w => w.Contains("双引号", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}
