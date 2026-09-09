using ImageToolkit.Domain.Assistant;
using System.Text.RegularExpressions;

namespace ImageToolkit.App.Services;

public sealed record AssistantAnswerRules(bool ClarityFirst, string Size, string Output,
    bool NeedsClarification, bool IsTemporary)
{
    public static AssistantAnswerRules Empty { get; } = new(false, "none", "none", false, false);
    public bool NeedsConfirmation => ClarityFirst || Size != "none" || Output != "none";
    public string Summary => string.Join("\n", new[]
    {
        ClarityFirst ? "目标：优先保留清晰度。" : "",
        Size switch { "relax" => "许可：必要时可放宽体积上限，不自行指定新数值。",
            "keep" => "限制：不放宽体积上限；不能达标时保留原图、不保证输出。", _ => "" },
        Output switch { "new_file" => "限制：不覆盖原图，只建议新文件输出。",
            "overwrite" => "许可：可以考虑覆盖，但仍须人工确认并满足软件格式限制。", _ => "" },
        IsTemporary ? "范围：本次问题；不改写长期偏好。" : ""
    }.Where(s => s.Length > 0));

    public static AssistantAnswerRules Resolve(string question, IEnumerable<KnowledgeEntry> knowledge)
    {
        var result = Empty;
        foreach (var entry in knowledge.Take(5000).Where(e => e.Kind == KnowledgeKind.Preference))
        {
            var next = Parse(AssistantPromptBuilder.Limit(entry.Text, 4096), preference: true);
            result = Merge(result, next);
        }
        // A clear temporary request can override a dimension for this call only, never the store.
        var current = Parse(AssistantPromptBuilder.Limit(question, 2000), preference: false);
        var temporary = question.Contains("本次", StringComparison.Ordinal) || question.Contains("这次", StringComparison.Ordinal);
        if (!temporary) return Merge(result, current);
        return new(result.ClarityFirst || current.ClarityFirst,
            current.Size == "none" ? result.Size : current.Size,
            current.Output == "none" ? result.Output : current.Output,
            result.NeedsClarification || current.NeedsClarification, current.NeedsConfirmation);
    }

    private static AssistantAnswerRules Merge(AssistantAnswerRules a, AssistantAnswerRules b) =>
        new(a.ClarityFirst || b.ClarityFirst, a.Size == "none" ? b.Size : a.Size,
            a.Output == "none" ? b.Output : a.Output,
            a.NeedsClarification || b.NeedsClarification ||
            (a.Size != "none" && b.Size != "none" && a.Size != b.Size) ||
            (a.Output != "none" && b.Output != "none" && a.Output != b.Output), false);

    private static AssistantAnswerRules Parse(string text, bool preference)
    {
        bool Has(params string[] values) => values.Any(text.Contains);
        var clarity = Has("清晰度优先", "优先清晰", "优先文字清晰", "优先保留") && Has("清晰", "细节");
        string[] keepWords = ["不允许放宽", "不能放宽", "不可以放宽", "不要放宽", "禁止放宽", "不放宽", "保持体积上限", "上限不要变", "上限不变", "体积上限固定"];
        string[] noOverwriteWords = ["不要覆盖", "不能覆盖", "禁止覆盖", "不允许覆盖", "不可以覆盖", "不覆盖", "仅生成新文件", "只生成新文件"];
        var keep = Has(keepWords);
        var newFile = Has(noOverwriteWords);
        // Remove recognized negative phrases before looking for their positive substrings.
        var positive = text;
        foreach (var word in keepWords.Concat(noOverwriteWords)) positive = positive.Replace(word, "", StringComparison.Ordinal);
        var relax = new[] { "允许放宽", "宁可放宽", "可以放宽", "可放宽", "愿意放宽" }.Any(positive.Contains);
        var overwrite = new[] { "允许覆盖", "可以覆盖", "可覆盖" }.Any(positive.Contains);
        var relevant = Has("覆盖", "体积", "清晰", "上限", "原文件", "替换");
        var ambiguous = relevant && Has("如果", "除非", "仅当", "不允许不", "不要不", "不能不", "不是", "不想", "不希望", "“", "”", "\"");
        // Unrecognized preference wording about a restriction is not promoted to a hard rule.
        ambiguous |= preference && Has("覆盖") && !newFile && !overwrite;
        ambiguous |= preference && Has("放宽") && !keep && !relax;
        // A recognized restriction in one dimension must not hide an unknown negative in another.
        ambiguous |= relevant && new[] { "不", "禁止", "不得", "不能" }.Any(positive.Contains);
        ambiguous |= preference && relevant && Has("是否", "？", "?");
        ambiguous |= (keep && relax) || (newFile && overwrite);
        // Questions about whether a change is possible are not permission.
        if (!preference && (Has("是否", "能否", "可以吗") ||
            Regex.IsMatch(text, @"(?:放宽|覆盖)[^。；;]{0,12}[吗么][？?]?")))
            return Empty with { NeedsClarification = relevant };
        return new(clarity, keep ? "keep" : relax ? "relax" : "none",
            newFile ? "new_file" : overwrite ? "overwrite" : "none", ambiguous, false);
    }
}
