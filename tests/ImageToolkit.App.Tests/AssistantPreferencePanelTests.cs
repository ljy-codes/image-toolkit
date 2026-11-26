using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ImageToolkit.App.ViewModels;
using ImageToolkit.App.Views;

namespace ImageToolkit.App.Tests;

/// <summary>Uses the actual themed WPF template off-screen, not just DisplayMemberPath metadata.</summary>
[Collection(WpfRenderingCollection.Name)]
public sealed class AssistantPreferencePanelTests
{
    [Theory]
    [InlineData("Colors.Dark.xaml")]
    [InlineData("Colors.xaml")]
    public void Preference_selection_renders_human_labels_for_every_value(string palette) => DarkDialogTests.OnSta(() =>
    {
        var fixture = new AssistantViewModelTests.Fixture();
        var vm = fixture.Create();
        try
        {
            vm.EditPreferencesAsync().GetAwaiter().GetResult();
            var view = CreateView(vm, palette, 660);
            foreach (var name in new[] { "PreferenceSizeChoice", "PreferenceOutputChoice" })
            {
                var combo = Assert.IsType<ComboBox>(view.FindName(name));
                Assert.True(combo.IsEnabled);
                foreach (var choice in combo.Items.Cast<AssistantPreferenceChoice>())
                {
                    combo.SelectedValue = choice.Key;
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                    view.UpdateLayout();
                    var texts = Descendants(combo).OfType<TextBlock>().Select(block => block.Text).ToArray();
                    Assert.Contains(choice.Label, texts);
                    Assert.DoesNotContain(texts, text => text.Contains(nameof(AssistantPreferenceChoice), StringComparison.Ordinal));
                }
                combo.BringIntoView();
                view.UpdateLayout();
                DarkDialogTests.SaveImage(view, $"preference-label-{name}-{palette}");
            }
            Assert.Equal("relax", vm.PreferenceSize);
            Assert.Equal("overwrite", vm.PreferenceOutput);
        }
        finally { vm.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    });

    [Theory]
    [InlineData(660)]
    [InlineData(550)]
    public void Edit_entry_is_visible_before_scrolling_past_disabled_cards(int height) => DarkDialogTests.OnSta(() =>
    {
        var fixture = new AssistantViewModelTests.Fixture();
        var vm = fixture.Create();
        try
        {
            vm.InitializeAsync().GetAwaiter().GetResult();
            var view = CreateView(vm, "Colors.Dark.xaml", height);
            var button = Assert.Single(Descendants(view).OfType<Button>(), b => ReferenceEquals(b.Command, vm.EditPreferencesCommand));
            Assert.True(button.IsEnabled);
            var bounds = button.TransformToAncestor(view).TransformBounds(new Rect(button.RenderSize));
            Assert.InRange(bounds.Top, 0, height - button.ActualHeight);
            Assert.True(bounds.Bottom < height - 28, "The edit entry must not require scrolling through disabled cards.");
            DarkDialogTests.SaveImage(view, $"preference-edit-entry-{height}");
        }
        finally { vm.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    });

    [Theory]
    [InlineData(660)]
    [InlineData(550)]
    public void Preference_scroll_viewport_stays_above_the_panel_footer(int height) => DarkDialogTests.OnSta(() =>
    {
        var fixture = new AssistantViewModelTests.Fixture();
        var vm = fixture.Create();
        try
        {
            var view = CreateView(vm, "Colors.Dark.xaml", height);
            var scroller = Assert.Single(Descendants(view).OfType<ScrollViewer>(), s => Grid.GetRow(s) == 3);
            var bounds = scroller.TransformToAncestor(view).TransformBounds(new Rect(scroller.RenderSize));
            Assert.True(bounds.Bottom <= height - 28, $"Scroll viewport bottom {bounds.Bottom} is clipped by the panel footer.");
            scroller.ScrollToBottom();
            view.UpdateLayout();
            Assert.True(scroller.VerticalOffset > 0);
        }
        finally { vm.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    });

    private static AssistantPanel CreateView(AssistantViewModel vm, string palette, int height)
    {
        var view = new AssistantPanel();
        view.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/ImageToolkit.App;component/Resources/{palette}", UriKind.Relative)
        });
        view.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/ImageToolkit.App;component/Resources/Controls.xaml", UriKind.Relative)
        });
        view.Resources["AppFontSize"] = 14d;
        vm.IsOpen = true;
        vm.SelectedAssistantTab = 1;
        view.DataContext = vm;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        view.ApplyTemplate();
        view.Measure(new Size(500, height));
        view.Arrange(new Rect(0, 0, 500, height));
        view.UpdateLayout();
        return view;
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
}
