using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Knowledge;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Tests;

public sealed class AssistantPreferenceEditingTests : IDisposable
{
    private readonly List<string> testDirectories = [];
    [Theory]
    [InlineData("本次允许放宽体积上限", "不放宽体积上限", "允许放宽体积上限", "relax", "none")]
    [InlineData("本次不要覆盖原图", "不要覆盖原图", "允许覆盖原图", "none", "new_file")]
    public void Temporary_explicit_dimension_resolves_only_that_stored_conflict(
        string question, string first, string second, string size, string output)
    {
        var entries = new[] { Entry(first), Entry(second) };
        var rules = AssistantAnswerRules.Resolve(question, entries);
        Assert.False(rules.NeedsClarification);
        Assert.True(rules.NeedsConfirmation);
        Assert.True(rules.IsTemporary);
        Assert.Equal(size, rules.Size);
        Assert.Equal(output, rules.Output);
        Assert.True(AssistantAnswerRules.Resolve("如何处理", entries).NeedsClarification);
    }

    [Theory]
    [InlineData("如果画质好才允许覆盖原图")]
    [InlineData("不希望失去清晰度")]
    [InlineData("不要覆盖原图；允许覆盖原图")]
    [InlineData("如果文件大才允许放宽体积上限")]
    public void Temporary_size_does_not_erase_other_or_conditional_ambiguity(string text)
    {
        var rules = AssistantAnswerRules.Resolve("本次允许放宽体积上限",
            [Entry("不放宽体积上限"), Entry("允许放宽体积上限"), Entry(text)]);
        Assert.True(rules.NeedsClarification);
    }

    [Theory]
    [InlineData("除非已经备份，否则不得改动源图")]
    [InlineData("仅当已经备份才可改动源图")]
    [InlineData("不得改动源图")]
    public void Temporary_size_keeps_unknown_stored_conditions_and_restrictions_ambiguous(string text)
    {
        var entries = new[] { Entry("不放宽体积上限"), Entry("允许放宽体积上限"),
            Entry("允许覆盖原图"), Entry(text) };
        var rules = AssistantAnswerRules.Resolve("本次允许放宽体积上限", entries);
        Assert.True(rules.NeedsClarification);
        Assert.Equal("relax", rules.Size);
        Assert.True(AssistantAnswerRules.Resolve("如何处理", entries).NeedsClarification);
    }

    [Fact]
    public async Task Saving_cards_does_not_cancel_blocked_model_import()
    {
        var f = new AssistantViewModelTests.Fixture();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Picker.Path = "trusted-model.gguf";
        f.Models.ImportOverride = async (_, ct) =>
        {
            started.TrySetResult(ct);
            await release.Task.WaitAsync(ct);
        };
        var store = NewStore();
        await using var vm = f.Create(store);
        var importing = vm.ImportModelAsync();
        try
        {
            var importToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.EditPreferencesAsync();
            vm.PreferenceSize = "keep";
            await vm.SavePreferenceCardsAsync();
            Assert.False(importToken.IsCancellationRequested);
            Assert.False(importing.IsCompleted);
            Assert.Contains(await store.ReadAsync(null, 5000, default),
                e => e.Kind == KnowledgeKind.Preference && e.Text.Contains("不放宽体积上限"));
        }
        finally
        {
            release.TrySetResult();
            await importing;
        }
        Assert.True(f.Models.Installed);
    }

    [Fact]
    public async Task Cards_load_conservatively_and_cancel_preserves_legacy()
    {
        var f = new AssistantViewModelTests.Fixture();
        await f.Store.RecordAsync(KnowledgeKind.Preference, "如果图片清晰就允许覆盖原图；自定义规则保留", default);
        await f.Store.RecordAsync(KnowledgeKind.Preference, "不放宽体积上限", default);
        await using var vm = f.Create();
        await Invoke(vm, "EditPreferencesAsync");
        Assert.Equal("keep", Get<string>(vm, "PreferenceSize"));
        Assert.Equal("none", Get<string>(vm, "PreferenceOutput"));
        Assert.Contains("自定义规则保留", Get<string>(vm, "ExistingPreferencesText"));
        Set(vm, "PreferenceSize", "relax");
        await Invoke(vm, "CancelPreferenceEditing");
        Assert.False(Get<bool>(vm, "IsPreferenceEditing"));
        Assert.Equal(2, f.Store.Entries.Count);
        Assert.Equal("keep", Get<string>(vm, "PreferenceSize"));
    }

