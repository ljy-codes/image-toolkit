using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Models;

namespace ImageToolkit.Infrastructure.Assistant.Inference;

/// <summary>One request per process. Call inside RunAssistantAsync; this class does not acquire a lease.</summary>
public sealed class OfflineAssistantEngine : IOfflineAssistantEngine
{
    public const int MaximumPromptCharacters = 8000;
    private const int MaximumResponseCharacters = 64 * 1024;
    private readonly Func<CancellationToken, Task<string>> modelPath;
    private readonly IAssistantWorkerProcessFactory processFactory;
    private readonly TimeSpan timeout;

    public OfflineAssistantEngine(AssistantModelManager modelManager, TimeSpan? timeout = null)
        : this(modelManager.GetModelPathAsync, new AssistantWorkerProcessFactory(), timeout) { }

    public OfflineAssistantEngine(Func<CancellationToken, Task<string>> modelPath,
        IAssistantWorkerProcessFactory processFactory, TimeSpan? timeout = null)
    {
        this.modelPath = modelPath ?? throw new ArgumentNullException(nameof(modelPath));
        this.processFactory = processFactory ?? throw new ArgumentNullException(nameof(processFactory));
        this.timeout = timeout ?? TimeSpan.FromMinutes(3);
        if (this.timeout <= TimeSpan.Zero || this.timeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<string> GenerateAsync(string prompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaximumPromptCharacters)
            throw new ArgumentException("问题不能为空，且不能超过 8000 个字符。", nameof(prompt));
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var drainCancellation = new CancellationTokenSource();
        IAssistantWorkerProcess? process = null;
        Task? stderr = null;
        var exited = false;
        try
        {
            var path = await modelPath(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            process = processFactory.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(AppContext.BaseDirectory, "assistant-worker", "ImageToolkit.Assistant.Worker.exe"),
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            });
            // Drain continuously with a fixed buffer. Never accumulate or expose native token logs.
            stderr = DrainAsync(process.StandardError, drainCancellation.Token);
            var request = JsonSerializer.Serialize(new
            {
                ModelPath = path,
                Prompt = prompt,
                MaxTokens = 512,
                StructuredAnswer = AssistantAnswerProtocol.IsStructuredPrompt(prompt)
            });
            await process.StandardInput.WriteLineAsync(request.AsMemory(), linked.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            var response = await ReadBoundedAsync(process.StandardOutput, linked.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            exited = true;
            var result = JsonSerializer.Deserialize<WorkerResponse>(response);
            if (result?.ErrorCode == "context_limit")
                throw new InvalidOperationException("问题和参考资料超过模型上下文限制，请缩短问题或减少引用资料。");
            if (process.ExitCode != 0 || result is null || result.ErrorCode is not null ||
                string.IsNullOrWhiteSpace(result.Answer) || result.Answer.Length > 8192 ||
                result.Answer.Contains("<think", StringComparison.OrdinalIgnoreCase) ||
                result.Answer.Contains("</think", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("离线模型未能生成有效回答，请检查模型是否为受支持的 Qwen3 GGUF。");
            return result.Answer.Trim();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("离线助手生成超时，已停止模型进程。可尝试更小的模型或缩短问题。");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or Win32Exception
                                   && ex is not FileNotFoundException)
        {
            throw new InvalidOperationException("离线助手运行失败，请检查本地模型和完整程序包。");
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!exited)
                    {
                        try { process.KillTree(); }
                        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                        {
                            // Even if termination is denied, never release the image barrier while
                            // the worker is alive. Its own deadline is the secondary escape hatch.
                        }
                        // Deliberately not cancellable: returning early would let image work race native memory.
                        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await drainCancellation.CancelAsync().ConfigureAwait(false);
                    if (stderr is not null)
                    {
                        try { await stderr.ConfigureAwait(false); }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
                    }
                    process.Dispose();
                }
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(TextReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > MaximumResponseCharacters)
                throw new InvalidDataException("助手输出超出限制。");
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }

    private static async Task DrainAsync(TextReader reader, CancellationToken token)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
    }

    private sealed record WorkerResponse(string? Answer, string? ErrorCode);
}
