using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.App.ViewModels;

public sealed partial class AssistantViewModel
{
    [ObservableProperty] private bool _isDownloadActive;
    [ObservableProperty] private bool _hasPendingDownload;
    [ObservableProperty] private string _downloadStatus = "";
    [ObservableProperty] private int _selectedAssistantTab;
    private bool _downloadControlBusy, _downloadCleanupFailed;
    private int _downloadGeneration;

    public bool ShowDownloadControls => IsDownloadActive || HasPendingDownload || _downloadCleanupFailed;
    public bool ShowGeneralCancel => IsBusy && !IsDownloadActive;
    public string DownloadActionText => HasPendingDownload ? "继续下载" : "一键下载推荐模型";
    public string CloseActionText => IsDownloadActive ? "下载最小化" : "关闭";

    partial void OnIsDownloadActiveChanged(bool value) => DownloadStateChanged();
    partial void OnHasPendingDownloadChanged(bool value) => DownloadStateChanged();
    private void DownloadStateChanged()
    {
        OnPropertyChanged(nameof(ShowDownloadControls));
        OnPropertyChanged(nameof(ShowGeneralCancel));
        OnPropertyChanged(nameof(DownloadActionText));
        OnPropertyChanged(nameof(CloseActionText));
        NotifyCommands();
    }

