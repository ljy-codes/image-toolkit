using System.Diagnostics;
using System.Text;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Files;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class OutputPathResolverTests : IDisposable
{
    private const string ReservationSuffix = ".imagetoolkit-reservation";
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Adds_default_suffix_in_source_directory()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");

        var result = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");

        Assert.Equal(Path.Combine(_directory, "photo-已处理.jpg"), result);
        Assert.False(File.Exists(result));
        Assert.True(File.Exists(result + ReservationSuffix));
    }

    [Fact]
    public void Adds_numeric_suffix_when_name_exists()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        File.WriteAllBytes(Path.Combine(_directory, "photo-已处理.jpg"), [1]);

        var result = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");

        Assert.Equal(Path.Combine(_directory, "photo-已处理-2.jpg"), result);
    }

    [Fact]
    public void Folder_source_uses_processed_sibling_and_preserves_relative_path()
    {
        var sourceRoot = Path.Combine(_directory, "图集");
        var childDirectory = Path.Combine(sourceRoot, "子目录");
        Directory.CreateDirectory(childDirectory);
        var source = Path.Combine(childDirectory, "photo.png");
        File.WriteAllBytes(source, [1]);
        var entry = ImageImportEntry.FromFolder(sourceRoot, source);

        var result = new OutputPathResolver().Resolve(
            entry,
            OutputOptions.Default,
            ".png");

        Assert.Equal(
            Path.Combine(_directory, "图集-已处理", "子目录", "photo.png"),
            result);
        Assert.False(File.Exists(result));
        Assert.True(File.Exists(result + ReservationSuffix));
    }

    [Theory]
    [InlineData(".jpeg", ".jpg")]
    [InlineData("png", ".png")]
    [InlineData(".webp", ".webp")]
    [InlineData(".bmp", ".bmp")]
    public void Uses_selected_output_extension(string requestedExtension, string expectedExtension)
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.tif");

        var result = new OutputPathResolver()
            .Resolve(source, OutputOptions.Default, requestedExtension);

        Assert.Equal(expectedExtension, Path.GetExtension(result));
    }

    [Fact]
    public void Writes_to_specific_directory()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var outputDirectory = Path.Combine(_directory, "output");
        var options = OutputOptions.Default with
        {
            Mode = OutputMode.SpecificDirectory,
            DirectoryPath = outputDirectory
        };

        var result = new OutputPathResolver().Resolve(source, options, ".png");

        Assert.Equal(Path.Combine(outputDirectory, "photo-已处理.png"), result);
        Assert.False(File.Exists(result));
        Assert.True(File.Exists(result + ReservationSuffix));
    }

    [Fact]
    public void Stale_application_reservation_is_reclaimed_without_removing_user_empty_files()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var userEmpty = Path.Combine(_directory, "photo-已处理.jpg");
        File.WriteAllBytes(userEmpty, []);
        var target = Path.Combine(_directory, "photo-已处理-2.jpg");
        File.WriteAllText(
            target + ReservationSuffix,
            $"ImageToolkit.OutputReservation.v1\n{int.MaxValue}\n1\n{Guid.NewGuid():N}");
        var unrelated = Path.Combine(_directory, "user.tmp");
        File.WriteAllBytes(unrelated, []);
        var unknownMarker = Path.Combine(_directory, "user.jpg") + ReservationSuffix;
        File.WriteAllText(unknownMarker, "user data");

        var resolved = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");

        Assert.Equal(target, resolved);
        Assert.True(File.Exists(userEmpty));
        Assert.Equal(0, new FileInfo(userEmpty).Length);
        Assert.True(File.Exists(unrelated));
        Assert.Equal("user data", File.ReadAllText(unknownMarker));
        Assert.Contains(
            $"\n{Environment.ProcessId}\n",
            File.ReadAllText(resolved + ReservationSuffix));
    }

    [Fact]
    public void Another_resolver_does_not_reclaim_a_live_reservation()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var first = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");

        var second = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");

        Assert.NotEqual(first, second);
        Assert.True(File.Exists(first + ReservationSuffix));
        Assert.True(File.Exists(second + ReservationSuffix));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void Repeated_resolves_defer_unrelated_stale_cleanup_but_reclaim_the_requested_name()
    {
        Directory.CreateDirectory(_directory);
        var resolver = new OutputPathResolver();
        var first = resolver.Resolve(CreateSource("first.jpg"), OutputOptions.Default, ".jpg");
        resolver.ReleaseReservation(first);
        var unrelated = Path.Combine(_directory, "unrelated.jpg");
        WriteStaleReservation(unrelated);
        var requested = Path.Combine(_directory, "second-已处理.jpg");
        WriteStaleReservation(requested);

        var resolved = resolver.Resolve(CreateSource("second.jpg"), OutputOptions.Default, ".jpg");

        Assert.Equal(requested, resolved);
        Assert.True(File.Exists(unrelated + ReservationSuffix));
        Assert.Contains($"\n{Environment.ProcessId}\n", File.ReadAllText(resolved + ReservationSuffix));
    }

    [Fact]
    public void Cleanup_history_evicts_old_directories_instead_of_retaining_every_path()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var resolver = new OutputPathResolver();
        for (var index = 0; index < 256; index++)
        {
            var options = OutputOptions.Default with
            {
                Mode = OutputMode.SpecificDirectory,
                DirectoryPath = Path.Combine(_directory, $"output-{index}")
            };
            var reserved = resolver.Resolve(source, options, ".jpg");
            resolver.ReleaseReservation(reserved);
        }

        var firstDirectory = Path.Combine(_directory, "output-0");
        var stale = Path.Combine(firstDirectory, "unrelated.jpg");
        WriteStaleReservation(stale);
        var resolved = resolver.Resolve(source, OutputOptions.Default with
        {
            Mode = OutputMode.SpecificDirectory,
            DirectoryPath = firstDirectory
        }, ".jpg");

        Assert.False(File.Exists(stale + ReservationSuffix));
        Assert.True(File.Exists(resolved + ReservationSuffix));
    }

    [Fact]
    public void Throttled_cleanup_still_observes_files_created_after_the_previous_resolve()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var resolver = new OutputPathResolver();
        var first = resolver.Resolve(source, OutputOptions.Default, ".jpg");
        resolver.ReleaseReservation(first);
        File.WriteAllBytes(first, []);

        var second = resolver.Resolve(source, OutputOptions.Default, ".jpg");

        Assert.Equal(Path.Combine(_directory, "photo-已处理-2.jpg"), second);
        Assert.True(File.Exists(first));
        Assert.Equal(0, new FileInfo(first).Length);
    }

    [Fact]
    public async Task Other_process_reservation_survives_until_its_owner_exits()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var target = Path.Combine(_directory, "photo-已处理.jpg");
        var marker = target + ReservationSuffix;
        var ready = Path.Combine(_directory, "ready");
        var stop = Path.Combine(_directory, "stop");
        const string script = """
            $marker = $env:IMAGETOOLKIT_TEST_MARKER
            $start = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks
            $token = [Guid]::NewGuid().ToString('N')
            [IO.File]::WriteAllText($marker, "ImageToolkit.OutputReservation.v1`n$PID`n$start`n$token")
            $handle = [IO.File]::Open($marker, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                [IO.File]::WriteAllText($env:IMAGETOOLKIT_TEST_READY, 'ready')
                while (!(Test-Path -LiteralPath $env:IMAGETOOLKIT_TEST_STOP)) {
                    Start-Sleep -Milliseconds 25
                }
            } finally { $handle.Dispose() }
            """;
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        startInfo.Environment["IMAGETOOLKIT_TEST_MARKER"] = marker;
        startInfo.Environment["IMAGETOOLKIT_TEST_READY"] = ready;
        startInfo.Environment["IMAGETOOLKIT_TEST_STOP"] = stop;
        using var owner = Process.Start(startInfo)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(ready))
            {
                await Task.Delay(25, timeout.Token);
            }

            var originalMarker = await File.ReadAllTextAsync(marker);
            var reserved = new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg");
            Assert.Equal(Path.Combine(_directory, "photo-已处理-2.jpg"), reserved);
            Assert.Equal(originalMarker, await File.ReadAllTextAsync(marker));
            new OutputPathResolver().ReleaseReservation(target); // Not owned by this process.
            Assert.True(File.Exists(marker));
        }
        finally
        {
            await File.WriteAllTextAsync(stop, "stop");
            try
            {
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                if (!owner.HasExited)
                {
                    owner.Kill(entireProcessTree: true);
                    await owner.WaitForExitAsync();
                }
            }
        }

        Assert.Equal(target, new OutputPathResolver().Resolve(source, OutputOptions.Default, ".jpg"));
    }

    [Fact]
    public void Overwrite_mode_returns_source_without_reserving()
    {
        Directory.CreateDirectory(_directory);
        var source = CreateSource("photo.jpg");
        var options = OutputOptions.Default with { Mode = OutputMode.OverwriteOriginal };

        var result = new OutputPathResolver().Resolve(source, options, ".png");

        Assert.Equal(source, result);
        Assert.Equal(1, new FileInfo(source).Length);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            foreach (var marker in Directory.EnumerateFiles(
                         _directory, "*" + ReservationSuffix, SearchOption.AllDirectories))
            {
                // Release through the public ownership boundary; never delete a live marker by hand.
                new OutputPathResolver().ReleaseReservation(marker[..^ReservationSuffix.Length]);
            }

            Directory.Delete(_directory, true);
        }
    }

    private string CreateSource(string fileName)
    {
        var path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, [1]);
        return path;
    }

    private static void WriteStaleReservation(string target) =>
        File.WriteAllText(target + ReservationSuffix,
            $"ImageToolkit.OutputReservation.v1\n{int.MaxValue}\n1\n{Guid.NewGuid():N}");
}
