using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AirBar.Rates;
using AirBar.Usage;

namespace AirBar;

public static class Program
{
    private static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(5);

    [STAThread]
    public static void Main()
    {
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, "AirBar.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            NativeMethods.SignalExistingInstance();
            return;
        }

        MigrateLegacyDataFolder();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        // The taskbar strip, left to right: Claude usage, the radio, then today's exchange rate.
        var claudeUsageTile = new ClaudeUsageTile();
        var radioTile = new RadioTile();
        var ratesTile = new RatesTile();
        var taskbarHost = new TaskbarHost([claudeUsageTile, radioTile, ratesTile]);
        var claudeUsageService = new ClaudeUsageService(SharedWebViewEnvironment.AppDataFolder);
        var ratesService = new RatesService(SharedWebViewEnvironment.AppDataFolder);
        taskbarHost.SetTileShown(claudeUsageTile, claudeUsageService.IsTileShown);
        taskbarHost.SetTileShown(ratesTile, ratesService.IsTileShown);
        claudeUsageService.SnapshotChanged += claudeUsageTile.UpdateSnapshot;

        var widgetWindow = new WidgetWindow(taskbarHost, radioTile);
        var ratesWindow = new RatesWindow(ratesService, taskbarHost, ratesTile);
        var claudeUsageWindow = new ClaudeUsageWindow(claudeUsageService, taskbarHost, claudeUsageTile);
        claudeUsageTile.ToggleRequested += claudeUsageWindow.ToggleAboveTile;
        ratesService.SnapshotChanged += ratesTile.UpdateSnapshot;
        ratesTile.ToggleRequested += ratesWindow.ToggleAboveTile;
        ratesTile.CurrencyStepRequested += ratesService.StepCurrency;

        using var trayIcon = new TrayIcon(
            taskbarHost,
            widgetWindow,
            ratesService,
            isShown => taskbarHost.SetTileShown(ratesTile, isShown),
            claudeUsageService,
            isShown => taskbarHost.SetTileShown(claudeUsageTile, isShown));
        ratesTile.MenuRequested += trayIcon.ShowMenuAtCursor;
        claudeUsageTile.MenuRequested += trayIcon.ShowMenuAtCursor;
        widgetWindow.Show();
        ratesService.Start();
        claudeUsageService.Start();
        // Back online (after starting without internet, or a dropped Wi-Fi): refresh now instead of at the next retry.
        NetworkChange.NetworkAvailabilityChanged += (_, availabilityEventArgs) =>
        {
            if (!availabilityEventArgs.IsAvailable)
            {
                return;
            }

            application.Dispatcher.InvokeAsync(async () =>
            {
                // Addresses and DNS settle a few seconds after the link comes up.
                await Task.Delay(NetworkSettleDelay);
                await ratesService.RefreshNowAsync();
                await claudeUsageService.RefreshNowAsync();
            });
        };
        application.Run();
    }

    /// <summary>Earlier builds were called RadioWidget; keep their favourites, volume and placement.</summary>
    private static void MigrateLegacyDataFolder()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string legacyDataFolder = Path.Combine(localAppData, "RadioWidget");
        string dataFolder = Path.Combine(localAppData, "AirBar");
        try
        {
            if (Directory.Exists(legacyDataFolder) && !Directory.Exists(dataFolder))
            {
                Directory.Move(legacyDataFolder, dataFolder);
            }
        }
        catch (IOException)
        {
            // A fresh start is acceptable; the old folder stays untouched.
        }
    }
}
