using System.Text.RegularExpressions;
using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.App.Services;

/// <summary>Bounded, offline lexical retrieval. No embeddings, training, I/O or generated conversation recall.</summary>
public static partial class AssistantKnowledgeRetriever
{
    private static readonly string[][] Topics =
    [
        ["抠图", "去背景", "移除背景", "去除背景", "分割", "birefnet", "onnx", "backgroundremoval"],
        ["压缩", "体积", "大小限制", "清晰", "模糊", "compression", "targetbytes"],
        ["尺寸", "缩放", "裁剪", "比例", "resize", "aspectratio"],
        ["格式", "透明", "png", "jpeg", "jpg", "webp", "outputformat"],
        ["模型", "下载", "安装", "运行库", "dll", "gguf", "vc++"],
        ["元数据", "隐私", "gps", "exif", "icc", "metadata"],
        ["覆盖", "输出", "保存", "文件名"]
    ];

    public static IReadOnlyList<KnowledgeEntry> Select(
        string question, IEnumerable<KnowledgeEntry> entries, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        question = AssistantPromptBuilder.Limit(question, 2000).ToLowerInvariant();
        var topics = Topics.Where(words => words.Any(question.Contains)).ToArray();
        // Only an explicit personal/general settings request may recall recent unrelated experience.
        var personalReview = new[] { "我的使用", "适合我", "我的习惯", "我的偏好", "该怎么设置", "使用情况", "给一些建议" }
            .Any(question.Contains) && topics.Length == 0;
        var terms = Terms().Matches(question).Select(m => m.Value).Distinct().Take(64).ToArray();
        // Preserve specific Chinese phrases even when the small topic catalog has no entry.
        // Avoid two-character generic question/error words becoming relevance evidence.
        var exactPhrase = question.Trim().TrimEnd('？', '?', '。', '.', '！', '!').Trim();
        var useChinesePhrase = exactPhrase.Length >= 4 &&
                               exactPhrase.Any(c => c is >= '\u3400' and <= '\u9fff');
        var ranked = new List<(KnowledgeEntry Entry, int Score)>();
        foreach (var entry in entries.Take(5000).DistinctBy(e => e.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Kind is not (KnowledgeKind.Preference or KnowledgeKind.Feedback or KnowledgeKind.Habit))
                continue;
            var text = AssistantPromptBuilder.Limit(entry.Text, 4096).ToLowerInvariant();
            var score = topics.Count(words => words.Any(text.Contains)) * 4 +
                        terms.Count(term => text.Contains(term, StringComparison.Ordinal)) * 2 +
                        (useChinesePhrase && text.Contains(exactPhrase, StringComparison.Ordinal) ? 6 : 0);
            if (entry.Kind == KnowledgeKind.Preference || score > 0 || personalReview)
                ranked.Add((entry, score));
        }
        KnowledgeEntry[] OfKind(KnowledgeKind kind) => ranked.Where(x => x.Entry.Kind == kind)
            .OrderByDescending(x => kind == KnowledgeKind.Preference ? 0 : x.Score)
            .ThenByDescending(x => x.Entry.LastSeen).ThenByDescending(x => x.Entry.Count)
            .ThenBy(x => x.Entry.Id, StringComparer.Ordinal).Select(x => x.Entry).ToArray();
        var preferences = OfKind(KnowledgeKind.Preference);
        var feedback = OfKind(KnowledgeKind.Feedback);
        var habits = OfKind(KnowledgeKind.Habit);
        return preferences.Take(3).Concat(feedback.Take(2)).Concat(habits.Take(1))
            .Concat(preferences).Concat(feedback).Concat(habits).DistinctBy(x => x.Id)
            .Take(AssistantPromptBuilder.MaxKnowledgeItems)
            .OrderBy(x => x.Kind == KnowledgeKind.Preference ? 0 : x.Kind == KnowledgeKind.Feedback ? 1 : 2)
            .ToArray();
    }

    // Technical tokens permit error names such as NativeMethods without treating generic Chinese
    // question words ("怎么"/"失败") as relevant evidence by themselves.
    [GeneratedRegex(@"[a-z][a-z0-9_+.]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Terms();
}
