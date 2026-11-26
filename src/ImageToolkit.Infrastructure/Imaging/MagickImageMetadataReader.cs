using ImageMagick;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public sealed class MagickImageMetadataReader : IImageMetadataReader
{
    private readonly ImageResourceBudget _budget;

    public MagickImageMetadataReader(
        ImageResourceBudget? budget = null)
    {
        _budget = budget ?? ImageResourceBudget.Default;
    }

    public Task<ImageFileInfo> ReadAsync(
        string sourcePath,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => Read(sourcePath, cancellationToken),
            cancellationToken);

    private ImageFileInfo Read(
        string sourcePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (size, hasAlpha) = ReadHeader(sourcePath, _budget, "读取");
        cancellationToken.ThrowIfCancellationRequested();
        var file = new FileInfo(sourcePath);
        return new ImageFileInfo(
            file.FullName,
            file.Name,
            file.Extension,
            file.Length,
            size,
            hasAlpha);
    }

    internal static (PixelSize Size, bool HasAlpha) ReadHeader(
        string path, ImageResourceBudget budget, string operation)
    {
        ImageResourceBudgetConfigurator.EnsureInitialized(budget);
        using var image = new MagickImage();
        image.Ping(path);
        var rotated = image.Orientation is
            OrientationType.LeftTop or OrientationType.RightTop or
            OrientationType.RightBottom or OrientationType.LeftBottom;
        var width = checked((int)(rotated ? image.Height : image.Width));
        var height = checked((int)(rotated ? image.Width : image.Height));
        budget.ValidateDimensions(width, height, operation);
        return (new PixelSize(width, height), image.HasAlpha);
    }
}
