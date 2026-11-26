using Microsoft.Extensions.Logging;
using ImageToolkit.Infrastructure.Logging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class RollingFileLoggerProviderTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Bursts_reuse_the_open_log_handle_and_dispose_flushes_all_entries()
    {
        var provider = new RollingFileLoggerProvider(_directory);
        try
        {
            var logger = provider.CreateLogger("burst");
            logger.LogInformation("first");
            var path = Path.Combine(_directory, $"ImageToolkit-{DateTime.Now:yyyyMMdd}.log");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                await Task.Delay(10, timeout.Token);
            }

            // The idle writer still owns its handle, so an exclusive reader cannot open it.
            var exception = Record.Exception(() =>
            {
                using var exclusive = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.None);
            });
            Assert.IsAssignableFrom<IOException>(exception);
            for (var index = 0; index < 200; index++)
            {
                logger.LogInformation("entry {Index}", index);
            }
        }
        finally
        {
            await provider.DisposeAsync();
        }

        var lines = await File.ReadAllLinesAsync(
            Assert.Single(Directory.EnumerateFiles(_directory, "*.log")));
        Assert.Equal(201, lines.Length);
        Assert.Contains("entry 199", lines[^1]);
        Assert.Equal(1, provider.FileOpenCount);
        Assert.Equal(0, provider.DroppedLogCount);
    }

    [Fact]
    public async Task Sustained_burst_keeps_queue_bounded_and_accounts_for_dropped_entries()
    {
        const int attempted = 20_000;
        var provider = new RollingFileLoggerProvider(_directory);
        var logger = provider.CreateLogger("overflow");
        try
        {
            for (var index = 0; index < attempted; index++)
            {
                logger.LogInformation("entry {Index}", index);
                Assert.InRange(provider.QueueLength, 0, provider.QueueCapacity);
            }
        }
        finally
        {
            await provider.DisposeAsync();
        }

        var written = (await File.ReadAllLinesAsync(
            Assert.Single(Directory.EnumerateFiles(_directory, "*.log")))).Length;
        Assert.Equal(attempted, written + provider.DroppedLogCount);
        Assert.True(provider.DroppedLogCount > 0);
        Assert.Equal(0, provider.QueueLength);
        Assert.Equal(1, provider.FileOpenCount);
    }

    [Fact]
    public async Task Writes_structured_exception_without_sensitive_value()
    {
        const string secret = "31.2304,121.4737";
        await using (var provider = new RollingFileLoggerProvider(
                         _directory,
                         sensitiveValues: [secret]))
        {
            var logger = provider.CreateLogger("ImageToolkit.Tests");
            logger.LogError(
                new EventId(42, "Decode"),
                new InvalidOperationException("decode failed"),
                "处理失败，位置 {Location}",
                secret);
        }

        var content = await File.ReadAllTextAsync(
            Assert.Single(Directory.EnumerateFiles(_directory, "*.log")));

        Assert.Contains("Error", content);
        Assert.Contains("42", content);
        Assert.Contains("处理失败", content);
        Assert.Contains(nameof(InvalidOperationException), content);
        Assert.DoesNotContain(secret, content);
    }

    [Fact]
    public async Task Keeps_only_newest_fourteen_log_files()
    {
        Directory.CreateDirectory(_directory);
        for (var day = 1; day <= 16; day++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(_directory, $"ImageToolkit-202608{day:00}.log"),
                "old");
        }

        await using (var provider = new RollingFileLoggerProvider(_directory))
        {
            provider.CreateLogger("test").LogInformation("current");
        }

        Assert.True(Directory.EnumerateFiles(_directory, "*.log").Count() <= 14);
    }

    [Fact]
    public async Task Write_failure_does_not_escape_dispose()
    {
        var provider = new RollingFileLoggerProvider(_directory);
        Directory.Delete(_directory, true);
        await File.WriteAllTextAsync(_directory, "blocks log directory");
        provider.CreateLogger("test").LogInformation("will fail");

        var exception = await Record.ExceptionAsync(
            async () => await provider.DisposeAsync());

        Assert.Null(exception);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
        else if (File.Exists(_directory))
        {
            File.Delete(_directory);
        }
    }
}
