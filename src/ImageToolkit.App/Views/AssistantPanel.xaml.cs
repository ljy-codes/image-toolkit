using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using ImageToolkit.App.ViewModels;

namespace ImageToolkit.App.Views;

public partial class AssistantPanel : UserControl
{
    private AssistantViewModel? _subscribed;

    public AssistantPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) QuestionInput.Focus();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Subscribe();
    private void OnUnloaded(object sender, RoutedEventArgs e) => Unsubscribe();
    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unsubscribe();
        if (IsLoaded) Subscribe();
    }

    private void Subscribe()
    {
        Unsubscribe();
        _subscribed = DataContext as AssistantViewModel;
        if (_subscribed is not null) _subscribed.Messages.CollectionChanged += OnMessagesChanged;
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.Messages.CollectionChanged -= OnMessagesChanged;
        _subscribed = null;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && ConversationList.Items.Count > 0)
            ConversationList.ScrollIntoView(ConversationList.Items[^1]);
    }
}
