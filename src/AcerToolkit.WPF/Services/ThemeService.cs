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
        Theme.Apply(IsDark ? ThemeType.Dark : ThemeType.Light, BackgroundType.Mica, false);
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
