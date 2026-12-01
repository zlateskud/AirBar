using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace AirBar;

public static class Program
{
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
        var widgetWindow = new WidgetWindow();
        using var trayIcon = new TrayIcon(widgetWindow);
        widgetWindow.Show();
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