    [Fact]
    public async Task Conflicting_old_values_are_not_guessed_and_declined_save_keeps_them()
    {
        var f = new AssistantViewModelTests.Fixture();
        await f.Store.RecordAsync(KnowledgeKind.Preference, "不放宽体积上限", default);
        await f.Store.RecordAsync(KnowledgeKind.Preference, "允许放宽体积上限", default);
        await using var vm = f.Create();
        await Invoke(vm, "EditPreferencesAsync");
        Assert.Equal("none", Get<string>(vm, "PreferenceSize"));
        Set(vm, "PreferenceSize", "keep");
        f.Dialogs.Accept = false;
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Equal(2, f.Store.Entries.Count);
        Assert.Contains("不放宽体积上限", f.Dialogs.LastConfirmation);
        Assert.Contains("允许放宽体积上限", f.Dialogs.LastConfirmation);
        Assert.Contains("全部旧明确偏好", f.Dialogs.LastConfirmation);
        Assert.True(Get<bool>(vm, "IsPreferenceEditing"));
    }

    [Fact]
    public async Task Unsupported_store_does_not_fallback_to_delete_then_record()
    {
        var f = new AssistantViewModelTests.Fixture();
        await f.Store.RecordAsync(KnowledgeKind.Preference, "自定义偏好", default);
        await using var vm = f.Create();
        await Invoke(vm, "EditPreferencesAsync");
        Set(vm, "PreferenceClarityFirst", true);
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Contains("自定义偏好", Assert.Single(f.Store.Entries).Text);
        Assert.Contains("失败", vm.Status);
        Assert.True(Get<bool>(vm, "IsPreferenceEditing"));
    }

    [Fact]
    public async Task Clear_invalidates_unsaved_editor_so_old_preferences_cannot_return()
    {
        var f = new AssistantViewModelTests.Fixture();
        await f.Store.RecordAsync(KnowledgeKind.Preference, "不放宽体积上限", default);
        await using var vm = f.Create();
        await Invoke(vm, "EditPreferencesAsync");
        Set(vm, "PreferenceSize", "relax");
        await vm.ClearKnowledgeAsync();
        Assert.False(Get<bool>(vm, "IsPreferenceEditing"));
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Empty(f.Store.Entries);
    }

    [Fact]
    public async Task Confirmed_cards_replace_legacy_keep_other_knowledge_and_do_not_touch_image_parameters()
    {
        var f = new AssistantViewModelTests.Fixture();
        var store = NewStore();
        const string legacy = "我的特殊偏好：周末用 PNG；工作日交付 JPEG";
        await store.RecordAsync(KnowledgeKind.Preference, legacy, default);
        await store.RecordAsync(KnowledgeKind.Feedback, "保留我的反馈", default);
        await using var vm = f.Create(store);
        var parameterReads = 0;
        vm.CurrentRequestProvider = () => { parameterReads++; return ProcessingRequest.Default; };
        await Invoke(vm, "EditPreferencesAsync");
        Assert.Contains(legacy, Get<string>(vm, "ExistingPreferencesText"));
        Set(vm, "PreferenceClarityFirst", true);
        Set(vm, "PreferenceSize", "keep");
        Set(vm, "PreferenceOutput", "new_file");
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Contains(legacy, f.Dialogs.LastConfirmation);
        Assert.Contains("不放宽体积上限", f.Dialogs.LastConfirmation);
        Assert.Contains("不覆盖原图", f.Dialogs.LastConfirmation);
        var saved = await store.ReadAsync(null, 5000, default);
        Assert.Equal(3, saved.Count(e => e.Kind == KnowledgeKind.Preference));
        Assert.Contains(saved, e => e.Kind == KnowledgeKind.Feedback);
        Assert.False(Get<bool>(vm, "IsPreferenceEditing"));
        Assert.Equal(0, parameterReads);
        await using var restarted = f.Create(store);
        await restarted.InitializeAsync();
        Assert.True(Get<bool>(restarted, "PreferenceClarityFirst"));
        Assert.Equal("keep", Get<string>(restarted, "PreferenceSize"));
        Assert.Equal("new_file", Get<string>(restarted, "PreferenceOutput"));
    }

