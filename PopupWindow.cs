using System;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AirBar;

/// <summary>
/// A tile's details popup: opens just above its tile on that tile's monitor, shows one page from <c>wwwroot/</c>
/// (styled by the shared <c>popup.css</c>), and closes when it loses focus or on Escape.
/// The page only draws: the host sends it <c>{type: "state", state}</c> and, on every opening, <c>{type: "shown"}</c>
/// so it can replay its entrance; the page answers with <c>ready</c>, <c>hide</c> or its own messages.
/// </summary>
internal abstract class PopupWindow : Window
{
    private const double GapAboveTaskbarDips = 10;
    private const double ScreenEdgeDips = 4;

    protected static readonly JsonSerializerOptions PageJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly WebView2 webView = new();
    private readonly TaskbarHost taskbarHost;
    private readonly ITaskbarTile anchorTile;
    private readonly string pageName;
    private readonly double popupWidthDips;
    private readonly double popupHeightDips;
    private IntPtr windowHandle;
    private Task? pageReadyTask;
    private bool isPageReady;
    private DateTime lastAutoHideUtc = DateTime.MinValue;

    protected PopupWindow(TaskbarHost taskbarHost, ITaskbarTile anchorTile, string pageName, string title, double popupWidthDips, double popupHeightDips)
    {
        this.taskbarHost = taskbarHost;
        this.anchorTile = anchorTile;
        this.pageName = pageName;
        this.popupWidthDips = popupWidthDips;
        this.popupHeightDips = popupHeightDips;
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = popupWidthDips;
        Height = popupHeightDips;
        Background = new SolidColorBrush(Color.FromRgb(0x13, 0x13, 0x18));
        webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x13, 0x13, 0x18);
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

        NativeMethods.ScreenRect? tileBounds = taskbarHost.GetTileScreenBounds(anchorTile);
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
            PostToPage(new { type = "shown" });
            PushState();
            webView.Focus();
        }
    }

    /// <summary>Sends the page what it shows now; a no-op until the page has said it is ready.</summary>
    public void PushState()
    {
        if (!isPageReady)
        {
            return;
        }

        object? pageState = BuildPageState();
        if (pageState is not null)
        {
            PostToPage(new { type = "state", state = pageState });
        }
    }

    protected abstract object? BuildPageState();

    protected virtual Task HandlePageMessageAsync(string messageType, JsonElement messageRoot) => Task.CompletedTask;

    /// <summary>Physical pixels of the tile's monitor, so mixed scaling across monitors cannot misplace the popup.</summary>
    private void PlaceAbove(NativeMethods.ScreenRect tileBounds)
    {
        System.Drawing.Rectangle workAreaPixels = System.Windows.Forms.Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(
            tileBounds.Left, tileBounds.Top, tileBounds.Right, tileBounds.Bottom)).WorkingArea;
        double targetScale = taskbarHost.GetDpiScale();
        int popupWidthPixels = (int)Math.Round(popupWidthDips * targetScale);
        int popupHeightPixels = Math.Min((int)Math.Round(popupHeightDips * targetScale), workAreaPixels.Height - (int)Math.Round(2 * GapAboveTaskbarDips * targetScale));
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
        browserCore.WebMessageReceived += HandleWebMessage;
        // Links open in the default browser, never in a WebView window.
        browserCore.NewWindowRequested += (_, newWindowEventArgs) =>
        {
            newWindowEventArgs.Handled = true;
            if (Uri.TryCreate(newWindowEventArgs.Uri, UriKind.Absolute, out Uri? requestedUri) && requestedUri.Scheme == Uri.UriSchemeHttps)
            {
                Process.Start(new ProcessStartInfo(requestedUri.AbsoluteUri) { UseShellExecute = true });
            }
        };
        browserCore.Navigate($"https://{SharedWebViewEnvironment.VirtualHostName}/{pageName}");
    }

    private async void HandleWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs messageEventArgs)
    {
        using JsonDocument pageMessage = JsonDocument.Parse(messageEventArgs.WebMessageAsJson);
        JsonElement messageRoot = pageMessage.RootElement;
        string messageType = messageRoot.GetProperty("type").GetString() ?? string.Empty;
        switch (messageType)
        {
            case "ready":
                isPageReady = true;
                PostToPage(new { type = "shown" });
                PushState();
                webView.Focus();
                break;
            case "hide":
                Hide();
                break;
            default:
                await HandlePageMessageAsync(messageType, messageRoot);
                break;
        }
    }

    private void PostToPage(object pageMessage) =>
        webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(pageMessage, PageJson));
}
