using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using System.Xml.Linq;

namespace ImageToolkit.App.Tests;

[Collection(WpfRenderingCollection.Name)]
public sealed class UiPolishRenderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Theme_semantics_are_readable_and_replace_existing_vector_and_card_colors(bool dark) =>
        DarkDialogTests.OnSta(() =>
        {
            var window = LoadWorkbench(dark, 14);
            try
            {
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1320, 820));
                content.Arrange(new Rect(0, 0, 1320, 820));
                content.UpdateLayout();
                Color ColorOf(string key) => Assert.IsType<SolidColorBrush>(window.FindResource(key)).Color;
                Assert.Equal(ColorConverter.ConvertFromString("#171B2D"), ColorOf("NavigationSurfaceBrush"));
                if (!dark)
                {
                    Assert.Equal(ColorConverter.ConvertFromString("#F5F6FA"), ColorOf("WindowBackgroundBrush"));
                    Assert.Equal(ColorConverter.ConvertFromString("#252B3D"), ColorOf("TextPrimaryBrush"));
                    Assert.Equal(ColorConverter.ConvertFromString("#7054DE"), ColorOf("PrimaryBrush"));
                    Assert.Equal(ColorConverter.ConvertFromString("#5C40C7"), ColorOf("PrimaryHoverBrush"));
                    Assert.Equal(ColorConverter.ConvertFromString("#F0ECFC"), ColorOf("SelectionBrush"));
                }
                foreach (var surface in new[] { "WindowBackgroundBrush", "SurfaceBrush", "SurfaceAltBrush" })
                foreach (var text in new[] { "TextPrimaryBrush", "TextSecondaryBrush" })
                    Assert.True(Contrast(ColorOf(text), ColorOf(surface)) >= 4.5, $"{text} on {surface} in dark={dark}");
                Assert.True(Contrast(ColorOf("NavigationTextBrush"), ColorOf("NavigationSurfaceBrush")) >= 4.5);
                Assert.True(Contrast(Colors.White, ColorOf("PrimaryBrush")) >= 4.5);
                Assert.IsType<SolidColorBrush>(window.FindResource("WarmWarningSurfaceBrush"));

                var card = Assert.IsType<Border>(window.FindName("PreviewWorkspaceCard"));
                var fill = Assert.IsType<LinearGradientBrush>(card.Background);
                Assert.NotEqual(fill.GradientStops[0].Color, fill.GradientStops[^1].Color);
                var entry = Assert.Single(Descendants(content).OfType<Button>(), b => Equals(b.Content, "AI"));
                var core = Assert.IsType<Ellipse>(entry.Template.FindName("Core", entry));
                var orbit = Assert.IsType<Ellipse>(entry.Template.FindName("Orbit", entry));
                var coreBefore = Assert.IsType<LinearGradientBrush>(core.Fill).GradientStops[0].Color;
                var orbitBefore = Assert.IsType<LinearGradientBrush>(orbit.Stroke).GradientStops[1].Color;
                var cardBefore = fill.GradientStops[^1].Color;
                Assert.False(Assert.IsType<System.Windows.Shapes.Path>(window.FindName("PreviewCropCorners")).IsHitTestVisible);
                window.Resources.MergedDictionaries[0] = Theme(!dark);
                content.UpdateLayout();
                Assert.NotEqual(coreBefore, Assert.IsType<LinearGradientBrush>(core.Fill).GradientStops[0].Color);
                Assert.NotEqual(orbitBefore, Assert.IsType<LinearGradientBrush>(orbit.Stroke).GradientStops[1].Color);
                Assert.NotEqual(cardBefore, Assert.IsType<LinearGradientBrush>(card.Background).GradientStops[^1].Color);
                Assert.True(entry.IsEnabled);
                Assert.True(entry.IsTabStop);
                Assert.True(entry.Focusable);
            }
            finally { window.Close(); }
        });

    [Fact]
    public void Icon_generator_emits_decodable_transparent_frames_with_the_brand_palette() =>
        DarkDialogTests.OnSta(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "ImageToolkit-icon-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var output = Path.Combine(directory, "nested", "generated.ico");
                var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                foreach (var argument in new[] { "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File",
                             UiPolishTests.RepositoryFile("scripts/generate-icon.ps1"), "-OutputPath", output })
                    start.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(start)!;
                var standardOutput = process.StandardOutput.ReadToEndAsync();
                var standardError = process.StandardError.ReadToEndAsync();
                var exited = process.WaitForExit(30_000);
                if (!exited) process.Kill(entireProcessTree: true);
                Assert.True(exited, "Icon generator exceeded 30 seconds.");
                Assert.True(process.ExitCode == 0, standardError.GetAwaiter().GetResult() + standardOutput.GetAwaiter().GetResult());
                Assert.InRange(new FileInfo(output).Length, 1, 256 * 1024);
                using var reader = new BinaryReader(File.OpenRead(output));
                Assert.Equal(0, reader.ReadUInt16());
                Assert.Equal(1, reader.ReadUInt16());
                var sizes = new[] { 16, 24, 32, 48, 64, 128, 256 };
                Assert.Equal(sizes.Length, reader.ReadUInt16());
                foreach (var size in sizes)
                {
                    var width = reader.ReadByte();
                    var height = reader.ReadByte();
                    Assert.Equal(size, width == 0 ? 256 : width);
                    Assert.Equal(size, height == 0 ? 256 : height);
                    reader.ReadUInt16();
                    Assert.Equal(1, reader.ReadUInt16());
                    Assert.Equal(32, reader.ReadUInt16());
                    var length = reader.ReadUInt32();
                    var offset = reader.ReadUInt32();
                    var nextEntry = reader.BaseStream.Position;
                    Assert.InRange(offset + length, 0L, reader.BaseStream.Length);
                    reader.BaseStream.Position = offset;
                    using var image = new MemoryStream(reader.ReadBytes((int)length));
                    var frame = new PngBitmapDecoder(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    Assert.Equal(size, frame.PixelWidth);
                    Assert.Equal(size, frame.PixelHeight);
                    var pixels = new byte[size * size * 4];
                    new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, size * 4, 0);
                    Assert.Equal(0, pixels[3]); // Transparent outside the rounded tile.
                    var purple = 0;
                    var cyan = 0;
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        if (pixels[i + 3] < 200) continue;
                        if (pixels[i] > 160 && pixels[i + 1] < 140 && pixels[i + 2] > 70) purple++;
                        if (pixels[i] > 160 && pixels[i + 1] > 150 && pixels[i + 2] < 130) cyan++;
                    }
                    Assert.True(purple > size * size / 25, $"Purple lens missing at {size}px.");
                    Assert.True(cyan > size * size / 150, $"Cyan orbit missing at {size}px.");
                    reader.BaseStream.Position = nextEntry;
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
        });

    private static ResourceDictionary Theme(bool dark) => new()
    {
        Source = new Uri($"/ImageToolkit.App;component/Resources/Colors{(dark ? ".Dark" : "")}.xaml", UriKind.Relative)
    };

    private static double Contrast(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255d;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Diagnostic_report_is_read_only_scrollable_and_save_is_bound(bool dark) =>
        DarkDialogTests.OnSta(() =>
        {
            var window = LoadWorkbench(dark, 18);
            try
            {
                var command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => { });
                var preview = new ImageToolkit.Domain.Models.AiLocalDiagnosticReport(
                    new Version(3, 1, 0), new Version(10, 0),
                    System.Runtime.InteropServices.Architecture.X64,
                    System.Runtime.InteropServices.Architecture.X64, true,
                    ImageToolkit.Domain.Models.AiNativeBinaryCheck.CandidatePresent,
                    ImageToolkit.Domain.Models.AiModelInstallationCheck.InstalledMarkerValid,
                    new Version(10, 0, 19042)).ToPreviewText();
                window.DataContext = new
                {
                    AiBackgroundRemoval = new
                    {
                        DiagnosticPreview = preview,
                        CheckDiagnosticsCommand = command, ExportDiagnosticsCommand = command,
                        CancelInstallCommand = command
                    },
                    Settings = new ImageToolkit.App.ViewModels.ProcessingSettingsViewModel(),
                    Assistant = new { IsOpen = false }
                };
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 680));
                content.Arrange(new Rect(0, 0, 1024, 680));
                content.UpdateLayout();
                var tab = Assert.Single(Descendants(content).OfType<TabItem>(),
                    t => Equals(t.Header, "AI 与背景"));
                tab.IsSelected = true;
                content.UpdateLayout();
                var group = Assert.Single(Descendants(content).OfType<Expander>(),
                    g => Equals(g.Header, "本机故障检查（按需展开）"));
                Assert.False(group.IsExpanded);
                group.IsExpanded = true;
                content.UpdateLayout();
                var box = Assert.Single(Descendants(group).OfType<TextBox>());
                Assert.True(box.IsReadOnly);
                Assert.Equal(preview, box.Text);
                Assert.InRange(box.ActualHeight, 64, 260);
                Assert.Equal(ScrollBarVisibility.Auto, box.VerticalScrollBarVisibility);
                var save = Assert.Single(Descendants(group).OfType<Button>(),
                    b => Equals(b.Content, "保存预览报告…"));
                Assert.Same(command, save.Command);
                Assert.True(save.ActualWidth > 100);
                // Render the real production group in full, even when the workbench page scrolls.
                var groupWidth = group.ActualWidth;
                Assert.IsType<StackPanel>(group.Parent).Children.Remove(group);
                var capture = new Border
                {
                    Child = group, Width = groupWidth, Background = window.Background,
                    Resources = window.Resources, DataContext = window.DataContext
                };
                capture.Measure(new Size(groupWidth, double.PositiveInfinity));
                capture.Arrange(new Rect(capture.DesiredSize));
                capture.UpdateLayout();
                DarkDialogTests.SaveImage(capture, $"diagnostic-report-{(dark ? "dark" : "light")}", 1.5);
                Assert.False(window.IsVisible);
            }
            finally { window.Close(); }
        });

    [Fact]
    public void Refinement_0909_core_renders_static_layers_and_keeps_click_and_keyboard_contract() =>
        DarkDialogTests.OnSta(() =>
        {
            var path = UiPolishTests.RepositoryFile("src/ImageToolkit.App/MainWindow.xaml");
            XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var markup = XDocument.Load(path);
            var styleMarkup = Assert.Single(markup.Descendants(p + "Style"),
                e => (string?)e.Attribute(x + "Key") == "AssistantEntryButton");
            foreach (var dark in new[] { true, false })
            {
                var activations = 0;
                var command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => activations++);
                var entry = new ActivationButton { Content = "AI", Style = (Style)XamlReader.Parse(styleMarkup.ToString()) };
                entry.DataContext = new { Assistant = new { IsOpen = false, ToggleCommand = command } };
                entry.SetBinding(Button.CommandProperty, new Binding("Assistant.ToggleCommand"));
                var canvas = new Border { Width = 160, Height = 100, Child = entry };
                canvas.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"/ImageToolkit.App;component/Resources/Colors{(dark ? ".Dark" : "")}.xaml", UriKind.Relative)
                });
                canvas.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                canvas.Measure(new Size(160, 100));
                canvas.Arrange(new Rect(0, 0, 160, 100));
                canvas.UpdateLayout();
                Assert.Equal(56d, entry.ActualWidth);
                Assert.Equal(56d, entry.ActualHeight);
                Assert.True(entry.IsEnabled);
                Assert.True(entry.Focusable);
                Assert.True(entry.IsTabStop);
                Assert.Same(command, entry.Command);
                entry.Activate(); // Actual WPF Button.OnClick path; no displayed/native window.
                Assert.Equal(1, activations);
                var core = Assert.IsType<Ellipse>(entry.Template.FindName("Core", entry));
                Assert.Equal(3, Assert.IsType<LinearGradientBrush>(core.Fill).GradientStops.Count);
                var orbit = Assert.IsType<Ellipse>(entry.Template.FindName("Orbit", entry));
                Assert.Equal(3, Assert.IsType<LinearGradientBrush>(orbit.Stroke).GradientStops.Count);
                Assert.False(orbit.IsHitTestVisible);
                var glow = Assert.IsType<Ellipse>(entry.Template.FindName("Glow", entry));
                Assert.IsType<RadialGradientBrush>(glow.Fill);
                Assert.Equal(Visibility.Collapsed, ((Ellipse)entry.Template.FindName("FocusRing", entry)).Visibility);
                Assert.Equal(Color.FromRgb(0xF1, 0xFB, 0xFF), Assert.IsType<SolidColorBrush>(entry.Foreground).Color);
                DarkDialogTests.SaveImage(canvas, $"ai-core-{(dark ? "dark" : "light")}-idle", 2);
                entry.DataContext = new { Assistant = new { IsOpen = true, ToggleCommand = command } };
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                canvas.UpdateLayout();
                Assert.Equal(Visibility.Visible, ((Ellipse)entry.Template.FindName("FocusRing", entry)).Visibility);
                Assert.Equal(1d, glow.Opacity);
                DarkDialogTests.SaveImage(canvas, $"ai-core-{(dark ? "dark" : "light")}-open", 2);
            }
        });

    private sealed class ActivationButton : Button
    {
        public void Activate() => OnClick();
    }

    [Theory]
    [InlineData(1024, 680, 18)]
    [InlineData(1320, 820, 14)]
    public void Workbench_active_download_header_keeps_actions_clear_at_minimum_and_default_size(
        int width, int height, int fontSize) =>
        DarkDialogTests.OnSta(() =>
        {
            foreach (var dark in new[] { true, false })
            {
                var window = LoadWorkbench(dark, fontSize);
                try
                {
                    window.Width = width;
                    window.Height = height;
                    var state = new ActiveWorkbenchState();
                    window.DataContext = state;
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                    var content = (FrameworkElement)window.Content;
                    content.Measure(new Size(width, height));
                    content.Arrange(new Rect(0, 0, width, height));
                    content.UpdateLayout();
                    Assert.False(window.IsVisible);

                    var addFiles = Assert.Single(Descendants(content).OfType<Button>(),
                        button => ReferenceEquals(button.Command, state.AddFilesCommand));
                    var addFolder = Assert.Single(Descendants(content).OfType<Button>(),
                        button => ReferenceEquals(button.Command, state.AddFolderCommand));
                    var header = Assert.IsType<Grid>(addFiles.Parent);
                    var include = Assert.Single(header.Children.OfType<CheckBox>());
                    var center = Assert.Single(header.Children.OfType<StackPanel>());
                    var chip = Assert.Single(Descendants(header).OfType<Button>(),
                        button => button.Name == "AssistantDownloadChip");
                    var entry = Assert.Single(Descendants(header).OfType<Button>(),
                        button => Equals(button.Content, "AI"));
                    Assert.Equal((double)fontSize, addFiles.FontSize); // Actually exercise the requested large font.
                    Assert.Equal(148d, chip.ActualWidth);
                    Assert.Equal(56d, entry.ActualWidth);
                    Assert.Equal(56d, entry.ActualHeight);
                    Assert.Same(state.Assistant.OpenDownloadCommand, chip.Command);
                    Assert.Equal(state.Assistant.DownloadStatus, chip.ToolTip);

                    // Check the complete real header, not a separately rendered download/AI fragment.
                    var controls = new Control[] { addFiles, addFolder, include, chip, entry };
                    foreach (var control in controls)
                    {
                        Assert.Equal(Visibility.Visible, control.Visibility);
                        Assert.True(control.IsEnabled);
                        Assert.True(control.Focusable);
                        Assert.True(control.ActualHeight >= control.FontSize);
                        Assert.True(control.ActualWidth + control.Margin.Left + control.Margin.Right + 0.5 >=
                                    control.DesiredSize.Width, $"Header control was squeezed: {control}");
                        var bounds = Bounds(control, header);
                        Assert.True(bounds.Left >= -0.5 && bounds.Right <= header.ActualWidth + 0.5 &&
                                    bounds.Top >= -0.5 && bounds.Bottom <= header.ActualHeight + 0.5,
                            $"Header control outside available space: {control}, {bounds}, header={header.RenderSize}");
                    }
                    Assert.True(center.ClipToBounds);
                    Assert.Equal(HorizontalAlignment.Stretch, center.HorizontalAlignment);
                    Assert.True(center.ActualWidth > 0, "Actions must leave a bounded area for title/status.");
                    var regions = controls.Cast<FrameworkElement>().Append(center).Select(e => Bounds(e, header)).ToArray();
                    for (var i = 0; i < regions.Length; i++)
                    for (var j = i + 1; j < regions.Length; j++)
                    {
                        var overlap = Rect.Intersect(regions[i], regions[j]);
                        Assert.True(overlap.IsEmpty || overlap.Width <= 0.5 || overlap.Height <= 0.5,
                            $"Header regions overlap at {width}px / font {fontSize}: {regions[i]} vs {regions[j]}");
                    }
                    var labels = center.Children.OfType<TextBlock>().ToArray();
                    Assert.Equal(2, labels.Length);
                    foreach (var label in labels)
                    {
                        Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
                        Assert.Equal(TextWrapping.NoWrap, label.TextWrapping);
                        Assert.Equal(label.Text, label.ToolTip); // Full text remains available when abbreviated.
                        Assert.True(label.ActualWidth <= center.ActualWidth + 0.5);
                        var bounds = Bounds(label, center);
                        Assert.True(bounds.Left >= -0.5 && bounds.Right <= center.ActualWidth + 0.5 &&
                                    bounds.Top >= -0.5 && bounds.Bottom <= center.ActualHeight + 0.5);
                    }
                    Assert.Equal(state.WorkspaceTitle, labels[0].Text);
                    Assert.Equal(state.Progress.StatusText, labels[1].Text);
                    var headerBounds = Bounds(header, content);
                    Assert.True(headerBounds.Left >= 0 && headerBounds.Right <= width + 0.5);
                    DarkDialogTests.SaveImage(content,
                        $"workbench-active-{(dark ? "dark" : "light")}-{width}x{height}-font{fontSize}");
                }
                finally
                {
                    window.Close();
                }
            }
        });

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private sealed class ActiveWorkbenchState
    {
        public string WorkspaceTitle => "苏影枢 · 图片批处理工作台 · 商品详情及透明背景素材质量复核";
        public ActiveWorkbenchProgress Progress { get; } = new();
        public bool IncludeSubdirectories { get; set; } = true;
        public bool ShowStartAction => true;
        public bool ShowNewBatchAction => false;
        public bool IsCompletionNoticeVisible => false;
        public CommunityToolkit.Mvvm.Input.RelayCommand AddFilesCommand { get; } = new(() => { });
        public CommunityToolkit.Mvvm.Input.RelayCommand AddFolderCommand { get; } = new(() => { });
        public AssistantDownloadUiTests.DownloadUiState Assistant { get; } = new(true, false, false) { IsOpen = false };
        public ImageToolkit.App.ViewModels.ProcessingSettingsViewModel Settings { get; } = new();
    }

    private sealed class ActiveWorkbenchProgress
    {
        public string StatusText => "正在处理第 128 / 1024 张图片 · 保留透明通道并等待模型下载完成（图片任务继续运行）";
    }

    [Fact]
    public void Workbench_role_tabs_and_ai_entry_render_in_both_themes_without_showing_window() =>
        DarkDialogTests.OnSta(() =>
        {
            foreach (var dark in new[] { true, false })
            {
                var window = LoadWorkbench(dark, 14);
                window.DataContext = new
                {
                    WorkspaceTitle = "苏影枢 · 本地图片工作台",
                    Progress = new { StatusText = "准备就绪" },
                    ShowStartAction = true, ShowNewBatchAction = false,
                    IsCompletionNoticeVisible = false,
                    Assistant = new { IsOpen = false, ShowDownloadControls = false, DownloadStatus = "" },
                    Settings = new ImageToolkit.App.ViewModels.ProcessingSettingsViewModel()
                };
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1320, 820));
                content.Arrange(new Rect(0, 0, 1320, 820));
                content.UpdateLayout();
                Assert.False(window.IsVisible);
                var roleTabs = Descendants(content).OfType<TabItem>()
                    .Where(tab => tab.Style == window.Resources["ParameterRoleTab"]).ToArray();
                Assert.Equal(6, roleTabs.Length);
                Assert.All(roleTabs, tab => Assert.True(tab.ActualHeight >= 44, $"Clipped header: {tab.Header}, height={tab.ActualHeight}"));
                Assert.True(roleTabs[0].TransformToAncestor(content).Transform(new Point()).Y <=
                            roleTabs[3].TransformToAncestor(content).Transform(new Point()).Y,
                    "Parameter header rows must keep their declared order when selection changes.");
                Assert.Equal(6, roleTabs.Select(t => ((SolidColorBrush)t.BorderBrush).Color).Distinct().Count());
                var entry = Assert.Single(Descendants(content).OfType<Button>(), b => Equals(b.Content, "AI"));
                Assert.Equal(56, entry.ActualWidth);
                Assert.Equal(56, entry.ActualHeight);
                Assert.NotNull(entry.Template.FindName("FocusRing", entry));
                var heading = Assert.Single(Descendants(content).OfType<TextBlock>(), t => t.Text == "处理参数");
                Assert.Equal(((SolidColorBrush)window.FindResource("TextPrimaryBrush")).Color,
                    ((SolidColorBrush)heading.Foreground).Color);
                DarkDialogTests.SaveImage(content, $"workbench-{(dark ? "dark" : "light")}");

                // Capture every role selected, at the real 400px parameter column width.
                var positions = roleTabs.Select(t => t.TransformToAncestor(content).Transform(new Point())).ToArray();
                var headerPanel = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(
                    VisualTreeHelper.GetParent(roleTabs[0]));
                Assert.Equal(2, headerPanel.Rows);
                Assert.Equal(3, headerPanel.Columns);
                foreach (var tab in roleTabs)
                {
                    tab.IsSelected = true;
                    content.UpdateLayout();
                    var tint = (Border)tab.Template.FindName("Tint", tab);
                    Assert.Equal(1d, tint.Opacity);
                    Assert.Equal(positions, roleTabs.Select(t => t.TransformToAncestor(content).Transform(new Point())).ToArray());
                    DarkDialogTests.SaveImage(headerPanel,
                        $"parameter-tabs-{(dark ? "dark" : "light")}-{Array.IndexOf(roleTabs, tab)}");
                }
                var tabControl = (TabControl)ItemsControl.ItemsControlFromItemContainer(roleTabs[0]);
                DarkDialogTests.SaveImage(headerPanel, $"parameter-tabs-{(dark ? "dark" : "light")}");
                Assert.Equal(5, tabControl.SelectedIndex);
                var originalAccent = ((SolidColorBrush)roleTabs[0].BorderBrush).Color;
                window.Resources.MergedDictionaries[0] = new ResourceDictionary
                {
                    Source = new Uri($"/ImageToolkit.App;component/Resources/Colors{(dark ? "" : ".Dark")}.xaml", UriKind.Relative)
                };
                content.UpdateLayout();
                Assert.NotEqual(originalAccent, ((SolidColorBrush)roleTabs[0].BorderBrush).Color);
                Assert.Equal(((SolidColorBrush)window.FindResource("TextPrimaryBrush")).Color,
                    ((SolidColorBrush)heading.Foreground).Color);
                window.Close();
            }
        });

    private static Window LoadWorkbench(bool dark, double fontSize)
    {
        var path = UiPolishTests.RepositoryFile("src/ImageToolkit.App/MainWindow.xaml");
        var document = XDocument.Load(path);
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = document.Root!;
        root.Attribute(x + "Class")!.Remove();
        // Load the actual production layout, without code-behind events/VM work or native windows.
        foreach (var attribute in root.DescendantsAndSelf().Attributes()
                     .Where(a => !a.IsNamespaceDeclaration && a.Value.StartsWith("On", StringComparison.Ordinal)).ToArray())
            attribute.Remove();
        foreach (var attribute in root.Attributes().Where(a => a.IsNamespaceDeclaration &&
                     a.Value.StartsWith("clr-namespace:", StringComparison.Ordinal)).ToArray())
        {
            var originalNamespace = attribute.Value;
            attribute.Value += ";assembly=ImageToolkit.App";
            foreach (var element in root.Descendants().Where(e => e.Name.NamespaceName == originalNamespace))
                element.Name = XName.Get(element.Name.LocalName, attribute.Value);
        }
        var resources = root.Element(p + "Window.Resources")!;
        var dictionary = new XElement(p + "ResourceDictionary",
            new XElement(p + "ResourceDictionary.MergedDictionaries",
                new[] { dark ? "Colors.Dark.xaml" : "Colors.xaml", "Controls.xaml", "Strings.zh-CN.xaml" }
                    .Select(name => new XElement(p + "ResourceDictionary",
                        new XAttribute("Source", $"/ImageToolkit.App;component/Resources/{name}")))),
            new XElement(p + "BooleanToVisibilityConverter", new XAttribute(x + "Key", "BooleanToVisibilityConverter")),
            resources.Elements().Select(e => new XElement(e)));
        resources.ReplaceNodes(dictionary);
        var window = (Window)XamlReader.Parse(document.ToString());
        window.Resources["AppFontSize"] = fontSize;
        window.Resources["WorkspaceBackgroundBrush"] = window.FindResource("WindowBackgroundBrush");
        return window;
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
}
