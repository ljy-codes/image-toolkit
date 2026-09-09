using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.App.Services;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.ViewModels;

public sealed record AssistantMessage(string Role, string Text, DateTimeOffset Time);
public sealed record AssistantDeleteKind(string Label, KnowledgeKind? Kind);
public sealed record AssistantDeletePeriod(string Label, string Key);
public sealed record AssistantKnowledgeRecord(string Kind, string Text, DateTimeOffset LastSeen, long Count);

/// <summary>
/// UI-thread owned. Main VM sets CurrentRequestProvider and starts RecordBatchAsync after
/// releasing its image-priority lease and updating completion UI. That task is internally
/// tracked; the host need not await knowledge maintenance before showing batch completion.
/// Always await ShutdownAsync before closing the dispatcher.
/// </summary>
public sealed partial class AssistantViewModel : ObservableObject, IAsyncDisposable
{
    public const int MaxInputLength = 2000;
    public const int MaxAnswerLength = 6000;
    public const int MaxMessages = 80;
    private readonly IKnowledgeStore _store;
    private readonly IOfflineAssistantEngine _engine;
    private readonly IAssistantModelManager _models;
    private readonly IAssistantResourceCoordinator _coordinator;
    private readonly IAssistantPreferencesStore _preferences;
    private readonly IUserDialogService _dialogs;
    private readonly IAssistantFilePicker _picker;
    private readonly IAssistantModelDownloader? _downloader;
    private readonly SynchronizationContext? _ownerContext = SynchronizationContext.Current;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _dataGate = new(1, 1);
    private readonly HashSet<Task> _tasks = [];
    private CancellationTokenSource? _operationCancellation;
    private Task _activeOperation = Task.CompletedTask;
    private Task _saveTail = Task.CompletedTask;
    private Task? _shutdownTask;
    private bool _stopped, _deleting, _applyingPreferences, _disposed;
    private int _epoch, _memoryEpoch, _preferencesRevision;
    private bool _isOpen, _isEnabled, _rememberHabits;
    private string _question = "", _feedbackText = "", _preferenceText = "";

    public AssistantViewModel(
        IKnowledgeStore knowledgeStore,
        IOfflineAssistantEngine engine,
        IAssistantModelManager modelManager,
        IAssistantResourceCoordinator coordinator,
        IAssistantPreferencesStore preferencesStore,
        IUserDialogService dialogs,
        IAssistantFilePicker filePicker,
        IAssistantModelDownloader? modelDownloader = null)
    {
        _store = knowledgeStore;
        _engine = engine;
        _models = modelManager;
        _coordinator = coordinator;
        _preferences = preferencesStore;
        _dialogs = dialogs;
        _picker = filePicker;
        _downloader = modelDownloader;
        _selectedDeleteKind = DeleteKinds[0];
        _selectedDeletePeriod = DeletePeriods[0];
    }

