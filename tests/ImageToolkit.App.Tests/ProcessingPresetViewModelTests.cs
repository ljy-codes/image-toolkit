using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Tests;

public sealed class ProcessingPresetViewModelTests
{
    [Fact]
    public async Task Loaded_legacy_ai_modes_are_normalized_before_export()
    {
        var legacyRequest = ProcessingRequest.Default with
        {
            AiBackgroundRemoval = new(BackgroundRemovalMode.GeneralObject)
        };
        var viewModel = new ProcessingPresetViewModel(
            new RecordingPresetStore(
                [new ProcessingPreset("旧 AI 方案", legacyRequest)]),
            new ProcessingSettingsViewModel());

        await viewModel.InitializeAsync(CancellationToken.None);

        Assert.Equal(
            BackgroundRemovalMode.Automatic,
            Assert.Single(viewModel.GetUserPresets()).Request.AiBackgroundRemoval.Mode);
    }

    [Fact]
    public async Task Invalid_size_cannot_be_saved_or_update_existing_preset()
    {
        var store = new RecordingPresetStore([new ProcessingPreset("现有", ProcessingRequest.Default)]);
        var settings = new ProcessingSettingsViewModel { TargetSizeText = "1.5" };
        var viewModel = new ProcessingPresetViewModel(store, settings);
        await viewModel.InitializeAsync(CancellationToken.None);
        viewModel.PresetName = "新方案";
        await viewModel.SaveAsCommand.ExecuteAsync(null);
        Assert.Equal(2, viewModel.Items.Count);
        Assert.Empty(store.Saved);
        viewModel.SelectedPreset = viewModel.Items.Single(item => item.Name == "现有");
        await viewModel.UpdateSelectedCommand.ExecuteAsync(null);
        Assert.Empty(store.Saved);
        Assert.Contains("整数", viewModel.Notice);
    }

    [Fact]
    public async Task Renames_selected_preset_and_persists_it()
    {
        var store = new RecordingPresetStore(
        [
            new ProcessingPreset("旧方案", ProcessingRequest.Default)
        ]);
        var viewModel = new ProcessingPresetViewModel(
            store,
            new ProcessingSettingsViewModel());
        await viewModel.InitializeAsync(CancellationToken.None);
        viewModel.SelectedPreset = viewModel.Items.Single(
            item => item.Name == "旧方案");
        viewModel.PresetName = "电商图片";

        await viewModel.RenameSelectedCommand.ExecuteAsync(null);

        Assert.Equal("电商图片", viewModel.SelectedPreset?.Name);
        Assert.Equal("电商图片", Assert.Single(store.Saved).Name);
        Assert.DoesNotContain(
            viewModel.Items,
            item => item.Name == "旧方案");
    }

    [Fact]
    public async Task Default_preset_cannot_be_renamed()
    {
        var store = new RecordingPresetStore([]);
        var viewModel = new ProcessingPresetViewModel(
            store,
            new ProcessingSettingsViewModel());
        await viewModel.InitializeAsync(CancellationToken.None);
        viewModel.PresetName = "新名称";

        await viewModel.RenameSelectedCommand.ExecuteAsync(null);

        Assert.Equal(ProcessingPresetViewModel.DefaultPresetName, viewModel.SelectedPreset?.Name);
        Assert.Empty(store.Saved);
        Assert.Contains("不能重命名", viewModel.Notice);
    }

    private sealed class RecordingPresetStore : IProcessingPresetStore
    {
        private readonly IReadOnlyList<ProcessingPreset> _loaded;

        public RecordingPresetStore(IReadOnlyList<ProcessingPreset> loaded)
        {
            _loaded = loaded;
        }

        public IReadOnlyList<ProcessingPreset> Saved { get; private set; } = [];

        public Task<IReadOnlyList<ProcessingPreset>> LoadAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(_loaded);

        public Task SaveAsync(
            IReadOnlyList<ProcessingPreset> presets,
            CancellationToken cancellationToken)
        {
            Saved = presets;
            return Task.CompletedTask;
        }
    }
}
