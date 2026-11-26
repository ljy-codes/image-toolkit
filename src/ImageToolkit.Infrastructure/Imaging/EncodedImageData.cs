using ImageToolkit.Domain.Models;

namespace ImageToolkit.Infrastructure.Imaging;

/// <summary>Owns the temporary encoded file until the caller has copied or discarded it.</summary>
public sealed class EncodedImageData : IDisposable
{
    private readonly FileStream? _content;
    private bool _disposed;

    internal EncodedImageData(
        FileStream? content,
        long length,
        PixelSize finalSize,
        int? quality,
        bool reachedTarget,
        bool usedAutomaticResize,
        bool usedPngQuantization)
    {
        _content = content;
        Length = length;
        FinalSize = finalSize;
        Quality = quality;
        ReachedTarget = reachedTarget;
        UsedAutomaticResize = usedAutomaticResize;
        UsedPngQuantization = usedPngQuantization;
    }

    public long Length { get; }
    public PixelSize FinalSize { get; }
    public int? Quality { get; }
    public bool ReachedTarget { get; }
    public bool UsedAutomaticResize { get; }
    public bool UsedPngQuantization { get; }
    public bool HasContent => !_disposed && _content is not null;

    public Task CopyToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (_content is null)
        {
            throw new InvalidOperationException("未达到目标大小的编码结果没有输出内容。");
        }

        _content.Position = 0;
        return _content.CopyToAsync(destination, 64 * 1024, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _content?.Dispose();
    }
}
