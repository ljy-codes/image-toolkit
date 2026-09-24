using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.Domain.Assistant;
using System.Text.RegularExpressions;

namespace ImageToolkit.App.ViewModels;

public sealed record AssistantPreferenceChoice(string Key, string Label);

public sealed partial class AssistantViewModel
{
    // Never truncate old preferences in a destructive confirmation. Large legacy collections
    // remain inspectable, but must be reduced using the existing explicit cleanup workflow.
    private const int MaximumPreferencePreview = 16000;
    private IReadOnlyList<KnowledgeEntry> _preferenceSnapshot = [];
    private bool _preferenceEditorBusy;
    private int _preferenceEditorRevision;
    [ObservableProperty] private bool _isPreferenceEditing;
    [ObservableProperty] private bool _preferenceClarityFirst;
    [ObservableProperty] private string _preferenceSize = "none";
    [ObservableProperty] private string _preferenceOutput = "none";
    [ObservableProperty] private string _existingPreferencesText = "尚未读取明确偏好";
    [ObservableProperty] private string _preferenceLoadNotice = "";

    public IReadOnlyList<AssistantPreferenceChoice> PreferenceSizeChoices { get; } =
        [new("none", "未指定"), new("keep", "不放宽体积上限"), new("relax", "允许放宽体积上限")];
    public IReadOnlyList<AssistantPreferenceChoice> PreferenceOutputChoices { get; } =
        [new("none", "未指定"), new("new_file", "不覆盖原图"), new("overwrite", "允许考虑覆盖（仍需人工确认）")];

    public string PreferenceDraftSummary =>
        $"清晰度：{(PreferenceClarityFirst ? "清晰度优先" : "未指定")}\n" +
        $"体积：{PreferenceSizeChoices.FirstOrDefault(c => c.Key == PreferenceSize)?.Label ?? "无效选择"}\n" +
        $"输出：{PreferenceOutputChoices.FirstOrDefault(c => c.Key == PreferenceOutput)?.Label ?? "无效选择"}";

    partial void OnPreferenceClarityFirstChanged(bool value) => OnPropertyChanged(nameof(PreferenceDraftSummary));
    partial void OnPreferenceSizeChanged(string value) => OnPropertyChanged(nameof(PreferenceDraftSummary));
    partial void OnPreferenceOutputChanged(string value) => OnPropertyChanged(nameof(PreferenceDraftSummary));
    partial void OnIsPreferenceEditingChanged(bool value) => NotifyPreferenceCommands();

