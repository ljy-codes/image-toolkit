using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ImageToolkit.App.Views;

/// <summary>A self-contained, fixed-dark modal; no application resources or DI are needed at startup.</summary>
public partial class DarkDialog : Window
{
    public static readonly RoutedUICommand ConfirmAction = new("确认继续", nameof(ConfirmAction), typeof(DarkDialog));
    public static readonly RoutedUICommand CancelAction = new("取消", nameof(CancelAction), typeof(DarkDialog));

    public string Message { get; }
    public bool IsConfirmation { get; }
    public bool IsConfirmed { get; private set; }

    public DarkDialog(string message, string title, bool isConfirmation)
    {
        Message = message;
        IsConfirmation = isConfirmation;
        CommandBindings.Add(new CommandBinding(ConfirmAction, (_, _) => Complete(true),
            (_, e) => e.CanExecute = IsConfirmation));
        CommandBindings.Add(new CommandBinding(CancelAction, (_, _) => Complete(false)));
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        AutomationProperties.SetName(this, title);
        CancelButton.CommandTarget = this;
        ConfirmButton.CommandTarget = this;
        CloseButton.CommandTarget = this;
        // Assign only after the route and bindings exist. Assigning Command in XAML caches a
        // disabled state before construction finishes; CommandTarget alone does not refresh it.
        CancelButton.Command = CancelAction;
        ConfirmButton.Command = ConfirmAction;
        CloseButton.Command = CancelAction;
        FocusManager.SetFocusedElement(this, CancelButton);
        if (!isConfirmation)
        {
            ConfirmButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "知道了";
            AutomationProperties.SetName(CancelButton, "关闭提示");
            SafetyHint.Text = "本地工作台 · 操作提示";
        }
        FitToWorkArea(SystemParameters.WorkArea);
        SourceInitialized += (_, _) => FitToOwnerMonitor();
        Loaded += (_, _) => CancelButton.Focus();
    }

    /// <summary>Bounds are device-independent WPF units; keeps actions outside the scrollable body.</summary>
    public void FitToWorkArea(Rect workArea)
    {
        MaxWidth = Math.Max(1, workArea.Width - 32);
        Width = Math.Min(560, MaxWidth);
        MaxHeight = Math.Max(1, workArea.Height - 32);
        MessageScroll.MaxHeight = Math.Max(24, Math.Min(420, MaxHeight - 260));
    }

    private void Complete(bool confirmed)
    {
        IsConfirmed = confirmed && IsConfirmation;
        // Also allows command behavior to be tested without creating/showing a native window.
        if (IsVisible) DialogResult = IsConfirmed;
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed && IsVisible)
            DragMove();
    }

    private void FitToOwnerMonitor()
    {
        var hwnd = new WindowInteropHelper(Owner ?? this).Handle;
        var monitor = MonitorFromWindow(hwnd, 2 /* nearest monitor */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var bounds = new MatrixTransform(transform).TransformBounds(new Rect(info.Work.Left, info.Work.Top,
            info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top));
        FitToWorkArea(bounds);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
