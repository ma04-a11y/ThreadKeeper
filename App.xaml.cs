using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ThreadKeeper;

public partial class App : Application
{
    /// <summary>--library "path" uses a different library folder for this run only (not saved).</summary>
    public static string? LibraryOverride { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        for (int i = 0; i < e.Args.Length - 1; i++)
            if (e.Args[i] == "--library") LibraryOverride = Path.GetFullPath(e.Args[i + 1]);

        DispatcherUnhandledException += OnUnhandled;
        base.OnStartup(e);
    }

    public static void LogError(Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ThreadKeeper");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "errors.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }

    static bool _showingError;

    static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError(e.Exception);
        e.Handled = true;
        // One message at a time: the box keeps the window running, so an error in layout or drawing would
        // otherwise happen again behind it, open another box, and so on until the app crashes.
        if (_showingError) return;
        _showingError = true;
        try { MessageBox.Show(e.Exception.Message, "Thread Keeper — unexpected error", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { _showingError = false; }
    }
}
