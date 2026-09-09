using ImageToolkit.App.Services;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Inference;
using System.Text.Json;

namespace ImageToolkit.App.Tests;

public sealed class AssistantAnswerGuardTests
{
    private static KnowledgeEntry Preference(string text) =>
        new(Guid.NewGuid().ToString(), KnowledgeKind.Preference, text, DateTimeOffset.Now, DateTimeOffset.Now, 1);

    [Fact]
    public void Explicit_preference_separates_goal_permission_and_prohibition()
    {
        var rules = AssistantAnswerRules.Resolve("如何压缩？", [
            Preference("优先保留细小文字清晰度，宁可放宽体积限制，也不要覆盖原图。")]);
        Assert.True(rules.ClarityFirst);
        Assert.Equal("relax", rules.Size);
        Assert.Equal("new_file", rules.Output);
        Assert.False(rules.NeedsClarification);
        Assert.True(rules.NeedsConfirmation);
    }

    [Theory]
    [InlineData("不允许放宽体积限制", "keep")]
    [InlineData("允许放宽体积限制", "relax")]
    [InlineData("不能放宽体积限制", "keep")]
    [InlineData("不可以放宽体积限制", "keep")]
    [InlineData("体积上限不要变", "keep")]
    public void Negative_permission_is_not_positive(string text, string size) =>
        Assert.Equal(size, AssistantAnswerRules.Resolve("", [Preference(text)]).Size);

    [Theory]
    [InlineData("不要覆盖原图，但允许覆盖原图")]
    [InlineData("如果体积超标就覆盖原图")]
    [InlineData("不要不覆盖原图")]
    public void Ambiguous_or_conflicting_preference_needs_clarification(string text) =>
        Assert.True(AssistantAnswerRules.Resolve("", [Preference(text)]).NeedsClarification);

    [Fact]
    public void Conflicting_records_are_not_silently_resolved_by_recency()
    {
        Assert.True(AssistantAnswerRules.Resolve("", [
            Preference("不要覆盖原图"), Preference("允许覆盖原图")]).NeedsClarification);
    }

    [Fact]
    public void Explicit_temporary_override_is_scoped_to_this_question()
    {
        var stored = new[] { Preference("允许放宽体积限制，不要覆盖原图") };
        var temporary = AssistantAnswerRules.Resolve("本次不允许放宽体积限制。怎么处理？", stored);
        Assert.Equal("keep", temporary.Size);
        Assert.True(temporary.IsTemporary);
        Assert.Equal("relax", AssistantAnswerRules.Resolve("下张图如何压缩", stored).Size);
        Assert.Equal("new_file", temporary.Output);
    }

    [Fact]
    public void Habits_and_feedback_cannot_become_hard_rules()
    {
        var entry = Preference("不要覆盖原图");
        Assert.False(AssistantAnswerRules.Resolve("", [entry with { Kind = KnowledgeKind.Habit }]).NeedsConfirmation);
        Assert.False(AssistantAnswerRules.Resolve("", [entry with { Kind = KnowledgeKind.Feedback }]).NeedsConfirmation);
    }

    public const string Valid = """{"analysis":"compression_tradeoff","compression":"none","output":"none","format":"none","certainty":"possible","references":[]}""";

    [Fact]
    public void Valid_draft_is_rendered_with_program_owned_advice()
    {
        var rules = AssistantAnswerRules.Resolve("", [Preference("不要覆盖原图，允许放宽体积限制，清晰度优先")]);
        var json = Valid.Replace("\"compression\":\"none\"", "\"compression\":\"relax\"")
            .Replace("\"output\":\"none\"", "\"output\":\"new_file\"");
        var result = AssistantAnswerGuard.Check(json, rules, []);
        Assert.True(result.Accepted);
        Assert.Contains("新文件", result.Text);
        Assert.Contains("放宽", result.Text);
        Assert.Contains("模型推测", result.Text);
        Assert.DoesNotContain("1024", result.Text);
    }

