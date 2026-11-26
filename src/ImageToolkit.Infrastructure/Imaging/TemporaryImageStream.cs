namespace ImageToolkit.Infrastructure.Imaging;

internal static class TemporaryImageStream
{
    public static FileStream Create() =>
        new(
            Path.Combine(Path.GetTempPath(), $"image-toolkit-image-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            64 * 1024,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
}
