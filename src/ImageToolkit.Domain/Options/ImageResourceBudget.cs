namespace ImageToolkit.Domain.Options;

public sealed record ImageResourceBudget(
    int MaxWidth,
    int MaxHeight,
    long MaxPixels,
    long MaxAiTensorElements,
    int MaxResizeCandidates,
    long MagickMemoryBytes,
    long MagickMaxMemoryRequestBytes,
    long MagickDiskBytes)
{
    public int MagickThreads { get; init; } = 2;
    public int MagickListLength { get; init; } = 64;
    public long MagickMaxProfileBytes { get; init; } = 16L * 1024 * 1024;

    public static ImageResourceBudget Default { get; } = new(
        MaxWidth: 12_000,
        MaxHeight: 12_000,
        MaxPixels: 60_000_000,
        MaxAiTensorElements: 64_000_000,
        MaxResizeCandidates: 5,
        MagickMemoryBytes: 768L * 1024 * 1024,
        MagickMaxMemoryRequestBytes: 256L * 1024 * 1024,
        MagickDiskBytes: 2L * 1024 * 1024 * 1024);

    public void ValidateDimensions(
        int width,
        int height,
        string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException(
                $"{operation}图片尺寸无效：{width}×{height}。");
        }

        if (width > MaxWidth)
        {
            throw new InvalidDataException(
                $"{operation}图片宽度为 {width}，超过允许的最大宽度 {MaxWidth}。");
        }

        if (height > MaxHeight)
        {
            throw new InvalidDataException(
                $"{operation}图片高度为 {height}，超过允许的最大高度 {MaxHeight}。");
        }

        long pixels;
        try
        {
            pixels = checked((long)width * height);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException(
                $"{operation}图片像素数计算溢出，尺寸为 {width}×{height}。",
                exception);
        }

        if (pixels > MaxPixels)
        {
            throw new InvalidDataException(
                $"{operation}图片像素数为 {pixels:N0}，超过允许的最大像素数 {MaxPixels:N0}。");
        }
    }

    public void ValidateTensor(
        int width,
        int height,
        string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException(
                $"{operation}张量尺寸无效：{width}×{height}。");
        }

        long elements;
        try
        {
            elements = checked((long)width * height * 3);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException(
                $"{operation}张量元素数计算溢出，尺寸为 {width}×{height}×3。",
                exception);
        }

        if (elements > MaxAiTensorElements)
        {
            throw new InvalidDataException(
                $"{operation}张量元素数为 {elements:N0}，超过允许的最大元素数 {MaxAiTensorElements:N0}。");
        }
    }
}
