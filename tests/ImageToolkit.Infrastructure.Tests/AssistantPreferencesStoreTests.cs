using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantPreferencesStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "assistant-prefs-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Missing_preferences_default_to_disabled_without_creating_files()
    {
        var store = new JsonAssistantPreferencesStore(_directory);
        Assert.Equal(new AssistantPreferences(), await store.LoadAsync(default));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task Independent_toggles_roundtrip_and_replace_without_temporary_residue()
    {
        var store = new JsonAssistantPreferencesStore(_directory);
        await store.SaveAsync(new(true, false), default);
        Assert.Equal(new AssistantPreferences(true, false), await store.LoadAsync(default));
        await store.SaveAsync(new(false, true), default);
        Assert.Equal(new AssistantPreferences(false, true), await store.LoadAsync(default));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task Malformed_preferences_are_not_silently_enabled_or_destroyed()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "assistant-settings.json");
        await File.WriteAllTextAsync(path, "{ invalid");
        var store = new JsonAssistantPreferencesStore(_directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(default));
        Assert.Equal("{ invalid", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Cancelled_save_does_not_replace_existing_settings()
    {
        var store = new JsonAssistantPreferencesStore(_directory);
        await store.SaveAsync(new(false, false), default);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.SaveAsync(new(true, true), cancellation.Token));
        Assert.Equal(new AssistantPreferences(), await store.LoadAsync(default));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
