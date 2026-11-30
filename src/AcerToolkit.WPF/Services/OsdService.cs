using AcerToolkit.Lib;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Common;

namespace AcerToolkit.WPF.Services;

/// <summary>Shows the small on-screen notice (bottom centre) when a key or rule changes something, as Legion Toolkit does.</summary>
public sealed class OsdService
{
    private OsdWindow? _window;

    public void Show(AppNotification notification)
    {
        if (!AppServices.Settings.ShowOsd)
            return;
        _window ??= new OsdWindow();
        _window.Show(Icon(notification), notification.Title, notification.Message);
    }

    private static SymbolRegular Icon(AppNotification n) => n.Kind switch
    {
        NotificationKind.PowerMode when Enum.TryParse<AcerToolkit.Lib.Hardware.OperatingMode>(n.Title, out var mode) => TrayIcon.ModeIcon(mode),
        NotificationKind.PowerMode => SymbolRegular.Gauge24,
        NotificationKind.Fans => SymbolRegular.WeatherDuststorm24,
        NotificationKind.Keyboard => SymbolRegular.Keyboard24,
        NotificationKind.Battery => SymbolRegular.Battery524,
        NotificationKind.Display => SymbolRegular.Desktop24,
        NotificationKind.Warning => SymbolRegular.Warning24,
        _ => SymbolRegular.Info24,
    };
}
