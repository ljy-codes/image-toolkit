using ImageToolkit.Domain.Models;

namespace ImageToolkit.Domain.Interfaces;

public interface IAiLocalDiagnostics
{
    Task<AiLocalDiagnosticReport> CheckAsync(CancellationToken cancellationToken);
}
