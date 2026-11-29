using System.Windows;
using System.Windows.Media;
using AcerToolkit.Lib.Settings;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace AcerToolkit.WPF.Services;

/// <summary>Light/dark theme (following Windows when asked) and the accent colour.</summary>
public static class ThemeService
{
    /// <summary>Acer's Nitro red, the accent when Windows' own isn't used.</summary>
    public static Color AcerRed { get; } = Color.FromRgb(0xE8, 0x1F, 0x3A);

    public static event Action? Applied;

    public static bool IsDark { get; private set; } = true;

    public static void Apply(AppTheme theme)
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
        var accent = AcerRed;
        Accent.Apply(accent, accent, accent, accent);
        Applied?.Invoke();
    }

    public static void WatchSystem(Func<AppTheme> current)
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && current() == AppTheme.System)
                Application.Current.Dispatcher.BeginInvoke(() => Apply(AppTheme.System));
        };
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
