using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using AirBar.Rates;
using AirBar.Usage;
using Microsoft.Win32;

namespace AirBar;

internal sealed class TrayIcon : IDisposable
{
    private const string AutostartRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartValueName = "AirBar";
    private const string LegacyAutostartValueName = "RadioWidget";

    private readonly WidgetWindow widgetWindow;
    private readonly NotifyIcon notifyIcon;
    private readonly ToolStripMenuItem toggleVisibilityMenuEntry;
    private readonly ToolStripMenuItem topmostMenuEntry;
    private readonly ToolStripMenuItem autostartMenuEntry;
    private readonly ContextMenuStrip trayContextMenu;

    internal TrayIcon(
        TaskbarHost taskbarHost,
        WidgetWindow widgetWindow,
        RatesService ratesService,
        Action<bool> setRatesTileShown,
        ClaudeUsageService claudeUsageService,
        Action<bool> setClaudeUsageTileShown)
    {
        this.widgetWindow = widgetWindow;
        MigrateLegacyAutostart();

        toggleVisibilityMenuEntry = new ToolStripMenuItem("Hide player", null, (_, _) => widgetWindow.ToggleVisibility());
        var playPauseMenuEntry = new ToolStripMenuItem("Play / Pause", null, (_, _) => widgetWindow.SendPlayerCommand("toggle"));
        topmostMenuEntry = new ToolStripMenuItem("Always on top", null, (_, _) => ToggleTopmost())
        {
            Checked = widgetWindow.Topmost,
        };
        autostartMenuEntry = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleAutostart())
        {
            Checked = IsAutostartEnabled(),
        };
        var taskbarModeMenuEntry = new ToolStripMenuItem("In taskbar") { Checked = widgetWindow.IsTaskbarMode };
        taskbarModeMenuEntry.Click += (_, _) =>
        {
            widgetWindow.SetTaskbarMode(!widgetWindow.IsTaskbarMode);
            taskbarModeMenuEntry.Checked = widgetWindow.IsTaskbarMode;
        };
        var exitMenuEntry = new ToolStripMenuItem("Exit", null, (_, _) => widgetWindow.ExitApplication());

        // One line per widget on top, then AirBar's own settings, then Exit.
        var radioMenuEntry = new ToolStripMenuItem("Radio");
        var radioDropDown = (ToolStripDropDownMenu)radioMenuEntry.DropDown;
        radioDropDown.ShowImageMargin = false;
        radioDropDown.ShowCheckMargin = true;
        radioMenuEntry.DropDownItems.AddRange([
            toggleVisibilityMenuEntry,
            playPauseMenuEntry,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Radio Record", null, (_, _) => widgetWindow.SendPlayerCommand("source:record")),
            new ToolStripMenuItem("Kiss FM", null, (_, _) => widgetWindow.SendPlayerCommand("source:kiss")),
        ]);
        radioMenuEntry.DropDownOpening += (_, _) =>
            toggleVisibilityMenuEntry.Text = widgetWindow.IsPlayerShown ? "Hide player" : "Show player";
        // Each widget's line carries its own check: a click shows or hides the widget, hovering opens its settings.
        radioMenuEntry.Click += (_, _) =>
        {
            widgetWindow.ToggleVisibility();
            radioMenuEntry.Checked = widgetWindow.IsPlayerShown;
        };
        ToolStripMenuItem ratesMenuEntry = CreateRatesMenu(ratesService, setRatesTileShown);
        ToolStripMenuItem claudeUsageMenuEntry = CreateClaudeUsageMenu(claudeUsageService, setClaudeUsageTileShown);
        ToolStripMenuItem displayMenuEntry = CreateDisplayMenu(taskbarHost);
        trayContextMenu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        trayContextMenu.Items.AddRange([
            // In the strip's order, left to right.
            claudeUsageMenuEntry,
            radioMenuEntry,
            ratesMenuEntry,
            new ToolStripSeparator(),
            taskbarModeMenuEntry,
            displayMenuEntry,
            topmostMenuEntry,
            autostartMenuEntry,
            new ToolStripSeparator(),
            exitMenuEntry,
        ]);
        trayContextMenu.Opening += (_, _) =>
        {
            // "Always on top" only means something for the floating player, so it shows only then.
            topmostMenuEntry.Visible = !widgetWindow.IsTaskbarMode;
            displayMenuEntry.Visible = widgetWindow.IsTaskbarMode;
            autostartMenuEntry.Checked = IsAutostartEnabled();
            taskbarModeMenuEntry.Checked = widgetWindow.IsTaskbarMode;
            radioMenuEntry.Checked = widgetWindow.IsPlayerShown;
            ratesMenuEntry.Checked = ratesService.IsTileShown;
            claudeUsageMenuEntry.Checked = claudeUsageService.IsTileShown;
        };
        widgetWindow.ContextMenuRequested += ShowMenuAtCursor;

