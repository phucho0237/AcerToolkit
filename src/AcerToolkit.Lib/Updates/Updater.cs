using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace AcerToolkit.Lib.Updates;

/// <summary>How this copy was installed, which decides the download that updates it.</summary>
public enum AppFlavor
{
    /// <summary>Setup.exe, in Program Files: updated by running the new Setup.exe.</summary>
    Installed,

    /// <summary>The portable zip (runtime included): its files are replaced in place.</summary>
    Portable,

    /// <summary>The small zip that needs the .NET Desktop Runtime: its files are replaced in place.</summary>
    Lite,
}

public sealed record UpdateAsset(string Name, Uri Url, long Size, string? Sha256);

/// <param name="Asset">The download for this copy's flavor; null when the release doesn't have one.</param>
/// <param name="Checksums">The release's SHA256SUMS.txt, for assets GitHub gives no digest for.</param>
public sealed record UpdateInfo(AppVersion Version, string Tag, Uri Page, UpdateAsset? Asset, Uri? Checksums);

/// <summary>
/// Updates from the GitHub releases. Each download's SHA-256 is checked against the one GitHub lists for it (or the
/// release's SHA256SUMS.txt) before anything runs. An elevated copy (a portable one, which drives the hardware itself)
/// downloads to a fresh folder in ProgramData that only administrators can write to, because it runs what it downloads
/// elevated; the installed app runs as the user and downloads to its own folder, and Setup asks for administrator rights.
/// </summary>
public static class Updater
{
    public const string Repository = "phucho0237/AcerToolkit";
    public static Uri ReleasesPage { get; } = new($"https://github.com/{Repository}/releases");

    private const string FolderPrefix = "AcerToolkit-update-";

    /// <summary>The previous files of a portable copy, renamed aside while they were still running.</summary>
    private const string OldSuffix = ".acertoolkit-old";

    /// <summary>Setup.exe's entry in Settings → Apps (Inno Setup adds "_is1" to the AppId).</summary>
    private const string SetupUninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{456F75FE-04FC-40E0-838A-09E10EB1B508}_is1";

