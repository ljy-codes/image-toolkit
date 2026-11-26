using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageToolkit.App.Services;
using ImageToolkit.App.Views;

namespace ImageToolkit.App.Tests;

[Collection(WpfRenderingCollection.Name)]
public sealed class DarkDialogTests
{
    [Fact]
    public void Refinement_0909_dialog_has_ink_blue_thin_gradient_edge_and_noninteractive_accent() => OnSta(() =>
    {
        var dialog = new DarkDialog("仅更新视觉，不改变操作范围。", "操作确认", true);
        var shell = Assert.IsType<Border>(dialog.Content);
        Assert.Equal(Color.FromRgb(0x10, 0x18, 0x27), Assert.IsType<SolidColorBrush>(shell.Background).Color);
        Assert.Equal(new Thickness(1), shell.BorderThickness);
        Assert.Equal(3, Assert.IsType<LinearGradientBrush>(shell.BorderBrush).GradientStops.Count);
        var rail = Assert.IsType<Border>(dialog.FindName("DialogAccentRail"));
        Assert.False(rail.IsHitTestVisible);
        Assert.False(rail.Focusable);
        Assert.Equal(2d, rail.Height);
        Assert.IsType<LinearGradientBrush>(rail.Background);
        var card = Assert.IsType<Border>(dialog.FindName("MessageCard"));
        Assert.Equal(Color.FromRgb(0x19, 0x23, 0x34), Assert.IsType<SolidColorBrush>(card.Background).Color);
        Assert.True(((Button)dialog.FindName("CancelButton")).IsDefault);
        Assert.True(((Button)dialog.FindName("CancelButton")).IsEnabled);
        Assert.True(((Button)dialog.FindName("ConfirmButton")).IsEnabled);
        dialog.Close();
    });

    [Fact]
    public void Confirmation_is_opt_in_and_cancel_is_default_and_escape_action() => OnSta(() =>
    {
        var dialog = new DarkDialog("是否继续？", "确认操作", true);
        Assert.False(dialog.IsConfirmed);
        Assert.Equal(WindowStartupLocation.CenterOwner, dialog.WindowStartupLocation);
        Assert.Equal(WindowStyle.None, dialog.WindowStyle);
        var cancel = (Button)dialog.FindName("CancelButton");
        var accept = (Button)dialog.FindName("ConfirmButton");
        Assert.True(cancel.IsDefault);
        Assert.True(cancel.IsCancel);
        Assert.False(accept.IsDefault);
        Assert.Same(dialog, accept.CommandTarget);
        Assert.Same(dialog, cancel.CommandTarget);
        Assert.True(DarkDialog.ConfirmAction.CanExecute(null, dialog));
        Assert.True(DarkDialog.CancelAction.CanExecute(null, dialog));
        Assert.True(cancel.IsEnabled);
        Assert.True(accept.IsEnabled);
        Assert.Equal(Color.FromRgb(0x60, 0x44, 0x8D), ((SolidColorBrush)accept.Background).Color);
        Assert.Equal(Color.FromRgb(0xF5, 0xF0, 0xFF), ((SolidColorBrush)accept.Foreground).Color);
        Assert.Equal(cancel, FocusManager.GetFocusedElement(dialog));
        Assert.Contains(dialog.InputBindings.OfType<KeyBinding>(),
            b => b.Key == Key.Escape && b.Command == DarkDialog.CancelAction);
        DarkDialog.CancelAction.Execute(null, dialog);
        Assert.False(dialog.IsConfirmed);
        dialog.Close();

        var confirmed = new DarkDialog("是否继续？", "确认操作", true);
        DarkDialog.ConfirmAction.Execute(null, confirmed);
        Assert.True(confirmed.IsConfirmed);
        confirmed.Close();
    });

