using System.Text;
using System.Text.Json;
using ImageToolkit.Infrastructure.Assistant.Inference;
using ImageToolkit.Infrastructure.Assistant.Models;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace ImageToolkit.Assistant.Worker;

internal static class Program
{
    private const int ContextTokens = 4096;
    private const long MaximumModelBytes = 8L * 1024 * 1024 * 1024;

    public static async Task<int> Main()
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);
        // Keep protocol stdout separate from any managed library diagnostics.
        var protocol = Console.Out;
        Console.SetOut(Console.Error);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            var json = await ReadRequestAsync(deadline.Token).ConfigureAwait(false);
            var request = JsonSerializer.Deserialize<Request>(json);
            if (request is null || request.MaxTokens is < 1 or > 512 ||
                string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 8000)
                return await ReplyAsync(protocol, null, "invalid_request", 2).ConfigureAwait(false);
            var path = ValidatePath(request.ModelPath);
            // Keep a read handle open during native inference: on Windows this also prevents replacement.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            GgufModelValidator.Validate(file, MaximumModelBytes, deadline.Token);

            NativeLibraryConfig.All.WithCuda(false).WithVulkan(false).WithLogCallback((_, _) => { });
            var parameters = new ModelParams(path)
            {
                GpuLayerCount = 0,
                ContextSize = ContextTokens,
                Threads = Math.Max(1, Math.Min(Environment.ProcessorCount / 2, 8)),
                BatchThreads = Math.Max(1, Math.Min(Environment.ProcessorCount / 2, 8))
            };
            using var model = await LLamaWeights.LoadFromFileAsync(parameters, deadline.Token).ConfigureAwait(false);
            var prompt = AssistantPromptPolicy.BuildPrompt(request.Prompt);
            if (model.Tokenize(prompt, add_bos: true, special: true, Encoding.UTF8).Length + request.MaxTokens + 32 > ContextTokens)
                return await ReplyAsync(protocol, null, "context_limit", 2).ConfigureAwait(false);

            // 0.27.0 ApplyTemplate/SystemMessage exist, but have no enable_thinking argument.
            // Use explicit fixed ChatML with an empty, closed thinking prefix, not model-supplied templates.
            var executor = new StatelessExecutor(model, parameters) { ApplyTemplate = false };
            using var sampling = new DefaultSamplingPipeline
            {
                Temperature = 0.7f,
                TopP = 0.8f,
                TopK = 20,
                MinP = 0f,
                PresencePenalty = 1.5f,
                Grammar = request.StructuredAnswer && AssistantAnswerProtocol.IsStructuredPrompt(request.Prompt)
                    ? new Grammar(AssistantAnswerProtocol.GetGrammar(request.Prompt), "root")
                    : null
            };
            var inference = new InferenceParams
            {
                SamplingPipeline = sampling,
                MaxTokens = request.MaxTokens,
                AntiPrompts = ["<|im_end|>", "<|im_start|>", "<|endoftext|>"]
            };
            var answer = new StringBuilder();
            await foreach (var text in executor.InferAsync(prompt, inference, deadline.Token).ConfigureAwait(false))
            {
                if (answer.Length + text.Length > 8192)
                    return await ReplyAsync(protocol, null, "output_limit", 2).ConfigureAwait(false);
                answer.Append(text);
            }
            return await ReplyAsync(protocol, AssistantPromptPolicy.CleanAnswer(answer.ToString()), null, 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await ReplyAsync(protocol, null, "cancelled", 2).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never serialize exception text, file paths, prompts, native diagnostics, or tokens.
            return await ReplyAsync(protocol, null, "inference_failed", 2).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadRequestAsync(CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await Console.In.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > 64 * 1024) throw new InvalidDataException("request_limit");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }

    private static string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            !Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("invalid_model");
        var full = Path.GetFullPath(path);
        if (full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new InvalidDataException("invalid_model");
        LocalModelDriveGuard.EnsureLocalDrive(full);
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("invalid_model");
        }
        return full;
    }

    private static async Task<int> ReplyAsync(TextWriter output, string? answer, string? error, int exitCode)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(new { Answer = answer, ErrorCode = error })).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
        return exitCode;
    }

    private sealed record Request(string ModelPath, string Prompt, int MaxTokens, bool StructuredAnswer = false);
}