    [Fact]
    public async Task Saved_cards_invalidate_inflight_advice_even_if_engine_ignores_cancellation()
    {
        Assert.NotNull(typeof(AssistantViewModel).GetMethod("EditPreferencesAsync"));
        var f = new AssistantViewModelTests.Fixture();
        f.Models.Installed = true;
        f.Engine.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = NewStore();
        await using var vm = f.Create(store);
        vm.IsEnabled = true;
        vm.RememberHabits = true;
        vm.Question = "如何压缩";
        var asking = vm.AskAsync();
        await f.Engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Invoke(vm, "EditPreferencesAsync");
            Set(vm, "PreferenceSize", "keep");
            await Invoke(vm, "SavePreferenceCardsAsync");
        }
        finally { f.Engine.Release.TrySetResult(AssistantAnswerGuardTests.Valid); }
        await asking;
        Assert.DoesNotContain(vm.Messages, message => message.Role != "我");
        Assert.DoesNotContain(await store.ReadAsync(null, 5000, default), e => e.Kind == KnowledgeKind.Conversation);
    }

    [Fact]
    public async Task Stale_card_snapshot_cannot_replace_preferences_added_after_opening()
    {
        var f = new AssistantViewModelTests.Fixture();
        var store = NewStore();
        await store.RecordAsync(KnowledgeKind.Preference, "不覆盖原图", default);
        await using var vm = f.Create(store);
        await Invoke(vm, "EditPreferencesAsync");
        await store.RecordAsync(KnowledgeKind.Preference, "另一窗口的自定义偏好", default);
        Set(vm, "PreferenceSize", "keep");
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Equal(2, (await store.ReadAsync(null, 5000, default)).Count);
        Assert.True(Get<bool>(vm, "IsPreferenceEditing"));
        Assert.Contains("失败", vm.Status);
    }

    [Fact]
    public async Task Saving_same_card_rules_still_invalidates_cached_answer_confirmation()
    {
        var f = new AssistantViewModelTests.Fixture();
        f.Models.Installed = true;
        var store = NewStore();
        await store.RecordAsync(KnowledgeKind.Preference, "不覆盖原图", default);
        await using var vm = f.Create(store);
        vm.IsEnabled = true;
        vm.Question = "如何压缩";
        await vm.AskAsync();
        Assert.Single(f.Dialogs.Titles, t => t == "确认回答依据");
        await Invoke(vm, "EditPreferencesAsync");
        await Invoke(vm, "SavePreferenceCardsAsync");
        vm.Question = "如何压缩";
        await vm.AskAsync();
        Assert.Equal(2, f.Dialogs.Titles.Count(t => t == "确认回答依据"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Temporary_override_requires_confirmation_and_never_changes_storage(bool accept)
    {
        var f = new AssistantViewModelTests.Fixture();
        f.Models.Installed = true;
        await f.Store.RecordAsync(KnowledgeKind.Preference, "不放宽体积上限", default);
        await f.Store.RecordAsync(KnowledgeKind.Preference, "允许放宽体积上限", default);
        var before = f.Store.Entries.ToArray();
        await using var vm = f.Create();
        vm.IsEnabled = true;
        f.Dialogs.Accept = accept;
        vm.Question = "本次允许放宽体积上限，如何压缩";
        await vm.AskAsync();
        Assert.Single(f.Dialogs.Titles, t => t == "确认回答依据");
        Assert.Contains("本次问题", f.Dialogs.LastConfirmation);
        Assert.Equal(accept ? 1 : 0, f.Engine.Calls);
        Assert.Equal(before, f.Store.Entries);
    }

    [Fact]
    public async Task Oversized_preview_refuses_replacement_instead_of_truncating_legacy()
    {
        var f = new AssistantViewModelTests.Fixture();
        for (var i = 0; i < 12; i++)
            await f.Store.RecordAsync(KnowledgeKind.Preference, $"{i}:" + new string('x', 4000), default);
        await using var vm = f.Create();
        await Invoke(vm, "EditPreferencesAsync");
        Set(vm, "PreferenceSize", "keep");
        await Invoke(vm, "SavePreferenceCardsAsync");
        Assert.Empty(f.Dialogs.Titles);
        Assert.Equal(12, f.Store.Entries.Count);
        Assert.Contains("过长", vm.Status);
    }

    private SqliteKnowledgeStore NewStore()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AssistantPreferenceEditingTests", Guid.NewGuid().ToString("N"));
        testDirectories.Add(directory);
        return new(directory, availableDiskBytes: _ => long.MaxValue);
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AssistantPreferenceEditingTests"));
        foreach (var directory in testDirectories)
        {
            var target = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(target), "N", out _))
                throw new InvalidOperationException("Unsafe test cleanup path.");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
    }

    private static KnowledgeEntry Entry(string text) =>
        new(Guid.NewGuid().ToString(), KnowledgeKind.Preference, text, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);

    // Reflection lets the RED run report a missing capability assertion, not a compilation error.
    internal static async Task Invoke(AssistantViewModel vm, string method)
    {
        var info = typeof(AssistantViewModel).GetMethod(method);
        Assert.NotNull(info);
        if (info.Invoke(vm, null) is Task task) await task;
    }
    internal static T Get<T>(AssistantViewModel vm, string property)
    {
        var info = typeof(AssistantViewModel).GetProperty(property);
        Assert.NotNull(info);
        return (T)info.GetValue(vm)!;
    }
    internal static void Set(AssistantViewModel vm, string property, object value)
    {
        var info = typeof(AssistantViewModel).GetProperty(property);
        Assert.NotNull(info);
        info.SetValue(vm, value);
    }
}
