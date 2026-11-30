using AcerToolkit.Lib.Platform;

namespace AcerToolkit.WPF;

/// <summary>
/// The entry point. The keyboard service (<c>--service</c>) only sends the keyboard lighting, so it runs without WPF and
/// the app's styles: they would hold it up at the sign-in screen and keep about 50 MB in memory.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (KeyboardService.SettingsPathFrom(args) is { } settings)
            return KeyboardService.Run(settings);
        if (KeyboardService.SettingsPathFrom(args, KeyboardService.OldTaskArgument) is { } oldTask)
            return KeyboardService.RunOnce(oldTask);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
