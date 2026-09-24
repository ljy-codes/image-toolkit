using System.Runtime.InteropServices;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.Infrastructure.AI;

/// <summary>Read-only local metadata check. No inference session, download or native library loading.</summary>
public sealed class LocalAiDiagnostics(
    IAiModelManager modelManager,
    string? binaryDirectory = null,
    Version? applicationVersion = null) : IAiLocalDiagnostics
{
    public async Task<AiLocalDiagnosticReport> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var model = AiModelInstallationCheck.Unavailable;
        try
        {
            var status = await modelManager.GetStatusAsync(
                AiModelManifest.HrMattingModelId, cancellationToken).ConfigureAwait(false);
            model = status.IsInstalled
                ? AiModelInstallationCheck.InstalledMarkerValid
                : AiModelInstallationCheck.MissingOrInvalidMarker;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // No raw error text or arbitrary model metadata enters the report.
        }

        cancellationToken.ThrowIfCancellationRequested();
        var native = CheckNativeBinary();
        cancellationToken.ThrowIfCancellationRequested();
        return new AiLocalDiagnosticReport(
            applicationVersion ?? new Version(0, 0),
            Environment.Version,
            RuntimeInformation.ProcessArchitecture,
            RuntimeInformation.OSArchitecture,
            OperatingSystem.IsWindows(),
            native,
            model,
            Environment.OSVersion.Version);
    }

    private AiNativeBinaryCheck CheckNativeBinary()
    {
        try
        {
            var directory = binaryDirectory ?? AppContext.BaseDirectory;
            var runtime = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "win-x64",
                Architecture.X86 => "win-x86",
                Architecture.Arm64 => "win-arm64",
                _ => null
            };
            var exists = File.Exists(Path.Combine(directory, "onnxruntime.dll")) ||
                         runtime is not null &&
                         File.Exists(Path.Combine(directory, "runtimes", runtime, "native", "onnxruntime.dll"));
            return exists ? AiNativeBinaryCheck.CandidatePresent : AiNativeBinaryCheck.NotFound;
        }
        catch (Exception)
        {
            return AiNativeBinaryCheck.Unavailable;
        }
    }
}
