using System.Globalization;

namespace AcerToolkit.Lib;

/// <summary>A small rolling text log in %LocalAppData%\AcerToolkit\log.txt.</summary>
public static class Log
{
    private const long MaxSize = 2 * 1024 * 1024;
    private static readonly object Gate = new();

    public static string Directory { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcerToolkit");

    public static string FilePath => Path.Combine(Directory, "log.txt");

    /// <summary>Writes to another folder: the keyboard service runs as SYSTEM but logs next to the user's settings.</summary>
    public static void UseDirectory(string directory)
    {
        lock (Gate)
            Directory = directory;
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                global::System.IO.Directory.CreateDirectory(Directory);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxSize)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {message}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static void Write(string message, Exception ex) => Write($"{message}: {ex.GetType().Name}: {ex.Message}");
}
