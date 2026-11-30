using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Power;
using AcerToolkit.Lib.Settings;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace AcerToolkit.WPF.Pages;

/// <summary>The automation rule editor: one expander per rule with its trigger and the actions to take.</summary>
public partial class ActionsPage : UiPage
{
    private readonly ToolkitClient _controller = AppServices.Controller;

    public ActionsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _controller.StateChanged += OnStateChanged;
            Build();
        };
        Unloaded += (_, _) => _controller.StateChanged -= OnStateChanged;
    }

    private static MachineSettings Settings => AppServices.Controller.Settings;

    /// <summary>The settings the cards edit: built again when the service sends new ones (a key, a rule, another app).</summary>
    private MachineSettings? _builtFrom;

    private void OnStateChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!ReferenceEquals(_builtFrom, Settings))
            Build();
    });

    /// <summary>The screen's refresh rates, read once per <see cref="Build"/> rather than for every rule.</summary>
    private static IReadOnlyList<int> _rates = [];

    private void Build()
    {
        _rates = Display.RefreshRates();
        _builtFrom = Settings;
        _enabled.IsChecked = Settings.AutomationEnabled;
        _rules.Children.Clear();
        foreach (var rule in Settings.Automation)
            _rules.Children.Add(RuleCard(rule));
        _empty.Visibility = Settings.Automation.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _rules.IsEnabled = Settings.AutomationEnabled;
    }

    private void Save() => _ = _controller.AutomationChanged();

    private void Enabled_Click(object sender, RoutedEventArgs e)
    {
        Settings.AutomationEnabled = _enabled.IsChecked == true;
        _rules.IsEnabled = Settings.AutomationEnabled;
        Save();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var rule = new AutomationRule { Name = $"Rule {Settings.Automation.Count + 1}", Trigger = AutomationTrigger.AppStarted };
        Settings.Automation.Add(rule);
        Save();
        Build();
        if (_rules.Children.OfType<CardExpander>().LastOrDefault() is { } card)
        {
            card.IsExpanded = true;
            card.BringIntoView();
        }
    }

    private static string TriggerName(AutomationTrigger trigger) => trigger switch
    {
        AutomationTrigger.AcConnected => "Adapter plugged in",
        AutomationTrigger.AcDisconnected => "Adapter unplugged",
        AutomationTrigger.AppStarted => "App starts",
        AutomationTrigger.AppClosed => "App closes",
        AutomationTrigger.Startup => "Acer Toolkit starts",
        AutomationTrigger.Resume => "Laptop wakes from sleep",
        _ => trigger.ToString(),
    };

    private static SymbolRegular TriggerIcon(AutomationTrigger trigger) => trigger switch
    {
        AutomationTrigger.AcConnected => SymbolRegular.PlugConnected24,
        AutomationTrigger.AcDisconnected => SymbolRegular.PlugDisconnected24,
        AutomationTrigger.AppStarted => SymbolRegular.PlayCircle24,
        AutomationTrigger.AppClosed => SymbolRegular.DismissCircle24,
        AutomationTrigger.Startup => SymbolRegular.Play24,
        AutomationTrigger.Resume => SymbolRegular.WeatherMoon24,
        _ => SymbolRegular.Flash24,
    };

    private static string Summary(AutomationRule rule)
    {
        var when = TriggerName(rule.Trigger);
        if (rule.Trigger is AutomationTrigger.AppStarted or AutomationTrigger.AppClosed)
            when = rule.Processes.Count == 0 ? $"{when} (no app picked)" : $"{when}: {string.Join(", ", rule.Processes)}";
        var actions = new List<string>();
        if (rule.PowerMode is { } mode)
            actions.Add(ToolkitEngine.Name(mode));
        if (rule.FanMode is { } fan)
            actions.Add($"fans {fan}");
        if (rule.CoolBoost is { } cool)
            actions.Add($"CoolBoost {(cool ? "on" : "off")}");
        if (rule.KeyboardPreset is { } preset)
            actions.Add(preset == 0 ? "keyboard off" : $"keyboard preset {preset}");
        if (rule.RefreshRate is { } hz)
            actions.Add(RateName(hz));
        if (rule.LcdOverdrive is { } od)
            actions.Add($"overdrive {(od ? "on" : "off")}");
        if (rule.ChargeLimit is { } limit)
            actions.Add($"charge limit {(limit ? "on" : "off")}");
        if (rule.PowerPlan is { } plan && plan != Guid.Empty)
            actions.Add("power plan");
        return actions.Count == 0 ? $"{when} → nothing yet" : $"{when} → {string.Join(", ", actions)}";
    }

    private CardExpander RuleCard(AutomationRule rule)
    {
        var caps = _controller.Capabilities;
        var card = new CardExpander { Margin = new Thickness(0, 0, 0, 8), Icon = TriggerIcon(rule.Trigger) };

        // Header: name + summary, enable switch on the right.
        var title = new TextBlock { Text = rule.Name, Style = (Style)FindResource("CardTitle") };
        var subtitle = new TextBlock { Text = Summary(rule), Style = (Style)FindResource("CardSubtitle"), TextTrimming = TextTrimming.CharacterEllipsis };
        var toggle = new ToggleSwitch { IsChecked = rule.Enabled, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        toggle.Click += (_, _) =>
        {
            rule.Enabled = toggle.IsChecked == true;
            Save();
        };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(title);
        headerText.Children.Add(subtitle);
        header.Children.Add(headerText);
        Grid.SetColumn(toggle, 1);
        header.Children.Add(toggle);
        card.Header = header;

        void Changed()
        {
            subtitle.Text = Summary(rule);
            card.Icon = TriggerIcon(rule.Trigger);
            Save();
        }

        var body = new StackPanel { Margin = new Thickness(4, 0, 4, 4) };

        // Name
        var name = new TextBox { Text = rule.Name, MinWidth = 240 };
        name.TextChanged += (_, _) =>
        {
            rule.Name = name.Text;
            title.Text = string.IsNullOrWhiteSpace(rule.Name) ? "Untitled rule" : rule.Name;
            _ = _controller.SaveSettingsAsync();
        };
        body.Children.Add(Row("Name", name));

        // Processes (for the app triggers)
        var processes = new TextBox { Text = string.Join(", ", rule.Processes), MinWidth = 240, ToolTip = "Executable names, separated by commas (for example: game.exe, obs64)" };
        processes.LostFocus += (_, _) =>
        {
            rule.Processes = [.. processes.Text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
            Changed();
        };
        var pick = new Button { Content = "Running apps", Icon = SymbolRegular.Apps24, Margin = new Thickness(8, 0, 0, 0) };
        pick.Click += (_, _) => ShowRunningApps(pick, processes, rule, Changed);
        var processPanel = new StackPanel { Orientation = Orientation.Horizontal };
        processPanel.Children.Add(processes);
        processPanel.Children.Add(pick);
        var processRow = Row("Apps", processPanel);

        // Trigger
        var trigger = new ComboBox { MinWidth = 240 };
        foreach (var t in Enum.GetValues<AutomationTrigger>())
            trigger.Items.Add(new ComboBoxItem { Content = TriggerName(t), Tag = t });
        trigger.SelectedItem = trigger.Items.OfType<ComboBoxItem>().First(i => (AutomationTrigger)i.Tag == rule.Trigger);
        void ShowProcesses() => processRow.Visibility = rule.Trigger is AutomationTrigger.AppStarted or AutomationTrigger.AppClosed
            ? Visibility.Visible
            : Visibility.Collapsed;
        trigger.SelectionChanged += (_, _) =>
        {
            if (trigger.SelectedItem is ComboBoxItem { Tag: AutomationTrigger t })
                rule.Trigger = t;
            ShowProcesses();
            Changed();
        };
        body.Children.Add(Row("When", trigger));
        body.Children.Add(processRow);
        ShowProcesses();

        body.Children.Add(new TextBlock { Text = "Then", Style = (Style)FindResource("GroupTitle"), Margin = new Thickness(0, 12, 0, 4) });

        if (caps.OperatingModes.Count > 0)
            body.Children.Add(Row("Power mode", Choice(caps.OperatingModes.Select(m => (ToolkitEngine.Name(m), (object?)m)), rule.PowerMode,
                v => rule.PowerMode = (OperatingMode?)v, Changed)));
        if (caps.FanControl)
            body.Children.Add(Row("Fans", Choice(Enum.GetValues<FanMode>().Select(m => (m.ToString(), (object?)m)), rule.FanMode,
                v => rule.FanMode = (FanMode?)v, Changed)));
        if (caps.CoolBoost)
            body.Children.Add(Row("CoolBoost", OnOff(rule.CoolBoost, v => rule.CoolBoost = v, Changed)));
        if (caps.RgbKeyboard)
        {
            var presets = new List<(string, object?)> { ("Off", 0) };
            for (var i = 1; i <= Settings.Keyboard.Presets.Count; i++)
                presets.Add(($"Preset {i}", i));
            body.Children.Add(Row("Keyboard", Choice(presets, rule.KeyboardPreset, v => rule.KeyboardPreset = (int?)v, Changed)));
        }
        var rates = _rates;
        if (rates.Count > 1 || rule.RefreshRate is not null)
        {
            // Highest and Lowest follow whatever the screen offers, e.g. 144 and 60 Hz on the AN515-57's panel.
            var choices = new[] { AutomationRule.HighestRefreshRate, AutomationRule.LowestRefreshRate }
                .Concat(rates.Union(rule.RefreshRate is { } r and > 0 ? [r] : []).OrderDescending())
                .Select(hz => (RateName(hz), (object?)hz));
            body.Children.Add(Row("Refresh rate", Choice(choices, rule.RefreshRate, v => rule.RefreshRate = (int?)v, Changed)));
        }
        if (caps.LcdOverdrive)
            body.Children.Add(Row("LCD overdrive", OnOff(rule.LcdOverdrive, v => rule.LcdOverdrive = v, Changed)));
        if (caps.BatteryChargeLimit)
            body.Children.Add(Row("Charge limit", OnOff(rule.ChargeLimit, v => rule.ChargeLimit = v, Changed)));
        var plans = PowerPlans.List();
        if (plans.Count > 0)
            body.Children.Add(Row("Power plan", Choice(plans.Select(p => (p.Name, (object?)p.Id)), rule.PowerPlan is { } id && id != Guid.Empty ? id : null,
                v => rule.PowerPlan = (Guid?)v, Changed)));

        // Commands
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var run = new Button { Content = "Run now", Icon = SymbolRegular.Play24 };
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            await _controller.RunRuleAsync(rule);
            run.IsEnabled = true;
            MainWindow.Toast(rule.Name, "Done.");
        };
        var delete = new Button { Content = "Delete", Icon = SymbolRegular.Delete24, Margin = new Thickness(8, 0, 0, 0) };
        delete.Click += (_, _) =>
        {
            Settings.Automation.Remove(rule);
            Save();
            Build();
        };
        commands.Children.Add(run);
        commands.Children.Add(delete);
        body.Children.Add(commands);

        card.Content = body;
        return card;
    }

    private Grid Row(string label, FrameworkElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
        });
        control.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static string RateName(int hz) => hz switch
    {
        AutomationRule.HighestRefreshRate => ToolkitEngine.ResolveRefreshRate(hz, _rates) is { } h ? $"Highest ({h} Hz)" : "Highest",
        AutomationRule.LowestRefreshRate => ToolkitEngine.ResolveRefreshRate(hz, _rates) is { } l ? $"Lowest ({l} Hz)" : "Lowest",
        > 0 => $"{hz} Hz",
        _ => "Unknown rate",
    };

    /// <summary>A combo box whose first item, "Don't change", stands for null.</summary>
    private static ComboBox Choice(IEnumerable<(string Label, object? Value)> options, object? current, Action<object?> set, Action changed)
    {
        var combo = new ComboBox { MinWidth = 240 };
        combo.Items.Add(new ComboBoxItem { Content = "Don't change", Tag = null });
        foreach (var (label, value) in options)
            combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, current)) ?? combo.Items[0];
        combo.SelectionChanged += (_, _) =>
        {
            set((combo.SelectedItem as ComboBoxItem)?.Tag);
            changed();
        };
        return combo;
    }

    private static ComboBox OnOff(bool? current, Action<bool?> set, Action changed) =>
        Choice([("On", true), ("Off", false)], current, v => set((bool?)v), changed);

    private static void ShowRunningApps(FrameworkElement anchor, TextBox box, AutomationRule rule, Action changed)
    {
        var names = Process.GetProcesses()
            .Where(p =>
            {
                try
                {
                    return p.MainWindowHandle != 0 && p.SessionId != 0;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            })
            .Select(p => p.ProcessName)
            .Where(n => !n.Equals("AcerToolkit", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (names.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No windowed apps running", IsEnabled = false });
        foreach (var name in names)
        {
            var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = rule.Processes.Contains(name, StringComparer.OrdinalIgnoreCase) };
            item.Click += (_, _) =>
            {
                if (item.IsChecked)
                    rule.Processes.Add(name);
                else
                    rule.Processes.RemoveAll(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
                box.Text = string.Join(", ", rule.Processes);
                changed();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
