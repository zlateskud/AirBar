using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AirBar;

public sealed class WidgetWindow : Window
{
    private const string VirtualHostName = SharedWebViewEnvironment.VirtualHostName;
    private const double WidgetWidth = 372;
    private const double ScreenMargin = 12;
    private const double OffScreen = -32000;
    private const int ReleaseWindowDays = 30;

    private static readonly string AppDataFolder = SharedWebViewEnvironment.AppDataFolder;
    private static readonly string PlacementFilePath = Path.Combine(AppDataFolder, "placement.json");
    private static readonly JsonSerializerOptions CamelCaseJson = new(JsonSerializerDefaults.Web);

    private readonly WebView2 webView = new();
    private readonly WidgetPlacement savedPlacement;
    private readonly RadioTile radioTile;
    private readonly TaskbarHost taskbarHost;
    private IntPtr windowHandle;
    private double compactHeight = 84;
    private bool isGrowingUp;
    private bool isExpanded;
    private bool isApplyingSize;
    private bool isTaskbarMode;
    private DateTime lastAutoHideUtc = DateTime.MinValue;
    private DateTime lastShownAboveTaskbarUtc = DateTime.MinValue;
    private bool isPopupShown;
    private bool isPanelPreferred;
    private double expandedHeight = 484;

    public event Action<string>? NowPlayingChanged;
    public event Action? ContextMenuRequested;

    public bool IsTaskbarMode => isTaskbarMode;

