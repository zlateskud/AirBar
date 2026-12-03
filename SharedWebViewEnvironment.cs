using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace AirBar;

/// <summary>
/// One WebView2 environment for every AirBar popup (the player and the rates). WebView2 refuses a second
/// environment with other options on the same data folder, and sharing one keeps a single browser process.
/// </summary>
internal static class SharedWebViewEnvironment
{
    public const string VirtualHostName = "radio.widget";

    public static readonly string AppDataFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirBar");

    private static Task<CoreWebView2Environment>? environmentTask;

    public static Task<CoreWebView2Environment> GetAsync() => environmentTask ??= CreateAsync();

    /// <summary>Settings every AirBar page gets: no browser chrome, the page folder on https://radio.widget.</summary>
    public static void PrepareBrowser(CoreWebView2 browserCore)
    {
        browserCore.Settings.AreDefaultContextMenusEnabled = false;
        browserCore.Settings.IsStatusBarEnabled = false;
        browserCore.Settings.IsZoomControlEnabled = false;
        browserCore.Settings.AreBrowserAcceleratorKeysEnabled = false;
        browserCore.Settings.IsSwipeNavigationEnabled = false;
        browserCore.Settings.AreDevToolsEnabled = Environment.GetEnvironmentVariable("AIRBAR_DEVTOOLS") == "1";
        string pageFolder = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        browserCore.SetVirtualHostNameToFolderMapping(VirtualHostName, pageFolder, CoreWebView2HostResourceAccessKind.Allow);
    }

    private static Task<CoreWebView2Environment> CreateAsync()
    {
        Directory.CreateDirectory(AppDataFolder);
        // AirBar is a background player: let it start and keep audio while its window is off screen.
        var environmentOptions = new CoreWebView2EnvironmentOptions(
            "--autoplay-policy=no-user-gesture-required --disable-background-media-suspend "
            + "--disable-renderer-backgrounding --disable-background-timer-throttling --disable-backgrounding-occluded-windows");
        return CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: Path.Combine(AppDataFolder, "WebView2"),
            options: environmentOptions);
    }
}
