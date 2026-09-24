using ImageToolkit.App.Services;

namespace ImageToolkit.App.ViewModels;

public sealed partial class AssistantViewModel
{
    private AssistantAnswerRules? _confirmedAnswerRules;
    private int _answerRulesRevision;

    private void InvalidateAnswerRules()
    {
        _confirmedAnswerRules = null;
        _answerRulesRevision++;
    }

    private Task<(string Answer, PreparedAssistantPrompt? Prepared, string Status)> AnswerWithGuardrailsAsync(
        string question, CancellationToken ct, int epoch) =>
        RunOnOwnerAsync(() => AnswerWithGuardrailsCoreAsync(question, ct, epoch), ct);

    private async Task<(string Answer, PreparedAssistantPrompt? Prepared, string Status)> AnswerWithGuardrailsCoreAsync(
        string question, CancellationToken ct, int epoch)
    {
        var revision = _answerRulesRevision;
        void Check(CancellationToken token)
        {
            EnsureCurrent(epoch, token);
            if (!IsEnabled || revision != _answerRulesRevision) throw new OperationCanceledException(token);
        }
        // Release the resource lease before reading/confirming rules. Human dialogs must never
        // hold the image-priority barrier, and the data gate is also released before confirmation.
        var model = await RunOnOwnerWithAssistantLeaseAsync(async lease =>
        {
            Check(lease);
            var status = await _models.GetStatusAsync(lease);
            Check(lease);
            return status;
        }, ct);
        Check(ct);
        ModelStatus = FormatModel(model);
        if (!model.Installed)
            return (AssistantPromptBuilder.LocalHelp(question), null,
                "未安装语言模型 · 请到模型设置下载或导入；当前仅提供本地说明");

        var (knowledge, unavailable, rules) = await ReadPromptKnowledgeAsync(question, ct);
        Check(ct);
        if (unavailable)
            return ("本地规则说明（不是AI回答）\n知识库读取失败，暂时无法确认已保存的限制。" +
                "为避免给出违背偏好的建议，本次未调用模型；请稍后重试。", null,
                "知识库读取失败 · 已暂停模型建议");
        if (rules.NeedsClarification)
            return ("本地规则说明（不是AI回答）\n偏好存在冲突或条件不明确，请先澄清：" +
                "是否允许放宽体积上限、是否禁止覆盖原图？\n" +
                "可在知识库的偏好卡片中编辑并确认替换旧偏好；本次未调用模型、未修改参数。",
                null, "等待澄清偏好 · 未调用模型");
        if (rules.NeedsConfirmation && (rules.IsTemporary || rules != _confirmedAnswerRules))
        {
            Status = "请确认本次建议依据";
            var accepted = _dialogs.Confirm("请核对从明确偏好和本次问题识别出的规则：\n\n" + rules.Summary +
                "\n\n确认仅用于约束文字建议，不会修改处理参数。若理解不对，请取消并澄清。是否按这些规则回答？",
                "确认回答依据");
            Check(ct);
            if (!accepted)
                return ("本地规则说明（不是AI回答）\n尚未确认偏好，请澄清后重新提问。本次未调用模型、未修改参数。",
                    null, "等待确认偏好 · 未调用模型");
            if (!rules.IsTemporary) _confirmedAnswerRules = rules;
        }
        string? parameters = null;
        try
        {
            if (CurrentRequestProvider is not null)
                parameters = AssistantPromptBuilder.DescribeRequest(CurrentRequestProvider());
        }
        catch { /* The editor may be temporarily invalid; never serialize its exception or paths. */ }
        Check(ct);
        var snapshot = AssistantPromptBuilder.Prepare(question, parameters, knowledge, unavailable, rules);
        return await RunOnOwnerWithAssistantLeaseAsync<(string, PreparedAssistantPrompt?, string)>(async lease =>
        {
            Check(lease);
            var currentModel = await _models.GetStatusAsync(lease);
            Check(lease);
            if (!currentModel.Installed)
                return (AssistantPromptBuilder.LocalHelp(question), null, "语言模型不可用 · 当前仅提供本地说明");
            var prompt = snapshot.Text;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Check(lease);
                Status = attempt == 0
                    ? $"本机模型回答中 · 已提供 {snapshot.PersonalKnowledgeCount} 条个人知识 · 可取消"
                    : "建议未通过校验 · 正在进行一次修正 · 可取消";
                // Exceptions/timeouts/cancellation escape; only a completed invalid draft is retried.
                var generated = await _engine.GenerateAsync(prompt, lease);
                Check(lease);
                var result = AssistantAnswerGuard.Check(generated, rules, snapshot.ReferenceIds, question);
                if (result.Accepted)
                    return (result.Text, snapshot with
                    {
                        EvidenceDetails = snapshot.EvidenceDetails + "\n\n" + result.Details
                    }, unavailable
                        ? "模型回答完成 · 知识库读取失败，本次未使用个人知识"
                        : $"模型回答完成 · 建议通过规则校验 · 已提供知识库参考 {snapshot.PersonalKnowledgeCount} 条");
                prompt = AssistantPromptBuilder.Repair(snapshot, result.Error);
            }
            return (AssistantAnswerGuard.Fallback(rules), null, "两次建议均未通过校验 · 已改为本地规则说明");
        }, ct);
    }
}
