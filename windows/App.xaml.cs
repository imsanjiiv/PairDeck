using System.Windows;
using System.Windows.Media;

namespace DirectCast;

public partial class App : Application
{
    static Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, "DirectCast.SingleInstance", out bool first);
        if (!first) { MessageBox.Show("PairDeck (or the older DirectCast) is already open.", "PairDeck"); Shutdown(); return; }
        DispatcherUnhandledException += (_, x) =>
        {
            Log.Write("unexpected: " + x.Exception);
            MessageBox.Show("Something went wrong: " + x.Exception.Message + "\n\nDetails are in " + Log.FilePath, "PairDeck");
            x.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, x) => Log.Write("fatal: " + x.ExceptionObject);
        var s = Settings.Load();
        ApplyTheme(s.Theme);
        new MainWindow(s).Show();
    }

    internal static bool Dark { get; private set; }

    internal static void ApplyTheme(string theme)
    {
        Dark = theme == "Dark" || theme == "System" &&
            Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        Current.ThemeMode = Dark ? ThemeMode.Dark : ThemeMode.Light;
        void Set(string k, string light, string dark) => Current.Resources[k] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Dark ? dark : light));
        Set("Page", "#F3F7FD", "#0F141C"); Set("Surface", "#FFFFFF", "#18202B"); Set("Line", "#DCE6F4", "#273243");
        Set("Ink", "#10233F", "#EAF1FB"); Set("Muted", "#4C607C", "#A3B4CB"); Set("Tint", "#E3EEFD", "#22334B");
        Set("Accent", "#1F6FEB", "#6AA6FF"); Set("Focus", "#10233F", "#FFFFFF"); Set("Warn", "#A33A00", "#FFB184"); Set("Danger", "#C42B1C", "#FF8A80");
    }
}
