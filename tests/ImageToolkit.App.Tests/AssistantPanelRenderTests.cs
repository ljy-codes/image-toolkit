using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageToolkit.App.Services;
using ImageToolkit.App.ViewModels;
using ImageToolkit.App.Views;
using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.App.Tests;

/// <summary>Off-screen WPF layout verification; never opens a window or touches real user settings.</summary>
[Collection(WpfRenderingCollection.Name)]
public sealed class AssistantPanelRenderTests
{
    [Fact]
    public void Assistant_has_context_help_and_prominent_model_download()
    {
        DarkDialogTests.OnSta(() =>
        {
            var view = new AssistantPanel();
            var services = new Services();
            var vm = new AssistantViewModel(services, services, services, services, services, services, services, services);
            view.DataContext = vm;
            vm.IsOpen = true;
            view.Resources["AppFontSize"] = 14d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ImageToolkit.App;component/Resources/Colors.Dark.xaml", UriKind.Relative)
            });
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ImageToolkit.App;component/Resources/Controls.xaml", UriKind.Relative)
            });
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            Assert.Equal(Visibility.Visible, view.Visibility);
            view.ApplyTemplate();
            view.Measure(new Size(500, 660));
            view.Arrange(new Rect(0, 0, 500, 660));
            view.UpdateLayout();
            var tabs = Descendants(view).OfType<TabControl>().Single();
            tabs.SelectedIndex = 2;
            view.UpdateLayout();
            var helpButtons = Descendants(view).OfType<Button>()
                .Where(b => b.Content?.ToString() == "?").ToArray();
            Assert.True(helpButtons.Length >= 6, "Settings needs per-action clickable help, not paragraphs.");
            foreach (var button in helpButtons)
            {
                Assert.NotNull(button.Command);
                Assert.NotEmpty(System.Windows.Automation.AutomationProperties.GetName(button));
                Assert.True(button.Focusable);
                Assert.True(button.ActualWidth >= 28 && button.ActualHeight >= 28);
                button.Command.Execute(button.CommandParameter);
            }
            Assert.Equal(helpButtons.Length, services.HelpShown);
            var download = Assert.Single(Descendants(view).OfType<Button>(), b => b.Name == "RecommendedModelDownload");
            Assert.Contains("一键下载", download.Content?.ToString());
            Assert.Same(vm.DownloadModelCommand, download.Command);
            Assert.True(download.IsEnabled);
            var position = download.TransformToAncestor(view).TransformBounds(new Rect(download.RenderSize));
            Assert.True(position.Bottom < 500, "Recommended download must be visible without scrolling.");
            Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), t =>
                t.Text.Contains("默认关闭。开启后记录") || t.Text.Contains("自动习惯不采集图片"));
            foreach (var toggle in Descendants(view).OfType<CheckBox>())
                Assert.NotNull(toggle.Template.FindName("SwitchTrack", toggle));
            // The compact page fits at 660px; constrain height to exercise its actual scrollbar.
            view.Measure(new Size(500, 550));
            view.Arrange(new Rect(0, 0, 500, 550));
            view.UpdateLayout();
            var rail = Assert.Single(Descendants(view).OfType<Border>(),
                b => b.Name == "AssistantRail" && b.ActualHeight > 0);
            var color = Assert.IsType<SolidColorBrush>(rail.Background).Color;
            Assert.True(color.R + color.G + color.B < 180, "Assistant scroll rail should remain dark.");
            vm.ShutdownAsync().GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void Assistant_panel_renders_all_tabs_in_both_themes()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var dark in new[] { false, true })
                {
                    var view = new AssistantPanel();
                    var palette = dark ? "Colors.Dark.xaml" : "Colors.xaml";
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri($"/ImageToolkit.App;component/Resources/{palette}", UriKind.Relative)
                    });
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("/ImageToolkit.App;component/Resources/Controls.xaml", UriKind.Relative)
                    });
                    view.Resources["AppFontSize"] = 14d;
                    var services = new Services();
                    var vm = new AssistantViewModel(services, services, services, services, services, services, services, services);
                    vm.IsOpen = true;
                    vm.Messages.Add(new("我", "添加图片是什么意思？处理后会覆盖原图吗？", DateTimeOffset.Now));
                    vm.Messages.Add(new("离线助手", "添加图片会将文件加入待处理列表。处理前请确认输出位置和覆盖设置，先预览再开始批处理。", DateTimeOffset.Now)
                    {
                        EvidenceDetails = "本次提供给模型的参考（不代表每条均被采纳）\n" +
                            string.Join("\n", Enumerable.Repeat("明确偏好：商品图优先清晰，不覆盖原图。", 30))
                    });
                    vm.Messages.Add(new("本地说明", "这是本地使用说明，不是 AI 回答。模型下载需主动确认；问答仍在本机运行。", DateTimeOffset.Now));
                    vm.KnowledgeRecords.Add(new("明确偏好", "商品图优先输出透明背景 PNG，不覆盖原图。", DateTimeOffset.Now, 3));
                    view.DataContext = vm;
                    // Materialize all three role fixtures even when the compact viewport scrolls.
                    VirtualizingPanel.SetIsVirtualizing((ListBox)view.FindName("ConversationList"), false);
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                        () => { }, System.Windows.Threading.DispatcherPriority.DataBind);
                    view.ApplyTemplate();
                    view.Measure(new Size(500, 660));
                    view.Arrange(new Rect(0, 0, 500, 660));
                    view.UpdateLayout();
                    var tabs = Descendants(view).OfType<TabControl>().Single();
                    Assert.Equal(3, tabs.Items.Count);
                    var cards = Descendants(view).OfType<Border>().Where(b => b.Name == "MessageCard").ToArray();
                    Assert.Equal(3, cards.Length);
                    Assert.Equal(3, cards.Select(b => ((SolidColorBrush)b.Background).Color).Distinct().Count());
                    Assert.All(cards, card => Assert.True(card.ActualWidth <= 456, "Message card exceeds its viewport."));
                    Assert.Equal(3, tabs.Items.Cast<TabItem>().Select(t => ((SolidColorBrush)t.Tag).Color).Distinct().Count());
                    var evidence = Assert.Single(Descendants(view).OfType<Expander>(),
                        e => e.Name == "AnswerEvidence" && e.Visibility == Visibility.Visible);
                    Assert.False(evidence.IsExpanded);
                    evidence.IsExpanded = true;
                    view.UpdateLayout();
                    var evidenceText = Descendants(evidence).OfType<TextBox>().Single();
                    Assert.True(evidenceText.IsReadOnly);
                    Assert.InRange(evidenceText.ActualHeight, 1, 240);
                    var conversation = (ListBox)view.FindName("ConversationList");
                    var scroller = Descendants(conversation).OfType<ScrollViewer>().First();
                    var headerY = evidence.TranslatePoint(new Point(), conversation).Y;
                    scroller.ScrollToVerticalOffset(headerY);
                    view.UpdateLayout();
                    Assert.True(scroller.VerticalOffset > 0);
                    DarkDialogTests.SaveImage(view, $"assistant-evidence-{(dark ? "dark" : "light")}");
                    evidence.IsExpanded = false;
                    for (var i = 0; i < tabs.Items.Count; i++)
                    {
                        tabs.SelectedIndex = i;
                        view.UpdateLayout();
                        if (i == 2)
                        {
                            Assert.Contains(Descendants(view).OfType<Button>(), button =>
                                button.Name == "RecommendedModelDownload" &&
                                button.Content?.ToString() == "一键下载推荐模型");
                        }
                        var image = new RenderTargetBitmap(500, 660, 96, 96, PixelFormats.Pbgra32);
                        image.Render(view);
                        Assert.Equal(500, view.ActualWidth);
                        var output = Environment.GetEnvironmentVariable("IMAGE_TOOLKIT_ASSISTANT_RENDER");
                        if (!string.IsNullOrWhiteSpace(output))
                        {
                            Directory.CreateDirectory(output);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(image));
                            using var file = File.Create(Path.Combine(output, $"{(dark ? "dark" : "light")}-{i}.png"));
                            encoder.Save(file);
                        }
                    }
                    // Large UI text must retain an accessible, visible primary download action.
                    view.Resources["AppFontSize"] = 18d;
                    tabs.SelectedIndex = 2;
                    view.Measure(new Size(500, 660));
                    view.Arrange(new Rect(0, 0, 500, 660));
                    view.UpdateLayout();
                    var primary = (Button)view.FindName("RecommendedModelDownload");
                    var primaryBounds = primary.TransformToAncestor(view).TransformBounds(new Rect(primary.RenderSize));
                    Assert.True(primaryBounds.Right <= 480 && primaryBounds.Bottom <= 600);
                    DarkDialogTests.SaveImage(view, $"assistant-settings-{(dark ? "dark" : "light")}-large");
                    vm.ShutdownAsync().GetAwaiter().GetResult();
                }
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Off-screen rendering timed out.");
        Assert.Null(failure);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private sealed class Services : IKnowledgeStore, IOfflineAssistantEngine, IAssistantModelManager,
        IAssistantResourceCoordinator, IAssistantPreferencesStore, IUserDialogService, IAssistantFilePicker,
        IAssistantModelDownloader
    {
        public bool IsImageWorkActive => false;
        public bool Confirm(string message, string title = "请确认") => true;
        public int HelpShown { get; private set; }
        public void ShowMessage(string message, string title = "提示") => HelpShown++;
        public Task<string?> PickModelPathAsync() => Task.FromResult<string?>(null);
        public Task<AssistantPreferences> LoadAsync(CancellationToken ct) => Task.FromResult(new AssistantPreferences());
        public Task SaveAsync(AssistantPreferences preferences, CancellationToken ct) => Task.CompletedTask;
        public Task RecordAsync(KnowledgeKind kind, string text, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<KnowledgeEntry>> ReadAsync(string? query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<KnowledgeEntry>>([]);
        public Task<KnowledgeUsage> GetUsageAsync(CancellationToken ct) => Task.FromResult(new KnowledgeUsage(0, 5L * 1024 * 1024 * 1024, 0));
        public Task ClearAsync(KnowledgeDeleteFilter filter, CancellationToken ct) => Task.CompletedTask;
        public Task CompactAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> GenerateAsync(string prompt, CancellationToken ct) => Task.FromResult("建议");
        public Task<AssistantModelStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(new AssistantModelStatus(false, "未导入", 0, null));
        public Task ImportAsync(string sourcePath, IProgress<string>? progress, CancellationToken ct) => Task.CompletedTask;
        public Task RemoveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task DownloadAsync(IProgress<string>? progress, CancellationToken ct) => Task.CompletedTask;
        public Task<T> RunAssistantAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) => action(ct);
        public Task<IDisposable> AcquireImagePriorityAsync(CancellationToken ct) => Task.FromResult<IDisposable>(new Lease());
        public Task CancelAssistantAsync(CancellationToken ct) => Task.CompletedTask;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }
}