    /// <summary>
    /// Installed when Setup.exe put this copy here: the folder its Settings → Apps entry names (it lets you choose one), or
    /// Program Files\Acer Toolkit, where the older installer always put it.
    /// </summary>
    public static AppFlavor DetectFlavor(string exePath, bool selfContained)
    {
        var exeDir = Path.GetDirectoryName(Path.GetFullPath(exePath)) ?? "";
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Acer Toolkit");
        if (SameFolder(exeDir, defaultDir) || SetupFolder() is { } setupDir && SameFolder(exeDir, setupDir))
            return AppFlavor.Installed;
        return selfContained ? AppFlavor.Portable : AppFlavor.Lite;

        static bool SameFolder(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static string? SetupFolder()
    {
        try
        {
            using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = machine.OpenSubKey(SetupUninstallKey);
            return key?.GetValue("InstallLocation") is string { Length: > 0 } folder ? folder : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static string AssetName(AppFlavor flavor, AppVersion version) => flavor switch
    {
        AppFlavor.Installed => $"AcerToolkit-{version}-Setup.exe",
        AppFlavor.Portable => $"AcerToolkit-{version}-portable.zip",
        _ => $"AcerToolkit-{version}.zip",
    };

    /// <summary>The newest release above <paramref name="current"/>, or null when this is the newest.</summary>
    public static async Task<UpdateInfo?> CheckAsync(AppVersion current, AppFlavor flavor, bool includePrereleases, CancellationToken ct = default)
    {
        using var http = NewClient(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases?per_page=30");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        UpdateInfo? best = null;
        foreach (var release in json.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean())
                continue;
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            if (AppVersion.Parse(tag) is not { } version || version.IsPrerelease && !includePrereleases)
                continue;
            if (!(version > current) || best is not null && !(version > best.Version))
                continue;

            var page = Uri.TryCreate(release.GetProperty("html_url").GetString(), UriKind.Absolute, out var html) && IsGitHub(html)
                ? html
                : ReleasesPage;
            UpdateAsset? asset = null;
            Uri? sums = null;
            var wanted = AssetName(flavor, version);
            foreach (var a in release.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!Uri.TryCreate(a.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url) || !IsReleaseDownload(url))
                    continue;
                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    sums = url;
                else if (name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                {
                    var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
                    asset = new UpdateAsset(name, url, a.TryGetProperty("size", out var size) ? size.GetInt64() : 0, sha);
                }
            }
            best = new UpdateInfo(version, tag, page, asset, sums);
        }
        return best;
    }

    /// <summary>Downloads the update and checks its SHA-256. Returns the file, in a new folder (see <see cref="NewPrivateFolder"/>).</summary>
    /// <exception cref="InvalidDataException">No checksum, or the download doesn't match it.</exception>
    public static async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default)
    {
        var asset = update.Asset ?? throw new InvalidOperationException("This release has no download for this copy of Acer Toolkit.");
        using var http = NewClient(TimeSpan.FromMinutes(20));
        var expected = asset.Sha256 ?? await ChecksumFromListAsync(http, update.Checksums, asset.Name, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException($"The release lists no SHA-256 checksum for {asset.Name}, so it wasn't installed.");

        var folder = NewPrivateFolder();
        var file = Path.Combine(folder, asset.Name);
        try
        {
            string actual;
            using (var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? asset.Size;
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha.AppendData(buffer, 0, read);
                    done += read;
                    if (total > 0)
                        progress?.Report(Math.Min(1, (double)done / total));
                }
                actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            }
            if (!actual.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The download of {asset.Name} doesn't match its SHA-256 checksum, so it wasn't installed.");
            Log.Write($"Update: downloaded {asset.Name}, SHA-256 {actual} checked");
            return file;
        }
        catch
        {
            DeleteFolder(folder);
            throw;
        }
    }

    /// <summary>Passed to Setup: it starts the app again, as the signed-in user, once it has installed.</summary>
    public const string RelaunchSwitch = "/RELAUNCH=1";

    /// <summary>Setup's exit code when it can't go on (Inno Setup's "Preparing to Install" failed): it refused the folder.</summary>
    public const int SetupCannotProceed = 7;

    /// <summary>Starts the line of Setup's log that says why it refused the install folder (RefusalMarker in AcerToolkit.iss).</summary>
    public const string RefusalMarker = "Acer Toolkit Setup refused the folder: ";

    /// <summary>Where <see cref="RunSetup"/> has Setup write its log: next to the downloaded Setup.exe.</summary>
    public static string SetupLogPath(string setupPath) => Path.ChangeExtension(setupPath, ".log");

    /// <summary>
    /// Runs the new Setup.exe without questions, showing only its progress. It asks for administrator rights itself
    /// (one UAC prompt), closes this app through its own --quit step, keeps the folder and shortcuts chosen before, and
    /// starts the installed app again unelevated. Returns Setup's process: when it exits and this app is still running,
    /// the update didn't happen (the prompt was declined, say, or Setup refused the folder: see
    /// <see cref="ReadSetupRefusal"/>). Setup logs to <see cref="SetupLogPath"/>.
    /// </summary>
    public static Process RunSetup(string setupPath)
    {
        Log.Write($"Update: running {Path.GetFileName(setupPath)}");
        return Process.Start(new ProcessStartInfo(setupPath, $"/SILENT /SUPPRESSMSGBOXES /NORESTART {RelaunchSwitch} /LOG=\"{SetupLogPath(setupPath)}\"")
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(setupPath),
        }) ?? throw new InvalidOperationException("Setup didn't start.");
    }

    /// <summary>
    /// Why Setup refused the install folder, from the <see cref="RefusalMarker"/> line of its log; null when the log has
    /// none (or can't be read). Setup shows the reason in a message box, which an update run by this app suppresses.
    /// </summary>
    public static string? ReadSetupRefusal(string logPath)
    {
        try
        {
            string? reason = null;
            foreach (var line in File.ReadLines(logPath))
            {
                var at = line.IndexOf(RefusalMarker, StringComparison.Ordinal);
                if (at >= 0)
                    reason = line[(at + RefusalMarker.Length)..].Trim();
            }
            return string.IsNullOrEmpty(reason) ? null : reason;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces a portable copy's files with the zip's. Running files can't be overwritten but can be renamed, so each
    /// old file is moved aside first (and removed at the next start). Everything is put back if a file fails.
    /// </summary>
    public static void InstallZip(string zipPath, string appDir)
    {
        var root = Path.GetFullPath(appDir).TrimEnd('\\') + "\\";
        var replaced = new List<(string Target, string? Old)>();
        try
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entries = zip.Entries.Where(e => e.Name.Length > 0).ToList();
                if (!entries.Any(e => e.FullName.Equals("AcerToolkit.exe", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The download has no AcerToolkit.exe.");
                foreach (var entry in entries)
                {
                    var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"The download has a file outside the app folder: {entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    string? old = null;
                    if (File.Exists(target))
                    {
                        old = $"{target}.{Guid.NewGuid():N}{OldSuffix}";
                        File.Move(target, old);
                    }
                    replaced.Add((target, old));
                    entry.ExtractToFile(target, overwrite: false);
                }
            }
            Log.Write($"Update: replaced {replaced.Count} files in {appDir}");
        }
        catch
        {
            for (var i = replaced.Count - 1; i >= 0; i--)
            {
                var (target, old) = replaced[i];
                try
                {
                    if (File.Exists(target))
                        File.Delete(target);
                    if (old is not null)
                        File.Move(old, target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Write($"Update: couldn't put {target} back", ex);
                }
            }
            throw;
        }
        finally
        {
            DeleteFolder(Path.GetDirectoryName(zipPath)!);
        }
    }

    /// <summary>Passed to the new copy: wait for this process id to exit before starting.</summary>
    public const string AfterUpdateArgument = "--after-update";

    /// <summary>Starts the updated copy, which waits for this one to exit. The caller quits right after.</summary>
    public static void Restart(string exePath)
    {
        using var _ = Process.Start(new ProcessStartInfo(exePath, $"{AfterUpdateArgument} {Environment.ProcessId}")
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exePath),
        });
    }

    /// <summary>Waits (up to 30 s) for the copy that started this one to exit.</summary>
    public static void WaitForPrevious(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals(AfterUpdateArgument, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var pid))
            return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            previous.WaitForExit(30000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>Removes what earlier updates left: the old files of a portable copy, and finished downloads.</summary>
    public static void CleanUp(string appDir)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(appDir, "*" + OldSuffix))
                TryDelete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        try
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            foreach (var folder in Directory.EnumerateDirectories(root, FolderPrefix + "*"))
            {
                // Only folders this app made: a link or someone else's folder is left alone.
                var info = new DirectoryInfo(folder);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !OwnedByAdministrators(info))
                    continue;
                DeleteFolder(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        try
        {
            if (Directory.Exists(UserDownloads))
                foreach (var folder in Directory.EnumerateDirectories(UserDownloads))
                    if (!new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
                        DeleteFolder(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Where the app, running as the user, downloads updates.</summary>
    private static string UserDownloads => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcerToolkit", "updates");

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AcerToolkit", version));
        return http;
    }

    private static async Task<string?> ChecksumFromListAsync(HttpClient http, Uri? list, string name, CancellationToken ct)
    {
        if (list is null)
            return null;
        var text = await http.GetStringAsync(list, ct).ConfigureAwait(false);
        foreach (var line in text.Split('\n'))
        {
            // "<sha256>  <file name>"
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*').Equals(name, StringComparison.OrdinalIgnoreCase) && parts[0].Length == 64)
                return parts[0];
        }
        return null;
    }

    private static bool IsGitHub(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsReleaseDownload(Uri url) =>
        IsGitHub(url) && url.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A new folder for a download. Elevated: in ProgramData, only administrators and SYSTEM can change it, since what's in
    /// it runs elevated. Not elevated: in the user's own AppData, as Setup's UAC prompt is the user's to answer anyway.
    /// </summary>
    private static string NewPrivateFolder()
    {
        using (var current = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator))
                return Directory.CreateDirectory(Path.Combine(UserDownloads, Guid.NewGuid().ToString("N"))).FullName;

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), FolderPrefix + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(IdentityReference who) => security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        security.CreateDirectory(folder);
        return folder;
    }

    private static bool OwnedByAdministrators(DirectoryInfo folder)
    {
        try
        {
            var owner = folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner is not null && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
