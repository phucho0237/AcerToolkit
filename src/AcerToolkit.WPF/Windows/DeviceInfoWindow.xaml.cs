using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Platform;
using AcerToolkit.WPF.Services;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace AcerToolkit.WPF.Windows;

/// <summary>"About your device": the hardware, firmware and battery at a glance, with copy buttons for support requests.</summary>
public partial class DeviceInfoWindow : UiWindow
{
    /// <summary>Acer's support search, which opens on the visitor's own region: the US warranty page only knows US laptops.</summary>
    public const string WarrantyUrl = "https://www.acer.com/support";

    public DeviceInfoWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>Opens the window over the main window.</summary>
    public static void ShowFor(Window? owner)
    {
        var window = new DeviceInfoWindow();
        if (owner is { IsVisible: true })
            window.Owner = owner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.ShowDialog();
    }

    /// <summary>Reads and shows everything; awaited by the self-test before its screenshot.</summary>
    public async Task LoadAsync()
    {
        if (_loaded)
            return;
        _loaded = true;
        DeviceInfo info;
        try
        {
            info = await Task.Run(DeviceInfo.Read);
        }
        catch (Exception e)
        {
            Log.Write("Device information failed: " + e);
            info = new DeviceInfo();
        }
        _loading.Visibility = Visibility.Collapsed;
        Fill(info);
    }

    private bool _loaded;

