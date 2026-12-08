using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AirBar;

/// <summary>
/// AirBar's strip inside the Windows taskbar: one child window of the taskbar (Shell_TrayWnd, or the secondary
/// taskbar that hosts other widgets) holding the tiles side by side. It finds the free slot between other embedded
/// widgets and the Start button, re-measures it every two seconds as the centred task list grows and shrinks,
/// follows the light or dark taskbar theme, and re-attaches itself if Explorer restarts.
/// </summary>
internal sealed class TaskbarHost : IDisposable
{
    private const double SlotGapDips = 6;
    private const double StartSideGapDips = 2;
    private const double TileGapDips = 6;
    private const double CardCornerRadiusDips = 8;
    private const double CardInsetDips = 4;
    private const double TrayFallbackOffsetDips = 320;

    private readonly IReadOnlyList<ITaskbarTile> tiles;
    private readonly Border[] tileSlots;
    private readonly Border[] gapSlots;
    private readonly Border[] tileCards;
    private readonly bool[] tileShownFlags;
    private readonly StackPanel tileRow;
    private readonly DispatcherTimer placementTimer;

    private static readonly string StripSettingsPath = Path.Combine(SharedWebViewEnvironment.AppDataFolder, "strip.json");

    private HwndSource? childSource;
    private string? preferredDisplayName;
    private IntPtr attachedTaskbarHandle;
    private NativeMethods.ScreenRect lastPlacement;
    private TaskbarPalette? currentPalette;

    public TaskbarHost(IReadOnlyList<ITaskbarTile> tiles)
    {
        this.tiles = tiles;
        // Each tile sits on its own card lit from the top in the tile's colour, fading to neutral by mid-height,
        // so the strip reads as separate widgets at a glance and the numbers stay on the calm lower half.
        tileCards = tiles.Select(_ => new Border
        {
            Margin = new Thickness(0, CardInsetDips, 0, CardInsetDips),
            CornerRadius = new CornerRadius(CardCornerRadiusDips),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        }).ToArray();
        tileSlots = tiles.Select((tile, tileIndex) => new Border
        {
            Child = new Grid { Children = { tileCards[tileIndex], tile.View } },
        }).ToArray();
        gapSlots = tiles.Select(_ => new Border { Width = TileGapDips, Visibility = Visibility.Collapsed }).ToArray();
        tileShownFlags = tiles.Select(_ => true).ToArray();
        tileRow = new StackPanel { Orientation = Orientation.Horizontal, UseLayoutRounding = true, SnapsToDevicePixels = true };
        for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
        {
            tileRow.Children.Add(gapSlots[tileIndex]);
            tileRow.Children.Add(tileSlots[tileIndex]);
            int accentTileIndex = tileIndex;
            tiles[tileIndex].AccentChanged += () => PaintTileCard(accentTileIndex);
        }

        placementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        placementTimer.Tick += (_, _) => Attach();
        preferredDisplayName = ReadPreferredDisplayName();
        ApplyTheme();
    }

    /// <summary>
    /// The monitor the user chose for the strip (a display's device name), or null for automatic:
    /// next to other taskbar widgets, else the main display. A chosen monitor that is unplugged falls back to automatic.
    /// </summary>
    public string? PreferredDisplayName
    {
        get => preferredDisplayName;
        set
        {
            preferredDisplayName = value;
            SavePreferredDisplayName(value);
            if (IsAttached)
            {
                Attach();
            }
        }
    }

    public bool IsAttached => childSource is not null && !childSource.IsDisposed;

    public void Start()
    {
        Attach();
        placementTimer.Start();
    }

    public void Stop()
    {
        placementTimer.Stop();
        foreach (ITaskbarTile tile in tiles)
        {
            tile.HandleHostStopped();
        }

        DestroyChild();
    }

    /// <summary>Shows or hides one tile; the others close up and the strip is re-measured at once.</summary>
    public void SetTileShown(ITaskbarTile tile, bool isShown)
    {
        int tileIndex = IndexOf(tile);
        if (tileIndex < 0 || tileShownFlags[tileIndex] == isShown)
        {
            return;
        }

        tileShownFlags[tileIndex] = isShown;
        if (IsAttached)
        {
            Attach();
        }
    }

