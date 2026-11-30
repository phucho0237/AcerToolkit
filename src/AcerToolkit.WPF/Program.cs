namespace AcerToolkit.WPF;

/// <summary>The entry point.</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 1.0.2-beta.2 and beta.3 ran their keyboard service from AcerToolkit.exe ("--service"), and 1.0.1 a boot task
        // ("--boot-lighting"): the service is AcerToolkit.Service.exe now, which Setup registers in their place.
        if (args.Any(a => a.Equals("--service", StringComparison.OrdinalIgnoreCase) || a.Equals("--boot-lighting", StringComparison.OrdinalIgnoreCase)))
            return 0;

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