    private void Fill(DeviceInfo d)
    {
        var caps = AppServices.Controller.Capabilities;

        // Column 1: the laptop itself.
        var device = Card(_column1, "Device", SymbolRegular.Laptop24);
        Field(device, "Model", Join(d.Manufacturer, d.Model));
        Field(device, "Family", d.Family);
        Field(device, "Part number", d.PartNumber, copy: true);
        if (!string.Equals(d.Sku, d.PartNumber?.Replace(".", ""), StringComparison.OrdinalIgnoreCase))
            Field(device, "Product number (SKU)", d.Sku, copy: true);
        SecretField(device, "Serial number", d.SerialNumber);
        Field(device, "BIOS version", d.BiosVersion, copy: true);
        Field(device, "BIOS date", d.BiosDate?.ToString("d"));
        Field(device, "Windows", d.Windows);

        var warranty = Card(_column1, "Warranty", SymbolRegular.ShieldCheckmark24);
        Text(warranty, "Acer's support site, for your region, shows the warranty from the serial number, SNID or part number.", secondary: true);
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var check = new Button { Content = "Check warranty", Icon = SymbolRegular.Open24, Appearance = ControlAppearance.Primary, Margin = new Thickness(0, 4, 8, 0) };
        check.Click += (_, _) => Open(WarrantyUrl);
        buttons.Children.Add(check);
        if (d.SerialNumber.Length > 0)
        {
            var copySerial = new Button { Content = "Copy serial", Icon = SymbolRegular.Copy24, Margin = new Thickness(0, 4, 0, 0) };
            copySerial.Click += (_, _) => Copy(copySerial, d.SerialNumber);
            buttons.Children.Add(copySerial);
        }
        warranty.Children.Add(buttons);

        var firmware = Card(_column1, "Acer firmware", SymbolRegular.DeveloperBoard24);
        Field(firmware, "Gaming interface", caps.FirmwarePresent ? "Found (AcerGamingFunction)"
            : caps.AccessDenied ? "Needs administrator rights" : "Not found");
        if (caps.FirmwarePresent)
        {
            Field(firmware, "Power modes", caps.OperatingModes.Count > 0 ? string.Join(", ", caps.OperatingModes.Select(ToolkitEngine.Name)) : "None");
            var features = new (bool, string)[]
            {
                (caps.FanControl, "fan control"), (caps.CoolBoost, "CoolBoost"), (caps.RgbKeyboard, "RGB keyboard"),
                (caps.BacklightAutoOff, "backlight auto-off"), (caps.WindowsKeyLock, "Windows key lock"), (caps.LcdOverdrive, "LCD overdrive"),
                (caps.GpuSwitch, "GPU mode"), (caps.BatteryChargeLimit, "charge limit"), (caps.BatteryCalibration, "calibration"),
                (caps.UsbCharging, "USB charging when off"), (caps.BootAnimation, "boot animation"),
            }.Where(f => f.Item1).Select(f => f.Item2).ToList();
            Field(firmware, "Features", features.Count > 0 ? Capitalize(string.Join(", ", features)) : "None");
            Field(firmware, "Sensors", caps.Sensors.Count.ToString());
        }

        // Column 2: processor, graphics, memory, board.
        if (d.Cpu is { } cpu)
        {
            var c = Card(_column2, "Processor", SymbolRegular.DeveloperBoard24);
            Field(c, "Name", cpu.Name);
            Field(c, "Cores", cpu.Cores > 0 ? $"{cpu.Cores} cores, {cpu.Threads} threads" : null);
            // Windows reports the clock from the bus speed (2688 MHz for a 2.70 GHz i5-11400H): to the nearest 50 MHz, as Intel and AMD rate them.
            Field(c, "Base clock", cpu.MaxClockMhz > 0 ? $"{Math.Round(cpu.MaxClockMhz / 50.0) * 50 / 1000.0:0.00} GHz" : null);
            Field(c, "Cache", cpu.L3Kb > 0 ? $"L2 {CacheSize(cpu.L2Kb)}, L3 {CacheSize(cpu.L3Kb)}" : null);
        }

        if (d.Gpus.Count > 0)
        {
            var g = Card(_column2, "Graphics", SymbolRegular.Desktop24);
            foreach (var gpu in d.Gpus)
            {
                Heading(g, gpu.Name, g.Children.Count > 1);
                Field(g, "Video memory", gpu.MemoryBytes is > 0 and var mem ? Size(mem) : "Shared");
                Field(g, "Driver", Join(gpu.DriverVersion, gpu.DriverDate is { } date ? $"· {date:d}" : null));
            }
        }

        if (d.Memory.Count > 0)
        {
            var m = Card(_column2, "Memory", SymbolRegular.Ram20);
            var first = d.Memory[0];
            Field(m, "Installed", Join(Size(d.TotalMemoryBytes), first.Type, first.SpeedMts > 0 ? $"{first.SpeedMts} MT/s" : null));
            foreach (var module in d.Memory)
            {
                Heading(m, module.Slot.Length > 0 ? module.Slot : "Module", true);
                Field(m, "Module", Join(Size(module.CapacityBytes), module.Type, module.SpeedMts > 0 ? $"{module.SpeedMts} MT/s" : null));
                Field(m, "Maker", Join(MemoryMaker(module.Manufacturer), module.PartNumber));
            }
        }

        if (d.Board is { } board)
        {
            var b = Card(_column2, "Motherboard", SymbolRegular.Board24);
            Field(b, "Model", Join(board.Manufacturer, board.Product));
            Field(b, "Version", board.Version);
        }

        // Column 3: drives, screens, battery.
        if (d.Drives.Count > 0)
        {
            var s = Card(_column3, "Storage", SymbolRegular.HardDrive20);
            var firstDrive = true;
            foreach (var drive in d.Drives)
            {
                Heading(s, Join(drive.Letter, drive.Label.Length > 0 ? $"({drive.Label})" : null), !firstDrive);
                firstDrive = false;
                if (drive.SizeBytes > 0)
                    Bar(s, (double)drive.UsedBytes / drive.SizeBytes, $"{Size(drive.UsedBytes)} used", $"{Size(drive.FreeBytes)} free of {Size(drive.SizeBytes)}");
                Field(s, "Disk", drive.DiskModel);
            }
        }

        if (d.Screens.Count > 0)
        {
            var sc = Card(_column3, "Displays", SymbolRegular.Desktop24);
            var firstScreen = true;
            foreach (var screen in d.Screens)
            {
                var where = screen.BuiltIn ? "Built-in" : "External";
                Heading(sc, $"{screen.Name} · {where}{(screen.Primary ? ", main" : "")}", !firstScreen);
                firstScreen = false;
                Field(sc, "Mode", $"{screen.Width} × {screen.Height} @ {screen.RefreshRate} Hz");
                Field(sc, "Size", screen.DiagonalInches is { } inches ? $"{inches:0.0}\"" : null);
                Field(sc, "Graphics", screen.Adapter);
            }
        }

        if (d.Battery is { } battery && (battery.DesignMWh is > 0 || battery.Percent is not null))
        {
            var bt = Card(_column3, "Battery", SymbolRegular.Battery1024);
            if (battery.Percent is { } pct)
                Bar(bt, pct / 100.0, "Charge", $"{pct}%{(battery.Charging ? ", charging" : battery.OnAc == true ? ", plugged in" : "")}");
            if (battery.Health is { } health)
                Bar(bt, health / 100.0, "Health", $"{health:0}%");
            Field(bt, "Capacity", battery.FullChargeMWh is { } full && battery.DesignMWh is { } design
                ? $"{full / 1000.0:0.0} Wh of {design / 1000.0:0.0} Wh design" : null);
            Field(bt, "Cycles", battery.CycleCount?.ToString());
            Field(bt, "Battery", Join(battery.Manufacturer, battery.DeviceName, battery.Chemistry is { Length: > 0 } chem ? $"({chem})" : null));
            Field(bt, "Made", d.BatteryManufactured?.ToString("d"));
        }
    }