    /// <summary>Screen rectangle of one tile in physical pixels, used to anchor that tile's popup above it.</summary>
    public NativeMethods.ScreenRect? GetTileScreenBounds(ITaskbarTile tile)
    {
        int tileIndex = IndexOf(tile);
        if (!IsAttached || tileIndex < 0 || !tileShownFlags[tileIndex])
        {
            return null;
        }

        NativeMethods.GetWindowRect(childSource!.Handle, out NativeMethods.ScreenRect stripBounds);
        Border tileSlot = tileSlots[tileIndex];
        double dpiScale = GetDpiScale();
        double tileLeftDips = tileSlot.TranslatePoint(new Point(0, 0), tileRow).X;
        double tileWidthDips = double.IsNaN(tileSlot.Width) ? tileSlot.ActualWidth : tileSlot.Width;
        int tileLeftPixels = stripBounds.Left + (int)Math.Round(tileLeftDips * dpiScale);
        return new NativeMethods.ScreenRect
        {
            Left = tileLeftPixels,
            Top = stripBounds.Top,
            Right = tileLeftPixels + (int)Math.Round(tileWidthDips * dpiScale),
            Bottom = stripBounds.Bottom,
        };
    }

    /// <summary>Scale factor (DPI / 96) of the monitor whose taskbar hosts the strip.</summary>
    public double GetDpiScale()
    {
        IntPtr scaleSourceHandle = IsAttached ? childSource!.Handle : attachedTaskbarHandle;
        uint monitorDpi = scaleSourceHandle != IntPtr.Zero ? NativeMethods.GetDpiForWindow(scaleSourceHandle) : 0;
        return monitorDpi > 0 ? monitorDpi / 96.0 : 1.0;
    }

    private int IndexOf(ITaskbarTile tile)
    {
        for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
        {
            if (ReferenceEquals(tiles[tileIndex], tile))
            {
                return tileIndex;
            }
        }

        return -1;
    }

    /// <summary>
    /// Runs every 2 seconds, so a failure here must never end the app: when a monitor is unplugged its taskbar
    /// takes the strip down with it, and while Explorer is still starting Windows may refuse the strip ("access denied").
    /// Either way the strip is dropped and the next tick attaches it again, to whichever taskbar is there.
    /// </summary>
    private void Attach()
    {
        try
        {
            AttachToTaskbar();
        }
        catch (Exception attachException) when (attachException is Win32Exception or ObjectDisposedException or InvalidOperationException)
        {
            DestroyChild();
        }
    }

