using System.Security.Cryptography;
using System.Text;
using ImageToolkit.Infrastructure.Assistant.Models;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantModelManagerTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "AssistantModels", Guid.NewGuid().ToString("N"));
    private string Models => Path.Combine(root, "models");

    [Fact]
    public async Task Missing_model_has_local_instructions()
    {
        var status = await new AssistantModelManager(Models).GetStatusAsync(default);
        Assert.False(status.Installed);
        Assert.Contains("GGUF", status.Description);
    }

    [Fact]
    public async Task Import_copies_source_persists_hash_and_replaces_single_model()
    {
        var source = CreateGguf("one.gguf");
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(source, null, default);
        var first = await manager.GetStatusAsync(default);
        Assert.True(File.Exists(source));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))), first.Sha256);
        var reloaded = new AssistantModelManager(Models);
        Assert.Equal(first, await reloaded.GetStatusAsync(default));
        await reloaded.ImportAsync(CreateGguf("two.gguf", padding: 512), null, default);
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
        Assert.NotEqual(first.Sha256, (await reloaded.GetStatusAsync(default)).Sha256);
        Assert.Empty(Directory.GetFiles(Models, "*.tmp"));
    }

    [Theory]
    [InlineData("bad.exe", "qwen3", false)]
    [InlineData("bad.ps1", "qwen3", false)]
    [InlineData("bad.gguf", "llama", false)]
    [InlineData("bad.gguf", "qwen3moe", false)]
    [InlineData("bad.gguf", "qwen3", true)]
    public async Task Invalid_import_preserves_previous_model(string name, string architecture, bool corrupt)
    {
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(CreateGguf("old.gguf"), null, default);
        var old = await manager.GetStatusAsync(default);
        var source = CreateGguf(name, architecture);
        if (corrupt) await File.WriteAllBytesAsync(source, "MZnot-a-model"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => manager.ImportAsync(source, null, default));
        Assert.Equal(old, await manager.GetStatusAsync(default));
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
        Assert.Empty(Directory.GetFiles(Models, "*.tmp"));
    }

    [Fact]
    public async Task Size_limit_is_checked_without_large_test_files()
    {
        var manager = new AssistantModelManager(Models, maximumModelBytes: 256);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.ImportAsync(CreateGguf("large.gguf", padding: 512), null, default));
        Assert.False((await manager.GetStatusAsync(default)).Installed);
    }

    [Fact]
    public async Task Cancellation_during_copy_preserves_old_and_cleans_staging()
    {
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(CreateGguf("old.gguf"), null, default);
        var old = await manager.GetStatusAsync(default);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ImportAsync(
            CreateGguf("new.gguf", padding: 512 * 1024),
            new InlineProgress(_ => cts.Cancel()), cts.Token));
        Assert.Equal(old, await manager.GetStatusAsync(default));
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
        Assert.Empty(Directory.GetFiles(Models, "*.tmp"));
    }

    [Fact]
    public async Task Tampering_is_detected_before_inference()
    {
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(CreateGguf("source.gguf"), null, default);
        var path = await manager.GetModelPathAsync(default);
        var data = await File.ReadAllBytesAsync(path);
        data[^1] ^= 1;
        await File.WriteAllBytesAsync(path, data);
        Assert.False((await manager.GetStatusAsync(default)).Installed);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.GetModelPathAsync(default));
    }

    [Fact]
    public async Task Remove_is_idempotent_and_does_not_remove_source()
    {
        var source = CreateGguf("source.gguf");
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(source, null, default);
        await manager.RemoveAsync(default);
        await manager.RemoveAsync(default);
        Assert.False((await manager.GetStatusAsync(default)).Installed);
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(Models, "*.gguf"));
    }

    [Fact]
    public async Task Malicious_metadata_length_is_bounded()
    {
        var source = CreateGguf("bad.gguf");
        using (var stream = new FileStream(source, FileMode.Open, FileAccess.Write))
        {
            stream.Position = 24;
            stream.Write(BitConverter.GetBytes(ulong.MaxValue));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AssistantModelManager(Models).ImportAsync(source, null, default));
    }

    [Fact]
    public async Task Commit_failure_preserves_old_model_and_cleans_candidate()
    {
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(CreateGguf("old.gguf"), null, default);
        var old = await manager.GetStatusAsync(default);
        using (var locked = new FileStream(Path.Combine(Models, "active-model.json"),
                   FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                manager.ImportAsync(CreateGguf("new.gguf", padding: 512), null, default));
        }
        Assert.Equal(old, await manager.GetStatusAsync(default));
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
        Assert.Empty(Directory.GetFiles(Models, "*.tmp"));
    }

    [Fact]
    public async Task Manifest_cannot_point_outside_model_directory()
    {
        var source = CreateGguf("source.gguf");
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(source, null, default);
        var manifest = Path.Combine(Models, "active-model.json");
        await File.WriteAllTextAsync(manifest,
            "{\"FileName\":\"../source.gguf\",\"SizeBytes\":200,\"Sha256\":\"" + new string('a', 64) +
            "\",\"Architecture\":\"qwen3\",\"FormatVersion\":1}");
        Assert.False((await manager.GetStatusAsync(default)).Installed);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.GetModelPathAsync(default));
        await manager.RemoveAsync(default);
        Assert.True(File.Exists(source));
    }

    [Theory]
    [InlineData(@"\\server\share\model.gguf")]
    [InlineData(@"\\?\C:\models\model.gguf")]
    [InlineData(@"C:\models\model:stream.gguf")]
    public async Task Network_device_and_alternate_stream_sources_are_rejected(string path)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AssistantModelManager(Models).ImportAsync(path, null, default));
    }

    [Fact]
    public void Model_manager_constructor_does_not_query_drive_type_or_reject_network_paths()
    {
        var checkedRoots = new List<string>();
        foreach (var path in new[] { @"Z:\offline-models", @"\\server\share\models" })
        {
            _ = new AssistantModelManager(path, AssistantModelManager.DefaultMaximumModelBytes, driveRoot =>
            {
                checkedRoots.Add(driveRoot);
                return DriveType.Network;
            });
        }
        Assert.Empty(checkedRoots);
    }

    [Fact]
    public async Task Mapped_network_source_is_rejected_before_file_access()
    {
        // Simulate a mapped drive on a LOCAL fixture; even the RED run cannot contact a network.
        var source = CreateGguf("local.gguf");
        var manager = new AssistantModelManager(Models, AssistantModelManager.DefaultMaximumModelBytes,
            _ => DriveType.Network);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.ImportAsync(source, null, default));
        Assert.Contains("网络", error.Message);
        Assert.False(Directory.Exists(Models));
    }

    [Fact]
    public void Mapped_drive_guard_checks_only_drive_root_without_opening_the_path()
    {
        var roots = new List<string>();
        Assert.Throws<InvalidDataException>(() => LocalModelDriveGuard.EnsureLocalDrive(@"Z:\models\qwen.gguf", root =>
        {
            roots.Add(root);
            return DriveType.Network;
        }));
        Assert.Equal(new[] { @"Z:\" }, roots);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("path")]
    [InlineData("import")]
    [InlineData("remove")]
    public async Task Model_directory_drive_type_is_rechecked_for_each_operation(string operation)
    {
        var source = CreateGguf("local.gguf");
        var driveType = DriveType.Fixed;
        var manager = new AssistantModelManager(Models, AssistantModelManager.DefaultMaximumModelBytes, _ => driveType);
        await manager.ImportAsync(source, null, default);
        var manifest = Path.Combine(Models, "active-model.json");
        var original = await File.ReadAllTextAsync(manifest);
        driveType = DriveType.Network;
        if (operation == "status")
        {
            Assert.False((await manager.GetStatusAsync(default)).Installed);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => operation switch
            {
                "path" => manager.GetModelPathAsync(default),
                "import" => manager.ImportAsync(source, null, default),
                _ => manager.RemoveAsync(default)
            });
        }
        Assert.Equal(original, await File.ReadAllTextAsync(manifest));
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
    }

    [Theory]
    [InlineData(DriveType.Fixed)]
    [InlineData(DriveType.Removable)]
    public async Task Local_drive_types_remain_compatible(DriveType driveType)
    {
        var manager = new AssistantModelManager(Models, AssistantModelManager.DefaultMaximumModelBytes, _ => driveType);
        await manager.ImportAsync(CreateGguf("local.gguf"), null, default);
        Assert.True((await manager.GetStatusAsync(default)).Installed);
    }

    [Fact]
    public async Task Callback_failure_during_copy_preserves_old_model()
    {
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(CreateGguf("old.gguf"), null, default);
        var old = await manager.GetStatusAsync(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ImportAsync(
            CreateGguf("new.gguf"), new InlineProgress(_ => throw new InvalidOperationException("callback")), default));
        Assert.Equal(old, await manager.GetStatusAsync(default));
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
    }

    private string CreateGguf(string name, string architecture = "qwen3", int padding = 128)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(1ul);
        writer.Write(1ul);
        WriteString(writer, "general.architecture");
        writer.Write(8u);
        WriteString(writer, architecture);
        writer.Write(new byte[padding]);
        return path;
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.Write((ulong)bytes.Length);
        writer.Write(bytes);
    }

    private sealed class InlineProgress(Action<string> action) : IProgress<string>
    {
        public void Report(string value) => action(value);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