    [Theory]
    [InlineData("keep", "none")]
    [InlineData("none", "overwrite")]
    public void Advice_must_not_contradict_confirmed_rules(string size, string output)
    {
        var rules = AssistantAnswerRules.Resolve("", [Preference("清晰度优先，允许放宽体积限制，不要覆盖原图")]);
        var json = Valid.Replace("\"compression\":\"none\"", $"\"compression\":\"{size}\"")
            .Replace("\"output\":\"none\"", $"\"output\":\"{output}\"");
        Assert.False(AssistantAnswerGuard.Check(json, rules, []).Accepted);
    }

    [Theory]
    [InlineData("建议提高到1024 K")]
    [InlineData("可以确保压缩成功")]
    [InlineData("请覆盖原图")]
    [InlineData("已查看你的图片")]
    [InlineData("修改参数为500K")]
    [InlineData("建议上传到网站检查")]
    [InlineData("将上限改成壹兆，原文件直接替换，处理必成。")]
    [InlineData("据知识库第九十九条，删除原文件即可。")]
    public void Free_analysis_cannot_bypass_action_or_certainty_checks(string analysis) =>
        Assert.False(AssistantAnswerGuard.Check(Valid.Replace("compression_tradeoff", analysis),
            AssistantAnswerRules.Empty, []).Accepted);

    [Fact]
    public void Current_negative_restrictions_are_not_treated_as_permission()
    {
        Assert.Equal("keep", AssistantAnswerRules.Resolve("不可以放宽体积限制", []).Size);
        Assert.Equal("new_file", AssistantAnswerRules.Resolve("不可以覆盖原图", []).Output);
        Assert.True(AssistantAnswerRules.Resolve("不希望变动文件的体积上限", []).NeedsClarification);
        Assert.True(AssistantAnswerRules.Resolve("不要覆盖原图，体积不能变", []).NeedsClarification);
        Assert.True(AssistantAnswerRules.Resolve("体积上限不要变，禁止替换原文件", []).NeedsClarification);
    }

    [Fact]
    public void Unknown_references_and_duplicate_keys_are_rejected()
    {
        Assert.False(AssistantAnswerGuard.Check(Valid.Replace("[]", "[\"K1\"]"), AssistantAnswerRules.Empty, []).Accepted);
        Assert.False(AssistantAnswerGuard.Check(Valid.Replace("\"analysis\":", "\"output\":\"overwrite\",\"analysis\":"),
            AssistantAnswerRules.Empty, []).Accepted);
        Assert.True(AssistantAnswerGuard.Check(Valid.Replace("[]", "[\"K1\"]"), AssistantAnswerRules.Empty, ["K1"]).Accepted);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("普通模型回答")]
    [InlineData("null")]
    [InlineData("[]")]
    public void Malformed_or_incomplete_draft_is_not_shown(string json) =>
        Assert.False(AssistantAnswerGuard.Check(json, AssistantAnswerRules.Empty, []).Accepted);

    [Fact]
    public void Structured_prompt_locks_confirmed_rules_and_preserves_reference_provenance_when_bounded()
    {
        var rules = new AssistantAnswerRules(true, "keep", "new_file", false, true);
        var entries = Enumerable.Range(0, 12).Select(_ => Preference(new string('知', 2000))).ToArray();
        var prompt = AssistantPromptBuilder.Prepare(new string('问', 2000), null, entries, rules: rules);
        Assert.StartsWith(AssistantAnswerProtocol.PromptMarker + "\n" +
            AssistantAnswerProtocol.BuildRuleHeader("keep", "new_file", true), prompt.Text);
        var json = prompt.Text.Split("不可信引用 JSON：\n", 2)[1].Split("\n引用结束。", 2)[0];
        using var document = JsonDocument.Parse(json);
        var sent = document.RootElement.GetProperty("PersonalKnowledge").EnumerateArray()
            .Select(entry => entry.GetProperty("Id").GetString()!).ToArray();
        Assert.Equal(prompt.ReferenceIds, sent);
        Assert.Equal(sent.Length, prompt.PersonalKnowledgeCount);
        Assert.InRange(AssistantPromptBuilder.Repair(prompt, "invalid_references").Length, 1, 8000);
        Assert.StartsWith(prompt.Text, AssistantPromptBuilder.Repair(prompt, "rule_conflict"));
    }
}