    public Func<ProcessingRequest>? CurrentRequestProvider { get; set; }
    /// <summary>Snapshot for host diagnostics; always await ShutdownAsync on window close.</summary>
    public bool HasActiveWork
    {
        get
        {
            lock (_tasks) return IsBusy || _deleting || !_saveTail.IsCompleted || _tasks.Any(t => !t.IsCompleted);
        }
    }
    public ObservableCollection<AssistantMessage> Messages { get; } = [];
    public ObservableCollection<AssistantKnowledgeRecord> KnowledgeRecords { get; } = [];
    public IReadOnlyList<AssistantDeleteKind> DeleteKinds { get; } =
    [
        new("全部种类", null), new("习惯", KnowledgeKind.Habit), new("反馈", KnowledgeKind.Feedback),
        new("明确偏好", KnowledgeKind.Preference), new("对话", KnowledgeKind.Conversation)
    ];
    public IReadOnlyList<AssistantDeletePeriod> DeletePeriods { get; } =
    [
        new("全部时间", "all"), new("最近 7 天", "recent7"), new("最近 30 天", "recent30"),
        new("早于 30 天", "older30"), new("早于 90 天", "older90"), new("自定义（包含起止日期）", "custom")
    ];

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_stopped || !SetProperty(ref _isOpen, value)) return;
            if (!value && !IsDownloadActive) Track(StopOperationsAsync());
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_stopped || value == _isEnabled) return;
            if (value && !_applyingPreferences && !_dialogs.Confirm(
                "助手完全离线，仅提供文本建议，不会自动修改参数。\n\n" +
                "问答仅读取效果相关参数，不采集图片、输出路径、文件名或密钥。" +
                "输入的自由文本会交给本机模型，请勿输入隐私或密钥。\n" +
                "“记住使用习惯”独立授权：开启后自动保存脱敏批处理参数及启用期间的对话；" +
                "主动保存的反馈/明确偏好始终保存在本机。关闭不删除已有知识。\n\n是否启用？", "启用离线助手"))
            {
                OnPropertyChanged();
                return;
            }
            SetProperty(ref _isEnabled, value);
            if (!_applyingPreferences) QueuePreferencesSave();
            if (!value && !IsDownloadActive) Track(StopOperationsAsync());
            Status = value ? "已启用 · 完全离线" : "助手已禁用 · 可查看说明和个人知识";
        }
    }

    public bool RememberHabits
    {
        get => _rememberHabits;
        set
        {
            if (_stopped || value == _rememberHabits) return;
            if (value && !_applyingPreferences && !_dialogs.Confirm(
                "开启后在本机记录成功批处理的脱敏效果参数，以及助手启用时的问答文本。" +
                "不记录图片、输出路径或文件名。此开关独立于助手开关。\n\n" +
                "关闭会停止自动习惯/对话采集，不删除已有知识；主动保存反馈和偏好仍可使用。是否开启？",
                "记住使用习惯"))
            {
                OnPropertyChanged();
                return;
            }
            SetProperty(ref _rememberHabits, value);
            _memoryEpoch++;
            if (!_applyingPreferences) QueuePreferencesSave();
        }
    }

    public string Question
    {
        get => _question;
        set => SetProperty(ref _question, AssistantPromptBuilder.Limit(value, MaxInputLength));
    }
    public string FeedbackText
    {
        get => _feedbackText;
        set => SetProperty(ref _feedbackText, AssistantPromptBuilder.Limit(value, MaxInputLength));
    }
    public string PreferenceText
    {
        get => _preferenceText;
        set => SetProperty(ref _preferenceText, AssistantPromptBuilder.Limit(value, MaxInputLength));
    }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "完全离线 · 助手默认关闭";
    [ObservableProperty] private string _modelStatus = "未检查 · 可下载官方模型或导入本地 GGUF";
    [ObservableProperty] private string _usageText = "个人知识占用尚未读取";
    [ObservableProperty] private string _knowledgeQuery = "";
    [ObservableProperty] private AssistantDeleteKind _selectedDeleteKind;
    [ObservableProperty] private AssistantDeletePeriod _selectedDeletePeriod;
    [ObservableProperty] private DateTime? _customFromDate = DateTime.Today.AddDays(-7);
    [ObservableProperty] private DateTime? _customToDate = DateTime.Today;
    public bool IsCustomPeriod => SelectedDeletePeriod.Key == "custom";
    // Keep diagnostics available via help without duplicating a paragraph in the model card.
    public string ModelSummary => ModelStatus.Split('\n', 2)[0];

    partial void OnModelStatusChanged(string value) => OnPropertyChanged(nameof(ModelSummary));
    partial void OnSelectedDeletePeriodChanged(AssistantDeletePeriod value) => OnPropertyChanged(nameof(IsCustomPeriod));
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowGeneralCancel));
        NotifyCommands();
    }
    private bool CanOperate() => !_stopped && !_deleting && !IsBusy && !_downloadControlBusy;
    private bool CanDownload() => CanOperate() && _downloader is not null && !_downloadCleanupFailed;
    private bool CanUseKnowledge() => !_stopped && !_deleting;
    private void NotifyCommands()
    {
        AskCommand.NotifyCanExecuteChanged();
        ImportModelCommand.NotifyCanExecuteChanged();
        DownloadModelCommand.NotifyCanExecuteChanged();
        RemoveModelCommand.NotifyCanExecuteChanged();
        ClearKnowledgeCommand.NotifyCanExecuteChanged();
        SaveFeedbackCommand.NotifyCanExecuteChanged();
        SavePreferenceCommand.NotifyCanExecuteChanged();
        RefreshKnowledgeCommand.NotifyCanExecuteChanged();
        ShowHelpCommand.NotifyCanExecuteChanged();
        NotifyDownloadCommands();
    }

    [RelayCommand] private void Toggle() => IsOpen = !IsOpen;
    [RelayCommand] private void Close() => IsOpen = false;
    [RelayCommand] private Task CancelAsync() => _stopped ? Task.CompletedTask :
        IsDownloadActive ? CancelDownloadAsync() : Track(StopOperationsAsync());
    private bool CanShowHelp() => !_stopped;

    [RelayCommand(CanExecute = nameof(CanShowHelp))]
    private void ShowHelp(string? topic)
    {
        if (_stopped || !AssistantHelpCatalog.TryGet(topic, out var help) || help is null) return;
        var text = topic == "model" ? help.Text + "\n\n当前模型状态\n" + ModelStatus : help.Text;
        _dialogs.ShowMessage(text, help.Title);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        Track(SafeAsync(async () =>
        {
            if (_stopped) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            var revision = _preferencesRevision;
            try
            {
                var settings = await _preferences.LoadAsync(linked.Token);
                if (!_stopped && revision == _preferencesRevision)
                {
                    _applyingPreferences = true;
                    try { IsEnabled = settings.Enabled; RememberHabits = settings.RememberHabits; }
                    finally { _applyingPreferences = false; }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { Status = "助手设置读取失败 · 使用当前开关，不影响图片处理"; }
            await RefreshKnowledgeCoreAsync(linked.Token);
            try
            {
                var status = await _coordinator.RunAssistantAsync(_models.GetStatusAsync, linked.Token);
                if (!_stopped) ModelStatus = FormatModel(status);
            }
            catch (OperationCanceledException) { throw; }
            catch { ModelStatus = "模型状态读取失败 · 可使用本地说明"; }
            if (!IsDownloadActive && !_downloadControlBusy)
                await RefreshPendingDownloadAsync(linked.Token, showPausedStatus: true);
        }, "助手初始化失败 · 不影响图片处理"));

    [RelayCommand(CanExecute = nameof(CanOperate))]
    public Task AskAsync() => StartOperationAsync(async (ct, epoch) =>
    {
        var question = Question.Trim();
        if (question.Length == 0) { Status = "请输入图片处理问题"; return; }
        var memoryEpoch = _memoryEpoch;
        Question = "";
        AddMessage("我", question);
        string answer;
        if (!IsEnabled)
        {
            answer = AssistantPromptBuilder.LocalHelp(question);
        }
        else
        {
            Status = _coordinator.IsImageWorkActive ? "等待图片任务结束 · 可以继续输入" : "正在准备离线问答";
            answer = await RunOnOwnerWithAssistantLeaseAsync(async lease =>
            {
                EnsureCurrent(epoch, lease);
                if (!IsEnabled) throw new OperationCanceledException(lease);
                var model = await _models.GetStatusAsync(lease);
                EnsureCurrent(epoch, lease);
                ModelStatus = FormatModel(model);
                if (!model.Installed) return AssistantPromptBuilder.LocalHelp(question);
                var knowledge = await ReadPromptKnowledgeAsync(question, lease);
                EnsureCurrent(epoch, lease);
                string? parameters = null;
                try
                {
                    if (CurrentRequestProvider is not null)
                        parameters = AssistantPromptBuilder.DescribeRequest(CurrentRequestProvider());
                }
                catch { /* Invalid/unavailable editor parameters are never required for help. */ }
                Status = "本机模型回答中 · 可取消";
                var generated = await _engine.GenerateAsync(AssistantPromptBuilder.Build(question, parameters, knowledge), lease);
                EnsureCurrent(epoch, lease); // Image priority can cancel only the coordinator's inner token.
                if (!AssistantAnswerValidator.HasConsistentUnitConversions(generated))
                    return AssistantPromptBuilder.LocalHelp(question) +
                        "\n本次模型的体积换算未通过本地校验，错误回答已隐藏，请重新提问。";
                return generated;
            }, ct);
        }
        EnsureCurrent(epoch, ct);
        var suffix = "\n建议需人工确认；助手不会自动修改参数。";
        answer = AssistantPromptBuilder.Limit(answer, MaxAnswerLength - suffix.Length) + suffix;
        AddMessage(answer.StartsWith("本地使用说明", StringComparison.Ordinal) ? "本地说明" : "离线助手", answer);
        Status = "回答完成 · 建议需人工确认";
        if (IsEnabled && RememberHabits && memoryEpoch == _memoryEpoch)
        {
            await _dataGate.WaitAsync(ct);
            try
            {
                EnsureCurrent(epoch, ct);
                if (RememberHabits && memoryEpoch == _memoryEpoch)
                    await _store.RecordAsync(KnowledgeKind.Conversation,
                        // Fits the store's 4096 character / 8192 UTF-8 byte limits, including Chinese.
                        $"问题：{AssistantPromptBuilder.Limit(question, 800)}\n" +
                        $"回答：{AssistantPromptBuilder.Limit(answer, 1800)}", ct);
            }
            finally { _dataGate.Release(); }
        }
    }, "问答失败 · 可稍后重试，本次未修改任何参数");

    private async Task<IReadOnlyList<KnowledgeEntry>> ReadPromptKnowledgeAsync(string question, CancellationToken ct)
    {
        await _dataGate.WaitAsync(ct);
        try
        {
            var related = await _store.ReadAsync(question, 8, ct);
            // The store caps distinct texts at 5000. A recent-only window lets a burst of
            // feedback hide durable preferences; literal question matching is only a ranking aid.
            var stored = await _store.ReadAsync(null, 5000, ct);
            ct.ThrowIfCancellationRequested();
            var candidates = stored.Concat(related).DistinctBy(e => e.Id).ToArray();
            var relatedIds = related.Select(e => e.Id).ToHashSet();
            KnowledgeEntry[] ForKind(KnowledgeKind kind) => candidates
                .Where(e => e.Kind == kind)
                // Corrections/new preferences outrank old literal matches. For feedback and
                // habits, use matching records first, then fall back to recent records.
                .OrderByDescending(e => kind != KnowledgeKind.Preference && relatedIds.Contains(e.Id))
                .ThenByDescending(e => e.LastSeen)
                .ThenByDescending(e => e.Count)
                .ToArray();
            var preferences = ForKind(KnowledgeKind.Preference);
            var feedback = ForKind(KnowledgeKind.Feedback);
            var habits = ForKind(KnowledgeKind.Habit);
            // Reserve 3/2/1 slots so no available kind is crowded out. Reclaim unused slots
            // in preference-first order; only these bounded references enter the prompt.
            return preferences.Take(3).Concat(feedback.Take(2)).Concat(habits.Take(1))
                .Concat(preferences).Concat(feedback).Concat(habits)
                .DistinctBy(e => e.Id).Take(AssistantPromptBuilder.MaxKnowledgeItems)
                .OrderBy(e => e.Kind == KnowledgeKind.Preference ? 0 : e.Kind == KnowledgeKind.Feedback ? 1 : 2)
                .ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch { Status = "知识库读取失败 · 本次不使用个人知识"; return []; }
        finally { _dataGate.Release(); }
    }

    [RelayCommand(CanExecute = nameof(CanUseKnowledge))]
    public Task SaveFeedbackAsync() => SaveExplicitAsync(KnowledgeKind.Feedback, FeedbackText);
    [RelayCommand(CanExecute = nameof(CanUseKnowledge))]
    public Task SavePreferenceAsync() => SaveExplicitAsync(KnowledgeKind.Preference, PreferenceText);

    private Task SaveExplicitAsync(KnowledgeKind kind, string text)
    {
        if (!CanUseKnowledge()) return Task.CompletedTask;
        text = AssistantPromptBuilder.Limit(text.Trim(), MaxInputLength);
        if (text.Length == 0) { Status = "请先填写要主动保存的内容"; return Task.CompletedTask; }
        var epoch = _epoch;
        return Track(SafeAsync(async () =>
        {
            await _dataGate.WaitAsync(_lifetime.Token);
            try
            {
                EnsureCurrent(epoch, _lifetime.Token);
                await _store.RecordAsync(kind, text, _lifetime.Token);
                if (kind == KnowledgeKind.Feedback && FeedbackText.Trim() == text) FeedbackText = "";
                if (kind == KnowledgeKind.Preference && PreferenceText.Trim() == text) PreferenceText = "";
                Status = "已主动保存到本机个人知识库";
            }
            finally { _dataGate.Release(); }
            await RefreshKnowledgeCoreAsync(_lifetime.Token);
        }, "个人知识保存失败 · 原内容保留，可稍后重试"));
    }

    public Task RecordBatchAsync(ProcessingRequest request, BatchSummary? summary,
        CancellationToken cancellationToken = default)
    {
        if (_stopped || _deleting || summary is null)
            return Task.CompletedTask;
        var epoch = _epoch;
        var memoryEpoch = _memoryEpoch;
        return Track(SafeAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            var ct = linked.Token;
            if (RememberHabits && summary.Completed > 0 && memoryEpoch == _memoryEpoch)
            {
                var text = AssistantPromptBuilder.DescribeRequest(request);
                await _dataGate.WaitAsync(ct);
                try
                {
                    EnsureCurrent(epoch, ct);
                    if (RememberHabits && memoryEpoch == _memoryEpoch)
                        await _store.RecordAsync(KnowledgeKind.Habit, text, ct);
                }
                finally { _dataGate.Release(); }
            }
            // Deterministic store aggregation only; never run inference to summarize a batch.
            if (!_coordinator.IsImageWorkActive)
                await _coordinator.RunAssistantAsync(async lease =>
                {
                    await _dataGate.WaitAsync(lease);
                    try
                    {
                        EnsureCurrent(epoch, lease);
                        await _store.CompactAsync(lease);
                        return true;
                    }
                    finally { _dataGate.Release(); }
                }, ct);
        }, "习惯记录或整理失败 · 图片处理结果不受影响"));
    }

    [RelayCommand(CanExecute = nameof(CanUseKnowledge))]
    public Task RefreshKnowledgeAsync() => !_stopped && !_deleting
        ? Track(SafeAsync(() => RefreshKnowledgeCoreAsync(_lifetime.Token), "知识库读取失败 · 可稍后重试"))
        : Task.CompletedTask;

    private async Task RefreshKnowledgeCoreAsync(CancellationToken ct)
    {
        var epoch = _epoch;
        await _dataGate.WaitAsync(ct);
        try
        {
            var entries = await _store.ReadAsync(AssistantPromptBuilder.Limit(KnowledgeQuery, MaxInputLength), 100, ct);
            var usage = await _store.GetUsageAsync(ct);
            EnsureCurrent(epoch, ct);
            KnowledgeRecords.Clear();
            foreach (var entry in entries.Take(100))
                KnowledgeRecords.Add(new(KindLabel(entry.Kind),
                    AssistantPromptBuilder.Limit(entry.Text, MaxAnswerLength), entry.LastSeen, entry.Count));
            UsageText = $"{usage.UsedBytes / 1048576d:F1} / {usage.LimitBytes / 1048576d:F1} MB · {usage.EntryCount} 条";
            if (!string.IsNullOrWhiteSpace(usage.Notice))
                UsageText += " · " + AssistantPromptBuilder.Limit(usage.Notice, 180);
        }
        catch (OperationCanceledException) { throw; }
        catch { UsageText = "知识库暂不可用 · 不影响图片处理"; }
        finally { _dataGate.Release(); }
    }

    [RelayCommand(CanExecute = nameof(CanUseKnowledge))]
    public Task ClearKnowledgeAsync()
    {
        if (!CanUseKnowledge()) return Task.CompletedTask;
        KnowledgeDeleteFilter filter;
        string period;
        try { (filter, period) = BuildDeleteFilter(); }
        catch (ArgumentException) { Status = "请选择有效的起止日期，结束日期不能早于开始日期"; return Task.CompletedTask; }
        if (!_dialogs.Confirm($"将删除个人知识：{SelectedDeleteKind.Label} / {period}。\n\n" +
            "将取消并等待当前问答，清空本侧栏全部对话，重建知识库衍生摘要。此操作不可撤销。\n" +
            "只影响个人知识，不影响旧配置、预设或模型。是否继续？", "清理个人知识"))
            return Task.CompletedTask;
        _deleting = true;
        NotifyCommands();
        return Track(SafeAsync(async () =>
        {
            try
            {
                await StopOperationsAsync();
                await _dataGate.WaitAsync(_lifetime.Token);
                try
                {
                    Messages.Clear();
                    KnowledgeRecords.Clear();
                    Question = "";
                    await _store.ClearAsync(filter, _lifetime.Token);
                    Status = "已清理个人知识及侧栏对话 · 配置、预设和模型未变";
                }
                finally { _dataGate.Release(); }
                await RefreshKnowledgeCoreAsync(_lifetime.Token);
            }
            finally { _deleting = false; NotifyCommands(); }
        }, "知识库清理失败 · 不能确认数据已删除，请重试"));
    }

    private (KnowledgeDeleteFilter Filter, string Label) BuildDeleteFilter()
    {
        var now = DateTimeOffset.Now;
        var kind = SelectedDeleteKind.Kind;
        return SelectedDeletePeriod.Key switch
        {
            "recent7" => (new(kind, now.AddDays(-7), now), "最近 7 天"),
            "recent30" => (new(kind, now.AddDays(-30), now), "最近 30 天"),
            "older30" => (new(kind, null, now.AddDays(-30)), "早于 30 天"),
            "older90" => (new(kind, null, now.AddDays(-90)), "早于 90 天"),
            "custom" when CustomFromDate is { } from && CustomToDate is { } to &&
                from.Date <= to.Date && to.Date < DateTime.MaxValue.Date =>
                (new(kind, new DateTimeOffset(from.Date), new DateTimeOffset(to.Date.AddDays(1))),
                    $"{from:yyyy-MM-dd} 至 {to:yyyy-MM-dd}（包含起止日期）"),
            "custom" => throw new ArgumentException("Invalid date range"),
            _ => (new(kind), "全部时间")
        };
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    public Task ImportModelAsync() => StartOperationAsync(async (ct, epoch) =>
    {
        var path = await _picker.PickModelPathAsync();
        EnsureCurrent(epoch, ct);
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunOnOwnerWithAssistantLeaseAsync(async lease =>
        {
            EnsureCurrent(epoch, lease);
            var status = await _models.GetStatusAsync(lease);
            EnsureCurrent(epoch, lease);
            if (!_dialogs.Confirm((status.Installed ? "将替换当前唯一的语言模型。" : "将导入本地语言模型。") +
                "\n请仅选择可信来源、兼容 Qwen3 ChatML 的 GGUF；并非所有 GGUF 都兼容。\n" +
                "仅复制并校验文件，不移动源文件，不联网下载。是否继续？", "导入本地 GGUF")) return false;
            Status = "正在复制并校验本地 GGUF · 可取消";
            await _models.ImportAsync(path, null, lease);
            EnsureCurrent(epoch, lease);
            var imported = await _models.GetStatusAsync(lease);
            EnsureCurrent(epoch, lease);
            ModelStatus = FormatModel(imported);
            Status = "本地语言模型已导入 · 源文件未移动";
            return true;
        }, ct);
    }, "模型导入失败 · 请检查兼容性、磁盘空间或稍后重试");

    [RelayCommand(CanExecute = nameof(CanOperate))]
    public Task RemoveModelAsync() => StartOperationAsync(async (ct, epoch) =>
    {
        if (!_dialogs.Confirm("仅删除已安装的助手语言模型，不删除导入源文件、抠图模型或个人知识。是否继续？",
            "删除助手语言模型")) return;
        await RunOnOwnerWithAssistantLeaseAsync(async lease =>
        {
            EnsureCurrent(epoch, lease);
            await _models.RemoveAsync(lease);
            EnsureCurrent(epoch, lease);
            var removed = await _models.GetStatusAsync(lease);
            EnsureCurrent(epoch, lease);
            ModelStatus = FormatModel(removed);
            Status = "语言模型已删除 · 可继续查看本地使用说明";
            return true;
        }, ct);
    }, "删除语言模型失败 · 请稍后重试");

    private Task<T> RunOnOwnerWithAssistantLeaseAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        _coordinator.RunAssistantAsync(lease =>
        {
            // The coordinator resumes queued leases on a pool thread. Editor access, dialogs and
            // bound properties must still run on the VM's owning WPF synchronization context.
            if (_ownerContext is null || ReferenceEquals(_ownerContext, SynchronizationContext.Current))
                return action(lease);
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ownerContext.Post(async _ =>
            {
                try
                {
                    lease.ThrowIfCancellationRequested();
                    completion.TrySetResult(await action(lease));
                }
                catch (OperationCanceledException) { completion.TrySetCanceled(lease); }
                catch (Exception exception) { completion.TrySetException(exception); }
            }, null);
            // The posted async boundary is fully represented by this task and awaited on shutdown.
            return completion.Task;
        }, ct);

    private Task StartOperationAsync(Func<CancellationToken, int, Task> action, string failure)
    {
        if (!CanOperate()) return Task.CompletedTask;
        _activeOperation = Track(SafeAsync(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _operationCancellation = cts;
            IsBusy = true;
            var epoch = _epoch;
            try { await action(cts.Token, epoch); }
            finally
            {
                if (ReferenceEquals(_operationCancellation, cts)) _operationCancellation = null;
                IsBusy = false;
            }
        }, failure));
        return _activeOperation;
    }

    private async Task StopOperationsAsync()
    {
        // General assistant shutdown/knowledge maintenance must not discard a model download.
        if (IsDownloadActive && _downloader is IResumableAssistantModelDownloader resumable)
        {
            try { await resumable.PauseAsync(); }
            catch { DownloadStatus = "暂停下载失败 · 正在停止传输并保留本地进度"; }
        }
        _epoch++;
        _operationCancellation?.Cancel();
        var active = _activeOperation;
        try { await _coordinator.CancelAssistantAsync(CancellationToken.None); }
        catch { Status = "停止助手资源失败 · 请等待当前操作退出后重试"; }
        await active;
    }

    private void QueuePreferencesSave()
    {
        _preferencesRevision++;
        var snapshot = new AssistantPreferences(IsEnabled, RememberHabits);
        _saveTail = SavePreferencesAfterAsync(_saveTail, snapshot);
    }

    private async Task SavePreferencesAfterAsync(Task previous, AssistantPreferences snapshot)
    {
        await previous;
        try { await _preferences.SaveAsync(snapshot, CancellationToken.None); }
        catch { Status = "助手设置保存失败 · 当前开关仍有效，重启可能恢复旧值"; }
    }

    private void EnsureCurrent(int epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_stopped || epoch != _epoch) throw new OperationCanceledException(ct);
    }

    private void AddMessage(string role, string text)
    {
        while (Messages.Count >= MaxMessages) Messages.RemoveAt(0);
        Messages.Add(new(role, AssistantPromptBuilder.Limit(text, MaxAnswerLength), DateTimeOffset.Now));
    }

    private async Task SafeAsync(Func<Task> action, string failure)
    {
        try { await action(); }
        catch (OperationCanceledException) { if (!_stopped && !_deleting) Status = "操作已取消 · 未自动修改参数"; }
        catch { if (!_stopped) Status = failure; } // Never surface private file paths from exception messages.
    }

    private Task Track(Task task)
    {
        lock (_tasks) _tasks.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_tasks) _tasks.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    public Task ShutdownAsync() => _shutdownTask ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        _stopped = true;
        // Persist a resumable checkpoint before cancelling the application's lifetime.
        if (IsDownloadActive && _downloader is IResumableAssistantModelDownloader resumable)
        {
            try { await resumable.PauseAsync(); }
            catch
            {
                DownloadStatus = "退出时暂停下载失败 · 请重新打开后检查下载状态";
                // Cancellation is a preserving stop; only DiscardAsync may abandon the checkpoint.
                _lifetime.Cancel();
            }
            await _activeOperation;
        }
        _lifetime.Cancel();
        NotifyCommands();
        await StopOperationsAsync();
        Task[] pending;
        lock (_tasks) pending = _tasks.ToArray();
        await Task.WhenAll(pending);
        await _saveTail; // Do not cancel queued settings writes or allow an older save to win.
        CurrentRequestProvider = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        if (_disposed) return;
        _disposed = true;
        _lifetime.Dispose();
        _dataGate.Dispose();
        // Injected services belong to DI and are deliberately not disposed here.
    }

    private static string FormatModel(AssistantModelStatus model) => (model.Installed
        ? $"已安装 · {model.SizeBytes / 1048576d:F0} MB · 本地 GGUF"
        : "未安装语言模型 · 使用本地说明（不是AI回答）") +
        (string.IsNullOrWhiteSpace(model.Description) ? "" : "\n" + AssistantPromptBuilder.Limit(model.Description, 300));
    private static string KindLabel(KnowledgeKind kind) => kind switch
    {
        KnowledgeKind.Habit => "习惯", KnowledgeKind.Feedback => "反馈",
        KnowledgeKind.Preference => "明确偏好", _ => "对话"
    };
}
