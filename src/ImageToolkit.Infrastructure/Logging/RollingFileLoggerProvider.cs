using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace ImageToolkit.Infrastructure.Logging;

public sealed class RollingFileLoggerProvider :
    ILoggerProvider,
    IAsyncDisposable
{
    private readonly string _logDirectory;
    private readonly string[] _sensitiveValues;
    private readonly Channel<LogEntry> _entries;
    private readonly Task _writerTask;
    private DateOnly? _lastCleanupDate;
    private int _disposed;
    private long _droppedLogCount;
    private long _fileOpenCount;

    public int QueueCapacity => 1024;
    public int QueueLength => _entries.Reader.Count;
    public long DroppedLogCount => Interlocked.Read(ref _droppedLogCount);
    public long FileOpenCount => Interlocked.Read(ref _fileOpenCount);

    public RollingFileLoggerProvider(
        string logDirectory,
        IEnumerable<string>? sensitiveValues = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        _logDirectory = Path.GetFullPath(logDirectory);
        _sensitiveValues = sensitiveValues?
            .Where(value => !string.IsNullOrEmpty(value))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        try
        {
            Directory.CreateDirectory(_logDirectory);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"无法创建日志目录：{exception}");
        }

        TryDeleteExpiredLogs();
        _entries = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        _writerTask = WriteLoopAsync();
    }

    public ILogger CreateLogger(string categoryName) =>
        new RollingFileLogger(this, categoryName);

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _entries.Writer.TryComplete();
        }

        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"日志写入任务退出异常：{exception}");
        }

        GC.SuppressFinalize(this);
    }

    private void Enqueue(
        string category,
        LogLevel level,
        EventId eventId,
        string message,
        Exception? exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_entries.Writer.TryWrite(new LogEntry(
            DateTimeOffset.Now,
            category,
            level,
            eventId,
            Redact(message),
            exception is null
                ? null
                : $"{exception.GetType().Name}: {Redact(exception.Message)}")))
        {
            Interlocked.Increment(ref _droppedLogCount);
        }
    }

    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        DateOnly? openDate = null;
        try
        {
            while (await _entries.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var batchCount = 0;
                try
                {
                    while (batchCount < 64 && _entries.Reader.TryRead(out var entry))
                    {
                        batchCount++;
                        var entryDate = DateOnly.FromDateTime(entry.Timestamp.LocalDateTime);
                        if (writer is null || openDate != entryDate)
                        {
                            await CloseWriterAsync(writer).ConfigureAwait(false);
                            writer = null;
                            var path = Path.Combine(
                                _logDirectory, $"ImageToolkit-{entry.Timestamp:yyyyMMdd}.log");
                            var stream = new FileStream(
                                path, FileMode.Append, FileAccess.Write, FileShare.Read,
                                16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                            writer = new StreamWriter(stream, new UTF8Encoding(false), 16384);
                            Interlocked.Increment(ref _fileOpenCount);
                            openDate = entryDate;
                        }

                        await writer.WriteAsync(Format(entry)).ConfigureAwait(false);
                    }

                    if (writer is not null)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                    }

                    if (_lastCleanupDate != openDate && TryDeleteExpiredLogs())
                    {
                        _lastCleanupDate = openDate;
                    }
                }
                catch (Exception exception)
                {
                    Interlocked.Add(ref _droppedLogCount, batchCount);
                    Trace.WriteLine($"日志批量写入失败 dropped={DroppedLogCount}：{exception}");
                    await CloseWriterAsync(writer).ConfigureAwait(false);
                    writer = null;
                    openDate = null;
                }
            }
        }
        finally
        {
            await CloseWriterAsync(writer).ConfigureAwait(false);
            Trace.WriteLine($"logging.stopped dropped={DroppedLogCount} queue.length={QueueLength}");
        }
    }

    private static async Task CloseWriterAsync(StreamWriter? writer)
    {
        if (writer is null)
        {
            return;
        }

        try
        {
            await writer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"关闭日志文件失败：{exception}");
        }
    }

    private string Redact(string text)
    {
        var result = text;
        foreach (var value in _sensitiveValues)
        {
            result = result.Replace(
                value,
                "[已隐藏]",
                StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    private bool TryDeleteExpiredLogs()
    {
        try
        {
            var files = Directory
                .EnumerateFiles(_logDirectory, "ImageToolkit-*.log")
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(14)
                .ToArray();

            foreach (var file in files)
            {
                file.Delete();
            }

            return true;
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"清理过期日志失败：{exception}");
            return false;
        }
    }

    private static string Format(LogEntry entry)
    {
        var exception = entry.Exception is null
            ? string.Empty
            : $" | {entry.Exception}";
        return
            $"{entry.Timestamp:O} | {entry.Level} | {entry.EventId.Id}:{entry.EventId.Name} | " +
            $"{entry.Category} | {entry.Message}{exception}{Environment.NewLine}";
    }

    private sealed class RollingFileLogger(
        RollingFileLoggerProvider provider,
        string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            NoopScope.Instance;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            provider.Enqueue(
                categoryName,
                logLevel,
                eventId,
                formatter(state, exception),
                exception);
        }
    }

    private sealed class NoopScope : IDisposable
    {
        public static NoopScope Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private sealed record LogEntry(
        DateTimeOffset Timestamp,
        string Category,
        LogLevel Level,
        EventId EventId,
        string Message,
        string? Exception);
}
