using AcerToolkit.Lib.Platform;

namespace AcerToolkit.WPF;

/// <summary>
/// The entry point. The boot task (<c>--boot-lighting</c>) only sends the keyboard lighting, so it runs before WPF and the
/// app's styles load, which would otherwise hold it up for a moment at the sign-in screen.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (BootLighting.SettingsPathFrom(args) is { } settings)
            return BootLighting.Run(settings);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
