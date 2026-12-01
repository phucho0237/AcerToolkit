using System.Windows;
using System.Windows.Media;
using AcerToolkit.Lib.Settings;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using UIColor = global::Windows.UI.ViewManagement.UIColorType;

namespace AcerToolkit.WPF.Services;

/// <summary>Light/dark theme (following Windows when asked) and the accent colour.</summary>
public static class ThemeService
{
    /// <summary>Acer's Nitro red, the accent when Windows' own isn't used.</summary>
    public static Color AcerRed { get; } = Color.FromRgb(0xE8, 0x1F, 0x3A);

    public static event Action? Applied;

    public static bool IsDark { get; private set; } = true;

    public static void Apply(AppSettings settings) => Apply(settings.Theme, settings.UseWindowsAccent);

    public static void Apply(AppTheme theme, bool windowsAccent)
    {
        IsDark = theme switch
        {
            AppTheme.Dark => true,
            AppTheme.Light => false,
            _ => SystemUsesDarkTheme(),
        };
        var type = IsDark ? ThemeType.Dark : ThemeType.Light;
        if (Application.Current.MainWindow is null)
        {
            // Before the main window exists Theme.Apply throws (it applies the backdrop to the main window), so just
            // swap the theme dictionary; the window applies its own Mica backdrop when it opens.
            if (Application.Current.Resources.MergedDictionaries.OfType<Wpf.Ui.Markup.ThemesDictionary>().FirstOrDefault() is { } themes)
                themes.Theme = type;
        }
        else
        {
            Theme.Apply(type, BackgroundType.Mica, false);
        }
        if (windowsAccent && WindowsAccent(IsDark) is { } palette)
        {
            Accent.Apply(palette.System, palette.Primary, palette.Secondary, palette.Tertiary);
        }
        else
        {
            var accent = AcerRed;
            Accent.Apply(accent, accent, accent, accent);
        }
        Applied?.Invoke();
    }

    /// <summary>Applies the theme again when Windows' light/dark mode or accent colour changes, if the app follows it.</summary>
    public static void WatchSystem(Func<AppSettings> current)
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            var settings = current();
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color
                && (settings.Theme == AppTheme.System || settings.UseWindowsAccent))
                Application.Current.Dispatcher.BeginInvoke(() => Apply(current()));
        };
    }

    /// <summary>
    /// Windows' accent and its shades, as WinUI uses them: the lighter shades on a dark theme, the darker ones on a light
    /// theme, so text and controls in the accent stay readable. Null if Windows doesn't say.
    /// </summary>
    private static (Color System, Color Primary, Color Secondary, Color Tertiary)? WindowsAccent(bool dark)
    {
        try
        {
            var ui = new global::Windows.UI.ViewManagement.UISettings();
            Color Get(UIColor type)
            {
                var c = ui.GetColorValue(type);
                return Color.FromArgb(c.A, c.R, c.G, c.B);
            }
            return dark
                ? (Get(UIColor.Accent), Get(UIColor.AccentLight1), Get(UIColor.AccentLight2), Get(UIColor.AccentLight3))
                : (Get(UIColor.Accent), Get(UIColor.AccentDark1), Get(UIColor.AccentDark2), Get(UIColor.AccentDark3));
        }
        catch (Exception ex)
        {
            AcerToolkit.Lib.Log.Write("Windows' accent colour could not be read", ex);
            return null;
        }
    }

    private static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light ? light == 0 : true;
        }
        catch (Exception)
        {
            return true;
        }
    }
}
