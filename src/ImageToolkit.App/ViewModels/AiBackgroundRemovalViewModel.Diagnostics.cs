using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.ViewModels;

public sealed partial class AiBackgroundRemovalViewModel
{
    private readonly IAiLocalDiagnostics _diagnostics;
    private readonly IAssistantResourceCoordinator? _resourceCoordinator;
    private AiLocalDiagnosticReport? _diagnosticReport;
    private bool _diagnosticsShutdown;

    // Read-only: export cannot accidentally include UI-edited or arbitrary free-form text.
    public string DiagnosticPreview => _diagnosticReport?.ToPreviewText() ?? "";

    /// <summary>Seal new diagnostic work before awaiting any application shutdown cleanup.</summary>
    public async Task ShutdownDiagnosticsAsync()
    {
        _diagnosticsShutdown = true;
        CheckDiagnosticsCommand.NotifyCanExecuteChanged();
        ExportDiagnosticsCommand.NotifyCanExecuteChanged();
        await CancelActiveInstallAsync();
    }

    private bool CanCheckDiagnostics() => !_diagnosticsShutdown && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheckDiagnostics))]
    private Task CheckDiagnosticsAsync()
    {
        if (!CanCheckDiagnostics()) return Task.CompletedTask;
        if (_resourceCoordinator?.IsImageWorkActive == true)
        {
            Notice = "图片任务优先，请在图片处理结束后再主动运行本机检查。";
            return Task.CompletedTask;
        }

        SetDiagnosticReport(null);
        Notice = "正在进行本机检查；不联网、不加载推理权重。";
        return StartDiagnosticOperationAsync(async token =>
        {
            var report = _resourceCoordinator is null
                ? await CheckWithCancellationAsync(token)
                : await _resourceCoordinator.RunAssistantAsync(CheckWithCancellationAsync, token);
            token.ThrowIfCancellationRequested();
            SetDiagnosticReport(report);
            Notice = "本机检查完成，请先查看报告预览；尚未保存任何报告。";
        }, "本机检查已取消；未生成报告。", "本机检查未完成；未生成报告，可稍后重试。");
    }

    private async Task<AiLocalDiagnosticReport> CheckWithCancellationAsync(CancellationToken token)
    {
        // GetStatusAsync can contain synchronous metadata I/O. Keep it off the UI thread.
        var report = await Task.Run(() => _diagnostics.CheckAsync(token), token).ConfigureAwait(false);
        // The image-priority token may be cancelled even when the caller's token is not.
        token.ThrowIfCancellationRequested();
        return report;
    }

    [RelayCommand(CanExecute = nameof(CanExportDiagnostics))]
    private Task ExportDiagnosticsAsync()
    {
        if (!CanExportDiagnostics()) return Task.CompletedTask;
        var content = DiagnosticPreview;
        return StartDiagnosticOperationAsync(async token =>
        {
            var path = await _filePicker.PickAiDiagnosticExportPathAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                Notice = "已取消保存报告。";
                return;
            }

            await SaveDiagnosticReportAsync(path, content, token);
            Notice = "已将预览中的白名单报告保存到所选位置。";
        }, "已取消保存报告。", "诊断报告未保存，请检查所选位置是否可写后重试。");
    }

    private bool CanExportDiagnostics() => CanCheckDiagnostics() && _diagnosticReport is not null;

    private Task StartDiagnosticOperationAsync(
        Func<CancellationToken, Task> action, string cancelledNotice, string failureNotice)
    {
        if (!CanCheckDiagnostics()) return Task.CompletedTask;
        var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        IsBusy = true;
        var task = RunDiagnosticOperationAsync(action, cancellation, cancelledNotice, failureNotice);
        _activeOperationTask = task;
        return task;
    }

    private async Task RunDiagnosticOperationAsync(
        Func<CancellationToken, Task> action, CancellationTokenSource cancellation,
        string cancelledNotice, string failureNotice)
    {
        try
        {
            // Register the task before any synchronous native picker can open a modal loop.
            await Task.Yield();
            cancellation.Token.ThrowIfCancellationRequested();
            await action(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Notice = cancelledNotice;
        }
        catch (Exception)
        {
            // Exceptions can contain usernames/paths; diagnostics UI never copies them.
            Notice = failureNotice;
        }
        finally
        {
            _operationCancellation = null;
            cancellation.Dispose();
            IsBusy = false;
        }
    }

    private void SetDiagnosticReport(AiLocalDiagnosticReport? report)
    {
        _diagnosticReport = report;
        OnPropertyChanged(nameof(DiagnosticPreview));
        ExportDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private static async Task SaveDiagnosticReportAsync(
        string path, string content, CancellationToken token)
    {
        // Write alongside the explicit destination, then commit. Cancellation/failure before
        // commit must not truncate an existing user-selected report.
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!,
            $".ai-diagnostic-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, content, new UTF8Encoding(false), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
