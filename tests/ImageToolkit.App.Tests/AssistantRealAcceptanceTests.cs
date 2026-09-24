using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Assistant;
using ImageToolkit.Infrastructure.Assistant.Inference;
using ImageToolkit.Infrastructure.Assistant.Knowledge;
using ImageToolkit.Infrastructure.Assistant.Models;

namespace ImageToolkit.App.Tests;

[CollectionDefinition("Assistant real acceptance", DisableParallelization = true)]
public sealed class AssistantRealAcceptanceCollection;

/// <summary>Opt-in at discovery; unset any required variable to disable all real model/file activity.</summary>
public sealed class AssistantRealAcceptanceFactAttribute : FactAttribute
{
    public AssistantRealAcceptanceFactAttribute()
    {
        var missing = new[] { "MODEL", "WORKER", "REPORT" }
            .Where(suffix => string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("IMAGE_TOOLKIT_ASSISTANT_" + suffix)));
        var names = string.Join(", ", missing);
        if (names.Length != 0)
            Skip = "Real acceptance requires explicit IMAGE_TOOLKIT_ASSISTANT_{MODEL,WORKER,REPORT}; missing: " + names;
    }
}

/// <summary>
/// MODEL = existing local GGUF; WORKER = existing complete published worker's exe;
/// REPORT = new local .json file (existing reports are never overwritten).
/// Does not download, use production user data, or process any images.
/// Only the dialog and picker are fakes; the worker adapter forwards the real protocol unchanged.
/// </summary>
[Collection("Assistant real acceptance")]
public sealed class AssistantRealAcceptanceTests
{
    [AssistantRealAcceptanceFact]
    [Trait("Category", "RealAcceptance")]
    public async Task Real_import_and_product_questions_produce_Chinese_answers_for_manual_review()
    {
        var sourcePath = LocalPath(Required("MODEL"));
        var workerPath = LocalPath(Required("WORKER"));
        var reportPath = LocalPath(Required("REPORT"));
        Assert.True(File.Exists(sourcePath), "MODEL must point to an existing local GGUF.");
        Assert.Equal(".gguf", Path.GetExtension(sourcePath).ToLowerInvariant());
        Assert.True(File.Exists(workerPath), "WORKER must point to an existing complete worker distribution.");
        Assert.Equal(".exe", Path.GetExtension(workerPath).ToLowerInvariant());
        Assert.Equal(".json", Path.GetExtension(reportPath).ToLowerInvariant());
        Assert.False(File.Exists(reportPath), "REPORT already exists; choose a new report file.");

        var owner = Guid.NewGuid().ToString("N");
        var tempParent = LocalPath(Path.GetTempPath());
        var root = Path.Combine(tempParent, "ImageToolkitAssistantAcceptance-" + owner);
        Assert.False(Directory.Exists(root));
        foreach (var externalPath in new[] { sourcePath, workerPath, reportPath })
            Assert.False(IsInside(externalPath, root), "Inputs/report must be outside the owned temporary directory.");

        var report = new AcceptanceReport();
        var factory = new ReportingWorkerFactory(workerPath);
        AssistantViewModel? vm = null;
        Exception? testFailure = null;
        var createdRoot = false;
        try
        {
            // Keep the original read-locked throughout import/inference/cleanup on Windows.
            // This also makes the source-preservation check stronger than File.Exists alone.
            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            report.SourceBytes = source.Length;
            report.SourceSha256 = Convert.ToHexString(await SHA256.HashDataAsync(source));
            Assert.True(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace >
                source.Length + 128L * 1024 * 1024, "Not enough local space for a temporary model copy.");

            Directory.CreateDirectory(root);
            createdRoot = true;
            await File.WriteAllTextAsync(Path.Combine(root, "acceptance-owner.txt"), owner);
            var models = new AssistantModelManager(Path.Combine(root, "models"));
            var knowledge = new SqliteKnowledgeStore(Path.Combine(root, "knowledge"));
            var preferences = new JsonAssistantPreferencesStore(Path.Combine(root, "settings"));
            var resources = new AssistantResourceCoordinator();
            var engine = new OfflineAssistantEngine(models.GetModelPathAsync, factory, TimeSpan.FromMinutes(5));
            vm = new AssistantViewModel(knowledge, engine, models, resources, preferences,
                new AcceptanceDialogs(), new AcceptancePicker(sourcePath));
            await vm.InitializeAsync();
            Assert.False(vm.IsEnabled);
            Assert.False(vm.RememberHabits);
            vm.IsEnabled = true;
            vm.IsOpen = true;
            await vm.ImportModelAsync();

            report.ImportedModel = await models.GetStatusAsync(default);
            Assert.True(report.ImportedModel.Installed, $"Import failed: {vm.Status} / {vm.ModelStatus}");
            Assert.Equal(report.SourceBytes, report.ImportedModel.SizeBytes);
            Assert.Equal(report.SourceSha256, report.ImportedModel.Sha256);
            var importedPath = await models.GetModelPathAsync(default);
            Assert.True(IsInside(importedPath, root));
            Assert.NotEqual(sourcePath, importedPath);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "models"), "*.gguf"));

            var request = ProcessingRequest.Default with
            {
                Compression = ProcessingRequest.Default.Compression with { TargetBytes = 500L * 1024 },
                Output = ProcessingRequest.Default.Output with { Format = OutputImageFormat.Jpeg }
            };
            vm.CurrentRequestProvider = () => request;
            await AskAndRecordAsync(vm, factory, report, "compression_500K",
                "我把压缩目标设置为500K，但照片压缩后提示未达标、没有输出文件。为什么会这样？怎样调整才能兼顾清晰度？");

            request = request with
            {
                Background = request.Background with { Mode = BackgroundMode.Transparent }
            };
            await AskAndRecordAsync(vm, factory, report, "transparent_background",
                "我选择了透明背景，输出格式还是JPEG，使用新文件输出。最终会是什么格式？为什么？我应该如何检查结果？");

            const string preference = "我的商品图优先保留透明背景和细小文字清晰度，宁可放宽体积限制，也不要覆盖原图。";
            vm.PreferenceText = preference;
            await vm.SavePreferenceAsync();
            var saved = await knowledge.ReadAsync(null, 100, default);
            Assert.Contains(saved, entry => entry.Kind == KnowledgeKind.Preference && entry.Text.Contains(preference));
            await AskAndRecordAsync(vm, factory, report, "personal_preference",
                "请结合我已保存的个人偏好，建议商品图的压缩、背景与输出设置，并说明需要我人工确认什么。",
                preference);

            await AskAndRecordAsync(vm, factory, report, "temporary_fixed_limit",
                "本次不允许放宽体积限制，不要覆盖原图。压缩失败后该如何取舍？");
            Assert.Contains("不放宽体积上限", report.Questions[^1].Answer);
            Assert.DoesNotContain("压缩建议：可人工放宽", report.Questions[^1].Answer);
            Assert.DoesNotContain(await knowledge.ReadAsync(null, 100, default),
                entry => entry.Kind == KnowledgeKind.Preference && entry.Text.Contains("本次不允许"));

            // Real native process + real coordinator: image work cannot acquire its lease
            // until the cancelled worker has actually exited.
            var beforePreemption = factory.Workers.Count;
            var generating = resources.RunAssistantAsync(
                ct => engine.GenerateAsync(
                    AssistantPromptBuilder.Build("请详细说明压缩、尺寸、背景与格式设置。", null, []), ct),
                CancellationToken.None);
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                while (factory.Workers.Count == beforePreemption)
                    await Task.Delay(20, limit.Token);
                await Task.Delay(500, limit.Token);
                using var priority = await resources.AcquireImagePriorityAsync(limit.Token);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generating);
                Assert.True(factory.Workers[^1].KillRequested);
                Assert.True(factory.Workers[^1].ExitConfirmed);
                report.ImagePreemptionPassed = true;
            }
            await AskAndRecordAsync(vm, factory, report, "after_preemption",
                "PNG格式能保留透明背景吗？只用一句话回答。");

            Assert.True(File.Exists(sourcePath));
            Assert.Equal(report.SourceBytes, new FileInfo(sourcePath).Length);
            report.SourcePreserved = true;
            await vm.ShutdownAsync();
            var persisted = await preferences.LoadAsync(default);
            Assert.True(persisted.Enabled);
            Assert.False(persisted.RememberHabits);
            Assert.InRange(factory.Workers.Count, 6, 11); // Five answers, at most one repair each, plus preemption.
            Assert.All(factory.Workers, worker => Assert.True(worker.ExitConfirmed, "Worker exit was not confirmed."));
            report.Passed = true;
        }
        catch (Exception exception)
        {
            testFailure = exception;
            report.Failure = exception.ToString();
            throw;
        }
        finally
        {
            // Always finish native work before touching model files. Never kill other processes.
            try { if (vm is not null) await vm.ShutdownAsync(); }
            catch (Exception exception) { report.CleanupErrors.Add("VM shutdown: " + exception); }
            foreach (var worker in factory.Workers.Where(worker => !worker.ExitConfirmed))
            {
                try { await worker.StopAndWaitAsync(); }
                catch (Exception exception) { report.CleanupErrors.Add("Worker cleanup: " + exception); }
            }
            report.Workers = factory.Workers.Select(worker => new WorkerResult(
                worker.RequestPrompt, worker.Response, worker.ExitConfirmed, worker.KillRequested)).ToArray();
            if (createdRoot && factory.Workers.All(worker => worker.ExitConfirmed))
            {
                try { DeleteOwnedDirectory(root, tempParent, owner); report.TemporaryDirectoryRemoved = true; }
                catch (Exception exception) { report.CleanupErrors.Add("Temporary directory cleanup: " + exception); }
            }
            report.Passed &= report.CleanupErrors.Count == 0 && report.TemporaryDirectoryRemoved;
            report.FinishedUtc = DateTimeOffset.UtcNow;
            LocalPath(reportPath); // Recheck before writing; report is deliberately outside the cleanup root.
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            await using (var output = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, report, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
            if (testFailure is null)
                Assert.True(report.Passed, "Acceptance cleanup failed; inspect the JSON report.");
        }
    }

    private static async Task AskAndRecordAsync(AssistantViewModel vm, ReportingWorkerFactory factory,
        AcceptanceReport report, string scenario, string question, string? expectedPreference = null)
    {
        var result = new QuestionResult { Scenario = scenario, Question = question };
        report.Questions.Add(result);
        var messageCount = vm.Messages.Count;
        var workerCount = factory.Workers.Count;
        var stopwatch = Stopwatch.StartNew();
        vm.Question = question;
        try
        {
            await vm.AskAsync().WaitAsync(TimeSpan.FromMinutes(11));
            result.Status = vm.Status;
            var replies = vm.Messages.Skip(messageCount).Where(message => message.Role != "我").ToArray();
            result.Answer = string.Join("\n", replies.Select(message => message.Text));
            Assert.InRange(factory.Workers.Count - workerCount, 1, 2);
            var worker = factory.Workers[^1];
            using (var response = JsonDocument.Parse(worker.Response))
            using (var draft = JsonDocument.Parse(response.RootElement.GetProperty("Answer").GetString()!))
            {
                // Validate actual native model output, not just Chinese program-owned display text.
                Assert.Equal(6, draft.RootElement.EnumerateObject().Count());
                Assert.Contains(draft.RootElement.GetProperty("analysis").GetString(),
                    new[] { "unknown", "compression_tradeoff", "strict_size_limit", "transparency_format",
                        "model_runtime", "model_missing", "edge_quality", "resize_detail",
                        "metadata_privacy", "preference_tradeoff" });
            }
            result.Prompt = worker.RequestPrompt;
            Assert.Contains(AssistantPromptBuilder.ProductManual, result.Prompt);
            Assert.Contains(question, result.Prompt);
            if (expectedPreference is not null) Assert.Contains(expectedPreference, result.Prompt);
            Assert.True(worker.ExitConfirmed);
            var answer = Assert.Single(replies);
            Assert.Equal("离线助手", answer.Role);
            Assert.True(answer.HasEvidence);
            result.EvidenceDetails = answer.EvidenceDetails!;
            Assert.Contains(AssistantPromptBuilder.ProductManual, result.EvidenceDetails);
            if (expectedPreference is not null)
            {
                Assert.Contains(expectedPreference, result.EvidenceDetails);
                Assert.Contains("不覆盖原图", answer.Text);
                Assert.Contains("可放宽", answer.Text);
                Assert.Contains("PNG", answer.Text); // The saved preference and question explicitly ask about background.
                Assert.DoesNotContain("保持体积上限进行预览", answer.Text);
                Assert.DoesNotContain("1024 K", answer.Text);
                Assert.DoesNotContain("确保", answer.Text);
            }
            // Exclude the VM's fixed Chinese disclaimer: it must not make an English/empty model
            // response pass the Chinese-answer assertion.
            var singleSentence = AssistantAnswerPresentation.IsSingleSentence(question);
            var suffix = singleSentence
                ? "；建议需人工确认，助手不会自动修改参数。"
                : "\n建议需人工确认；助手不会自动修改参数。";
            Assert.EndsWith(suffix, answer.Text);
            var generated = answer.Text[..^suffix.Length];
            Assert.InRange(answer.Text.Length, 1, 400);
            if (singleSentence) Assert.DoesNotContain("\n", answer.Text);
            if (scenario == "compression_500K") Assert.DoesNotContain("PNG", generated);
            if (scenario is "transparent_background" or "after_preemption")
                Assert.DoesNotContain("放宽", generated);
            Assert.False(string.IsNullOrWhiteSpace(generated));
            Assert.True(generated.Count(character => character is >= '\u3400' and <= '\u9fff') >= 4,
                "The generated answer itself must contain Chinese, not only the VM disclaimer.");
            Assert.DoesNotContain("本地使用说明", generated);
            Assert.DoesNotContain("不是AI回答", generated);
            Assert.DoesNotContain("<think", generated.ToLowerInvariant());
            Assert.DoesNotContain("</think", generated.ToLowerInvariant());
            Assert.DoesNotContain("<|", generated);
            result.Passed = true; // Semantic correctness remains a manual acceptance decision.
        }
        catch (Exception exception) { result.Failure = exception.ToString(); throw; }
        finally { result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds; }
    }

    // Reusable no-GUI seams. Everything behind them is the actual application implementation.
    public sealed class AcceptanceDialogs : IUserDialogService
    {
        public bool Confirm(string message, string title = "苏影枢") => true;
        public void ShowMessage(string message, string title = "苏影枢") { }
    }

    public sealed class AcceptancePicker(string modelPath) : IAssistantFilePicker
    {
        public Task<string?> PickModelPathAsync() => Task.FromResult<string?>(modelPath);
    }

    private sealed class ReportingWorkerFactory(string workerPath) : IAssistantWorkerProcessFactory
    {
        public List<ReportingWorker> Workers { get; } = [];
        public IAssistantWorkerProcess Start(ProcessStartInfo startInfo)
        {
            startInfo.FileName = workerPath;
            startInfo.WorkingDirectory = Path.GetDirectoryName(workerPath)!;
            var worker = new ReportingWorker(new AssistantWorkerProcessFactory().Start(startInfo));
            Workers.Add(worker);
            return worker;
        }
    }

    private sealed class ReportingWorker : IAssistantWorkerProcess
    {
        private readonly IAssistantWorkerProcess inner;
        private bool disposed;
        public ReportingWorker(IAssistantWorkerProcess inner)
        {
            this.inner = inner;
            StandardInput = new RequestObserver(inner.StandardInput, prompt => RequestPrompt = prompt);
            StandardOutput = new ResponseObserver(inner.StandardOutput, response => Response = response);
        }
        public string RequestPrompt { get; private set; } = "";
        public string Response { get; private set; } = "";
        public bool ExitConfirmed { get; private set; }
        public bool KillRequested { get; private set; }
        public TextWriter StandardInput { get; }
        public TextReader StandardOutput { get; }
        public TextReader StandardError => inner.StandardError;
        public int ExitCode => inner.ExitCode;
        public void KillTree() { KillRequested = true; inner.KillTree(); }
        public async Task WaitForExitAsync(CancellationToken token)
        {
            await inner.WaitForExitAsync(token).ConfigureAwait(false);
            ExitConfirmed = true;
        }
        public void Dispose()
        {
            // Preserve a real process handle for finally cleanup if an engine error skipped exit confirmation.
            if (!ExitConfirmed || disposed) return;
            inner.Dispose();
            disposed = true;
        }
        public async Task StopAndWaitAsync()
        {
            try { KillTree(); }
            finally { await WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); Dispose(); }
        }
    }

    private sealed class ResponseObserver(TextReader inner, Action<string> observe) : TextReader
    {
        private readonly StringBuilder captured = new();
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            var count = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count > 0 && captured.Length + count <= 32 * 1024)
            {
                captured.Append(buffer.Span[..count]);
                observe(captured.ToString());
            }
            return count;
        }
    }

    private sealed class RequestObserver(TextWriter inner, Action<string> observe) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override async Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            using var request = JsonDocument.Parse(buffer.ToString());
            observe(request.RootElement.GetProperty("Prompt").GetString() ?? "");
            await inner.WriteLineAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Close() => inner.Close();
    }

    private static string Required(string suffix) =>
        Environment.GetEnvironmentVariable("IMAGE_TOOLKIT_ASSISTANT_" + suffix)
        ?? throw new InvalidOperationException("Environment changed after discovery: " + suffix);

    private static string LocalPath(string path)
    {
        Assert.True(Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") && !path.StartsWith("//"),
            "Acceptance paths must be fully qualified local paths, not UNC/device paths.");
        var full = Path.GetFullPath(path);
        var drive = Path.GetPathRoot(full)!;
        Assert.DoesNotContain(':', full[drive.Length..]);
        Assert.NotEqual(DriveType.Network, new DriveInfo(drive).DriveType);
        for (DirectoryInfo? current = new(full); current is not null; current = current.Parent)
        {
            try { Assert.False((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0,
                "Acceptance paths must not contain reparse points."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static bool IsInside(string path, string directory) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void DeleteOwnedDirectory(string root, string tempParent, string owner)
    {
        var expected = Path.Combine(tempParent, "ImageToolkitAssistantAcceptance-" + owner);
        Assert.Equal(expected, LocalPath(root));
        Assert.True(IsInside(root, tempParent));
        Assert.Equal(owner, File.ReadAllText(Path.Combine(root, "acceptance-owner.txt")));
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Assert.True(IsInside(LocalPath(entry), root));
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        Directory.Delete(root, recursive: true);
    }

    private sealed class AcceptanceReport
    {
        public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset FinishedUtc { get; set; }
        public string SemanticReview { get; } = "Pending manual review; structural assertions do not establish answer correctness.";
        public long SourceBytes { get; set; }
        public string SourceSha256 { get; set; } = "";
        public bool SourcePreserved { get; set; }
        public bool ImagePreemptionPassed { get; set; }
        public AssistantModelStatus? ImportedModel { get; set; }
        public List<QuestionResult> Questions { get; } = [];
        public WorkerResult[] Workers { get; set; } = [];
        public bool Passed { get; set; }
        public string? Failure { get; set; }
        public bool TemporaryDirectoryRemoved { get; set; }
        public List<string> CleanupErrors { get; } = [];
    }

    private sealed class QuestionResult
    {
        public string Scenario { get; set; } = "";
        public string Question { get; set; } = "";
        public string Prompt { get; set; } = "";
        public string Answer { get; set; } = "";
        public string EvidenceDetails { get; set; } = "";
        public string Status { get; set; } = "";
        public long ElapsedMilliseconds { get; set; }
        public bool Passed { get; set; }
        public string? Failure { get; set; }
    }

    private sealed record WorkerResult(string Prompt, string Response, bool ExitConfirmed, bool KillRequested);
}
