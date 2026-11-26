using ImageMagick.Factories;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public static class ImageResourceBudgetConfigurator
{
    private static readonly object Gate = new();
    private static readonly MagickFactory Factory = new();
    private static bool _initialized;

    public static void EnsureInitialized(ImageResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        lock (Gate)
        {
            if (!_initialized)
            {
                // A narrower per-operation admission budget must not restrict other
                // default components in the same process. Explicit Apply remains the
                // composition root's way to impose a stricter global native limit.
                var defaults = ImageResourceBudget.Default;
                // Native decoding checks stored axes before EXIF orientation.
                var nativeEdge = Math.Max(Math.Max(defaults.MaxWidth, defaults.MaxHeight),
                    Math.Max(budget.MaxWidth, budget.MaxHeight));
                Apply(budget with
                {
                    MaxWidth = nativeEdge,
                    MaxHeight = nativeEdge,
                    MaxPixels = Math.Max(defaults.MaxPixels, budget.MaxPixels)
                });
            }
        }
    }

    public static void Apply(ImageResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ValidateLimit(budget.MagickMemoryBytes, nameof(budget.MagickMemoryBytes));
        ValidateLimit(budget.MagickMaxMemoryRequestBytes, nameof(budget.MagickMaxMemoryRequestBytes));
        ValidateLimit(budget.MagickDiskBytes, nameof(budget.MagickDiskBytes));
        ValidateLimit(budget.MaxPixels, nameof(budget.MaxPixels));
        ValidateLimit(budget.MaxWidth, nameof(budget.MaxWidth));
        ValidateLimit(budget.MaxHeight, nameof(budget.MaxHeight));
        ValidateLimit(budget.MagickThreads, nameof(budget.MagickThreads));
        ValidateLimit(budget.MagickListLength, nameof(budget.MagickListLength));
        ValidateLimit(budget.MagickMaxProfileBytes, nameof(budget.MagickMaxProfileBytes));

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
            limits.Thread = (ulong)budget.MagickThreads;
            limits.ListLength = (ulong)budget.MagickListLength;
            limits.MaxProfileSize = (ulong)budget.MagickMaxProfileBytes;
            _initialized = true;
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
