using System.IO;

namespace ImageToolkit.App.Services;

/// <summary>同一数据目录只允许一个应用进程；进程退出或崩溃后系统自动释放文件锁。</summary>
public sealed class ApplicationInstanceLease : IDisposable
{
    private FileStream? _handle;

    private ApplicationInstanceLease(FileStream handle) => _handle = handle;

    public static ApplicationInstanceLease? TryAcquire(string dataDirectory)
    {
        var directory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(directory);
        try
        {
            return new ApplicationInstanceLease(new FileStream(
                Path.Combine(directory, ".instance.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
