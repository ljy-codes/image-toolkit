using System.Reflection;
using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Config;
using Microsoft.Extensions.DependencyInjection;

namespace ImageToolkit.App.Tests;

public sealed class AppServiceIntegrationTests
{
    [Fact]
    public async Task Closing_application_explains_pause_and_download_does_not_block_image_lease()
    {
        var directory = Path.Combine(Path.GetTempPath(), "image-toolkit-di-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var services = new ServiceCollection();
            typeof(App).GetMethod("RegisterServices", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [services, new JsonConfigurationStore(Path.Combine(directory, "config.json")), directory]);
            var downloader = new PausableDownloader();
            var dialogs = new DownloadDialogs();
            services.AddSingleton<IAssistantModelDownloader>(downloader);
            services.AddSingleton<IUserDialogService>(dialogs);
            await using var provider = services.BuildServiceProvider();
            var vm = provider.GetRequiredService<MainWindowViewModel>();
            var downloading = vm.Assistant!.DownloadModelAsync();
            Assert.True(vm.Assistant.IsDownloadActive);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            using (await provider.GetRequiredService<IAssistantResourceCoordinator>()
                .AcquireImagePriorityAsync(deadline.Token))
            {
                Assert.False(downloading.IsCompleted);
            }
            Assert.True(await vm.PrepareCloseAsync());
            await downloading;
            Assert.Equal(1, downloader.Pauses);
            Assert.Contains("暂停", dialogs.Message);
            Assert.Contains("继续下载", dialogs.Message);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class DownloadDialogs : IUserDialogService
    {
        public string Message { get; private set; } = "";
        public bool Confirm(string message, string title = "苏影枢") { Message = message; return true; }
        public void ShowMessage(string message, string title = "苏影枢") { Message = message; }
    }

    private sealed class PausableDownloader : IResumableAssistantModelDownloader
    {
        private readonly CancellationTokenSource pause = new();
        public int Pauses { get; private set; }
        public async Task DownloadAsync(IProgress<string>? progress, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, pause.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        }
        public Task<AssistantDownloadSnapshot?> GetPendingAsync(CancellationToken ct) =>
            Task.FromResult<AssistantDownloadSnapshot?>(new(50, 100));
        public Task PauseAsync() { Pauses++; pause.Cancel(); return Task.CompletedTask; }
        public Task DiscardAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_service_graph_starts_with_assistant_off_even_when_knowledge_path_is_unusable(bool obstructKnowledge)
    {
        var directory = Path.Combine(Path.GetTempPath(), "image-toolkit-di-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (obstructKnowledge)
            {
                Directory.CreateDirectory(Path.Combine(directory, "assistant"));
                await File.WriteAllTextAsync(Path.Combine(directory, "assistant", "knowledge"), "not a directory");
            }
            var services = new ServiceCollection();
            var register = typeof(App).GetMethod("RegisterServices", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(register);
            register.Invoke(null, [services, new JsonConfigurationStore(Path.Combine(directory, "config.json")), directory]);
            await using var provider = services.BuildServiceProvider();
            var vm = provider.GetRequiredService<MainWindowViewModel>();
            Assert.NotNull(vm.Assistant);
            await vm.Assistant.InitializeAsync();
            Assert.False(vm.Assistant.IsEnabled);
            Assert.False(vm.Assistant.RememberHabits);
            Assert.NotNull(provider.GetRequiredService<IOfflineAssistantEngine>());
            Assert.NotNull(provider.GetRequiredService<IAssistantModelDownloader>());
            Assert.False(Directory.Exists(Path.Combine(directory, "assistant-downloads")));
            Assert.False(vm.IsRunning);
            Assert.False(File.Exists(Path.Combine(directory, "config.json")));
            await vm.Assistant.ShutdownAsync();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