    private bool CanEditPreferences() => CanUseKnowledge() && !_preferenceEditorBusy;
    private bool CanSavePreferenceCards() => CanEditPreferences() && IsPreferenceEditing;
    public bool CanChangePreferenceDraft => CanSavePreferenceCards();
    private void NotifyPreferenceCommands()
    {
        OnPropertyChanged(nameof(CanChangePreferenceDraft));
        EditPreferencesCommand.NotifyCanExecuteChanged();
        SavePreferenceCardsCommand.NotifyCanExecuteChanged();
        CancelPreferenceEditingCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEditPreferences))]
    public Task EditPreferencesAsync()
    {
        if (!CanEditPreferences()) return Task.CompletedTask;
        var epoch = _epoch;
        var revision = ++_preferenceEditorRevision;
        _preferenceEditorBusy = true;
        NotifyCommands();
        return Track(SafeAsync(async () =>
        {
            try
            {
                await _dataGate.WaitAsync(_lifetime.Token);
                try
                {
                    var entries = await _store.ReadAsync(null, 5000, _lifetime.Token);
                    EnsureCurrent(epoch, _lifetime.Token);
                    if (revision != _preferenceEditorRevision) return;
                    LoadPreferenceSnapshot(entries);
                    IsPreferenceEditing = true;
                    Status = "正在编辑偏好 · 保存前会预览并确认替换；取消保留全部旧偏好";
                }
                finally { _dataGate.Release(); }
            }
            finally { _preferenceEditorBusy = false; NotifyCommands(); }
        }, "偏好读取失败 · 未开始编辑，原偏好保留"));
    }

    [RelayCommand(CanExecute = nameof(CanSavePreferenceCards))]
    public void CancelPreferenceEditing()
    {
        if (!CanSavePreferenceCards()) return;
        _preferenceEditorRevision++;
        IsPreferenceEditing = false;
        LoadPreferenceSnapshot(_preferenceSnapshot);
        Status = "已取消编辑 · 保留全部旧明确偏好";
    }

    [RelayCommand(CanExecute = nameof(CanSavePreferenceCards))]
    public Task SavePreferenceCardsAsync()
    {
        if (!CanSavePreferenceCards()) return Task.CompletedTask;
        if (!PreferenceSizeChoices.Any(c => c.Key == PreferenceSize) ||
            !PreferenceOutputChoices.Any(c => c.Key == PreferenceOutput))
        {
            Status = "请选择有效的偏好值";
            return Task.CompletedTask;
        }
        if (ExistingPreferencesText.Length > MaximumPreferencePreview)
        {
            Status = "旧偏好预览过长 · 为避免遗漏未执行替换；请先查看旧记录，按需明确清理后重新编辑";
            return Task.CompletedTask;
        }
        var replacement = new List<string>();
        if (PreferenceClarityFirst) replacement.Add("清晰度优先");
        if (PreferenceSize != "none") replacement.Add(PreferenceSize == "keep" ? "不放宽体积上限" : "允许放宽体积上限");
        if (PreferenceOutput != "none") replacement.Add(PreferenceOutput == "new_file" ? "不覆盖原图" : "允许覆盖原图");
        var expected = _preferenceSnapshot.ToArray();
        var revision = _preferenceEditorRevision;
        var epoch = _epoch;
        _preferenceEditorBusy = true;
        NotifyCommands();
        return Track(SafeAsync(async () =>
        {
            try
            {
                // No data gate or assistant resource lease is held while the user decides.
                if (!_dialogs.Confirm(
                    "将替换全部旧明确偏好（包括自定义、无法识别和冲突的条目），不是追加。\n" +
                    "反馈、习惯和对话保持不变，不修改图片处理参数。未指定表示不再保存该项限制。\n\n" +
                    "旧明确偏好（完整记录）：\n" + ExistingPreferencesText +
                    "\n\n替换后的新值：\n" + PreferenceDraftSummary +
                    "\n\n确认替换全部旧明确偏好？取消可保留全部旧记录。", "确认替换全部明确偏好"))
                    return;
                EnsureCurrent(epoch, _lifetime.Token);
                if (revision != _preferenceEditorRevision || !IsPreferenceEditing) return;
                // Invalidate before awaiting a transaction: even a cancellation-ignoring engine
                // must not publish advice based on the superseded confirmation.
                InvalidateAnswerRules();
                if (_isAsking) _operationCancellation?.Cancel();
                await _dataGate.WaitAsync(_lifetime.Token);
                try
                {
                    EnsureCurrent(epoch, _lifetime.Token);
                    if (revision != _preferenceEditorRevision) return;
                    await _store.ReplacePreferencesAsync(expected, replacement, _lifetime.Token);
                    ResetPreferenceEditor();
                    Status = "已替换明确偏好 · 反馈、习惯、对话和图片参数保持不变";
                }
                finally { _dataGate.Release(); }
                await RefreshKnowledgeCoreAsync(_lifetime.Token);
            }
            finally { _preferenceEditorBusy = false; NotifyCommands(); }
        }, "偏好替换失败 · 原记录保留；若记录已变化，请取消并重新编辑"));
    }

    private void ResetPreferenceEditor()
    {
        _preferenceEditorRevision++;
        IsPreferenceEditing = false;
        LoadPreferenceSnapshot([]);
    }

    private void LoadPreferenceSnapshot(IEnumerable<KnowledgeEntry> entries)
    {
        _preferenceSnapshot = entries.Where(e => e.Kind == KnowledgeKind.Preference).ToArray();
        ExistingPreferencesText = _preferenceSnapshot.Count == 0 ? "（无旧明确偏好）" :
            string.Join("\n\n", _preferenceSnapshot.Select((e, i) => $"{i + 1}. {e.Text}"));
        PreferenceClarityFirst = false;
        var sizes = new HashSet<string>();
        var outputs = new HashSet<string>();
        var legacy = false;
        foreach (var entry in _preferenceSnapshot)
        {
            // Only exact known statements can become card values. Free-form/conditional legacy
            // text is preserved in the preview, never interpreted by permissive substring matching.
            var text = Regex.Replace(entry.Text, @"^明确偏好（记录 [0-9]+ 次）：", "").Trim();
            switch (text)
            {
                case "清晰度优先": case "优先保留清晰度": PreferenceClarityFirst = true; break;
                case "不放宽体积上限": case "保持体积上限": sizes.Add("keep"); break;
                case "允许放宽体积上限": sizes.Add("relax"); break;
                case "不要覆盖原图": case "不覆盖原图": case "只生成新文件": outputs.Add("new_file"); break;
                case "允许覆盖原图": outputs.Add("overwrite"); break;
                default: legacy = true; break;
            }
        }
        PreferenceSize = sizes.Count == 1 ? sizes.Single() : "none";
        PreferenceOutput = outputs.Count == 1 ? outputs.Single() : "none";
        PreferenceLoadNotice = legacy || sizes.Count > 1 || outputs.Count > 1
            ? "有自定义、未识别或冲突的旧偏好；卡片不猜测其含义。请查看旧记录，保存会确认替换全部旧明确偏好。"
            : "仅识别无歧义的明确偏好；未指定不代表许可。卡片不会修改图片处理参数。";
    }
}
