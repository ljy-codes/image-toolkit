using System.Diagnostics;

namespace ImageToolkit.Infrastructure.Assistant.Inference;

/// <summary>Injectable process boundary; production always uses the fixed application worker path.</summary>
public interface IAssistantWorkerProcessFactory
{
    IAssistantWorkerProcess Start(ProcessStartInfo startInfo);
}

public interface IAssistantWorkerProcess : IDisposable
{
    TextWriter StandardInput { get; }
    TextReader StandardOutput { get; }
    TextReader StandardError { get; }
    int ExitCode { get; }
    void KillTree();
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

public sealed class AssistantWorkerProcessFactory : IAssistantWorkerProcessFactory
{
    public IAssistantWorkerProcess Start(ProcessStartInfo startInfo)
    {
        if (!File.Exists(startInfo.FileName))
            throw new FileNotFoundException("离线助手组件未安装，请重新解压完整程序包。");
        return new WorkerProcess(Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动离线助手组件。"));
    }

    private sealed class WorkerProcess(Process process) : IAssistantWorkerProcess
    {
        public TextWriter StandardInput => process.StandardInput;
        public TextReader StandardOutput => process.StandardOutput;
        public TextReader StandardError => process.StandardError;
        public int ExitCode => process.ExitCode;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
        public void KillTree()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        public void Dispose() => process.Dispose();
    }
}
