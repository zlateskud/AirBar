using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AirBar.Rates;

/// <summary>
/// The rates popup: opens above the rates tile, shows <c>wwwroot/rates.html</c>, and closes when it loses focus.
/// The page only draws what it is sent; currency, "banks only" and refresh go back to the <see cref="RatesService"/>.
/// </summary>
internal sealed class RatesWindow : Window
{
    private const double PopupWidthDips = 392;
    private const double PopupHeightDips = 760;
    private const double GapAboveTaskbarDips = 10;
    private const double ScreenEdgeDips = 4;

    private static readonly JsonSerializerOptions PageJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly WebView2 webView = new();
    private readonly RatesService ratesService;
    private readonly TaskbarHost taskbarHost;
    private readonly RatesTile ratesTile;
    private IntPtr windowHandle;
    private Task? pageReadyTask;
    private bool isPageReady;
    private DateTime lastAutoHideUtc = DateTime.MinValue;

    public RatesWindow(RatesService ratesService, TaskbarHost taskbarHost, RatesTile ratesTile)
    {
        this.ratesService = ratesService;
        this.taskbarHost = taskbarHost;
        this.ratesTile = ratesTile;
        Title = "AirBar · Exchange rates";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = PopupWidthDips;
        Height = PopupHeightDips;
        Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x22));
        webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x1C, 0x1C, 0x22);
        Content = webView;

        SourceInitialized += (_, _) =>
        {
            windowHandle = new WindowInteropHelper(this).Handle;
            NativeMethods.ApplyModernFrame(windowHandle);
        };
        Deactivated += (_, _) =>
        {
            lastAutoHideUtc = DateTime.UtcNow;
            Hide();
        };
        ratesService.SnapshotChanged += _ => PostSnapshot();
    }

    public void ToggleAboveTile()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        // A click on the tile first deactivates (and hides) the popup; don't reopen it right away.
        if ((DateTime.UtcNow - lastAutoHideUtc).TotalMilliseconds < 350)
        {
            return;
        }

        NativeMethods.ScreenRect? tileBounds = taskbarHost.GetTileScreenBounds(ratesTile);
        if (tileBounds is null)
        {
            return;
        }

        Show();
        PlaceAbove(tileBounds.Value);
        Activate();
        pageReadyTask ??= InitializeWebViewAsync();
        if (isPageReady)
        {
            PostSnapshot();
            webView.Focus();
        }
    }

    /// <summary>Physical pixels of the tile's monitor, so mixed scaling across monitors cannot misplace the popup.</summary>
    private void PlaceAbove(NativeMethods.ScreenRect tileBounds)
    {
        System.Drawing.Rectangle workAreaPixels = System.Windows.Forms.Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(
            tileBounds.Left, tileBounds.Top, tileBounds.Right, tileBounds.Bottom)).WorkingArea;
        double targetScale = taskbarHost.GetDpiScale();
        int popupWidthPixels = (int)Math.Round(PopupWidthDips * targetScale);
        int popupHeightPixels = Math.Min((int)Math.Round(PopupHeightDips * targetScale), workAreaPixels.Height - (int)Math.Round(2 * GapAboveTaskbarDips * targetScale));
        int edgePixels = (int)Math.Round(ScreenEdgeDips * targetScale);
        int popupLeftPixels = Math.Clamp(tileBounds.Left, workAreaPixels.Left + edgePixels,
            Math.Max(workAreaPixels.Left + edgePixels, workAreaPixels.Right - popupWidthPixels - edgePixels));
        int popupTopPixels = workAreaPixels.Bottom - popupHeightPixels - (int)Math.Round(GapAboveTaskbarDips * targetScale);
        // Twice: the first move may cross into a monitor with another DPI, and WPF then rescales the window.
        for (int placementPass = 0; placementPass < 2; placementPass++)
        {
            NativeMethods.MoveWindowAtomically(windowHandle, popupLeftPixels, popupTopPixels, popupWidthPixels, popupHeightPixels);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            NativeMethods.GetWindowRect(windowHandle, out NativeMethods.ScreenRect settledBounds);
            if (IsVisible && (settledBounds.Left != popupLeftPixels || settledBounds.Top != popupTopPixels))
            {
                NativeMethods.MoveWindowAtomically(windowHandle, popupLeftPixels, popupTopPixels, popupWidthPixels, popupHeightPixels);
            }
        });
    }

    private async Task InitializeWebViewAsync()
    {
        CoreWebView2Environment webViewEnvironment = await SharedWebViewEnvironment.GetAsync();
        await webView.EnsureCoreWebView2Async(webViewEnvironment);
        CoreWebView2 browserCore = webView.CoreWebView2;
        SharedWebViewEnvironment.PrepareBrowser(browserCore);
        browserCore.WebMessageReceived += HandlePageMessage;
        browserCore.NewWindowRequested += (_, newWindowEventArgs) =>
        {
            newWindowEventArgs.Handled = true;
            if (Uri.TryCreate(newWindowEventArgs.Uri, UriKind.Absolute, out Uri? requestedUri) && requestedUri.Scheme == Uri.UriSchemeHttps)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(requestedUri.AbsoluteUri) { UseShellExecute = true });
            }
        };
        browserCore.Navigate($"https://{SharedWebViewEnvironment.VirtualHostName}/rates.html");
    }

    private async void HandlePageMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs messageEventArgs)
    {
        using JsonDocument pageMessage = JsonDocument.Parse(messageEventArgs.WebMessageAsJson);
        JsonElement messageRoot = pageMessage.RootElement;
        switch (messageRoot.GetProperty("type").GetString())
        {
            case "ready":
                isPageReady = true;
                PostSnapshot();
                webView.Focus();
                break;
            case "currency":
                ratesService.SelectCurrency(messageRoot.GetProperty("currency").GetString() ?? ratesService.Currency);
                break;
            case "banksOnly":
                ratesService.SetBanksOnly(messageRoot.GetProperty("value").GetBoolean());
                break;
            case "refresh":
                await ratesService.RefreshNowAsync();
                break;
            case "hide":
                Hide();
                break;
        }
    }

    private void PostSnapshot()
    {
        if (!isPageReady || ratesService.CurrentSnapshot is null)
        {
            return;
        }

        string snapshotJson = JsonSerializer.Serialize(new { type = "snapshot", snapshot = ratesService.CurrentSnapshot }, PageJson);
        webView.CoreWebView2.PostWebMessageAsJson(snapshotJson);
    }
}
