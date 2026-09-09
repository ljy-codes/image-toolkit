using ImageToolkit.App.Services;

namespace ImageToolkit.App.Tests;

public sealed class ApplicationInstanceLeaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "image-toolkit-instance-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void One_data_directory_cannot_be_owned_by_two_application_instances()
    {
        var path = Path.Combine(_root, "same");
        using (var first = ApplicationInstanceLease.TryAcquire(path))
        {
            Assert.NotNull(first);
            Assert.Null(ApplicationInstanceLease.TryAcquire(path.ToUpperInvariant()));
        }
        using var reopened = ApplicationInstanceLease.TryAcquire(path);
        Assert.NotNull(reopened);
    }

    [Fact]
    public void Different_data_directories_do_not_block_each_other()
    {
        var path = Path.Combine(_root, "different");
        using var first = ApplicationInstanceLease.TryAcquire(path);
        using var second = ApplicationInstanceLease.TryAcquire(path + "-other");
        Assert.NotNull(first);
        Assert.NotNull(second);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
