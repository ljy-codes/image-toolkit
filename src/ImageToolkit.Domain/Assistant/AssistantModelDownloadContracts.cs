namespace ImageToolkit.Domain.Assistant;

/// <summary>Only an explicit user download may access the network; inference remains local.</summary>
public interface IAssistantModelDownloader
{
    Task DownloadAsync(IProgress<string>? progress, CancellationToken cancellationToken);
}

/// <summary>
/// Querying pending state never accesses the network. Cancellation/normal shutdown preserves a
/// resumable checkpoint; only DiscardAsync explicitly abandons it. Completed or invalid data can
/// be cleaned by the downloader. PauseAsync and DiscardAsync wait for active file handles to close.
/// </summary>
public interface IResumableAssistantModelDownloader : IAssistantModelDownloader
{
    Task<AssistantDownloadSnapshot?> GetPendingAsync(CancellationToken cancellationToken);
    Task PauseAsync();
    Task DiscardAsync(CancellationToken cancellationToken);
}

public sealed record AssistantDownloadSnapshot(long DownloadedBytes, long TotalBytes);

/// <summary>The server ignored a resume Range request; the existing checkpoint is untouched.</summary>
public sealed class AssistantModelResumeNotSupportedException : IOException
{
    public AssistantModelResumeNotSupportedException()
        : base("下载源暂不支持续传，进度已保留；可重试或取消后重新下载。") { }
}

/// <summary>
/// A download/import may already have committed; cleanup failed and must remain visible in the UI.
/// The installed model must not be rolled back. Contains no paths or remote response details.
/// </summary>
public sealed class AssistantModelDownloadCleanupException : IOException
{
    public AssistantModelDownloadCleanupException()
        : base("模型可能已安装，但暂存清理未完成。请检查模型下载目录后重试。") { }
}

/// <summary>Integrity expectations. No caller-supplied URL: even small test fixtures use the pinned endpoint.</summary>
public sealed record AssistantModelDownloadManifest(long SizeBytes, string Sha256)
{
    public const string Repository = "Qwen/Qwen3-4B-GGUF";
    public const string Revision = "bc640142c66e1fdd12af0bd68f40445458f3869b";
    public const string FileName = "Qwen3-4B-Q4_K_M.gguf";
    public static Uri DownloadUri { get; } =
        new($"https://huggingface.co/{Repository}/resolve/{Revision}/{FileName}?download=true");
    public static AssistantModelDownloadManifest Official { get; } = new(
        2_497_280_256,
        "7485FE6F11AF29433BC51CAB58009521F205840F5B4AE3A32FA7F92E8534FDF5");
}
