using System.Text.RegularExpressions;

namespace ImageToolkit.App.Services;

/// <summary>
/// Presentation only: the caller must validate the complete draft before filtering irrelevant
/// suggestions. No model prose, current settings, or retrieved text can become a recommendation.
/// </summary>
public static class AssistantAnswerPresentation
{
    [Flags]
    private enum Topic { None = 0, Compression = 1, Format = 2, Cutout = 4, Resize = 8,
        Model = 16, Metadata = 32, Output = 64, Preferences = 128 }

    public static bool IsSingleSentence(string question)
    {
        var text = AssistantPromptBuilder.Limit(question, 2000);
        if (Regex.IsMatch(text, @"(?:不要|不能|不必|别|无需|不只|不止)[^。！？\n]{0,8}一句"))
            return false;
        return new[] { "一句话", "一句回答", "回答一句", "只说一句" }.Any(text.Contains);
    }

    private static Topic Topics(string question)
    {
        var text = AssistantPromptBuilder.Limit(question, 2000).ToLowerInvariant();
        bool Has(params string[] words) => words.Any(text.Contains);
        var topic = Topic.None;
        if (Has("压缩", "体积", "模糊", "清晰", "大小限制")) topic |= Topic.Compression;
        if (Has("格式", "透明", "背景", "png", "jpeg", "jpg", "webp")) topic |= Topic.Format;
        if (Has("抠图", "去背景", "移除背景", "边缘", "发丝", "毛发")) topic |= Topic.Cutout;
        if (Has("尺寸", "缩放", "裁剪", "比例", "像素", "放大", "缩小")) topic |= Topic.Resize;
        if (Has("模型", "运行库", "安装", "下载", "内存", "dll", "onnx", "gguf", "nativemethods")) topic |= Topic.Model;
        if (Has("元数据", "隐私", "exif", "gps", "icc")) topic |= Topic.Metadata;
        if (Has("输出", "覆盖", "保存", "新文件", "原图")) topic |= Topic.Output;
        if (Has("偏好", "习惯", "适合我", "怎么设置", "如何设置", "取舍")) topic |= Topic.Preferences;
        return topic;
    }

    internal static AssistantGuardResult Render(string question, string reason, string compression,
        string output, string format, string certainty, AssistantAnswerRules rules,
        IEnumerable<string> references, string reasonDetails)
    {
        var topics = Topics(question);
        bool Has(Topic value) => (topics & value) != 0;
        var relevant = reason switch
        {
            "compression_tradeoff" or "strict_size_limit" => Has(Topic.Compression | Topic.Preferences),
            "transparency_format" => Has(Topic.Format),
            "model_runtime" or "model_missing" => Has(Topic.Model | Topic.Cutout),
            "edge_quality" => Has(Topic.Cutout),
            "resize_detail" => Has(Topic.Resize),
            "metadata_privacy" => Has(Topic.Metadata),
            "preference_tradeoff" => Has(Topic.Preferences | Topic.Compression | Topic.Output),
            "unknown" => true,
            _ => false
        };
        if (topics != Topic.None && !relevant)
            return new(false, "", "off_topic");

        var conclusion = topics == Topic.None ? "请补充具体图片处理问题或完整错误提示" : reason switch
        {
            "compression_tradeoff" => "压缩体积与清晰度可能需要取舍",
            "strict_size_limit" => "目标体积可能过严，未达标时不会保留超标文件",
            "transparency_format" => "PNG 支持透明通道，JPEG 不支持；透明背景以 JPEG 新文件输出时，软件最终采用 PNG",
            "model_runtime" => "可能涉及运行库、模型或内存，需要本机检查，尚不能确定故障原因",
            "model_missing" => "相关模型可能尚未准备好，抠图模型与助手模型需要分别检查",
            "edge_quality" => "复杂边缘或半透明区域可能影响抠图效果，需要预览确认",
            "resize_detail" => "缩放或裁剪可能损失细节，放大不能保证恢复原有信息",
            "metadata_privacy" => "拍摄位置与色彩信息应分别设置是否保留",
            "preference_tradeoff" => "请按已确认偏好选择效果与体积的取舍，当前参数不等于推荐值",
            _ => "信息不足，请补充具体现象或完整错误提示"
        };

        var steps = new List<string>();
        if (topics != Topic.None && reason != "unknown")
        {
            if (Has(Topic.Compression | Topic.Preferences) && !Has(Topic.Model))
            {
                if (rules.Size == "keep")
                    steps.Add("不放宽体积上限；先预览，未达标时保留原图，不保证生成输出");
                else if (compression == "relax")
                    steps.Add("可放宽目标体积上限（需人工调整），数值由你决定；先预览，不保证达标");
                else if (compression == "keep")
                    steps.Add("保持体积上限预览；若细节不满足要求，先明确质量与体积取舍");
                else if (compression == "ask")
                    steps.Add("先确认优先清晰度，还是必须保持体积上限");
            }
            if (Has(Topic.Format) && !Has(Topic.Model))
            {
                if (format == "png") steps.Add("需要透明时使用 PNG；在棋盘格预览中检查实际透明区域");
                else if (format == "original") steps.Add("保持原格式前先检查它是否支持所需透明效果");
                else if (format == "ask") steps.Add("先确认需要的格式与是否保留透明背景");
            }
            if (Has(Topic.Output | Topic.Compression | Topic.Resize | Topic.Preferences) && !Has(Topic.Model))
            {
                if (output == "new_file") steps.Add("生成新文件，不覆盖原图");
                else if (output == "overwrite") steps.Add("先备份；人工确认且满足原格式限制后才考虑覆盖");
                else if (output == "ask") steps.Add("先确认生成新文件还是允许覆盖");
            }
            if (reason is "model_runtime" or "model_missing")
                steps.Insert(0, "到“AI 与背景”检查抠图模型；助手 GGUF 请在助手设置检查，勿将两者混用");
            if (reason == "edge_quality") steps.Insert(0, "放大预览发丝和边缘，确认效果后再批处理");
            if (reason == "resize_detail") steps.Insert(0, "先保持原尺寸对比预览，再决定是否缩小或裁剪");
            if (reason == "metadata_privacy") steps.Insert(0, "在“元数据”页分别检查 GPS、EXIF 与 ICC 开关");
        }
        if (certainty == "needs_confirmation" && reason != "unknown" && topics != Topic.None)
            conclusion += "；请补充具体现象或错误提示以确认原因";

        // Full rule provenance stays in the existing collapsed evidence panel, not repeated in chat.
        var details = "【回答说明（程序生成，原因尚未证实）】\n" +
            (topics == Topic.None ? "未识别出具体处理主题，未展示模型选择的原因或操作建议。" : reasonDetails);
        if (rules.NeedsConfirmation) details += "\n\n【本次已确认的规则】\n" + rules.Summary;
        var ids = references.ToArray();
        if (ids.Length > 0) details += "\n\n模型声明参考：" + string.Join("、", ids) + "（编号已核对，不代表推论已证实）";
        var text = IsSingleSentence(question)
            ? "模型推测：" + conclusion + (rules.Size == "keep" && Has(Topic.Compression) ? "；本次不放宽体积上限" : "")
            : "结论（模型推测）：\n" + conclusion + "。" +
              (steps.Count == 0 ? "" : "\n\n操作步骤：\n" +
                  string.Join("\n", steps.Distinct().Take(3).Select((step, index) => $"{index + 1}. {step}。")));
        return new(true, text, "") { Details = details };
    }
}