    // ---- Card building blocks ----

    private StackPanel Card(Panel column, string title, SymbolRegular icon)
    {
        var body = new StackPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 18, Margin = new Thickness(0, 0, 8, 0), Foreground = Brush("SystemAccentColorPrimaryBrush") });
        header.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextFillColorPrimaryBrush") });
        body.Children.Add(header);
        column.Children.Add(new Border
        {
            Child = body,
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
        });
        return body;
    }

    private void Heading(Panel card, string text, bool spaced) =>
        card.Children.Add(new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, spaced ? 10 : 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("TextFillColorPrimaryBrush"),
        });

    private void Text(Panel card, string text, bool secondary) =>
        card.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush(secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush"),
        });

    /// <summary>A label above its value, with a copy button if asked. Empty values are left out.</summary>
    private void Field(Panel card, string label, string? value, bool copy = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var (row, text) = FieldRow(label, value);
        if (copy)
            AddButton(row, SymbolRegular.Copy24, "Copy", b => Copy(b, value));
        card.Children.Add(row);
    }

    /// <summary>A value hidden behind asterisks until the eye is clicked, like the serial number.</summary>
    private void SecretField(Panel card, string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        var masked = new string('•', Math.Min(value.Length, 16));
        var (row, text) = FieldRow(label, masked);
        AddButton(row, SymbolRegular.Eye24, "Show", b =>
        {
            var hidden = text.Text == masked;
            text.Text = hidden ? value : masked;
            b.Icon = hidden ? SymbolRegular.EyeOff24 : SymbolRegular.Eye24;
            b.ToolTip = hidden ? "Hide" : "Show";
        });
        AddButton(row, SymbolRegular.Copy24, "Copy", b => Copy(b, value));
        card.Children.Add(row);
    }

    private (Grid Row, TextBlock Value) FieldRow(string label, string value)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Brush("TextFillColorSecondaryBrush") });
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorPrimaryBrush") };
        stack.Children.Add(text);
        row.Children.Add(stack);
        return (row, text);
    }

    private static void AddButton(Grid row, SymbolRegular icon, string tip, Action<Button> click)
    {
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var button = new Button
        {
            Icon = icon,
            ToolTip = tip,
            Appearance = ControlAppearance.Transparent,
            Padding = new Thickness(6),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => click(button);
        Grid.SetColumn(button, row.ColumnDefinitions.Count - 1);
        row.Children.Add(button);
    }

    /// <summary>A thin bar with a caption on each side, for used space, charge and health.</summary>
    private void Bar(Panel card, double fraction, string left, string right)
    {
        var captions = new Grid { Margin = new Thickness(0, 6, 0, 3) };
        captions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        captions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        captions.Children.Add(new TextBlock { Text = left, FontSize = 12, Foreground = Brush("TextFillColorSecondaryBrush") });
        var r = new TextBlock { Text = right, FontSize = 12, Foreground = Brush("TextFillColorPrimaryBrush") };
        Grid.SetColumn(r, 1);
        captions.Children.Add(r);
        card.Children.Add(captions);
        card.Children.Add(new ProgressBar { Minimum = 0, Maximum = 1, Value = Math.Clamp(fraction, 0, 1), Height = 4, MinHeight = 4 });
    }

    private void Copy(Button button, string value)
    {
        try
        {
            System.Windows.Clipboard.SetText(value);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return; // The clipboard is busy; the user can click again.
        }
        var icon = button.Icon;
        button.Icon = SymbolRegular.Checkmark24;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Icon = icon;
        };
        timer.Start();
    }

    private static void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            Log.Write($"Couldn't open {url}: {e.Message}");
        }
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    private static string Join(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>A cache size from KB: 7680 KB is 7.5 MB, not 8.</summary>
    private static string CacheSize(int kb) => kb >= 1024 ? $"{kb / 1024.0:0.##} MB" : $"{kb} KB";

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.##} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    /// <summary>Win32_PhysicalMemory often gives the JEDEC code ("80CE") instead of a name.</summary>
    private static string MemoryMaker(string code) => code.ToUpperInvariant() switch
    {
        "80CE" or "CE00" or "00CE" => "Samsung",
        "80AD" or "AD00" or "00AD" => "SK hynix",
        "802C" or "2C00" or "002C" => "Micron",
        "859B" or "9B85" => "Crucial",
        "04CB" or "CB04" => "A-DATA",
        "0198" or "9801" => "Kingston",
        _ => code,
    };
}
