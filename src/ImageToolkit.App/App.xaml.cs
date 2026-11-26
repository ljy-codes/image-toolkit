using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Application.Import;
using ImageToolkit.Application.Preview;
using ImageToolkit.Application.Processing;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Config;
using ImageToolkit.Infrastructure.Files;
using ImageToolkit.Infrastructure.Imaging;
using ImageToolkit.Infrastructure.AI;
using ImageToolkit.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant;
using ImageToolkit.Infrastructure.Assistant.Inference;
using ImageToolkit.Infrastructure.Assistant.Knowledge;
using ImageToolkit.Infrastructure.Assistant.Models;

namespace ImageToolkit.App;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;
    private IConfigurationStore<AppConfiguration>? _configurationStore;
    private MainWindowViewModel? _mainViewModel;
    private RollingFileLoggerProvider? _loggerProvider;
    private ILogger? _logger;
    private CancellationTokenSource? _saveCancellation;
    private bool _configurationReady;
    private ApplicationInstanceLease? _instanceLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // The workbench uses static 2D visuals. Limit graphics rendering caches
        // for an otherwise idle image-processing tool.
        System.Windows.Media.RenderOptions.ProcessRenderMode =
            System.Windows.Interop.RenderMode.SoftwareOnly;
        base.OnStartup(e);

        if (e.Args is ["--verify-installation", var verificationDirectory])
        {
            try
            {
                await InstallationSmokeTest.RunAsync(verificationDirectory);
                Shutdown(0);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"安装验收失败：{exception}");
                Shutdown(1);
            }
            return;
        }

        try
        {
            var dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ImageToolkit");
            _instanceLease = ApplicationInstanceLease.TryAcquire(dataDirectory);
            if (_instanceLease is null)
            {
                new UserDialogService().ShowMessage("苏影枢已经在运行，请使用已打开的窗口。", "苏影枢");
                Shutdown(0);
                return;
            }
            _configurationStore = new JsonConfigurationStore(
                Path.Combine(dataDirectory, "config.json"));
            try
            {
                _loggerProvider = new RollingFileLoggerProvider(
                    Path.Combine(dataDirectory, "Logs"));
                _logger = _loggerProvider.CreateLogger("ImageToolkit.App");
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"日志初始化失败，应用将继续运行：{exception}");
                _loggerProvider = null;
                _logger = NullLogger.Instance;
            }

            var registrations = new ServiceCollection();
            RegisterServices(registrations, _configurationStore, dataDirectory);
            _services = registrations.BuildServiceProvider();

            var configuration = await _configurationStore.LoadAsync(
                CancellationToken.None);
            _mainViewModel = _services.GetRequiredService<MainWindowViewModel>();
            _mainViewModel.ApplyConfiguration(configuration);
            await _mainViewModel.Presets.InitializeAsync(CancellationToken.None);
            await _mainViewModel.AiBackgroundRemoval.InitializeAsync(
                CancellationToken.None);
            if (_mainViewModel.Assistant is not null)
                await _mainViewModel.Assistant.InitializeAsync(CancellationToken.None);
            SubscribeConfigurationChanges(_mainViewModel);
            _configurationReady = true;

            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
            _logger.LogInformation("应用已启动。");
        }
        catch (Exception exception)
        {
            _logger?.LogCritical(
                exception,
                "应用启动失败：{ExceptionDetails}",
                exception.ToString());
            new UserDialogService().ShowMessage(
                $"应用启动失败：{exception.Message}",
                "苏影枢 · 启动提示");
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _configurationReady = false;
        _saveCancellation?.Cancel();
        _saveCancellation?.Dispose();
        _saveCancellation = null;

        if (_configurationStore is not null && _mainViewModel is not null)
        {
            try
            {
                _configurationStore.SaveAsync(
                    _mainViewModel.BuildConfiguration(),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "退出时保存配置失败。");
            }
        }

        _logger?.LogInformation("应用已退出。");
        try
        {
            _services?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "退出时释放应用服务失败。");
        }

        try
        {
            _loggerProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"退出时释放日志服务失败：{exception}");
        }

        _instanceLease?.Dispose();
        _instanceLease = null;
        base.OnExit(e);
    }

    private static void RegisterServices(
        IServiceCollection services,
        IConfigurationStore<AppConfiguration> configurationStore,
        string dataDirectory)
    {
        var imageResourceBudget = ImageResourceBudget.Default;
        ImageResourceBudgetConfigurator.Apply(imageResourceBudget);
        services.AddSingleton(imageResourceBudget);
        services.AddSingleton(configurationStore);
        services.AddSingleton<IProcessingPresetStore>(_ =>
            new JsonProcessingPresetStore(Path.Combine(dataDirectory, "presets.json")));
        services.AddSingleton<IConfigurationPackageService, JsonConfigurationPackageService>();
        services.AddSingleton<IAtomicFileWriter, AtomicFileWriter>();
        services.AddSingleton(new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(20)
        });
        services.AddSingleton<IAiModelManager>(provider =>
            new LocalAiModelManager(
                provider.GetRequiredService<HttpClient>(),
                Path.Combine(dataDirectory, "models")));
        services.AddSingleton<IAssistantResourceCoordinator, AssistantResourceCoordinator>();
        services.AddSingleton<IAiLocalDiagnostics>(provider =>
            new LocalAiDiagnostics(
                provider.GetRequiredService<IAiModelManager>(),
                applicationVersion: typeof(App).Assembly.GetName().Version));
        services.AddSingleton<IKnowledgeStore>(_ =>
            new DeferredKnowledgeStore(() =>
                new SqliteKnowledgeStore(Path.Combine(dataDirectory, "assistant", "knowledge"))));
        services.AddSingleton<IAssistantPreferencesStore>(_ =>
            new JsonAssistantPreferencesStore(Path.Combine(dataDirectory, "assistant")));
        services.AddSingleton(_ =>
            new AssistantModelManager(Path.Combine(dataDirectory, "assistant-models")));
        services.AddSingleton<IAssistantModelManager>(provider =>
            provider.GetRequiredService<AssistantModelManager>());
        services.AddSingleton<IAssistantModelDownloader>(provider =>
            new AssistantModelDownloader(
                provider.GetRequiredService<IAssistantModelManager>(),
                Path.Combine(dataDirectory, "assistant-downloads"),
                provider.GetRequiredService<IAssistantResourceCoordinator>()));
        services.AddSingleton<IOfflineAssistantEngine, OfflineAssistantEngine>();
        services.AddSingleton<IAssistantFilePicker, AssistantFilePicker>();
        services.AddSingleton<AssistantViewModel>();
        services.AddSingleton<OnnxBackgroundRemovalEngine>();
        services.AddSingleton<IBackgroundRemovalEngine>(provider =>
            new PrioritizedBackgroundRemovalEngine(
                provider.GetRequiredService<OnnxBackgroundRemovalEngine>(),
                provider.GetRequiredService<IAssistantResourceCoordinator>()));
        services.AddSingleton<IOutputPathResolver, OutputPathResolver>();
        services.AddSingleton<IFailedItemArchiver, FailedItemArchiver>();
        services.AddSingleton<IImageFileDiscovery, ImageFileDiscovery>();
        services.AddSingleton<IImageMetadataReader, MagickImageMetadataReader>();
        services.AddSingleton<IImagePreviewRenderer, MagickPreviewRenderer>();
        services.AddSingleton<IImageProcessor, MagickImageProcessor>();
        services.AddSingleton<ProcessingRequestValidator>();
        services.AddSingleton<ImageProcessingPipeline>();
        services.AddSingleton<ImportImagesUseCase>();
        services.AddSingleton<BuildPreviewUseCase>();
        services.AddSingleton<IDesktopFilePicker, DesktopFilePicker>();
        services.AddSingleton<IUserDialogService, UserDialogService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<ProcessingSettingsViewModel>();
        services.AddSingleton<ProcessingPresetViewModel>();
        services.AddSingleton<AiBackgroundRemovalViewModel>();
        services.AddSingleton<AppearanceSettingsViewModel>();
        services.AddSingleton<PreviewViewModel>();
        services.AddSingleton<FileQueueViewModel>();
        services.AddSingleton<BatchProgressViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private void SubscribeConfigurationChanges(MainWindowViewModel viewModel)
    {
        viewModel.Settings.PropertyChanged += OnConfigurationChanged;
        viewModel.Appearance.PropertyChanged += OnConfigurationChanged;
        viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
    }

    private void OnMainViewModelPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IncludeSubdirectories))
        {
            ScheduleConfigurationSave();
        }
    }

    private void OnConfigurationChanged(
        object? sender,
        PropertyChangedEventArgs e) =>
        ScheduleConfigurationSave();

    private void ScheduleConfigurationSave()
    {
        if (!_configurationReady)
        {
            return;
        }

        _saveCancellation?.Cancel();
        _saveCancellation?.Dispose();
        _saveCancellation = new CancellationTokenSource();
        _ = SaveConfigurationAfterDelayAsync(_saveCancellation.Token);
    }

    private async Task SaveConfigurationAfterDelayAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken);
            if (_configurationStore is not null && _mainViewModel is not null)
            {
                await _configurationStore.SaveAsync(
                    _mainViewModel.BuildConfiguration(),
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "自动保存配置失败。");
        }
    }

}