        notifyIcon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "AirBar",
            ContextMenuStrip = trayContextMenu,
            Visible = true,
        };
        notifyIcon.MouseClick += (_, mouseEventArgs) =>
        {
            if (mouseEventArgs.Button == MouseButtons.Left)
            {
                widgetWindow.ToggleVisibility();
            }
        };
        widgetWindow.NowPlayingChanged += nowPlayingText =>
            notifyIcon.Text = Truncate(string.IsNullOrWhiteSpace(nowPlayingText) ? "AirBar" : nowPlayingText, 127);
    }

    /// <summary>The same menu opens from the tray icon and from a right-click on any tile.</summary>
    public void ShowMenuAtCursor() => trayContextMenu.Show(Cursor.Position);

    /// <summary>
    /// "Show on" submenu: Automatic (next to other taskbar widgets, else the main display) or one monitor.
    /// Built each time it opens, so it lists the monitors connected right now.
    /// </summary>
    private static ToolStripMenuItem CreateDisplayMenu(TaskbarHost taskbarHost)
    {
        var displayMenuEntry = new ToolStripMenuItem("Show on");
        var displayDropDown = (ToolStripDropDownMenu)displayMenuEntry.DropDown;
        displayDropDown.ShowImageMargin = false;
        displayDropDown.ShowCheckMargin = true;
        displayMenuEntry.DropDownItems.Add(new ToolStripMenuItem("Automatic"));
        displayMenuEntry.DropDownOpening += (_, _) =>
        {
            displayMenuEntry.DropDownItems.Clear();
            displayMenuEntry.DropDownItems.Add(new ToolStripMenuItem(
                "Automatic", null, (_, _) => taskbarHost.PreferredDisplayName = null)
            {
                Checked = taskbarHost.PreferredDisplayName is null,
                ToolTipText = "Next to other taskbar widgets, or on the main display",
            });
            displayMenuEntry.DropDownItems.Add(new ToolStripSeparator());
            foreach (NativeMethods.TaskbarDisplay taskbarDisplay in NativeMethods.ListTaskbarDisplays())
            {
                displayMenuEntry.DropDownItems.Add(new ToolStripMenuItem(
                    taskbarDisplay.Label, null, (_, _) => taskbarHost.PreferredDisplayName = taskbarDisplay.DeviceName)
                {
                    Checked = taskbarHost.PreferredDisplayName == taskbarDisplay.DeviceName,
                });
            }
        };
        return displayMenuEntry;
    }

    /// <summary>"Claude usage" submenu: show the tile or not, refresh now.</summary>
    private static ToolStripMenuItem CreateClaudeUsageMenu(ClaudeUsageService claudeUsageService, Action<bool> setClaudeUsageTileShown)
    {
        var showTileMenuEntry = new ToolStripMenuItem("Show in taskbar") { Checked = claudeUsageService.IsTileShown };
        var refreshMenuEntry = new ToolStripMenuItem("Refresh now", null, (_, _) => _ = claudeUsageService.RefreshNowAsync());
        var claudeUsageMenuEntry = new ToolStripMenuItem("Claude usage") { Checked = claudeUsageService.IsTileShown };
        void ToggleClaudeUsageTile()
        {
            bool isShown = !claudeUsageService.IsTileShown;
            claudeUsageService.SetTileShown(isShown);
            setClaudeUsageTileShown(isShown);
            claudeUsageMenuEntry.Checked = isShown;
        }

        showTileMenuEntry.Click += (_, _) => ToggleClaudeUsageTile();
        claudeUsageMenuEntry.Click += (_, _) => ToggleClaudeUsageTile();
        var claudeUsageDropDown = (ToolStripDropDownMenu)claudeUsageMenuEntry.DropDown;
        claudeUsageDropDown.ShowImageMargin = false;
        claudeUsageDropDown.ShowCheckMargin = true;
        claudeUsageMenuEntry.DropDownItems.Add(showTileMenuEntry);
        claudeUsageMenuEntry.DropDownItems.Add(refreshMenuEntry);
        claudeUsageMenuEntry.DropDownOpening += (_, _) => showTileMenuEntry.Checked = claudeUsageService.IsTileShown;
        return claudeUsageMenuEntry;
    }

    /// <summary>"Exchange rates" submenu: show the tile, pick the currency, limit the best rates to banks.</summary>
    private static ToolStripMenuItem CreateRatesMenu(RatesService ratesService, Action<bool> setRatesTileShown)
    {
        var showTileMenuEntry = new ToolStripMenuItem("Show in taskbar") { Checked = ratesService.IsTileShown };
        var ratesMenuEntry = new ToolStripMenuItem("Exchange rates") { Checked = ratesService.IsTileShown };
        void ToggleRatesTile()
        {
            bool isShown = !ratesService.IsTileShown;
            ratesService.SetTileShown(isShown);
            setRatesTileShown(isShown);
            ratesMenuEntry.Checked = isShown;
        }

        showTileMenuEntry.Click += (_, _) => ToggleRatesTile();
        ratesMenuEntry.Click += (_, _) => ToggleRatesTile();
        var currencyMenuEntries = new List<ToolStripMenuItem>();
        foreach (string currency in RatesService.Currencies)
        {
            currencyMenuEntries.Add(new ToolStripMenuItem(currency, null, (_, _) => ratesService.SelectCurrency(currency)));
        }

        var bestOfficeMenuEntry = new ToolStripMenuItem("Best office", null, (_, _) => ratesService.SetMyOfficeShown(false));
        var myOfficeMenuEntry = new ToolStripMenuItem("My office", null, (_, _) => ratesService.SetMyOfficeShown(true));
        var banksOnlyMenuEntry = new ToolStripMenuItem("Banks only");
        banksOnlyMenuEntry.Click += (_, _) => ratesService.SetBanksOnly(!ratesService.IsBanksOnly);
        var ratesDropDown = (ToolStripDropDownMenu)ratesMenuEntry.DropDown;
        ratesDropDown.ShowImageMargin = false;
        ratesDropDown.ShowCheckMargin = true;
        ratesMenuEntry.DropDownItems.Add(showTileMenuEntry);
        ratesMenuEntry.DropDownItems.Add(new ToolStripSeparator());
        ratesMenuEntry.DropDownItems.AddRange(currencyMenuEntries.ToArray());
        ratesMenuEntry.DropDownItems.Add(new ToolStripSeparator());
        ratesMenuEntry.DropDownItems.Add(bestOfficeMenuEntry);
        ratesMenuEntry.DropDownItems.Add(myOfficeMenuEntry);
        ratesMenuEntry.DropDownItems.Add(new ToolStripSeparator());
        ratesMenuEntry.DropDownItems.Add(banksOnlyMenuEntry);
        ratesMenuEntry.DropDownOpening += (_, _) =>
        {
            showTileMenuEntry.Checked = ratesService.IsTileShown;
            foreach (ToolStripMenuItem currencyMenuEntry in currencyMenuEntries)
            {
                currencyMenuEntry.Checked = currencyMenuEntry.Text == ratesService.Currency;
            }

            banksOnlyMenuEntry.Checked = ratesService.IsBanksOnly;
            bestOfficeMenuEntry.Checked = !ratesService.IsMyOfficeShown;
            myOfficeMenuEntry.Checked = ratesService.IsMyOfficeShown;
            // Without a chosen office, the entry explains where to choose one.
            myOfficeMenuEntry.Enabled = ratesService.MyOfficeName is not null;
            myOfficeMenuEntry.Text = ratesService.MyOfficeName is null ? "My office (pick one with ☆ in the popup)" : $"My office: {ratesService.MyOfficeName}";
        };
        return ratesMenuEntry;
    }

    private void ToggleTopmost()
    {
        widgetWindow.SetTopmost(!widgetWindow.Topmost);
        topmostMenuEntry.Checked = widgetWindow.Topmost;
    }

    private void ToggleAutostart()
    {
        using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(AutostartRegistryKey, writable: true);
        if (IsAutostartEnabled())
        {
            runKey.DeleteValue(AutostartValueName, throwOnMissingValue: false);
        }
        else
        {
            runKey.SetValue(AutostartValueName, $"\"{Environment.ProcessPath}\"");
        }

        autostartMenuEntry.Checked = IsAutostartEnabled();
    }

    /// <summary>Earlier builds were called RadioWidget; carry their "start with Windows" choice over.</summary>
    private static void MigrateLegacyAutostart()
    {
        using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(AutostartRegistryKey, writable: true);
        if (runKey.GetValue(LegacyAutostartValueName) is string)
        {
            runKey.DeleteValue(LegacyAutostartValueName, throwOnMissingValue: false);
            runKey.SetValue(AutostartValueName, $"\"{Environment.ProcessPath}\"");
        }
    }

    private static bool IsAutostartEnabled()
    {
        using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(AutostartRegistryKey);
        return runKey?.GetValue(AutostartValueName) is string;
    }

    private static string Truncate(string text, int maximumLength) =>
        text.Length <= maximumLength ? text : text[..(maximumLength - 1)] + "…";

    public void Dispose()
    {
        notifyIcon.Visible = false;
        notifyIcon.Dispose();
    }
}