    [Fact]
    public void Service_only_accepts_explicit_true_and_information_never_confirms() => OnSta(() =>
    {
        foreach (bool? result in new bool?[] { null, false, true })
        {
            var service = new UserDialogService(dialog =>
            {
                Assert.Equal("安全清理", dialog.Title);
                Assert.Equal("仅删除个人知识", dialog.Message);
                Assert.True(dialog.IsConfirmation);
                dialog.Close();
                return result;
            });
            Assert.Equal(result == true, service.Confirm("仅删除个人知识", "安全清理"));
        }
        var shown = false;
        new UserDialogService(dialog =>
        {
            shown = true;
            Assert.False(dialog.IsConfirmation);
            Assert.Equal(Visibility.Collapsed, ((Button)dialog.FindName("ConfirmButton")).Visibility);
            Assert.False(DarkDialog.ConfirmAction.CanExecute(null, dialog));
            dialog.Close();
            return null;
        }).ShowMessage("操作完成");
        Assert.True(shown);
    });

    [Fact]
    public void Dialogs_render_offscreen_with_fixed_dark_palette_and_scrollable_long_text() => OnSta(() =>
    {
        foreach (var theme in new[] { "Dark", "Light" })
        foreach (var scenario in new[] { "confirm", "information", "long" })
        {
            var longText = scenario == "long";
            var message = longText
                ? string.Join("\n", Enumerable.Range(1, 70).Select(i =>
                    $"{i:00} · 本次只删除所选类型与日期范围内的个人知识；原图、参数方案、旧配置和本地模型不受影响。"))
                : scenario == "confirm"
                    ? "即将删除「明确偏好」中最近 30 天的记录。\n\n此操作不可撤销。原图、旧配置、参数方案与本地模型不受影响。"
                    : "模型已导入，可以开始离线问答。\n源文件仍保留在原位置；所有问答均在本机运行。";
            var dialog = new DarkDialog(message, longText ? "查看操作详情" :
                scenario == "confirm" ? "确认清理个人知识" : "本地模型已就绪", scenario == "confirm");
            dialog.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/ImageToolkit.App;component/Resources/Colors{(theme == "Dark" ? ".Dark" : "")}.xaml", UriKind.Relative)
            });
            dialog.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ImageToolkit.App;component/Resources/Controls.xaml", UriKind.Relative)
            });
            dialog.Resources["AppFontSize"] = 18d;
            // 150% DPI, a deliberately constrained laptop work area in device-independent pixels.
            dialog.FitToWorkArea(new Rect(0, 0, 640, 480));
            var root = (FrameworkElement)dialog.Content;
            root.Measure(new Size(dialog.Width, dialog.MaxHeight));
            root.Arrange(new Rect(0, 0, dialog.Width, root.DesiredSize.Height));
            root.UpdateLayout();
            Assert.False(dialog.IsVisible); // Never Show/ShowDialog in tests.
            Assert.InRange(root.ActualHeight, 1, 448);
            Assert.Equal(Color.FromRgb(0x10, 0x18, 0x27), ((SolidColorBrush)((Border)root).Background).Color);
            var scroll = (ScrollViewer)dialog.FindName("MessageScroll");
            if (longText) Assert.True(scroll.ScrollableHeight > 0);
            var cancel = (Button)dialog.FindName("CancelButton");
            Assert.True(cancel.IsEnabled);
            var bounds = cancel.TransformToAncestor(root).TransformBounds(new Rect(cancel.RenderSize));
            Assert.True(bounds.Bottom <= root.ActualHeight);
            SaveImage(root, $"dialog-{theme.ToLowerInvariant()}-{scenario}", 1.5);
            dialog.Close();
        }
    });

    internal static void SaveImage(FrameworkElement element, string name, double scale = 1)
    {
        var directory = Environment.GetEnvironmentVariable("IMAGE_TOOLKIT_REFINEMENT_RENDER")
                        ?? Environment.GetEnvironmentVariable("IMAGE_TOOLKIT_POLISH_RENDER");
        if (string.IsNullOrWhiteSpace(directory)) return;
        // Keep September 8 evidence intact even if a shell still has yesterday's render variable.
        var target = new DirectoryInfo(Path.GetFullPath(directory));
        if (target.Name.Equals("assistant-polish", StringComparison.OrdinalIgnoreCase))
            directory = Path.Combine(target.Parent!.FullName, "assistant-refinement-0909");
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale),
            (int)Math.Ceiling(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }

    internal static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA offscreen test timed out.");
        Assert.Null(error);
    }
}
