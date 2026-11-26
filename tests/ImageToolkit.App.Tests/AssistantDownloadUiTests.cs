using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageToolkit.App.Services;
using ImageToolkit.App.Views;

namespace ImageToolkit.App.Tests;

/// <summary>UI-only contract tests: no network, downloader, application launch or real preferences.</summary>
[Collection(WpfRenderingCollection.Name)]
public sealed class AssistantDownloadUiTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static XDocument Source(string file) => XDocument.Load(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "ImageToolkit.App", file)));

    [Fact]
    public void Download_controls_have_separate_commands_and_active_pending_visibility()
    {
        var doc = Source("Views/AssistantPanel.xaml");
        foreach (var (name, command, visible) in new[]
                 {
                     ("PauseModelDownload", "PauseDownloadCommand", "IsDownloadActive"),
                     ("CancelModelDownload", "CancelDownloadCommand", "ShowDownloadControls"),
                     ("MinimizeModelDownload", "MinimizeDownloadCommand", "ShowDownloadControls")
                 })
        {
            var button = Named(doc, name);
            Assert.Equal($"{{Binding {command}}}", (string?)button.Attribute("Command"));
            Assert.Equal($"{{Binding {visible}, Converter={{StaticResource AssistantVisibility}}}}",
                (string?)button.Attribute("Visibility"));
            Assert.NotNull(button.Attribute("AutomationProperties.Name"));
            Assert.NotNull(button.Attribute("ToolTip"));
        }
        Assert.Equal("停止下载（暂停）", (string?)Named(doc, "PauseModelDownload").Attribute("Content"));
        Assert.Equal("{Binding DownloadActionText}", (string?)Named(doc, "RecommendedModelDownload").Attribute("Content"));
        Assert.Equal("{Binding DownloadStatus}", (string?)Named(doc, "DownloadProgressText").Attribute("Text"));
        Assert.Equal("{Binding SelectedAssistantTab, Mode=TwoWay}",
            (string?)Assert.Single(doc.Descendants(P + "TabControl")).Attribute("SelectedIndex"));
    }

    [Fact]
    public void Download_close_and_general_cancel_do_not_claim_to_stop_background_downloads()
    {
        var doc = Source("Views/AssistantPanel.xaml");
        var close = Named(doc, "CloseAssistantButton");
        Assert.Equal("{Binding CloseCommand}", (string?)close.Attribute("Command"));
        Assert.Equal("{Binding CloseActionText}", (string?)close.Attribute("Content"));
        Assert.Contains("继续", (string?)close.Attribute("ToolTip"));
        var cancelButtons = doc.Descendants(P + "Button")
            .Where(e => (string?)e.Attribute("Command") == "{Binding CancelCommand}").ToArray();
        Assert.Equal(2, cancelButtons.Length);
        Assert.All(cancelButtons, button => Assert.Equal(
            "{Binding ShowGeneralCancel, Converter={StaticResource AssistantVisibility}}",
            (string?)button.Attribute("Visibility")));
        Assert.Contains(doc.Descendants(P + "KeyBinding"), key =>
            (string?)key.Attribute("Key") == "Escape" &&
            (string?)key.Attribute("Command") == "{Binding CloseCommand}");
    }

    [Fact]
    public void Workbench_download_chip_opens_download_without_toggling_or_cancelling()
    {
        var doc = Source("MainWindow.xaml");
        var chip = Named(doc, "AssistantDownloadChip");
        Assert.Equal("{Binding Assistant.OpenDownloadCommand}", (string?)chip.Attribute("Command"));
        Assert.Equal("{Binding Assistant.ShowDownloadControls, Converter={StaticResource BooleanToVisibilityConverter}}",
            (string?)chip.Attribute("Visibility"));
        Assert.Contains(chip.Descendants(P + "TextBlock"), e =>
            (string?)e.Attribute("Text") == "{Binding Assistant.DownloadStatus}" &&
            (string?)e.Attribute("TextTrimming") == "CharacterEllipsis");
        Assert.Equal("{Binding Assistant.DownloadStatus}", (string?)chip.Attribute("ToolTip"));
        Assert.NotNull(chip.Attribute("AutomationProperties.Name"));
        Assert.InRange(double.Parse(chip.Attribute("Width")!.Value,
            System.Globalization.CultureInfo.InvariantCulture), 120, 160);
        var entry = Assert.Single(doc.Descendants(P + "Button"),
            e => (string?)e.Attribute("Command") == "{Binding Assistant.ToggleCommand}");
        Assert.Same(entry.Parent, chip.Parent);
        Assert.Equal("4", (string?)chip.Parent!.Attribute("Grid.Column"));
    }

    [Fact]
    public void Download_help_distinguishes_pause_cancel_minimize_and_offline_restart()
    {
        Assert.True(AssistantHelpCatalog.TryGet("download", out var help));
        Assert.NotNull(help);
        foreach (var phrase in new[] { "停止下载（暂停）", "继续下载", "取消下载", "下载最小化",
                     "退出", "不自动联网", "无法续传", "明确", "断点", "已安装模型" })
            Assert.Contains(phrase, help.Text);
        Assert.DoesNotContain("不支持断点续传", help.Text);
        Assert.True(AssistantHelpCatalog.TryGet("ask", out var ask));
        Assert.NotNull(ask);
        Assert.Contains("下载", ask.Text);
        Assert.DoesNotContain("关闭侧栏会停止当前操作", ask.Text);
    }

    [Theory]
    [InlineData(true, false, false, 14)]
    [InlineData(false, true, false, 14)]
    [InlineData(false, false, false, 14)]
    [InlineData(false, false, true, 14)]
    [InlineData(true, false, false, 18)]
    [InlineData(false, true, false, 18)]
    public void Download_panel_renders_active_paused_idle_and_question_states(bool active, bool pending, bool questionBusy, int fontSize) =>
        DarkDialogTests.OnSta(() =>
        {
            var state = new DownloadUiState(active, pending, questionBusy) { SelectedAssistantTab = 2 };
            var view = new AssistantPanel { DataContext = state };
            view.Resources["AppFontSize"] = (double)fontSize;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ImageToolkit.App;component/Resources/Controls.xaml", UriKind.Relative)
            });
            Layout(view);
            var tabs = Assert.Single(Descendants(view).OfType<TabControl>());
            Assert.Equal(2, tabs.SelectedIndex); // OpenDownloadCommand selects settings before opening.
            var pause = Assert.IsType<Button>(view.FindName("PauseModelDownload"));
            var cancel = Assert.IsType<Button>(view.FindName("CancelModelDownload"));
            var minimize = Assert.IsType<Button>(view.FindName("MinimizeModelDownload"));
            Assert.Equal(active ? Visibility.Visible : Visibility.Collapsed, pause.Visibility);
            Assert.Equal(state.ShowDownloadControls ? Visibility.Visible : Visibility.Collapsed, cancel.Visibility);
            Assert.Equal(cancel.Visibility, minimize.Visibility);
            Assert.Same(state.PauseDownloadCommand, pause.Command);
            Assert.Same(state.CancelDownloadCommand, cancel.Command);
            Assert.Same(state.MinimizeDownloadCommand, minimize.Command);
            foreach (var button in new[] { pause, cancel, minimize }.Where(b => b.Visibility == Visibility.Visible))
            {
                Assert.True(button.IsEnabled);
                Assert.True(button.Focusable);
                Assert.True(button.IsTabStop);
                Assert.True(button.ActualHeight >= 36);
                var bounds = button.TransformToAncestor(view).TransformBounds(new Rect(button.RenderSize));
                Assert.InRange(bounds.Right, 1, 480);
            }
            var primary = Assert.IsType<Button>(view.FindName("RecommendedModelDownload"));
            Assert.Equal(state.DownloadActionText, primary.Content);
            Assert.Same(state.DownloadModelCommand, primary.Command);
            Assert.Equal(!active, primary.IsEnabled);
            Assert.Equal(state.CloseActionText, Assert.IsType<Button>(view.FindName("CloseAssistantButton")).Content);
            Assert.Equal(state.DownloadStatus, Assert.IsType<TextBlock>(view.FindName("DownloadProgressText")).Text);
            Assert.Equal(questionBusy ? Visibility.Visible : Visibility.Collapsed,
                Assert.IsType<Button>(view.FindName("GeneralAssistantCancel")).Visibility);
            DarkDialogTests.SaveImage(view, $"download-panel-{(active ? "active" : pending ? "paused" : questionBusy ? "question" : "idle")}-{fontSize}");
            tabs.SelectedIndex = 0;
            Layout(view);
            Assert.Equal(0, state.SelectedAssistantTab);
            Assert.Equal(questionBusy ? Visibility.Visible : Visibility.Collapsed,
                Assert.IsType<Button>(view.FindName("QuestionCancel")).Visibility);
            state.SelectedAssistantTab = 2;
            Layout(view);
            Assert.Equal(2, tabs.SelectedIndex); // Reopening downloads also works on an existing panel.
            state.Status = "图片处理完成 · 或已显示另一个问题的说明";
            Layout(view);
            Assert.Equal(state.DownloadStatus, Assert.IsType<TextBlock>(view.FindName("DownloadProgressText")).Text);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Download_chip_renders_bounded_next_to_ai_in_both_themes(bool dark) =>
        DarkDialogTests.OnSta(() =>
        {
            var doc = Source("MainWindow.xaml");
            var header = Named(doc, "AssistantDownloadChip").Parent!;
            var styles = new[] { "AssistantEntryButton", "AssistantDownloadStatusButton" }
                .Select(key => new XElement(Assert.Single(doc.Descendants(P + "Style"),
                    e => (string?)e.Attribute(X + "Key") == key)));
            var markup = new XElement(P + "UserControl",
                new XElement(P + "UserControl.Resources", new XElement(P + "ResourceDictionary",
                    new XElement(P + "ResourceDictionary.MergedDictionaries",
                        new[] { dark ? "Colors.Dark.xaml" : "Colors.xaml", "Controls.xaml" }.Select(name =>
                            new XElement(P + "ResourceDictionary", new XAttribute("Source",
                                $"/ImageToolkit.App;component/Resources/{name}")))),
                    new XElement(P + "BooleanToVisibilityConverter", new XAttribute(X + "Key", "BooleanToVisibilityConverter")),
                    styles)),
                new XElement(P + "Border", new XAttribute("Background", "{DynamicResource SurfaceBrush}"),
                    new XAttribute("Padding", "12"), new XElement(header)));
            var view = Assert.IsType<UserControl>(XamlReader.Parse(markup.ToString()));
            foreach (var state in new[]
                     {
                         new DownloadUiState(true, false, false),
                         new DownloadUiState(false, true, false),
                         new DownloadUiState(false, false, false)
                     })
            {
                view.DataContext = new { Assistant = state };
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                view.Measure(new Size(260, 90));
                view.Arrange(new Rect(0, 0, 260, 90));
                view.UpdateLayout();
                var chip = Assert.Single(Descendants(view).OfType<Button>(), b => b.Name == "AssistantDownloadChip");
                var entry = Assert.Single(Descendants(view).OfType<Button>(), b => Equals(b.Content, "AI"));
                Assert.Equal(state.ShowDownloadControls ? Visibility.Visible : Visibility.Collapsed, chip.Visibility);
                Assert.Equal(56d, entry.ActualWidth);
                if (!state.ShowDownloadControls) continue;
                Assert.True(chip.IsEnabled);
                Assert.True(chip.Focusable);
                Assert.True(chip.IsTabStop);
                Assert.Same(state.OpenDownloadCommand, chip.Command);
                Assert.Equal(state.DownloadStatus, chip.ToolTip);
                Assert.Equal(148d, chip.ActualWidth);
                var bounds = chip.TransformToAncestor(view).TransformBounds(new Rect(chip.RenderSize));
                Assert.True(bounds.Right < entry.TransformToAncestor(view).Transform(new Point()).X);
                Assert.True(entry.TransformToAncestor(view).TransformBounds(new Rect(entry.RenderSize)).Right <= 260);
                DarkDialogTests.SaveImage(view, $"download-chip-{(dark ? "dark" : "light")}-{(state.IsDownloadActive ? "active" : "paused")}", 2);
            }
        });

    private static XElement Named(XDocument doc, string name) =>
        Assert.Single(doc.Descendants(), e => (string?)e.Attribute(X + "Name") == name);

    private static void Layout(FrameworkElement view)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        view.Measure(new Size(500, 660));
        view.Arrange(new Rect(0, 0, 500, 660));
        view.UpdateLayout();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    public sealed class DownloadUiState : ObservableObject
    {
        private readonly bool _active, _pending, _questionBusy;
        private int _selectedAssistantTab;
        private string _status;

        public DownloadUiState(bool active, bool pending, bool questionBusy)
        {
            _active = active;
            _pending = pending;
            _questionBusy = questionBusy;
            _status = questionBusy ? "正在回答问题" : "本地使用说明";
            DownloadModelCommand = new RelayCommand(() => { }, () => !active);
            PauseDownloadCommand = new RelayCommand(() => { }, () => active);
            CancelDownloadCommand = new RelayCommand(() => { }, () => active || pending);
            MinimizeDownloadCommand = new RelayCommand(() => { }, () => active || pending);
            CancelCommand = new RelayCommand(() => { }, () => questionBusy);
        }

        public bool IsOpen { get; set; } = true;
        public bool IsEnabled { get; set; }
        public bool RememberHabits { get; set; }
        public int SelectedAssistantTab
        {
            get => _selectedAssistantTab;
            set => SetProperty(ref _selectedAssistantTab, value);
        }
        public bool IsDownloadActive => _active;
        public bool HasPendingDownload => _pending;
        public bool ShowDownloadControls => _active || _pending;
        public bool IsBusy => _active || _questionBusy;
        public bool ShowGeneralCancel => IsBusy && !_active;
        public string Status
        {
            get => _status;
            set => SetProperty(ref _status, value);
        }
        public string DownloadStatus => _active ? "正在下载 · 42% · 1.05 / 2.5 GB" : _pending ? "下载已暂停 · 保留本地断点" : "";
        public string DownloadActionText => _pending ? "继续下载" : "一键下载推荐模型";
        public string CloseActionText => _active ? "下载最小化" : "关闭";
        public string ModelSummary => "尚未安装语言模型";
        public string Question { get; set; } = "";
        public ICommand DownloadModelCommand { get; }
        public ICommand PauseDownloadCommand { get; }
        public ICommand CancelDownloadCommand { get; }
        public ICommand MinimizeDownloadCommand { get; }
        public ICommand OpenDownloadCommand { get; } = new RelayCommand(() => { });
        public ICommand CloseCommand { get; } = new RelayCommand(() => { });
        public ICommand CancelCommand { get; }
        public ICommand ToggleCommand { get; } = new RelayCommand(() => { });
    }
}
