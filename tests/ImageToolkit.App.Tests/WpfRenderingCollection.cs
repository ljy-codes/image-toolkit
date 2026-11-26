namespace ImageToolkit.App.Tests;

// Compiled XAML shares a process-wide PackagePart cache. Render tests must not
// open that cache concurrently from different STA threads.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfRenderingCollection
{
    public const string Name = "WPF rendering";
}