    private bool CanPauseDownload() => !_stopped && !_downloadControlBusy && IsDownloadActive &&
        _downloader is IResumableAssistantModelDownloader;
    private bool CanCancelDownload() => !_stopped && !_downloadControlBusy && ShowDownloadControls &&
        _downloader is IResumableAssistantModelDownloader;
    private void NotifyDownloadCommands()
    {
        PauseDownloadCommand.NotifyCanExecuteChanged();
        CancelDownloadCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void MinimizeDownload() => IsOpen = false;
    [RelayCommand] private void OpenDownload()
    {
        if (_stopped) return;
        SelectedAssistantTab = 2;
        IsOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    public Task DownloadModelAsync()
    {
        if (!CanDownload()) return Task.CompletedTask;
        return StartOperationAsync(async (ct, epoch) =>
        {
            if (!_dialogs.Confirm(
                (HasPendingDownload ? "继续联网下载" : "将联网从官方来源下载") +
                " Qwen3-4B Q4_K_M 语言模型（约 2.5 GB）。\n\n" +
                "请预留约 5 GB 空间及余量，用于暂存、校验和导入。校验成功后替换当前唯一语言模型，" +
                "不删除个人知识或抠图模型。\n\n停止下载会保留进度；取消下载会清理暂存；最小化不停止下载。" +
                "退出软件会暂停，下次由你点击继续。\n\n" +
                "仅模型下载联网，不发送图片、问题或个人知识；问答仍在本机运行。是否继续？",
                HasPendingDownload ? "继续下载语言模型" : "下载语言模型"))
                return;
            EnsureCurrent(epoch, ct);
            var generation = ++_downloadGeneration;
            IsDownloadActive = true;
            _downloadCleanupFailed = false;
            SetDownloadStatus(HasPendingDownload ? "正在准备继续下载…" : "正在准备模型下载…");
            var operation = _operationCancellation;
            var progress = new Progress<string>(text =>
            {
                if (!_stopped && IsDownloadActive && generation == _downloadGeneration &&
                    !ct.IsCancellationRequested && ReferenceEquals(operation, _operationCancellation))
                    SetDownloadStatus(text);
            });
            try
            {
                // Network transfer holds no inference/image lease. The downloader coordinates
                // only final import, so minimizing cannot block image processing.
                await _downloader!.DownloadAsync(progress, ct);
                if (!_stopped)
                {
                    ModelStatus = FormatModel(await _models.GetStatusAsync(CancellationToken.None));
                    SetDownloadStatus("语言模型下载完成并已校验导入 · 问答仍完全离线");
                }
            }
            catch (OperationCanceledException)
            {
                if (!_stopped) SetDownloadStatus("下载已停止 · 正在确认本地进度");
            }
            catch (AssistantModelResumeNotSupportedException)
            {
                if (!_stopped)
                    SetDownloadStatus("下载源暂不支持续传，进度已保留 · 可重试或取消后重新下载");
            }
            catch (AssistantModelDownloadCleanupException)
            {
                _downloadCleanupFailed = true;
                if (!_stopped)
                {
                    ModelStatus = "模型状态待核验 · 下载暂存清理未完成";
                    SetDownloadStatus("下载暂存清理未完成 · 请点击取消下载重试清理；已安装模型不会删除");
                }
            }
            catch
            {
                if (!_stopped) SetDownloadStatus("模型下载失败 · 可继续重试或取消下载，不影响已安装模型");
            }
            finally
            {
                ++_downloadGeneration; // Suppress already queued reports before state inspection.
                IsDownloadActive = false;
                await RefreshPendingDownloadAsync(CancellationToken.None);
                if (!_stopped && HasPendingDownload && DownloadStatus.StartsWith("下载已停止"))
                    SetDownloadStatus(PausedDownloadText);
                DownloadStateChanged();
            }
        }, "模型下载失败 · 请检查网络、磁盘空间后重试");
    }

    private string PausedDownloadText = "下载已暂停 · 点击继续下载";
    private async Task<bool> RefreshPendingDownloadAsync(CancellationToken ct, bool showPausedStatus = false)
    {
        if (_downloader is not IResumableAssistantModelDownloader resumable) return true;
        var generation = _downloadGeneration;
        try
        {
            var pending = await resumable.GetPendingAsync(ct);
            if (generation != _downloadGeneration) return false;
            HasPendingDownload = pending is not null;
            if (pending is not null)
            {
                var percent = pending.TotalBytes > 0
                    ? Math.Clamp((int)(100d * pending.DownloadedBytes / pending.TotalBytes), 0, 100) : 0;
                PausedDownloadText = $"下载已暂停：{percent}% · 点击继续下载";
                if (showPausedStatus && !_stopped) SetDownloadStatus(PausedDownloadText);
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            _downloadCleanupFailed = true;
            if (!_stopped) SetDownloadStatus("本地下载进度读取失败 · 请取消下载清理后重试");
            DownloadStateChanged();
            return false;
        }
    }

    private void SetDownloadStatus(string text)
    {
        DownloadStatus = text;
        Status = text;
    }

    [RelayCommand(CanExecute = nameof(CanPauseDownload))]
    public Task PauseDownloadAsync() => CanPauseDownload()
        ? Track(ControlDownloadAsync(discard: false)) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    public Task CancelDownloadAsync() => CanCancelDownload()
        ? Track(ControlDownloadAsync(discard: true)) : Task.CompletedTask;

    private async Task ControlDownloadAsync(bool discard)
    {
        var resumable = (IResumableAssistantModelDownloader)_downloader!;
        _downloadControlBusy = true;
        ++_downloadGeneration;
        NotifyCommands();
        SetDownloadStatus(discard ? "正在取消下载并清理暂存…" : "正在停止下载并保存进度…");
        try
        {
            var active = IsDownloadActive ? _activeOperation : Task.CompletedTask;
            if (discard) await resumable.DiscardAsync(CancellationToken.None);
            else await resumable.PauseAsync();
            await active;
            if (!await RefreshPendingDownloadAsync(CancellationToken.None)) return;
            _downloadCleanupFailed = false;
            if (!_stopped)
                SetDownloadStatus(discard ? "下载已取消 · 下载暂存和续传记录已清理" :
                    HasPendingDownload ? PausedDownloadText : "下载任务已结束 · 无待续传数据");
        }
        catch
        {
            _downloadCleanupFailed = true;
            if (!_stopped) SetDownloadStatus(discard
                ? "下载清理失败 · 请重试取消下载，未删除已安装模型"
                : "下载暂停失败 · 请检查下载状态后重试");
        }
        finally
        {
            _downloadControlBusy = false;
            DownloadStateChanged();
        }
    }
}
