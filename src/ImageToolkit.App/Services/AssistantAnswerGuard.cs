using System.Text.Json;

namespace ImageToolkit.App.Services;

public sealed record AssistantGuardResult(bool Accepted, string Text, string Error)
{
    public string Details { get; init; } = "";
}

public static class AssistantAnswerGuard
{
    private static readonly string[] Fields = ["analysis", "compression", "output", "format", "certainty", "references"];
    // No model-authored prose crosses the display boundary. The model selects a bounded possible
    // reason, not a verified diagnosis; program-owned text cannot invent targets/actions/references.
    private static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
    {
        ["unknown"] = "现有描述不足，暂不能判断原因。请补充具体错误提示或希望保留的效果。",
        ["compression_tradeoff"] = "压缩体积与细节保留之间可能存在取舍；更小的文件并不一定保留同样的清晰度。",
        ["strict_size_limit"] = "目标体积可能过严。严格压缩未达标时不会保留超标输出，这不等于原图已经损坏。",
        ["transparency_format"] = "JPEG 不支持透明通道。透明背景、JPEG 与新文件输出组合时，软件最终使用 PNG；PNG 扩展名本身不能证明画面已有透明区域。",
        ["model_runtime"] = "可能涉及模型文件、运行库或系统环境，尚不能确定具体原因；助手没有读取本机日志或系统信息。",
        ["model_missing"] = "相关模型可能尚未准备好。抠图使用 BiRefNet，离线问答使用 GGUF，两者不能互相替代。",
        ["edge_quality"] = "细小边缘、半透明区域与背景接近的主体可能增加抠图难度；仅凭描述无法确认实际图片效果。",
        ["resize_detail"] = "缩放或裁剪可能影响细节与画面范围，放大也不能保证恢复原本缺失的信息。",
        ["metadata_privacy"] = "元数据可能包含拍摄位置等信息；颜色相关信息与位置信息需要分别考虑。",
        ["preference_tradeoff"] = "清晰度、体积和背景需求可能需要取舍，当前参数只是现状，不等于最适合你的建议。"
    };

    public static AssistantGuardResult Check(string json, AssistantAnswerRules rules, IReadOnlyList<string> references,
        string? question = null)
    {
        AssistantGuardResult Reject(string reason) => new(false, "", reason);
        if (rules.NeedsClarification) return Reject("unresolved_rules");
        if (string.IsNullOrWhiteSpace(json) || json.Length > 8192) return Reject("invalid_json");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Reject("invalid_schema");
            var props = root.EnumerateObject().ToArray();
            if (props.Length != Fields.Length || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
                props.Any(p => !Fields.Contains(p.Name, StringComparer.Ordinal))) return Reject("invalid_schema");
            string? Get(string key) => root.GetProperty(key).ValueKind == JsonValueKind.String ? root.GetProperty(key).GetString() : null;
            var analysis = Get("analysis");
            var compression = Get("compression");
            var output = Get("output");
            var format = Get("format");
            var certainty = Get("certainty");
            if (analysis is null || !Reasons.ContainsKey(analysis) ||
                !new[] { "none", "keep", "relax", "ask" }.Contains(compression) ||
                !new[] { "none", "new_file", "overwrite", "ask" }.Contains(output) ||
                !new[] { "none", "png", "original", "ask" }.Contains(format) ||
                !new[] { "possible", "needs_confirmation" }.Contains(certainty))
                return Reject("invalid_schema");
            var ids = root.GetProperty("references");
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 6) return Reject("invalid_references");
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind != JsonValueKind.String || id.GetString() is not { } value ||
                    !references.Contains(value, StringComparer.Ordinal) || !used.Add(value))
                    return Reject("invalid_references");
            if (rules.Output == "new_file" && output is "overwrite" or "ask" ||
                output == "overwrite" && rules.Output != "overwrite" ||
                rules.Size == "keep" && compression == "relax" ||
                rules.ClarityFirst && rules.Size == "relax" && compression == "keep")
                return Reject("rule_conflict");
            if (question is not null)
                return AssistantAnswerPresentation.Render(question, analysis, compression!, output!, format!,
                    certainty!, rules, used, Reasons[analysis]);
            var lines = new List<string>();
            lines.Add("模型推测（原因尚未证实，说明由程序生成）：\n" + Reasons[analysis]);
            if (rules.NeedsConfirmation) lines.Add("本次已确认的规则：\n" + rules.Summary);
            if (compression == "relax") lines.Add("压缩建议：可人工放宽目标体积上限；具体数值由你确定，先预览，不保证达标。");
            if (compression == "keep") lines.Add("压缩建议：保持体积上限进行预览；若无法兼顾质量与体积，请先明确取舍，不能保证生成输出。");
            if (compression == "ask") lines.Add("请确认：优先清晰度，还是必须保持体积上限？");
            if (output == "new_file") lines.Add("输出建议：生成新文件，保留原图。");
            if (output == "overwrite") lines.Add("输出建议：仅在你人工确认后考虑覆盖；仍须满足原格式与透明度限制，建议先保留备份。");
            if (output == "ask") lines.Add("请确认：生成新文件，还是允许覆盖？");
            if (format == "png") lines.Add("格式建议：需要透明背景时可选 PNG；透明背景 + JPEG + 新文件输出时，软件最终会生成 PNG，无需二次转换。");
            if (format == "original") lines.Add("格式建议：可考虑保持原格式，但仍须检查透明通道兼容性；透明背景的新文件可能按规则转为 PNG。");
            if (format == "ask") lines.Add("请确认最终格式与是否需要透明背景。");
            if (certainty == "needs_confirmation") lines.Add("信息不足，请补充具体现象或错误提示，暂不能确定原因。");
            if (used.Count > 0) lines.Add("模型声明参考：" + string.Join("、", used) + "（编号已核对，不代表推论已证实）");
            if (lines.Count == 0) return Reject("empty_answer");
            return new(true, string.Join("\n\n", lines), "");
        }
        catch (JsonException) { return Reject("invalid_json"); }
    }

    public static string Fallback(AssistantAnswerRules rules) =>
        "本地规则说明（不是AI回答）\n模型建议未通过本地校验，已隐藏，不应照做。\n" +
        (rules.NeedsConfirmation ? rules.Summary + "\n" : "") +
        "请补充当前目标、必须保留的效果或具体错误提示；不能据此确定故障原因或保证处理成功。";

}
