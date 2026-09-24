using ImageToolkit.App.Services;

namespace ImageToolkit.App.Tests;

public sealed class AssistantAnswerPresentationTests
{
    private const string Draft = """{"analysis":"compression_tradeoff","compression":"relax","output":"new_file","format":"png","certainty":"possible","references":[]}""";

    [Fact]
    public void Compression_question_excludes_irrelevant_format_and_repeated_rules()
    {
        var rules = new AssistantAnswerRules(true, "relax", "new_file", false, false);
        var result = AssistantAnswerGuard.Check(Draft, rules, [], "照片压缩后模糊，该怎么处理？");
        Assert.True(result.Accepted);
        Assert.Contains("结论", result.Text);
        Assert.Contains("放宽", result.Text);
        Assert.DoesNotContain("PNG", result.Text);
        Assert.DoesNotContain("本次已确认的规则", result.Text);
        Assert.Contains("不覆盖原图", result.Details);
        Assert.True(result.Text.Length < 260);
    }

    [Fact]
    public void Format_question_ignores_compression_even_when_long_term_preference_allows_it()
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("compression_tradeoff", "transparency_format"),
            new(true, "relax", "new_file", false, false), [], "PNG能保留透明背景吗？");
        Assert.True(result.Accepted);
        Assert.Contains("PNG", result.Text);
        Assert.DoesNotContain("放宽", result.Text);
        Assert.DoesNotContain("压缩", result.Text);
    }

    [Fact]
    public void Single_sentence_has_no_steps_or_references_but_preserves_evidence()
    {
        var result = AssistantAnswerGuard.Check(
            Draft.Replace("compression_tradeoff", "transparency_format").Replace("[]", "[\"K1\"]"),
            AssistantAnswerRules.Empty, ["K1"], "PNG支持透明吗？只用一句话回答");
        Assert.True(result.Accepted);
        Assert.DoesNotContain("\n", result.Text);
        Assert.DoesNotContain("操作步骤", result.Text);
        Assert.DoesNotContain("K1", result.Text);
        Assert.Contains("K1", result.Details);
        Assert.Contains("PNG", result.Text);
        Assert.True(result.Text.Length < 120);
    }

    [Fact]
    public void Filtering_never_hides_a_conflicting_output_permission()
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("new_file", "overwrite"),
            new(false, "none", "new_file", false, false), [], "PNG支持透明吗？");
        Assert.False(result.Accepted);
        Assert.Equal("rule_conflict", result.Error);
    }

    [Theory]
    [InlineData("压缩后的文字不清晰", "model_runtime")]
    [InlineData("PNG支持透明吗", "strict_size_limit")]
    [InlineData("运行库加载失败怎么办", "transparency_format")]
    [InlineData("PNG格式能保留透明背景吗", "model_runtime")]
    public void Unrelated_reason_is_rejected_not_presented_as_a_relevant_diagnosis(string question, string reason)
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("compression_tradeoff", reason),
            AssistantAnswerRules.Empty, [], question);
        Assert.False(result.Accepted);
        Assert.Equal("off_topic", result.Error);
    }

    [Fact]
    public void Unknown_topic_does_not_display_model_selected_compression_advice()
    {
        var result = AssistantAnswerGuard.Check(Draft, AssistantAnswerRules.Empty, [], "你好");
        Assert.True(result.Accepted);
        Assert.Contains("补充", result.Text);
        Assert.DoesNotContain("放宽", result.Text);
        Assert.DoesNotContain("PNG", result.Text);
    }

    [Fact]
    public void Temporary_size_limit_remains_visible_in_relevant_short_answer()
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("\"relax\"", "\"none\""),
            new(true, "keep", "new_file", false, true), [], "本次压缩失败，体积不能增加怎么办？");
        Assert.True(result.Accepted);
        Assert.Contains("不放宽体积上限", result.Text);
        Assert.Contains("本次", result.Details);
    }

    [Fact]
    public void Model_unavailability_advice_does_not_include_png_or_compression()
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("compression_tradeoff", "model_missing"),
            AssistantAnswerRules.Empty, [], "抠图模型没安装怎么办？");
        Assert.True(result.Accepted);
        Assert.Contains("模型", result.Text);
        Assert.DoesNotContain("PNG", result.Text);
        Assert.DoesNotContain("放宽", result.Text);
    }

    [Fact]
    public void Off_topic_retry_keeps_snapshot_and_requests_relevant_reason()
    {
        var snapshot = AssistantPromptBuilder.Prepare("PNG支持透明吗？", null, [],
            rules: AssistantAnswerRules.Empty);
        var repair = AssistantPromptBuilder.Repair(snapshot, "off_topic");
        Assert.StartsWith(snapshot.Text, repair);
        Assert.Contains("analysis必须对应用户本次问题", repair);
        Assert.Contains("无法确定使用unknown", repair);
    }

    [Theory]
    [InlineData("图片放大后细节丢失怎么办？")]
    [InlineData("图片缩小后细节丢失怎么办？")]
    public void Ordinary_resize_words_keep_relevant_model_answer(string question)
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("compression_tradeoff", "resize_detail"),
            AssistantAnswerRules.Empty, [], question);
        Assert.True(result.Accepted);
        Assert.Contains("原尺寸对比预览", result.Text);
    }

    [Fact]
    public void Core_resize_step_survives_three_step_limit_and_clarification()
    {
        var result = AssistantAnswerGuard.Check(
            Draft.Replace("compression_tradeoff", "resize_detail").Replace("possible", "needs_confirmation"),
            AssistantAnswerRules.Empty, [], "缩放后不清晰怎么办？");
        Assert.True(result.Accepted);
        Assert.Contains("原尺寸对比预览", result.Text);
        Assert.DoesNotContain("\n4.", result.Text);
    }

    [Theory]
    [InlineData("PNG支持透明吗？不要只用一句话，请给操作步骤。", false)]
    [InlineData("PNG支持透明吗？别用一句话敷衍。", false)]
    [InlineData("PNG支持透明吗？只回答一句。", true)]
    [InlineData("PNG支持透明吗？只用一句话回答。", true)]
    public void Sentence_request_honors_common_phrasing_and_negation(string question, bool single)
    {
        var result = AssistantAnswerGuard.Check(Draft.Replace("compression_tradeoff", "transparency_format"),
            AssistantAnswerRules.Empty, [], question);
        Assert.True(result.Accepted);
        Assert.Equal(single, !result.Text.Contains('\n'));
        Assert.Equal(single, AssistantAnswerPresentation.IsSingleSentence(question));
    }

    [Fact]
    public void Explicit_background_request_retains_relevant_format_advice_within_three_steps()
    {
        var result = AssistantAnswerGuard.Check(Draft,
            new(true, "relax", "new_file", false, false), [],
            "结合我的偏好，建议商品图的压缩、背景与输出设置");
        Assert.True(result.Accepted);
        Assert.Contains("PNG", result.Text);
        Assert.Contains("不覆盖原图", result.Text);
        Assert.Contains("放宽", result.Text);
        Assert.DoesNotContain("\n4.", result.Text);
    }
}
