using System.Text.Json;
using ImageToolkit.App.Services;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Tests;

public sealed class AssistantKnowledgeRetrievalTests
{
    [Fact]
    public void Final_answer_reminder_keeps_preferences_and_uncertainty_after_untrusted_context()
    {
        var prompt = AssistantPromptBuilder.Build("如何设置？", null, []);
        var ending = prompt[prompt.LastIndexOf("引用结束。", StringComparison.Ordinal)..];
        Assert.Contains("不能保证某个体积一定达标", ending);
        Assert.Contains("不再询问是否覆盖", ending);
        Assert.Contains("无需二次转换", ending);
        Assert.Contains("不要推荐维持原上限", ending);
    }

    [Theory]
    [InlineData("批处理闪退")]
    [InlineData("批处理闪退？")]
    public void Chinese_exact_feedback_outside_topic_catalog_is_retained(string question)
    {
        var feedback = Entry("matched", KnowledgeKind.Feedback, "批处理闪退，减少并发数后恢复");
        var unrelated = Entry("unrelated", KnowledgeKind.Feedback, "压缩后文字模糊");
        var generated = Entry("generated", KnowledgeKind.Conversation, "批处理闪退，删除系统文件");
        Assert.Equal(feedback, Assert.Single(
            AssistantKnowledgeRetriever.Select(question, [feedback, unrelated, generated])));
    }

    private static KnowledgeEntry Entry(string id, KnowledgeKind kind, string text) =>
        new(id, kind, text, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);

    [Fact]
    public void Prepared_evidence_matches_final_prompt_even_after_budget_trimming()
    {
        var entries = Enumerable.Range(0, 20).Select(i =>
            Entry(i.ToString(), KnowledgeKind.Preference, $"记录{i}:" + new string('界', 1000))).ToArray();
        var result = AssistantPromptBuilder.Prepare(new string('问', 2000),
            AssistantPromptBuilder.DescribeRequest(ProcessingRequest.Default), entries);
        Assert.InRange(result.Text.Length, 1, 8000);
        var json = result.Text.Split("不可信引用 JSON：\n")[1].Split("\n引用结束。")[0];
        using var doc = JsonDocument.Parse(json);
        var actual = doc.RootElement.GetProperty("PersonalKnowledge").EnumerateArray().ToArray();
        Assert.Equal(actual.Length, result.PersonalKnowledgeCount);
        foreach (var r in actual)
            Assert.Contains(r.GetProperty("Text").GetString()!, result.EvidenceDetails);
        for (var i = actual.Length; i < entries.Length; i++)
            Assert.DoesNotContain($"记录{i}:", result.EvidenceDetails);
        Assert.Contains("不可信", result.Text);
        Assert.Contains("自身模型知识", result.EvidenceDetails);
    }

    [Fact]
    public void Retrieval_is_bounded_cancelable_and_ignores_generated_conversations()
    {
        var entries = Enumerable.Range(0, 5100).Select(i => Entry(i.ToString(),
            i % 2 == 0 ? KnowledgeKind.Conversation : KnowledgeKind.Feedback, "抠图问题"));
        Assert.InRange(AssistantKnowledgeRetriever.Select("抠图失败", entries).Count, 1, 6);
        Assert.All(AssistantKnowledgeRetriever.Select("抠图失败", entries),
            e => Assert.Equal(KnowledgeKind.Feedback, e.Kind));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            AssistantKnowledgeRetriever.Select("抠图失败", [], cts.Token));
        Assert.Throws<OperationCanceledException>(() =>
            AssistantKnowledgeRetriever.Select("抠图失败", entries, cts.Token));
    }
}
