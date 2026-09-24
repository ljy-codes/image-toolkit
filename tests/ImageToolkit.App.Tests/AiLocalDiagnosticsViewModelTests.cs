using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Assistant.Inference;

namespace ImageToolkit.App.Tests;

public sealed class AiLocalDiagnosticsViewModelTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ai-diagnostic-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Initialization_never_collects_or_exports_diagnostics()
    {
        var checks = new Checks();
        var picker = new Picker();
        var vm = Create(checks, picker);
        await vm.InitializeAsync(CancellationToken.None);
        Assert.Equal("", Preview(vm));
        Assert.False(Command(vm, "ExportDiagnosticsCommand").CanExecute(null));
        Assert.Equal(0, checks.Calls);
        Assert.Equal(0, picker.Calls);
    }

    [Fact]
    public async Task Direct_export_before_check_does_not_open_picker_or_collect()
    {
        var checks = new Checks();
        var picker = new Picker();
        var vm = Create(checks, picker);
        await Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(0, checks.Calls);
        Assert.Equal(0, picker.Calls);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task User_check_previews_then_explicit_save_exports_exact_preview()
    {
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, "report.txt");
        var checks = new Checks();
        var picker = new Picker { Path = destination };
        var vm = Create(checks, picker);
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(1, checks.Calls);
        Assert.Equal(0, picker.Calls);
        Assert.False(File.Exists(destination));
        Assert.Contains("未加载", Preview(vm));
        await Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(1, picker.Calls);
        Assert.Equal(Preview(vm), await File.ReadAllTextAsync(destination));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Cancelled_save_does_not_write_any_file()
    {
        var picker = new Picker();
        var vm = Create(new Checks(), picker);
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(1, picker.Calls);
        Assert.False(Directory.Exists(_directory));
        Assert.False(vm.IsBusy);
        Assert.NotEmpty(Preview(vm));
    }

    [Fact]
    public async Task Shutdown_cancels_check_and_waits_for_cleanup()
    {
        var checks = new Checks { Wait = true };
        var vm = Create(checks, new Picker());
        var running = Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await checks.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        Assert.False(vm.InstallModelCommand.CanExecute(null));
        Assert.False(Command(vm, "ExportDiagnosticsCommand").CanExecute(null));
        await vm.CancelActiveInstallAsync();
        await running;
        Assert.False(vm.IsBusy);
        Assert.True(checks.Cancelled);
        Assert.Equal("", Preview(vm));
        Assert.True(Command(vm, "CheckDiagnosticsCommand").CanExecute(null));
    }

    [Fact]
    public async Task Image_priority_cancels_diagnostic_check()
    {
        var coordinator = new AssistantResourceCoordinator();
        var checks = new Checks { Wait = true };
        var vm = Create(checks, new Picker(), coordinator);
        var running = Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await checks.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var image = await coordinator.AcquireImagePriorityAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await running;
        Assert.True(checks.Cancelled);
        Assert.False(vm.IsBusy);
        Assert.Equal("", Preview(vm));
    }

    [Fact]
    public async Task Image_preemption_discards_a_late_result_even_if_checker_ignores_cancellation()
    {
        var coordinator = new AssistantResourceCoordinator();
        var checks = new Checks { Wait = true, IgnoreCancellation = true };
        var vm = Create(checks, new Picker(), coordinator);
        var running = Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await checks.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var image = await coordinator.AcquireImagePriorityAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await running;
        Assert.Equal("", Preview(vm));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Active_image_work_defers_check_without_collecting()
    {
        var coordinator = new AssistantResourceCoordinator();
        using var image = await coordinator.AcquireImagePriorityAsync(CancellationToken.None);
        var checks = new Checks();
        var vm = Create(checks, new Picker(), coordinator);
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(0, checks.Calls);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Shutdown_during_picker_never_exports_late_selection()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "report.txt");
        var picker = new Picker { Wait = true };
        var vm = Create(new Checks(), picker);
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        var exporting = Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        await picker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsBusy);
        await vm.CancelActiveInstallAsync().WaitAsync(TimeSpan.FromSeconds(5));
        picker.Selection.TrySetResult(path);
        await exporting;
        Assert.False(File.Exists(path));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Failed_recheck_clears_stale_report_and_does_not_show_raw_error()
    {
        var checks = new Checks();
        var vm = Create(checks, new Picker());
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        Assert.NotEmpty(Preview(vm));
        checks.Fail = true;
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal("", Preview(vm));
        Assert.DoesNotContain("private", vm.Notice);
        Assert.False(Command(vm, "ExportDiagnosticsCommand").CanExecute(null));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Busy_check_rejects_second_check_and_export_even_if_invoked_directly()
    {
        var checks = new Checks { Wait = true };
        var picker = new Picker();
        var vm = Create(checks, picker);
        var running = Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await checks.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        Assert.Equal(1, checks.Calls);
        Assert.Equal(0, picker.Calls);
        await vm.CancelActiveInstallAsync();
        Assert.True(checks.Cancelled);
        Assert.False(vm.IsBusy);
        await running;
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Failed_export_is_sanitized_and_leaves_no_temporary_report()
    {
        Directory.CreateDirectory(_directory);
        var vm = Create(new Checks(), new Picker { Path = _directory });
        await Command(vm, "CheckDiagnosticsCommand").ExecuteAsync(null);
        await Command(vm, "ExportDiagnosticsCommand").ExecuteAsync(null);
        Assert.DoesNotContain(_directory, vm.Notice);
        Assert.Contains("未保存", vm.Notice);
        Assert.Empty(Directory.EnumerateFiles(_directory));
        Assert.False(vm.IsBusy);
    }

    private static AiBackgroundRemovalViewModel Create(
        Checks checks, Picker picker, IAssistantResourceCoordinator? coordinator = null) =>
        new(new ModelManager(), new Dialogs(), picker, checks, coordinator);

    private static IAsyncRelayCommand Command(AiBackgroundRemovalViewModel vm, string name)
    {
        var property = vm.GetType().GetProperty(name);
        Assert.NotNull(property);
        return Assert.IsAssignableFrom<IAsyncRelayCommand>(property.GetValue(vm));
    }

    private static string Preview(AiBackgroundRemovalViewModel vm)
    {
        var property = vm.GetType().GetProperty("DiagnosticPreview");
        Assert.NotNull(property);
        return Assert.IsType<string>(property.GetValue(vm));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private sealed class Checks : IAiLocalDiagnostics
    {
        public int Calls { get; private set; }
        public bool Wait { get; init; }
        public bool IgnoreCancellation { get; init; }
        public bool Fail { get; set; }
        public bool Cancelled { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AiLocalDiagnosticReport> CheckAsync(CancellationToken token)
        {
            Calls++;
            Started.TrySetResult();
            if (Wait)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    if (!IgnoreCancellation) throw;
                }
            }
            if (Fail) throw new IOException(@"private-user\private-model.onnx");
            return new(new Version(3, 1), new Version(10, 0), Architecture.X64,
                Architecture.X64, true, AiNativeBinaryCheck.CandidatePresent,
                AiModelInstallationCheck.InstalledMarkerValid);
        }
    }

    private sealed class Picker : IDesktopFilePicker
    {
        public string? Path { get; init; }
        public bool Wait { get; init; }
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Selection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> PickAiDiagnosticExportPathAsync()
        {
            Calls++;
            Started.TrySetResult();
            return Wait ? Selection.Task : Task.FromResult(Path);
        }
        public Task<IReadOnlyList<string>> PickFilesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickConfigurationImportPathAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickConfigurationExportPathAsync(string name) => Task.FromResult<string?>(null);
        public Task<string?> PickAiModelPathAsync() => Task.FromResult<string?>(null);
    }

    private sealed class Dialogs : IUserDialogService
    {
        public void ShowMessage(string message, string title = "苏影枢") { }
        public bool Confirm(string message, string title = "苏影枢") => false;
    }

    private sealed class ModelManager : IAiModelManager
    {
        public Task<AiModelStatus> GetStatusAsync(string id, CancellationToken token) =>
            Task.FromResult(new AiModelStatus(id, "model", 0, false, "MIT"));
        public Task InstallModelAsync(string id, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task<AiModelStatus> IdentifyLocalModelAsync(string path, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task ImportLocalModelAsync(string id, string path, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task RemoveModelAsync(string id, CancellationToken token) => throw new InvalidOperationException();
        public Task<string> GetModelPathAsync(string id, CancellationToken token) => throw new InvalidOperationException();
    }
}
