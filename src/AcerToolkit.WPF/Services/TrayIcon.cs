using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;
using Wpf.Ui.Common;
using MenuItem = Wpf.Ui.Controls.MenuItem;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// The notification-area icon: a click opens the window, a right click a WPF menu with the quick settings (power mode,
/// fan mode, keyboard presets), styled like the rest of the app.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly global::System.Windows.Forms.NotifyIcon _icon;
    private readonly ContextMenu _menu = new();
    private readonly Window _menuHost;

    public TrayIcon()
    {
        var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"))!.Stream;
        _icon = new global::System.Windows.Forms.NotifyIcon
        {
            Icon = new global::System.Drawing.Icon(stream, global::System.Windows.Forms.SystemInformation.SmallIconSize),
            Text = "Acer Toolkit",
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == global::System.Windows.Forms.MouseButtons.Left)
                AppServices.ToggleMainWindow();
            else if (e.Button == global::System.Windows.Forms.MouseButtons.Right)
                ShowMenu();
        };

        // An invisible window the menu belongs to, so it closes when the user clicks elsewhere.
        _menuHost = new Window
        {
            Width = 0, Height = 0, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            AllowsTransparency = true, Background = null, Left = -10000, Top = -10000,
        };
        _menu.Closed += (_, _) => _menuHost.Hide();
    }

    public void SetToolTip(string text) => _icon.Text = text.Length > 63 ? text[..63] : text;

    private void ShowMenu()
    {
        BuildMenu();
        _menuHost.Show();
        _menuHost.Activate();
        SetForegroundWindow(new WindowInteropHelper(_menuHost).Handle);
        _menu.Placement = global::System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    [global::System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    private void BuildMenu()
    {
        var controller = AppServices.Controller;
        var caps = controller.Capabilities;
        _menu.Items.Clear();

        _menu.Items.Add(Item("Open Acer Toolkit", SymbolRegular.Window24, AppServices.ShowMainWindow));
        _menu.Items.Add(new Separator());

        if (caps.OperatingModes.Count > 0)
        {
            var power = Item("Power mode", SymbolRegular.Gauge24, null);
            foreach (var mode in caps.OperatingModes)
            {
                var item = Item(AcerController.Name(mode), ModeIcon(mode), () => _ = controller.SetPowerModeAsync(mode));
                item.IsCheckable = true;
                item.IsChecked = controller.PowerMode == mode;
                power.Items.Add(item);
            }
            _menu.Items.Add(power);
        }

        if (caps.FanControl)
        {
            var fans = Item("Fans", SymbolRegular.WeatherDuststorm24, null);
            foreach (var mode in Enum.GetValues<FanMode>())
            {
                var item = Item(mode.ToString(), SymbolRegular.Empty, () => _ = controller.SetFanModeAsync(mode, notify: true));
                item.IsCheckable = true;
                item.IsChecked = AppServices.Settings.Fans.Mode == mode;
                fans.Items.Add(item);
            }
            _menu.Items.Add(fans);
        }

        if (caps.RgbKeyboard)
        {
            var keyboard = Item("Keyboard backlight", SymbolRegular.Keyboard24, null);
            for (var i = 0; i <= AppServices.Settings.Keyboard.Presets.Count; i++)
            {
                var preset = i;
                var item = Item(i == 0 ? "Off" : $"Preset {i}", SymbolRegular.Empty, () => _ = controller.ApplyKeyboardPresetAsync(preset));
                item.IsCheckable = true;
                item.IsChecked = AppServices.Settings.Keyboard.ActivePreset == i;
                keyboard.Items.Add(item);
            }
            _menu.Items.Add(keyboard);
        }

        _menu.Items.Add(new Separator());
        if (AppServices.Updates is { Available: { } update, AvailableSkipped: false } updates)
            _menu.Items.Add(Item($"Update to {update.Version}", SymbolRegular.ArrowDownload24, updates.ShowPrompt));
        _menu.Items.Add(Item("Exit", SymbolRegular.Power24, () => App.Current.Quit()));
    }

    public static SymbolRegular ModeIcon(OperatingMode mode) => mode switch
    {
        OperatingMode.Quiet => SymbolRegular.LeafOne24,
        OperatingMode.Balanced => SymbolRegular.Scales24,
        OperatingMode.Performance => SymbolRegular.Flash24,
        OperatingMode.Turbo => SymbolRegular.Rocket24,
        _ => SymbolRegular.Gauge24,
    };

    private static MenuItem Item(string header, SymbolRegular icon, Action? click)
    {
        var item = new MenuItem { Header = header, SymbolIcon = icon };
        if (click is not null)
            item.Click += (_, _) => click();
        return item;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menuHost.Close();
    }
}