    private void AttachToTaskbar()
    {
        IntPtr taskbarHandle = NativeMethods.FindTaskbar(IsAttached ? childSource!.Handle : IntPtr.Zero, attachedTaskbarHandle, preferredDisplayName);
        if (taskbarHandle == IntPtr.Zero)
        {
            DestroyChild();
            return;
        }

        if (attachedTaskbarHandle != taskbarHandle || !IsAttached)
        {
            DestroyChild();
        }

        NativeMethods.GetWindowRect(taskbarHandle, out NativeMethods.ScreenRect taskbarBounds);
        if (taskbarBounds.Width <= taskbarBounds.Height)
        {
            DestroyChild();
            return;
        }

        double dpiScale = NativeMethods.GetDpiForWindow(taskbarHandle) / 96.0;
        int gapPixels = (int)Math.Round(SlotGapDips * dpiScale);
        int heightPixels = taskbarBounds.Height;

        // Preferred spot: the free slot on the left, right after other embedded widgets (e.g. the usage monitor).
        (int slotLeft, int slotRight) = NativeMethods.FindLeftSlot(taskbarHandle, IsAttached ? childSource!.Handle : IntPtr.Zero);
        // The Start button has its own inner padding, so the gap on that side can be small.
        int startSideGapPixels = (int)Math.Round(StartSideGapDips * dpiScale);
        double slotWidthDips = (slotRight - slotLeft - gapPixels - startSideGapPixels) / dpiScale;

        // The centred task list grows towards the left as apps open, so the slot changes all the time:
        // full layouts when they fit, compact ones when it is tight, the tray side only as a last resort.
        TileLayout? leftSlotLayout = PlanTileLayout(slotWidthDips);
        TileLayout tileLayout = leftSlotLayout ?? FullTileLayout();
        int stripWidthPixels = (int)Math.Round(tileLayout.TotalWidthDips * dpiScale);
        int leftInTaskbar;
        if (leftSlotLayout is not null)
        {
            leftInTaskbar = slotLeft + gapPixels - taskbarBounds.Left;
        }
        else
        {
            // No room on the left: fall back to just left of the notification area.
            int trayLeft = NativeMethods.FindTrayLeft(taskbarHandle) ?? taskbarBounds.Right - (int)Math.Round(TrayFallbackOffsetDips * dpiScale);
            leftInTaskbar = trayLeft - taskbarBounds.Left - stripWidthPixels - gapPixels;
        }

        var desiredPlacement = new NativeMethods.ScreenRect
        {
            Left = leftInTaskbar,
            Top = 0,
            Right = leftInTaskbar + stripWidthPixels,
            Bottom = heightPixels,
        };

        if (!IsAttached)
        {
            var childParameters = new HwndSourceParameters("AirBarTaskbar", stripWidthPixels, heightPixels)
            {
                ParentWindow = taskbarHandle,
                WindowStyle = NativeMethods.WsChild | NativeMethods.WsVisible | NativeMethods.WsClipSiblings,
                PositionX = desiredPlacement.Left,
                PositionY = 0,
                UsesPerPixelTransparency = true,
            };
            childSource = new HwndSource(childParameters) { RootVisual = tileRow };
            attachedTaskbarHandle = taskbarHandle;
            lastPlacement = default;
        }

        int[] shownTileIndexes = ShownTileIndexes();
        for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
        {
            int shownPosition = Array.IndexOf(shownTileIndexes, tileIndex);
            Border tileSlot = tileSlots[tileIndex];
            tileSlot.Visibility = shownPosition >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (shownPosition < 0)
            {
                gapSlots[tileIndex].Visibility = Visibility.Collapsed;
                continue;
            }

            tiles[tileIndex].SetCompact(tileLayout.CompactFlags[shownPosition]);
            tileSlot.Width = tileLayout.WidthsDips[shownPosition];
            gapSlots[tileIndex].Visibility = shownPosition > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        tileRow.Height = heightPixels / dpiScale;
        bool hasThemeChanged = ApplyTheme();
        if (!desiredPlacement.Equals(lastPlacement) || hasThemeChanged)
        {
            NativeMethods.PlaceChildOnTop(childSource!.Handle, desiredPlacement);
            lastPlacement = desiredPlacement;
        }
    }

    /// <summary>
    /// Widths, one per shown tile, for the given room: every tile full if they fit (shrinking towards their minimum first),
    /// otherwise the rightmost tiles go compact one by one; null when even all-compact does not fit.
    /// </summary>
    private TileLayout? PlanTileLayout(double availableWidthDips)
    {
        ITaskbarTile[] shownTiles = ShownTileIndexes().Select(tileIndex => tiles[tileIndex]).ToArray();
        double gapsWidthDips = TileGapDips * Math.Max(0, shownTiles.Length - 1);
        for (int compactTileCount = 0; compactTileCount <= shownTiles.Length; compactTileCount++)
        {
            bool[] compactFlags = shownTiles.Select((_, shownPosition) => shownPosition >= shownTiles.Length - compactTileCount).ToArray();
            double minimumTotalDips = gapsWidthDips + shownTiles
                .Select((tile, shownPosition) => compactFlags[shownPosition] ? tile.CompactWidthDips : tile.MinimumWidthDips)
                .Sum();
            if (availableWidthDips < minimumTotalDips)
            {
                continue;
            }

            // Hand the spare room back to full tiles, left to right, up to their full width.
            double spareWidthDips = availableWidthDips - minimumTotalDips;
            double[] widthsDips = new double[shownTiles.Length];
            for (int shownPosition = 0; shownPosition < shownTiles.Length; shownPosition++)
            {
                ITaskbarTile tile = shownTiles[shownPosition];
                if (compactFlags[shownPosition])
                {
                    widthsDips[shownPosition] = tile.CompactWidthDips;
                    continue;
                }

                double grownWidthDips = Math.Min(tile.FullWidthDips - tile.MinimumWidthDips, spareWidthDips);
                spareWidthDips -= grownWidthDips;
                widthsDips[shownPosition] = Math.Floor(tile.MinimumWidthDips + grownWidthDips);
            }

            return new TileLayout(widthsDips, compactFlags, widthsDips.Sum() + gapsWidthDips);
        }

        return null;
    }

    private TileLayout FullTileLayout()
    {
        double[] widthsDips = ShownTileIndexes().Select(tileIndex => tiles[tileIndex].FullWidthDips).ToArray();
        double gapsWidthDips = TileGapDips * Math.Max(0, widthsDips.Length - 1);
        return new TileLayout(widthsDips, new bool[widthsDips.Length], widthsDips.Sum() + gapsWidthDips);
    }

    private int[] ShownTileIndexes() =>
        Enumerable.Range(0, tiles.Count).Where(tileIndex => tileShownFlags[tileIndex]).ToArray();

    private void DestroyChild()
    {
        // When its taskbar went away (a monitor unplugged, Explorer restarted), Windows has already destroyed the strip.
        if (childSource is not null && !childSource.IsDisposed)
        {
            childSource.RootVisual = null;
            childSource.Dispose();
        }

        childSource = null;

        attachedTaskbarHandle = IntPtr.Zero;
    }

    private bool ApplyTheme()
    {
        var taskbarPalette = new TaskbarPalette(ReadTaskbarUsesLightTheme());
        if (taskbarPalette == currentPalette)
        {
            return false;
        }

        currentPalette = taskbarPalette;
        foreach (ITaskbarTile tile in tiles)
        {
            tile.ApplyPalette(taskbarPalette);
        }

        for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
        {
            PaintTileCard(tileIndex);
        }

        return true;
    }

    /// <summary>The card's glow: the tile's colour at the top edge, fading into the neutral card by mid-height.</summary>
    private void PaintTileCard(int tileIndex)
    {
        bool isLight = currentPalette?.IsLight ?? false;
        Color accentColor = tiles[tileIndex].AccentColor;
        Color neutralColor = isLight ? Color.FromArgb(0x0A, 0, 0, 0) : Color.FromArgb(0x09, 255, 255, 255);
        var glowBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(isLight ? (byte)0x3A : (byte)0x4D, accentColor.R, accentColor.G, accentColor.B), 0));
        glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x14, accentColor.R, accentColor.G, accentColor.B), 0.48));
        glowBrush.GradientStops.Add(new GradientStop(neutralColor, 1));
        glowBrush.Freeze();
        tileCards[tileIndex].Background = glowBrush;
        tileCards[tileIndex].BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, accentColor.R, accentColor.G, accentColor.B));
    }

    private static string? ReadPreferredDisplayName()
    {
        try
        {
            if (!File.Exists(StripSettingsPath))
            {
                return null;
            }

            using JsonDocument stripSettings = JsonDocument.Parse(File.ReadAllText(StripSettingsPath));
            return stripSettings.RootElement.TryGetProperty("preferredDisplayName", out JsonElement displayNameElement)
                && displayNameElement.ValueKind == JsonValueKind.String
                ? displayNameElement.GetString()
                : null;
        }
        catch (Exception readException) when (readException is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SavePreferredDisplayName(string? displayName)
    {
        try
        {
            Directory.CreateDirectory(SharedWebViewEnvironment.AppDataFolder);
            File.WriteAllText(StripSettingsPath, JsonSerializer.Serialize(new { preferredDisplayName = displayName }));
        }
        catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
        {
            // The choice holds for this run.
        }
    }

    private static bool ReadTaskbarUsesLightTheme()
    {
        using RegistryKey? personalizeKey = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return personalizeKey?.GetValue("SystemUsesLightTheme") is int usesLightTheme && usesLightTheme == 1;
    }

    public void Dispose()
    {
        Stop();
    }

    private sealed record TileLayout(double[] WidthsDips, bool[] CompactFlags, double TotalWidthDips);
}
