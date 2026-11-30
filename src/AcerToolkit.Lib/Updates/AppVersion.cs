namespace AcerToolkit.Lib.Updates;

/// <summary>A release version as tagged: <c>1.0.1</c>, <c>v1.1.0-beta.2</c>. Compared by Semantic Versioning rules.</summary>
public sealed record AppVersion(int Major, int Minor, int Patch, string Prerelease) : IComparable<AppVersion>
{
    public bool IsPrerelease => Prerelease.Length > 0;

    public static AppVersion? Parse(string? text)
    {
        var s = (text ?? "").Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+');
        if (plus >= 0)
            s = s[..plus];
        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var pre = dash >= 0 ? s[(dash + 1)..] : "";
        var parts = core.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor) ||
            !int.TryParse(parts[2], out var patch) || major < 0 || minor < 0 || patch < 0)
            return null;
        return new AppVersion(major, minor, patch, pre);
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null)
            return 1;
        var c = Major.CompareTo(other.Major);
        if (c == 0)
            c = Minor.CompareTo(other.Minor);
        if (c == 0)
            c = Patch.CompareTo(other.Patch);
        if (c != 0)
            return c;
        // A release is newer than its pre-releases.
        if (!IsPrerelease || !other.IsPrerelease)
            return IsPrerelease == other.IsPrerelease ? 0 : IsPrerelease ? -1 : 1;
        var a = Prerelease.Split('.');
        var b = other.Prerelease.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNum = int.TryParse(a[i], out var x);
            var bNum = int.TryParse(b[i], out var y);
            c = aNum && bNum ? x.CompareTo(y) : aNum ? -1 : bNum ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0)
                return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator >(AppVersion a, AppVersion b) => a.CompareTo(b) > 0;

    public static bool operator <(AppVersion a, AppVersion b) => a.CompareTo(b) < 0;

    public override string ToString() => IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";
}
