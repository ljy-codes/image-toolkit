using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.AI;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class LocalAiDiagnosticsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "private-user-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Os_version_is_numeric_and_does_not_assert_compatibility()
    {
        var report = await CheckAsync(new StatusOnlyManager(false));
        Assert.Contains($"系统版本：{Environment.OSVersion.Version}", report);
        Assert.Contains("不据此判断兼容性", report);
    }

    [Fact]
    public async Task Check_uses_known_status_only_and_report_is_allowlisted()
    {
        var manager = new StatusOnlyManager(true);
        var report = await CheckAsync(manager);
        Assert.Equal([AiModelManifest.HrMattingModelId], manager.Requests);
        Assert.Contains("安装标记有效", report);
        Assert.Contains("未发现", report);
        Assert.Contains("未加载", report);
        Assert.Contains("未验证", report);
        Assert.Contains("架构", report);
        Assert.Contains(".NET", report);
        Assert.Contains("3.1.0", report);
        Assert.DoesNotContain("private", report);
        Assert.DoesNotContain(".onnx", report);
        Assert.DoesNotContain(".dll", report);
        Assert.DoesNotContain(_directory, report);
    }

    [Fact]
    public async Task Presence_of_dummy_native_binary_is_not_a_successful_load()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "onnxruntime.dll"), "not a library");
        var report = await CheckAsync(new StatusOnlyManager(false));
        Assert.Contains("发现候选文件", report);
        Assert.Contains("不代表", report);
        Assert.Contains("缺失或安装标记无效", report);
    }

    [Fact]
    public async Task Status_failure_is_neutral_and_does_not_disclose_exception()
    {
        var report = await CheckAsync(new StatusOnlyManager(false) { Fail = true });
        Assert.Contains("无法读取", report);
        Assert.DoesNotContain("private", report);
        Assert.DoesNotContain("重装", report);
    }

    [Fact]
    public async Task Cancellation_is_not_reported_as_model_failure()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var manager = new StatusOnlyManager(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CheckAsync(manager, cancellation.Token));
        Assert.Empty(manager.Requests);
    }

    private async Task<string> CheckAsync(StatusOnlyManager manager, CancellationToken token = default)
    {
        var service = new LocalAiDiagnostics(manager, _directory, new Version(3, 1, 0));
        return (await service.CheckAsync(token)).ToPreviewText();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private sealed class StatusOnlyManager(bool installed) : IAiModelManager
    {
        public List<string> Requests { get; } = [];
        public bool Fail { get; init; }
        public Task<AiModelStatus> GetStatusAsync(string modelId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(modelId);
            if (Fail) throw new IOException(@"private-user\private-model.onnx");
            return Task.FromResult(new AiModelStatus("private-id", "private-name", 42, installed, "private-license"));
        }
        public Task InstallModelAsync(string id, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task<AiModelStatus> IdentifyLocalModelAsync(string path, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task ImportLocalModelAsync(string id, string path, IProgress<double>? progress, CancellationToken token) => throw new InvalidOperationException();
        public Task RemoveModelAsync(string id, CancellationToken token) => throw new InvalidOperationException();
        public Task<string> GetModelPathAsync(string id, CancellationToken token) => throw new InvalidOperationException("Weights must not be loaded.");
    }
}
