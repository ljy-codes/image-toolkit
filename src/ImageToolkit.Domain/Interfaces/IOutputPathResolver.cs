using ImageToolkit.Domain.Options;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.Domain.Interfaces;

public interface IOutputPathResolver
{
    IDisposable? CaptureReservation(string outputPath) => null;

    void ReleaseReservation(string outputPath)
    {
    }

    string Resolve(string sourcePath, OutputOptions options, string outputExtension);

    string Resolve(
        ImageImportEntry entry,
        OutputOptions options,
        string outputExtension) =>
        Resolve(entry.SourcePath, options, outputExtension);
}
