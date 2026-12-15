using AcerToolkit.Lib;

namespace AcerToolkit.Tests;

/// <summary>Sends the library's log to a folder of this test run, so tests never write to the real log.</summary>
internal static class TestLog
{
    private static readonly Lazy<string> Folder = new(() =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "AcerToolkit.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Log.UseDirectory(folder);
        return folder;
    });

    /// <summary>Call before anything that logs.</summary>
    public static void Use() => _ = Folder.Value;

    /// <summary>The lines logged so far that contain <paramref name="text"/>.</summary>
    public static string[] Lines(string text)
    {
        Use();
        if (!File.Exists(Log.FilePath))
            return [];
        // Shared, as Log.Write may be appending from another test meanwhile.
        using var reader = new StreamReader(new FileStream(Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Split(Environment.NewLine).Where(l => l.Contains(text, StringComparison.Ordinal)).ToArray();
    }
}
