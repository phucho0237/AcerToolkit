using AcerToolkit.Lib.Updates;

namespace AcerToolkit.Tests;

/// <summary>Reading why Setup refused the install folder from its log, for an update run by the app.</summary>
public sealed class SetupRefusalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "AcerToolkit.Tests", Guid.NewGuid().ToString("N"));

    public SetupRefusalTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string LogWith(params string[] lines)
    {
        var path = Path.Combine(_folder, "AcerToolkit-1.2.0-Setup.log");
        File.WriteAllLines(path, lines, System.Text.Encoding.UTF8);
        return path;
    }

    [Fact]
    public void The_log_goes_next_to_Setup() =>
        Assert.Equal(@"C:\Downloads\AcerToolkit-1.2.0-Setup.log", Updater.SetupLogPath(@"C:\Downloads\AcerToolkit-1.2.0-Setup.exe"));

    [Fact]
    public void Reads_the_reason_from_the_marked_line()
    {
        var log = LogWith(
            "2026-12-15 18:00:00.100   Setup version: Inno Setup version 7.0.0",
            "2026-12-15 18:00:01.200   Checking the folders above D:\\Trò chơi\\Acer Toolkit: 2001",
            "2026-12-15 18:00:01.300   " + Updater.RefusalMarker + "D:\\Trò chơi belongs to a user account, not to the administrators. ",
            "2026-12-15 18:00:01.400   Exit code: 7");

        Assert.Equal("D:\\Trò chơi belongs to a user account, not to the administrators.", Updater.ReadSetupRefusal(log));
    }

    [Fact]
    public void No_marked_line_or_no_log_is_no_reason()
    {
        Assert.Null(Updater.ReadSetupRefusal(LogWith("2026-12-15 18:00:00.100   Installation process succeeded.")));
        Assert.Null(Updater.ReadSetupRefusal(Path.Combine(_folder, "missing.log")));
        Assert.Null(Updater.ReadSetupRefusal(Path.Combine(_folder, "no folder", "missing.log")));
    }
}
