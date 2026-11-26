using ImageMagick.Factories;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public static class ImageResourceBudgetConfigurator
{
    private static readonly object Gate = new();
    private static readonly MagickFactory Factory = new();

    public static void Apply(ImageResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ValidateLimit(budget.MagickMemoryBytes, nameof(budget.MagickMemoryBytes));
        ValidateLimit(budget.MagickMaxMemoryRequestBytes, nameof(budget.MagickMaxMemoryRequestBytes));
        ValidateLimit(budget.MagickDiskBytes, nameof(budget.MagickDiskBytes));
        ValidateLimit(budget.MaxPixels, nameof(budget.MaxPixels));
        ValidateLimit(budget.MaxWidth, nameof(budget.MaxWidth));
        ValidateLimit(budget.MaxHeight, nameof(budget.MaxHeight));

        lock (Gate)
        {
            var limits = Factory.ResourceLimits;
            limits.Area = (ulong)budget.MaxPixels;
            limits.Memory = (ulong)budget.MagickMemoryBytes;
            // A single allocation limit, not the total memory-mapped cache.
            limits.MaxMemoryRequest = (ulong)budget.MagickMaxMemoryRequestBytes;
            limits.Disk = (ulong)budget.MagickDiskBytes;
            limits.Width = (ulong)budget.MaxWidth;
            limits.Height = (ulong)budget.MaxHeight;
        }
    }

    private static void ValidateLimit(long value, string parameterName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                "资源限制必须大于零。");
        }
    }
}
