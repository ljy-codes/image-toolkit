using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.AI;

namespace ImageToolkit.App.Tests;

public sealed class AiBackgroundRemovalViewModelTests
{
    [Fact]
    public void Model_changes_are_disabled_during_image_processing()
    {
        var viewModel = new AiBackgroundRemovalViewModel(
            new ModelManager(), new Dialogs(), new Picker());
        viewModel.IsProcessing = true;
        Assert.False(viewModel.InstallModelCommand.CanExecute(null));
        Assert.False(viewModel.ImportLocalModelCommand.CanExecute(null));
        Assert.False(viewModel.RemoveModelCommand.CanExecute(null));
        viewModel.IsProcessing = false;
        Assert.True(viewModel.InstallModelCommand.CanExecute(null));
        Assert.True(viewModel.RemoveModelCommand.CanExecute(null));
    }

    [Fact]
    public async Task Install_requires_confirmation_with_download_details()
    {
        var manager = new ModelManager();
        var dialogs = new Dialogs { ConfirmResult = false };
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            dialogs,
            new Picker());

        await viewModel.InstallModelCommand.ExecuteAsync(null);

        Assert.Empty(manager.InstalledModels);
        Assert.Contains("MB", dialogs.LastConfirmation);
        Assert.Contains("Hugging Face", dialogs.LastConfirmation);
        Assert.Contains("ONNX 转换", dialogs.LastConfirmation);
        Assert.Contains("图片不会上传", dialogs.LastConfirmation);
        Assert.Contains("离线", dialogs.LastConfirmation);
    }

    [Fact]
    public async Task Active_install_can_be_cancelled()
    {
        var manager = new ModelManager { WaitForCancellation = true };
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker());

        var install = viewModel.InstallModelCommand.ExecuteAsync(null);
        await manager.InstallStarted.Task;

        viewModel.CancelInstallCommand.Execute(null);
        await install;

        Assert.True(manager.CancellationObserved);
        Assert.Contains("已取消", viewModel.Notice);
    }

    [Fact]
    public async Task Import_does_nothing_when_file_selection_is_cancelled()
    {
        var manager = new ModelManager();
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker());

        await viewModel.ImportLocalModelCommand.ExecuteAsync(null);

        Assert.Empty(manager.IdentifiedPaths);
        Assert.Empty(manager.ImportedModels);
    }

    [Fact]
    public async Task Import_identifies_and_installs_new_local_model()
    {
        var manager = new ModelManager();
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker { ModelPath = @"C:\Models\shared.onnx" });

        await viewModel.ImportLocalModelCommand.ExecuteAsync(null);

        Assert.Equal([@"C:\Models\shared.onnx"], manager.IdentifiedPaths);
        Assert.Equal(
            [(AiModelManifest.HrMattingModelId, @"C:\Models\shared.onnx")],
            manager.ImportedModels);
        Assert.Contains("本地文件导入", viewModel.Notice);
    }

    [Fact]
    public async Task Import_requires_confirmation_before_replacing_installed_model()
    {
        var manager = new ModelManager
        {
            LocalCandidate = new AiModelStatus(
                AiModelManifest.HrMattingModelId,
                "BiRefNet HR Matting 高精度模型",
                932_150_975,
                true,
                "MIT")
        };
        var dialogs = new Dialogs { ConfirmResult = false };
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            dialogs,
            new Picker { ModelPath = @"C:\Models\shared.onnx" });

        await viewModel.ImportLocalModelCommand.ExecuteAsync(null);

        Assert.Empty(manager.ImportedModels);
        Assert.Contains("BiRefNet HR Matting 高精度模型", dialogs.LastConfirmation);
        Assert.Contains("替换", dialogs.LastConfirmation);
    }

    [Fact]
    public async Task Import_replaces_installed_model_after_confirmation()
    {
        var manager = new ModelManager
        {
            LocalCandidate = new AiModelStatus(
                AiModelManifest.HrMattingModelId,
                "BiRefNet HR Matting 高精度模型",
                932_150_975,
                true,
                "MIT")
        };
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker { ModelPath = @"C:\Models\shared.onnx" });

        await viewModel.ImportLocalModelCommand.ExecuteAsync(null);

        Assert.Equal(
            [(AiModelManifest.HrMattingModelId, @"C:\Models\shared.onnx")],
            manager.ImportedModels);
    }

    [Fact]
    public async Task Active_local_import_can_be_cancelled()
    {
        var manager = new ModelManager { WaitForImportCancellation = true };
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker { ModelPath = @"C:\Models\shared.onnx" });

        var import = viewModel.ImportLocalModelCommand.ExecuteAsync(null);
        await manager.ImportStarted.Task;

        viewModel.CancelInstallCommand.Execute(null);
        await import;

        Assert.True(manager.CancellationObserved);
        Assert.Contains("已取消", viewModel.Notice);
    }

    [Fact]
    public async Task File_picker_failure_is_reported_without_starting_import()
    {
        var manager = new ModelManager();
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker { Failure = new IOException("模拟选择失败") });

        await viewModel.ImportLocalModelCommand.ExecuteAsync(null);

        Assert.Empty(manager.IdentifiedPaths);
        Assert.Contains("无法选择本地模型文件", viewModel.Notice);
        Assert.Contains("模拟选择失败", viewModel.Notice);
    }

    [Fact]
    public async Task Initialize_queries_only_the_single_hr_matting_model()
    {
        var manager = new ModelManager();
        var viewModel = new AiBackgroundRemovalViewModel(
            manager,
            new Dialogs(),
            new Picker());

        await viewModel.InitializeAsync(CancellationToken.None);

        Assert.Equal([AiModelManifest.HrMattingModelId], manager.StatusRequests);
        Assert.Contains("未安装", viewModel.ModelStatus);
    }

    private sealed class ModelManager : IAiModelManager
    {
        public List<string> InstalledModels { get; } = [];

        public List<string> IdentifiedPaths { get; } = [];

        public List<(string ModelId, string SourcePath)> ImportedModels { get; } = [];

        public List<string> StatusRequests { get; } = [];

        public TaskCompletionSource InstallStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ImportStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WaitForCancellation { get; init; }

        public bool WaitForImportCancellation { get; init; }

        public bool CancellationObserved { get; private set; }

        public AiModelStatus LocalCandidate { get; init; } =
            new(
                AiModelManifest.HrMattingModelId,
                "BiRefNet HR Matting 高精度模型",
                932_150_975,
                false,
                "MIT");

        public Task<AiModelStatus> GetStatusAsync(
            string modelId,
            CancellationToken cancellationToken)
        {
            StatusRequests.Add(modelId);
            return Task.FromResult(new AiModelStatus(
                modelId,
                "BiRefNet HR Matting 高精度模型",
                932_150_975,
                false,
                "MIT"));
        }

        public async Task InstallModelAsync(
            string modelId,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            InstalledModels.Add(modelId);
            InstallStarted.TrySetResult();
            if (!WaitForCancellation)
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CancellationObserved = true;
                throw;
            }
        }

        public Task<AiModelStatus> IdentifyLocalModelAsync(
            string sourcePath,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            IdentifiedPaths.Add(sourcePath);
            return Task.FromResult(LocalCandidate);
        }

        public async Task ImportLocalModelAsync(
            string modelId,
            string sourcePath,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            ImportedModels.Add((modelId, sourcePath));
            ImportStarted.TrySetResult();
            if (!WaitForImportCancellation)
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CancellationObserved = true;
                throw;
            }
        }

        public Task RemoveModelAsync(
            string modelId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<string> GetModelPathAsync(
            string modelId,
            CancellationToken cancellationToken) =>
            Task.FromResult(modelId);
    }

    private sealed class Dialogs : IUserDialogService
    {
        public bool ConfirmResult { get; init; } = true;

        public string LastConfirmation { get; private set; } = string.Empty;

        public void ShowMessage(string message, string title = "苏影枢")
        {
        }

        public bool Confirm(string message, string title = "苏影枢")
        {
            LastConfirmation = message;
            return ConfirmResult;
        }
    }

    private sealed class Picker : IDesktopFilePicker
    {
        public string? ModelPath { get; init; }

        public Exception? Failure { get; init; }

        public Task<IReadOnlyList<string>> PickFilesAsync() =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> PickFolderAsync() =>
            Task.FromResult<string?>(null);

        public Task<string?> PickConfigurationImportPathAsync() =>
            Task.FromResult<string?>(null);

        public Task<string?> PickConfigurationExportPathAsync(
            string suggestedFileName) =>
            Task.FromResult<string?>(null);

        public Task<string?> PickAiModelPathAsync() =>
            Failure is null
                ? Task.FromResult(ModelPath)
                : Task.FromException<string?>(Failure);
    }
}