    internal WidgetWindow(TaskbarHost taskbarHost, RadioTile radioTile)
    {
        Title = "AirBar";
        Width = WidgetWidth;
        Height = compactHeight;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x18));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = webView;

        savedPlacement = LoadPlacement();
        isTaskbarMode = savedPlacement.IsTaskbarMode;
        Topmost = isTaskbarMode || savedPlacement.IsTopmost;
        Left = isTaskbarMode ? OffScreen : savedPlacement.Left ?? double.NaN;
        Top = isTaskbarMode ? OffScreen : savedPlacement.BarTop ?? double.NaN;

        this.taskbarHost = taskbarHost;
        this.radioTile = radioTile;
        radioTile.ToggleRequested += ToggleAboveTaskbarWidget;
        radioTile.CommandRequested += SendPlayerCommand;
        radioTile.VolumeStepRequested += volumeDirection =>
            PostToPage(new { type = "command", command = "volumeStep", delta = volumeDirection });
        radioTile.MenuRequested += () => ContextMenuRequested?.Invoke();

        SourceInitialized += (_, _) =>
        {
            windowHandle = new WindowInteropHelper(this).Handle;
            NativeMethods.ApplyModernFrame(windowHandle);
            HwndSource.FromHwnd(windowHandle)!.AddHook(HandleWindowMessage);
            if (!isTaskbarMode)
            {
                EnsureOnScreen(placeAtDefaultWhenUnset: true);
            }
        };
        Loaded += async (_, _) =>
        {
            await InitializeWebViewAsync();
            if (isTaskbarMode)
            {
                ConcealPopup();
                taskbarHost.Start();
            }
        };
        Deactivated += (_, _) =>
        {
            // The taskbar grabs activation back right after a click on the mini player; ignore that bounce.
            if (isTaskbarMode && isPopupShown && (DateTime.UtcNow - lastShownAboveTaskbarUtc).TotalMilliseconds > 800)
            {
                lastAutoHideUtc = DateTime.UtcNow;
                ConcealPopup();
            }
        };
        LocationChanged += (_, _) =>
        {
            if (!isApplyingSize && !isTaskbarMode)
            {
                SavePlacement();
            }
        };
    }

    public void SetTaskbarMode(bool shouldEmbedInTaskbar)
    {
        isTaskbarMode = shouldEmbedInTaskbar;
        if (isTaskbarMode)
        {
            Topmost = true;
            ConcealPopup();
            taskbarHost.Start();
        }
        else
        {
            taskbarHost.Stop();
            Topmost = savedPlacement.IsTopmost;
            Left = savedPlacement.Left ?? double.NaN;
            Top = savedPlacement.BarTop ?? double.NaN;
            EnsureOnScreen(placeAtDefaultWhenUnset: true);
            ShowWidget();
        }

        SavePlacement();
    }

    public void ToggleVisibility()
    {
        if (isTaskbarMode)
        {
            ToggleAboveTaskbarWidget();
        }
        else if (IsVisible)
        {
            Hide();
        }
        else
        {
            ShowWidget();
        }
    }

    public void SetTopmost(bool shouldStayOnTop)
    {
        Topmost = shouldStayOnTop;
        SavePlacement();
    }

    public void SendPlayerCommand(string command) =>
        PostToPage(new { type = "command", command });

    public void ExitApplication()
    {
        SavePlacement();
        taskbarHost.Dispose();
        webView.Dispose();
        Application.Current.Shutdown();
    }

    /// <summary>Whether the full player is on screen (in taskbar mode it is parked off screen, never hidden).</summary>
    public bool IsPlayerShown => isTaskbarMode ? isPopupShown : IsVisible;

    /// <summary>
    /// Taskbar mode parks the player off screen instead of hiding it: a WebView2 page that has never been
    /// visible does not start media, so a hidden player would show "playing" while staying silent.
    /// </summary>
    private void ConcealPopup()
    {
        isPopupShown = false;
        if (!IsVisible)
        {
            Show();
        }

        isApplyingSize = true;
        MoveAndResize(OffScreen, OffScreen, Width, Height);
        isApplyingSize = false;
    }

    private void ToggleAboveTaskbarWidget()
    {
        if (isPopupShown)
        {
            ConcealPopup();
            return;
        }

        // A click on the mini player first deactivates (and hides) the popup; don't reopen it right away.
        if ((DateTime.UtcNow - lastAutoHideUtc).TotalMilliseconds < 350)
        {
            return;
        }

        NativeMethods.ScreenRect? miniPlayerBounds = taskbarHost.GetTileScreenBounds(radioTile);
        if (miniPlayerBounds is null)
        {
            ShowWidget();
            return;
        }

        // The player opens the way it was left: with the station list if the user had it open.
        // While the tile's dot announces new songs, it opens on the New tab instead, so the dot leads somewhere.
        bool opensOnNewReleases = radioTile.HasNewReleases;
        bool opensExpanded = isPanelPreferred || opensOnNewReleases;
        PostToPage(opensOnNewReleases
            ? new { type = "command", command = "expand", tab = (string?)"releases" }
            : new { type = "command", command = isPanelPreferred ? "expand" : "collapse", tab = (string?)null });
        lastShownAboveTaskbarUtc = DateTime.UtcNow;
        isPopupShown = true;
        if (!IsVisible)
        {
            Show();
        }

        // Work in physical pixels of the monitor the mini player is on: with several monitors at different scaling,
        // converting through this window's own (off-screen) DPI would put the popup in the wrong place or size.
        NativeMethods.ScreenRect anchorBounds = miniPlayerBounds.Value;
        System.Drawing.Rectangle workAreaPixels = System.Windows.Forms.Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(
            anchorBounds.Left, anchorBounds.Top, anchorBounds.Right, anchorBounds.Bottom)).WorkingArea;
        double targetScale = taskbarHost.GetDpiScale();
        int popupWidthPixels = (int)Math.Round(Width * targetScale);
        int popupHeightPixels = (int)Math.Round((opensExpanded ? expandedHeight : compactHeight) * targetScale);
        int edgePixels = (int)Math.Round(4 * targetScale);
        int popupLeftPixels = Math.Clamp(anchorBounds.Left, workAreaPixels.Left + edgePixels,
            Math.Max(workAreaPixels.Left + edgePixels, workAreaPixels.Right - popupWidthPixels - edgePixels));
        int popupTopPixels = workAreaPixels.Bottom - popupHeightPixels - (int)Math.Round(10 * targetScale);
        // Above the taskbar the list always grows up from the bar.
        isExpanded = opensExpanded;
        isGrowingUp = opensExpanded;
        PostToPage(new { type = "layout", growsUp = opensExpanded });
        isApplyingSize = true;
        // Twice: the first move may cross into a monitor with another DPI, and WPF then rescales the window.
        for (int placementPass = 0; placementPass < 2; placementPass++)
        {
            NativeMethods.MoveWindowAtomically(windowHandle, popupLeftPixels, popupTopPixels, popupWidthPixels, popupHeightPixels);
        }

        isApplyingSize = false;
        Activate();
        webView.Focus();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            // WPF may finish rescaling for the new monitor only now: put the popup back where it belongs.
            NativeMethods.GetWindowRect(windowHandle, out NativeMethods.ScreenRect settledBounds);
            if (isPopupShown && isExpanded == opensExpanded && (settledBounds.Left != popupLeftPixels || settledBounds.Bottom != popupTopPixels + popupHeightPixels))
            {
                isApplyingSize = true;
                NativeMethods.MoveWindowAtomically(windowHandle, popupLeftPixels, popupTopPixels, popupWidthPixels, popupHeightPixels);
                isApplyingSize = false;
            }

            Activate();
            webView.Focus();
        });
    }

    private void ShowWidget()
    {
        Show();
        EnsureOnScreen(placeAtDefaultWhenUnset: false);
        Activate();
    }

    private async Task InitializeWebViewAsync()
    {
        CoreWebView2Environment webViewEnvironment = await SharedWebViewEnvironment.GetAsync();

        webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x14, 0x14, 0x18);
        await webView.EnsureCoreWebView2Async(webViewEnvironment);

        CoreWebView2 browserCore = webView.CoreWebView2;
        SharedWebViewEnvironment.PrepareBrowser(browserCore);
        browserCore.Settings.IsNonClientRegionSupportEnabled = true;
        browserCore.WebMessageReceived += HandlePageMessage;
        // Links (a video's "Open on YouTube", the YouTube player's own logo) open in the default browser, never in a WebView popup.
        browserCore.NewWindowRequested += (_, newWindowEventArgs) =>
        {
            newWindowEventArgs.Handled = true;
            if (Uri.TryCreate(newWindowEventArgs.Uri, UriKind.Absolute, out Uri? requestedUri) && requestedUri.Scheme == Uri.UriSchemeHttps)
            {
                Process.Start(new ProcessStartInfo(requestedUri.AbsoluteUri) { UseShellExecute = true });
            }
        };
        browserCore.Navigate($"https://{VirtualHostName}/index.html");
    }

    private async void HandlePageMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs messageEventArgs)
    {
        using JsonDocument pageMessage = JsonDocument.Parse(messageEventArgs.WebMessageAsJson);
        JsonElement messageRoot = pageMessage.RootElement;
        string messageType = messageRoot.GetProperty("type").GetString() ?? string.Empty;

        switch (messageType)
        {
            case "drag":
                NativeMethods.ReleaseCapture();
                NativeMethods.SendMessage(windowHandle, NativeMethods.WmNcLeftButtonDown, NativeMethods.HtCaption, IntPtr.Zero);
                break;
            case "resize":
                double requestedHeight = messageRoot.GetProperty("height").GetDouble();
                bool shouldExpand = messageRoot.GetProperty("expanded").GetBoolean();
                if (shouldExpand)
                {
                    expandedHeight = requestedHeight;
                }

                ApplyRequestedSize(requestedHeight, shouldExpand);
                break;
            case "panelPreference":
                isPanelPreferred = messageRoot.GetProperty("isOpen").GetBoolean();
                if (!isTaskbarMode && isPanelPreferred)
                {
                    SendPlayerCommand("expand");
                }

                break;
            case "status":
                PlayerStatus playerStatus = ReadPlayerStatus(messageRoot);
                radioTile.UpdateStatus(playerStatus);
                NowPlayingChanged?.Invoke(string.IsNullOrEmpty(playerStatus.TrackLabel)
                    ? playerStatus.StationTitle
                    : $"{playerStatus.StationTitle} · {playerStatus.TrackLabel}");
                break;
            case "hide":
                if (isTaskbarMode)
                {
                    ConcealPopup();
                }
                else
                {
                    Hide();
                }

                break;
            case "fetch":
                await RelayFetchAsync(messageRoot);
                break;
        }
    }

    private static PlayerStatus ReadPlayerStatus(JsonElement messageRoot) => new(
        StationTitle: messageRoot.GetProperty("stationTitle").GetString() ?? string.Empty,
        TrackLabel: messageRoot.GetProperty("trackLabel").GetString() ?? string.Empty,
        Source: messageRoot.GetProperty("source").GetString() ?? string.Empty,
        IsPlaying: messageRoot.GetProperty("isPlaying").GetBoolean(),
        IsLoading: messageRoot.GetProperty("isLoading").GetBoolean(),
        VolumePercent: messageRoot.GetProperty("volumePercent").GetInt32(),
        IsMuted: messageRoot.GetProperty("isMuted").GetBoolean(),
        AccentHex: messageRoot.GetProperty("accentHex").GetString() ?? string.Empty,
        ArtworkUrl: messageRoot.GetProperty("artworkUrl").GetString() ?? string.Empty,
        ArtworkIsLogo: messageRoot.GetProperty("artworkIsLogo").GetBoolean(),
        NewReleaseCount: messageRoot.TryGetProperty("newReleaseCount", out JsonElement newReleaseCountElement) ? newReleaseCountElement.GetInt32() : 0,
        NewReleaseLabel: messageRoot.TryGetProperty("newReleaseLabel", out JsonElement newReleaseLabelElement) ? newReleaseLabelElement.GetString() ?? string.Empty : string.Empty);

    private async Task RelayFetchAsync(JsonElement messageRoot)
    {
        int requestId = messageRoot.GetProperty("requestId").GetInt32();
        string kind = messageRoot.GetProperty("kind").GetString() ?? string.Empty;
        string targetUrl = messageRoot.GetProperty("url").GetString() ?? string.Empty;
        try
        {
            string? fetchedText = kind switch
            {
                "icy" => await NetworkBridge.ReadStreamTitleAsync(targetUrl),
                "youtubeFeed" => await NetworkBridge.GetYoutubeFeedJsonAsync(targetUrl, ReleaseWindowDays),
                "youtubeChannel" => await NetworkBridge.ResolveYoutubeChannelJsonAsync(targetUrl),
                _ => await NetworkBridge.GetCatalogTextAsync(targetUrl),
            };
            PostToPage(new { type = "fetched", requestId, ok = true, text = fetchedText });
        }
        catch (Exception fetchException)
        {
            PostToPage(new { type = "fetched", requestId, ok = false, text = fetchException.Message });
        }
    }

    private void PostToPage(object pageMessage)
    {
        if (webView.CoreWebView2 is not null)
        {
            webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(pageMessage, CamelCaseJson));
        }
    }

    private void ApplyRequestedSize(double requestedHeight, bool shouldExpand)
    {
        if (windowHandle != IntPtr.Zero && IsVisible)
        {
            ApplyRequestedSizeInPixels(requestedHeight, shouldExpand);
            return;
        }

        isApplyingSize = true;
        try
        {
            Rect workArea = GetWorkArea();
            if (!shouldExpand)
            {
                compactHeight = requestedHeight;
            }

            double barTop = GetBarTop();
            if (shouldExpand && !isExpanded)
            {
                isGrowingUp = barTop + requestedHeight > workArea.Bottom - ScreenMargin;
            }

            isExpanded = shouldExpand;
            double newTop = isExpanded && isGrowingUp ? barTop + compactHeight - requestedHeight : barTop;
            if (IsVisible && (!isTaskbarMode || isPopupShown))
            {
                newTop = Math.Clamp(newTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - requestedHeight));
            }

            MoveAndResize(Left, newTop, Width, requestedHeight);
            PostToPage(new { type = "layout", growsUp = isExpanded && isGrowingUp });
        }
        finally
        {
            isApplyingSize = false;
        }
    }

    /// <summary>
    /// Grows or shrinks the player in physical pixels of the monitor it is on. WPF's Left/Top (DIPs) can still carry
    /// the previous monitor's scaling right after a move between monitors with different DPI, which shifted the popup.
    /// </summary>
    private void ApplyRequestedSizeInPixels(double requestedHeight, bool shouldExpand)
    {
        isApplyingSize = true;
        try
        {
            double monitorScale = Math.Max(1, NativeMethods.GetDpiForWindow(windowHandle)) / 96.0;
            NativeMethods.GetWindowRect(windowHandle, out NativeMethods.ScreenRect windowBounds);
            System.Drawing.Rectangle workAreaPixels = System.Windows.Forms.Screen.FromHandle(windowHandle).WorkingArea;
            if (!shouldExpand)
            {
                compactHeight = requestedHeight;
            }

            int requestedHeightPixels = (int)Math.Round(requestedHeight * monitorScale);
            int compactHeightPixels = (int)Math.Round(compactHeight * monitorScale);
            int marginPixels = (int)Math.Round(ScreenMargin * monitorScale);
            int barTopPixels = isExpanded && isGrowingUp ? windowBounds.Bottom - compactHeightPixels : windowBounds.Top;
            if (shouldExpand && !isExpanded)
            {
                isGrowingUp = barTopPixels + requestedHeightPixels > workAreaPixels.Bottom - marginPixels;
            }

            isExpanded = shouldExpand;
            int newTopPixels = isExpanded && isGrowingUp ? barTopPixels + compactHeightPixels - requestedHeightPixels : barTopPixels;
            bool isOnScreen = !isTaskbarMode || isPopupShown;
            if (isOnScreen)
            {
                newTopPixels = Math.Clamp(newTopPixels, workAreaPixels.Top, Math.Max(workAreaPixels.Top, workAreaPixels.Bottom - requestedHeightPixels));
            }

            NativeMethods.MoveWindowAtomically(windowHandle, windowBounds.Left, newTopPixels,
                (int)Math.Round(Width * monitorScale), requestedHeightPixels);
            PostToPage(new { type = "layout", growsUp = isExpanded && isGrowingUp });
        }
        finally
        {
            isApplyingSize = false;
        }
    }

    private void MoveAndResize(double left, double top, double width, double height)
    {
        if (windowHandle == IntPtr.Zero)
        {
            Left = left;
            Top = top;
            Height = height;
            return;
        }

        DpiScale dpiScale = VisualTreeHelper.GetDpi(this);
        NativeMethods.MoveWindowAtomically(
            windowHandle,
            (int)Math.Round(left * dpiScale.DpiScaleX),
            (int)Math.Round(top * dpiScale.DpiScaleY),
            (int)Math.Round(width * dpiScale.DpiScaleX),
            (int)Math.Round(height * dpiScale.DpiScaleY));
    }

    private double GetBarTop() => isExpanded && isGrowingUp ? Top + Height - compactHeight : Top;

    private Rect GetWorkArea()
    {
        System.Drawing.Rectangle workingAreaPixels = windowHandle == IntPtr.Zero
            ? System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea
            : System.Windows.Forms.Screen.FromHandle(windowHandle).WorkingArea;
        DpiScale dpiScale = VisualTreeHelper.GetDpi(this);
        return new Rect(
            workingAreaPixels.Left / dpiScale.DpiScaleX,
            workingAreaPixels.Top / dpiScale.DpiScaleY,
            workingAreaPixels.Width / dpiScale.DpiScaleX,
            workingAreaPixels.Height / dpiScale.DpiScaleY);
    }

    private void EnsureOnScreen(bool placeAtDefaultWhenUnset)
    {
        Rect workArea = GetWorkArea();
        if (placeAtDefaultWhenUnset && (double.IsNaN(Left) || double.IsNaN(Top)))
        {
            Left = workArea.Right - Width - ScreenMargin;
            Top = workArea.Bottom - compactHeight - ScreenMargin;
        }

        bool isVisibleOnAnyScreen = false;
        DpiScale dpiScale = VisualTreeHelper.GetDpi(this);
        foreach (System.Windows.Forms.Screen connectedScreen in System.Windows.Forms.Screen.AllScreens)
        {
            var screenBounds = new Rect(
                connectedScreen.WorkingArea.Left / dpiScale.DpiScaleX,
                connectedScreen.WorkingArea.Top / dpiScale.DpiScaleY,
                connectedScreen.WorkingArea.Width / dpiScale.DpiScaleX,
                connectedScreen.WorkingArea.Height / dpiScale.DpiScaleY);
            if (screenBounds.IntersectsWith(new Rect(Left + 40, Top + 10, Width - 80, 20)))
            {
                isVisibleOnAnyScreen = true;
            }
        }

        if (!isVisibleOnAnyScreen)
        {
            Left = workArea.Right - Width - ScreenMargin;
            Top = workArea.Bottom - Height - ScreenMargin;
        }
    }

    private IntPtr HandleWindowMessage(IntPtr hwnd, int message, IntPtr wordParameter, IntPtr longParameter, ref bool handled)
    {
        if (message == NativeMethods.ShowWidgetMessage)
        {
            ToggleVisibilityFromSecondLaunch();
            handled = true;
        }
        else if (message == NativeMethods.TaskbarCreatedMessage && isTaskbarMode)
        {
            // Explorer restarted: the old taskbar, and our child window in it, are gone.
            taskbarHost.Stop();
            taskbarHost.Start();
        }

        return IntPtr.Zero;
    }

    private void ToggleVisibilityFromSecondLaunch()
    {
        if (isTaskbarMode)
        {
            ToggleAboveTaskbarWidget();
        }
        else
        {
            ShowWidget();
        }
    }

    private static WidgetPlacement LoadPlacement()
    {
        try
        {
            return File.Exists(PlacementFilePath)
                ? JsonSerializer.Deserialize<WidgetPlacement>(File.ReadAllText(PlacementFilePath)) ?? new WidgetPlacement()
                : new WidgetPlacement();
        }
        catch (Exception)
        {
            return new WidgetPlacement();
        }
    }

    private void SavePlacement()
    {
        if (!isTaskbarMode && !double.IsNaN(Left) && !double.IsNaN(Top) && Left > OffScreen / 2)
        {
            savedPlacement.Left = Left;
            savedPlacement.BarTop = GetBarTop();
            savedPlacement.IsTopmost = Topmost;
        }

        savedPlacement.IsTaskbarMode = isTaskbarMode;
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(PlacementFilePath, JsonSerializer.Serialize(savedPlacement));
        }
        catch (IOException)
        {
            // Placement is a convenience; a locked file must not crash the widget.
        }
    }

    private sealed class WidgetPlacement
    {
        public double? Left { get; set; }
        public double? BarTop { get; set; }
        public bool IsTopmost { get; set; } = true;
        public bool IsTaskbarMode { get; set; } = true;
    }
}
