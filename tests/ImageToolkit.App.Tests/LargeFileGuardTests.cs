namespace ImageToolkit.App.Tests;

public sealed class LargeFileGuardTests
{
    [Fact]
    public void Delivery_scripts_enforce_the_300_mb_file_limit()
    {
        var root = RepositoryRoot();
        var guard = File.ReadAllText(
            Path.Combine(root, "scripts", "check-large-files.ps1"));

        Assert.Contains("$MaximumBytes = 300MB", guard);
        foreach (var scriptName in new[] { "test.ps1", "publish.ps1", "package.ps1" })
        {
            var script = File.ReadAllText(
                Path.Combine(root, "scripts", scriptName));
            Assert.Contains("check-large-files.ps1", script);
        }
    }

    [Fact]
    public void Download_script_checks_the_final_file_size()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(
            Path.Combine(root, "scripts", "download-acceptance-images.ps1"));

        Assert.Contains("300MB", script);
        Assert.Contains("Content-Length", script);
        Assert.Contains("Remove-Item", script);
    }

    private static string RepositoryRoot() =>
        Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "..",
                "..",
                "..",
                ".."));
}
