using System.Windows;
using System.Windows.Threading;
using ImageToolkit.App.Views;

namespace ImageToolkit.App.Services;

public interface IUserDialogService
{
    void ShowMessage(string message, string title = "苏影枢");

    bool Confirm(string message, string title = "苏影枢");
}

public sealed class UserDialogService : IUserDialogService
{
    private readonly Func<DarkDialog, bool?> _present;

    public UserDialogService() : this(dialog => dialog.ShowDialog()) { }

    // Presentation is injectable so confirmation semantics can be tested without showing windows.
    public UserDialogService(Func<DarkDialog, bool?> present) =>
        _present = present ?? throw new ArgumentNullException(nameof(present));

    public void ShowMessage(string message, string title = "苏影枢") =>
        Show(message, title, false);

    public bool Confirm(string message, string title = "苏影枢") =>
        Show(message, title, true);

    private bool Show(string message, string title, bool confirmation)
    {
        var application = System.Windows.Application.Current;
        var dispatcher = application?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (!dispatcher.CheckAccess())
            return dispatcher.Invoke(() => Show(message, title, confirmation));

        var previousMainWindow = application?.MainWindow;
        var previousShutdownMode = application?.ShutdownMode;
        var dialog = new DarkDialog(message, title, confirmation);
        var owner = application?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && window.IsVisible)
                    ?? (application?.MainWindow is { IsVisible: true } main ? main : null);
        if (owner is not null) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // A startup dialog must not become Application.MainWindow and shut down the app when dismissed.
        try
        {
            if (application is not null && owner is null)
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return _present(dialog) == true;
        }
        finally
        {
            if (application is not null && owner is null)
            {
                if (application.MainWindow == dialog) application.MainWindow = previousMainWindow;
                application.ShutdownMode = previousShutdownMode!.Value;
            }
        }
    }
}
