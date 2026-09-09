namespace ImageToolkit.Infrastructure.Assistant.Inference;

/// <summary>Pure protocol shared as source with the isolated worker; no native host dependency.</summary>
public static class AssistantAnswerProtocol
{
    public const string PromptMarker = "【苏影枢结构化建议 v1】";
    private const string RulePromptPrefix = PromptMarker + "\n";
    private const string RuleHeaderPrefix = "【回答约束:";
    private const int MaximumRuleHeaderCharacters = 128;
    private const string CompressionRule = """
        compression ::= "\"none\"" | "\"keep\"" | "\"relax\"" | "\"ask\""
        """;
    private const string OutputRule = """
        output ::= "\"none\"" | "\"new_file\"" | "\"overwrite\"" | "\"ask\""
        """;

    // Do not trim or search inside user text/knowledge. Only the host's leading protocol marker opts in.
    public static bool IsStructuredPrompt(string? prompt) =>
        prompt?.StartsWith(PromptMarker, StringComparison.Ordinal) == true;

    /// <summary>Build only from confirmed host rules, never by copying a header from user data.</summary>
    public static string BuildRuleHeader(string size, string output, bool clarity)
    {
        if (!IsValidSize(size))
            throw new ArgumentException("Size must be none, keep, or relax.", nameof(size));
        if (!IsValidOutput(output))
            throw new ArgumentException("Output must be none, new_file, or overwrite.", nameof(output));
        return $"{RuleHeaderPrefix}{size},{output},{(clarity ? "1" : "0")}】\n";
    }

    /// <summary>Read only the bounded header immediately after the exact marker and LF.</summary>
    public static string GetGrammar(string? prompt)
    {
        if (prompt is null || !prompt.StartsWith(RulePromptPrefix, StringComparison.Ordinal))
            return Grammar;

        // Bound the search itself, not just the resulting line. Never scan later user/knowledge text.
        var firstLine = prompt.AsSpan(RulePromptPrefix.Length,
            Math.Min(MaximumRuleHeaderCharacters, prompt.Length - RulePromptPrefix.Length));
        var newline = firstLine.IndexOf('\n');
        if (newline < 0)
            return Grammar;
        var header = firstLine[..newline];
        if (!header.StartsWith(RuleHeaderPrefix, StringComparison.Ordinal) ||
            !header.EndsWith("】", StringComparison.Ordinal))
            return Grammar;
        var fields = header[RuleHeaderPrefix.Length..^1].ToString().Split(',');
        if (fields.Length != 3 || !IsValidSize(fields[0]) || !IsValidOutput(fields[1]) ||
            fields[2] is not ("0" or "1"))
            return Grammar;

        // Only fixed grammar fragments are substituted after the whole header passes validation.
        var grammar = Grammar;
        if (fields[0] == "keep")
            grammar = grammar.Replace(CompressionRule, """
                compression ::= "\"none\"" | "\"keep\"" | "\"ask\""
                """, StringComparison.Ordinal);
        else if (fields[0] == "relax" && fields[2] == "1")
            grammar = grammar.Replace(CompressionRule, """
                compression ::= "\"none\"" | "\"relax\"" | "\"ask\""
                """, StringComparison.Ordinal);

        if (fields[1] == "new_file")
            grammar = grammar.Replace(OutputRule, """
                output ::= "\"none\"" | "\"new_file\""
                """, StringComparison.Ordinal);
        else if (fields[1] != "overwrite")
            grammar = grammar.Replace(OutputRule, """
                output ::= "\"none\"" | "\"new_file\"" | "\"ask\""
                """, StringComparison.Ordinal);
        return grammar;
    }

    private static bool IsValidSize(string? size) => size is "none" or "keep" or "relax";
    private static bool IsValidOutput(string? output) => output is "none" or "new_file" or "overwrite";

    // Compact JSON deliberately has no unbounded whitespace, collections, or free-form analysis.
    // Analysis is a reason code; the host renders its explanation using trusted templates.
    // This constrains syntax, not truth, reference provenance, uniqueness, or preference semantics:
    // the App must still validate the completed answer and handle token-limit truncation.
    public const string Grammar = """
        root ::= "{" "\"analysis\":" analysis "," "\"compression\":" compression "," "\"output\":" output "," "\"format\":" format "," "\"certainty\":" certainty "," "\"references\":" references "}"
        analysis ::= "\"unknown\"" | "\"compression_tradeoff\"" | "\"strict_size_limit\"" | "\"transparency_format\"" | "\"model_runtime\"" | "\"model_missing\"" | "\"edge_quality\"" | "\"resize_detail\"" | "\"metadata_privacy\"" | "\"preference_tradeoff\""
        compression ::= "\"none\"" | "\"keep\"" | "\"relax\"" | "\"ask\""
        output ::= "\"none\"" | "\"new_file\"" | "\"overwrite\"" | "\"ask\""
        format ::= "\"none\"" | "\"png\"" | "\"original\"" | "\"ask\""
        certainty ::= "\"possible\"" | "\"needs_confirmation\""
        references ::= "[" (reference ("," reference){0,5})? "]"
        reference ::= "\"K" [1-6] "\""
        """;
}
