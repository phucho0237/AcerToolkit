using AcerToolkit.Lib.Platform;

namespace AcerToolkit.WPF;

/// <summary>
/// The entry point. The keyboard service normally runs from AcerToolkit.Service.exe; <c>--service</c> here is for a build
/// without it, and for services installed by 1.0.2-beta.2 and beta.3 until the app points them at that exe. It runs
/// without WPF and the app's styles: they would hold it up at the sign-in screen and keep about 50 MB in memory.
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
