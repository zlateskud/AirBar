using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AirBar;

internal sealed record PlayerStatus(
    string StationTitle,
    string TrackLabel,
    bool IsPlaying,
    bool IsLoading,
    int VolumePercent,
    bool IsMuted,
    string AccentHex,
    string ArtworkUrl,
    bool ArtworkIsLogo);

/// <summary>
/// AirBar's mini player, embedded in the Windows taskbar (a child window of Shell_TrayWnd).
/// Row 1: live equalizer + station (scrolls on hover when too long).
/// Row 2: previous / play-pause / next, play-pause emphasised in the station's colour.
/// The bottom edge of the frame is the volume level.
/// </summary>
internal sealed class TaskbarWidget : IDisposable
{
    private const double WidgetWidthDips = 116;
    private const double SlotGapDips = 6;
    private const double StationRowHeight = 14;
    private const double ButtonRowHeight = 18;
    private const double FrameCornerRadius = 8;
    private const double VolumeLineThickness = 2;
    private const double VolumeRailInset = 9;
    private const double MarqueeSpeedDipsPerSecond = 28;

    private static readonly Geometry PlayGeometry = Geometry.Parse("M1.5,0 L9.5,5 L1.5,10 Z");
    private static readonly Geometry PauseGeometry = Geometry.Parse("M1,0 H3.8 V10 H1 Z M6.2,0 H9 V10 H6.2 Z");
    private static readonly Geometry PreviousGeometry = Geometry.Parse("M0,0 H1.8 V10 H0 Z M10,0 L2.8,5 L10,10 Z");
    private static readonly Geometry NextGeometry = Geometry.Parse("M8.2,0 H10 V10 H8.2 Z M0,0 L7.2,5 L0,10 Z");
    private static readonly double[] EqualizerRestHeights = [3, 5, 4];

    private readonly Grid rootGrid;
    private readonly Border frame;
    private readonly Rectangle[] equalizerBars;
    private readonly Canvas stationViewport;
    private readonly TextBlock stationText;
    private readonly Path previousGlyph;
    private readonly Path playGlyph;
    private readonly Path nextGlyph;
    private readonly Border playButton;
    private readonly Border volumeLine;
    private readonly Border volumeRail;
    private readonly DispatcherTimer placementTimer;
    private readonly DispatcherTimer equalizerTimer;
    private readonly DispatcherTimer volumeFlashTimer;
    private readonly Random equalizerRandom = new();

    private HwndSource? childSource;
    private IntPtr attachedTaskbarHandle;
    private NativeMethods.ScreenRect lastPlacement;
    private PlayerStatus? lastStatus;
    private Color accentColor = Color.FromRgb(0xE6, 0xE6, 0xE6);
    private bool isLightTheme;
    private bool isThemeApplied;

    public event Action? ToggleRequested;
    public event Action<string>? CommandRequested;
    public event Action<int>? VolumeStepRequested;
    public event Action? MenuRequested;

    public TaskbarWidget()
    {
        // Row 1 — equalizer + station name
        equalizerBars = new Rectangle[3];
        var equalizerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = 8,
            Width = 10,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (int barIndex = 0; barIndex < equalizerBars.Length; barIndex++)
        {
            equalizerBars[barIndex] = new Rectangle
            {
                Width = 2,
                Height = EqualizerRestHeights[barIndex],
                RadiusX = 1,
                RadiusY = 1,
                Margin = new Thickness(0, 0, barIndex < equalizerBars.Length - 1 ? 1.5 : 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            equalizerPanel.Children.Add(equalizerBars[barIndex]);
        }

        stationText = new TextBlock
        {
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        stationViewport = new Canvas { ClipToBounds = true, Height = StationRowHeight, Children = { stationText } };
        stationViewport.SizeChanged += (_, _) => ResetMarquee();
        var stationRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(equalizerPanel, Dock.Left);
        stationRow.Children.Add(equalizerPanel);
        stationRow.Children.Add(stationViewport);

        // Row 2 — transport: small muted skip buttons around an emphasised play/pause
        previousGlyph = CreateGlyph(PreviousGeometry, 8);
        nextGlyph = CreateGlyph(NextGeometry, 8);
        playGlyph = CreateGlyph(PlayGeometry, 8);
        Border previousButton = CreateTransportButton(previousGlyph, "previous", "Previous station", isPrimary: false);
        playButton = CreateTransportButton(playGlyph, "toggle", "Play / Pause", isPrimary: true);
        Border nextButton = CreateTransportButton(nextGlyph, "next", "Next station", isPrimary: false);
        // A tight, centred group: the buttons never drift apart, whatever the widget width.
        var transportGrid = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { previousButton, playButton, nextButton },
        };

        var rowsGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        rowsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(StationRowHeight) });
        rowsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ButtonRowHeight) });
        rowsGrid.Children.Add(stationRow);
        rowsGrid.Children.Add(transportGrid);
        Grid.SetRow(transportGrid, 1);

        // A Windows 11-style card: a soft fill and a hairline stroke instead of a hard outline.
        rowsGrid.VerticalAlignment = VerticalAlignment.Top;
        frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(FrameCornerRadius),
            Padding = new Thickness(8, 2, 8, 0),
            Child = rowsGrid,
        };

        // Volume: a faint rail inside the bottom edge of the card, filled in the station colour.
        volumeLine = new Border
        {
            Height = VolumeLineThickness,
            CornerRadius = new CornerRadius(VolumeLineThickness / 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        volumeRail = new Border
        {
            Height = VolumeLineThickness,
            CornerRadius = new CornerRadius(VolumeLineThickness / 2),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(VolumeRailInset, 0, VolumeRailInset, 4),
            IsHitTestVisible = false,
            Child = volumeLine,
        };
        volumeRail.SizeChanged += (_, _) => RenderVolume();
        rootGrid = new Grid { Margin = new Thickness(0, 4, 0, 4), Children = { frame, volumeRail } };

        rootGrid.MouseEnter += (_, _) =>
        {
            ApplyCardBrushes(isHovered: true);
            StartMarquee();
        };
        rootGrid.MouseLeave += (_, _) =>
        {
            ApplyCardBrushes(isHovered: false);
            ResetMarquee();
        };
        rootGrid.MouseLeftButtonUp += (_, _) => ToggleRequested?.Invoke();
        rootGrid.MouseWheel += (_, wheelEventArgs) =>
        {
            wheelEventArgs.Handled = true;
            VolumeStepRequested?.Invoke(wheelEventArgs.Delta > 0 ? 1 : -1);
        };
        rootGrid.MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        rootGrid.MouseDown += (_, mouseEventArgs) =>
        {
            if (mouseEventArgs.ChangedButton == MouseButton.Middle)
            {
                CommandRequested?.Invoke("mute");
            }
        };

        placementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        placementTimer.Tick += (_, _) => Attach();
        equalizerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        equalizerTimer.Tick += (_, _) => AnimateEqualizer();
        volumeFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        volumeFlashTimer.Tick += (_, _) =>
        {
            volumeFlashTimer.Stop();
            RenderStatus();
        };

        ApplyTheme();
        RenderStatus();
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
        equalizerTimer.Stop();
        DestroyChild();
    }

    /// <summary>Screen rectangle of the mini player in physical pixels, used to anchor the full player above it.</summary>
    public NativeMethods.ScreenRect? GetScreenBounds()
    {
        if (!IsAttached)
        {
            return null;
        }

        NativeMethods.GetWindowRect(childSource!.Handle, out NativeMethods.ScreenRect childBounds);
        return childBounds;
    }

    public void UpdateStatus(PlayerStatus playerStatus)
    {
        bool hasVolumeChanged = lastStatus is not null
            && lastStatus.StationTitle == playerStatus.StationTitle
            && (lastStatus.VolumePercent != playerStatus.VolumePercent || lastStatus.IsMuted != playerStatus.IsMuted);
        bool hasStationChanged = lastStatus?.StationTitle != playerStatus.StationTitle;
        lastStatus = playerStatus;
        if (hasVolumeChanged)
        {
            volumeFlashTimer.Stop();
            volumeFlashTimer.Start();
        }

        RenderStatus();
        if (hasStationChanged)
        {
            ResetMarquee();
            if (rootGrid.IsMouseOver)
            {
                StartMarquee();
            }
        }
    }

    private void RenderStatus()
    {
        PlayerStatus? playerStatus = lastStatus;
        accentColor = ReadableAccent(playerStatus?.AccentHex);
        var accentBrush = new SolidColorBrush(accentColor);
        foreach (Rectangle equalizerBar in equalizerBars)
        {
            equalizerBar.Fill = accentBrush;
        }

        volumeLine.Background = accentBrush;
        playButton.Background = new SolidColorBrush(Color.FromArgb(isLightTheme ? (byte)0x38 : (byte)0x4A, accentColor.R, accentColor.G, accentColor.B));

        bool isVolumeFlashing = playerStatus is not null && volumeFlashTimer.IsEnabled;
        string stationLabel = playerStatus is null
            ? "AirBar"
            : isVolumeFlashing
                ? (playerStatus.IsMuted ? "Volume · muted" : $"Volume · {playerStatus.VolumePercent}%")
                : playerStatus.StationTitle;
        if (stationText.Text != stationLabel)
        {
            stationText.Text = stationLabel;
            if (isVolumeFlashing)
            {
                ResetMarquee();
            }
        }

        stationText.Foreground = new SolidColorBrush(isVolumeFlashing ? accentColor : PrimaryColor());

        string trackLabel = playerStatus is null || string.IsNullOrEmpty(playerStatus.TrackLabel) ? "Live" : playerStatus.TrackLabel;
        rootGrid.ToolTip = playerStatus is null
            ? "AirBar"
            : $"{playerStatus.StationTitle}\n{trackLabel}\nVolume {(playerStatus.IsMuted ? "muted" : playerStatus.VolumePercent + "%")}\n\n"
              + "Scroll: volume · Click: stations · Right-click: menu";

        bool isActive = playerStatus is not null && (playerStatus.IsPlaying || playerStatus.IsLoading);
        playGlyph.Data = isActive ? PauseGeometry : PlayGeometry;
        if (playerStatus is not null && playerStatus.IsPlaying)
        {
            equalizerTimer.Start();
        }
        else
        {
            equalizerTimer.Stop();
            for (int barIndex = 0; barIndex < equalizerBars.Length; barIndex++)
            {
                equalizerBars[barIndex].Height = isActive ? EqualizerRestHeights[barIndex] : 2;
                equalizerBars[barIndex].Opacity = isActive ? 0.6 : 0.45;
            }
        }

        RenderVolume();
    }

    private void AnimateEqualizer()
    {
        foreach (Rectangle equalizerBar in equalizerBars)
        {
            equalizerBar.Opacity = 1;
            equalizerBar.Height = 2 + equalizerRandom.NextDouble() * 6;
        }
    }

    private void RenderVolume()
    {
        PlayerStatus? playerStatus = lastStatus;
        bool isMuted = playerStatus?.IsMuted ?? false;
        int volumePercent = isMuted ? 0 : playerStatus?.VolumePercent ?? 0;
        volumeLine.Width = Math.Max(0, volumeRail.ActualWidth * volumePercent / 100.0);
        volumeLine.Visibility = volumePercent > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Idle: the name sits still and ends in "…" when it does not fit.</summary>
    private void ResetMarquee()
    {
        stationText.BeginAnimation(Canvas.LeftProperty, null);
        Canvas.SetLeft(stationText, 0);
        Canvas.SetTop(stationText, (StationRowHeight - stationText.FontSize * 1.33) / 2);
        stationText.Width = Math.Max(0, stationViewport.ActualWidth);
    }

    /// <summary>Hover: a name that does not fit glides left to its end, pauses, and glides back.</summary>
    private void StartMarquee()
    {
        stationText.Width = double.NaN;
        stationText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double overflowWidth = stationText.DesiredSize.Width - stationViewport.ActualWidth;
        if (overflowWidth <= 1)
        {
            ResetMarquee();
            return;
        }

        TimeSpan glideDuration = TimeSpan.FromSeconds(overflowWidth / MarqueeSpeedDipsPerSecond);
        TimeSpan pauseDuration = TimeSpan.FromMilliseconds(900);
        var marqueeAnimation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        marqueeAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(pauseDuration)));
        marqueeAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflowWidth, KeyTime.FromTimeSpan(pauseDuration + glideDuration)));
        marqueeAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflowWidth, KeyTime.FromTimeSpan(pauseDuration + glideDuration + pauseDuration)));
        marqueeAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(pauseDuration + glideDuration + pauseDuration + glideDuration)));
        stationText.BeginAnimation(Canvas.LeftProperty, marqueeAnimation);
    }

    private void Attach()
    {
        IntPtr taskbarHandle = NativeMethods.FindTaskbar();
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
        double slotWidthDips = (slotRight - slotLeft - 2 * gapPixels) / dpiScale;
        const double widthDips = WidgetWidthDips;
        int leftInTaskbar;
        if (slotWidthDips >= widthDips)
        {
            leftInTaskbar = slotLeft + gapPixels - taskbarBounds.Left;
        }
        else
        {
            // No room on the left: fall back to just left of the notification area.
            int trayLeft = NativeMethods.FindTrayLeft(taskbarHandle) ?? taskbarBounds.Right - (int)Math.Round(320 * dpiScale);
            leftInTaskbar = trayLeft - taskbarBounds.Left - (int)Math.Round(widthDips * dpiScale) - gapPixels;
        }

        int widthPixels = (int)Math.Round(widthDips * dpiScale);
        var desiredPlacement = new NativeMethods.ScreenRect
        {
            Left = leftInTaskbar,
            Top = 0,
            Right = leftInTaskbar + widthPixels,
            Bottom = heightPixels,
        };

        if (!IsAttached)
        {
            var childParameters = new HwndSourceParameters("AirBarTaskbar", widthPixels, heightPixels)
            {
                ParentWindow = taskbarHandle,
                WindowStyle = NativeMethods.WsChild | NativeMethods.WsVisible | NativeMethods.WsClipSiblings,
                PositionX = desiredPlacement.Left,
                PositionY = 0,
                UsesPerPixelTransparency = true,
            };
            childSource = new HwndSource(childParameters) { RootVisual = rootGrid };
            attachedTaskbarHandle = taskbarHandle;
            lastPlacement = default;
        }

        rootGrid.Width = widthDips;
        rootGrid.Height = heightPixels / dpiScale - rootGrid.Margin.Top - rootGrid.Margin.Bottom;
        bool hasThemeChanged = ApplyTheme();
        if (!desiredPlacement.Equals(lastPlacement) || hasThemeChanged)
        {
            NativeMethods.PlaceChildOnTop(childSource!.Handle, desiredPlacement);
            lastPlacement = desiredPlacement;
        }
    }

    private void DestroyChild()
    {
        if (childSource is not null)
        {
            childSource.RootVisual = null;
            childSource.Dispose();
            childSource = null;
        }

        attachedTaskbarHandle = IntPtr.Zero;
    }

    private bool ApplyTheme()
    {
        bool shouldUseLightTheme = ReadTaskbarUsesLightTheme();
        bool hasChanged = shouldUseLightTheme != isLightTheme || !isThemeApplied;
        isLightTheme = shouldUseLightTheme;
        isThemeApplied = true;
        if (!hasChanged)
        {
            return false;
        }

        playGlyph.Fill = new SolidColorBrush(PrimaryColor());
        var secondaryBrush = new SolidColorBrush(SecondaryColor());
        previousGlyph.Fill = secondaryBrush;
        nextGlyph.Fill = secondaryBrush;
        volumeRail.Background = HoverBrush(isLightTheme ? (byte)0x1A : (byte)0x1E);
        ApplyCardBrushes(rootGrid.IsMouseOver);
        RenderStatus();
        return true;
    }

    private Color PrimaryColor() => isLightTheme ? Color.FromRgb(0x1F, 0x1F, 0x1F) : Color.FromRgb(0xEC, 0xEC, 0xEC);

    private Color SecondaryColor() => isLightTheme ? Color.FromRgb(0x5E, 0x5E, 0x5E) : Color.FromRgb(0xA4, 0xA4, 0xA8);

    /// <summary>The station colour, nudged so it stays legible against the taskbar.</summary>
    private Color ReadableAccent(string? accentHex)
    {
        Color stationColor;
        try
        {
            stationColor = string.IsNullOrEmpty(accentHex) ? PrimaryColor() : (Color)ColorConverter.ConvertFromString(accentHex);
        }
        catch (Exception colorException) when (colorException is FormatException or NotSupportedException)
        {
            return PrimaryColor();
        }

        double luminance = (0.2126 * stationColor.R + 0.7152 * stationColor.G + 0.0722 * stationColor.B) / 255;
        if (!isLightTheme && luminance < 0.55)
        {
            return Blend(stationColor, Colors.White, Math.Min(0.6, 0.55 - luminance + 0.25));
        }

        if (isLightTheme && luminance > 0.5)
        {
            return Blend(stationColor, Colors.Black, Math.Min(0.5, luminance - 0.5 + 0.15));
        }

        return stationColor;
    }

    private static Color Blend(Color baseColor, Color mixColor, double mixAmount) => Color.FromRgb(
        (byte)(baseColor.R + (mixColor.R - baseColor.R) * mixAmount),
        (byte)(baseColor.G + (mixColor.G - baseColor.G) * mixAmount),
        (byte)(baseColor.B + (mixColor.B - baseColor.B) * mixAmount));

    private Border CreateTransportButton(Path glyph, string command, string tooltipText, bool isPrimary)
    {
        var transportButton = new Border
        {
            Width = isPrimary ? ButtonRowHeight : 26,
            Height = ButtonRowHeight,
            Margin = new Thickness(isPrimary ? 3 : 0, 0, isPrimary ? 3 : 0, 0),
            CornerRadius = new CornerRadius(isPrimary ? ButtonRowHeight / 2 : 4),
            Background = Brushes.Transparent,
            Child = glyph,
            Cursor = Cursors.Hand,
            ToolTip = tooltipText,
        };
        if (!isPrimary)
        {
            transportButton.MouseEnter += (_, _) =>
            {
                transportButton.Background = HoverBrush(0x22);
                glyph.Fill = new SolidColorBrush(PrimaryColor());
            };
            transportButton.MouseLeave += (_, _) =>
            {
                transportButton.Background = Brushes.Transparent;
                glyph.Fill = new SolidColorBrush(SecondaryColor());
            };
        }
        else
        {
            transportButton.MouseEnter += (_, _) => transportButton.Opacity = 0.85;
            transportButton.MouseLeave += (_, _) => transportButton.Opacity = 1;
        }

        transportButton.MouseLeftButtonDown += (_, mouseEventArgs) => mouseEventArgs.Handled = true;
        transportButton.MouseLeftButtonUp += (_, mouseEventArgs) =>
        {
            mouseEventArgs.Handled = true;
            CommandRequested?.Invoke(command);
        };
        return transportButton;
    }

    private void ApplyCardBrushes(bool isHovered)
    {
        frame.Background = HoverBrush(isHovered ? (byte)0x18 : (byte)0x0D);
        frame.BorderBrush = HoverBrush(isHovered ? (byte)0x26 : (byte)0x14);
    }

    private Brush HoverBrush(byte alpha) =>
        new SolidColorBrush(isLightTheme ? Color.FromArgb(alpha, 0, 0, 0) : Color.FromArgb(alpha, 255, 255, 255));

    private static Path CreateGlyph(Geometry glyphGeometry, double size) => new()
    {
        Data = glyphGeometry,
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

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
}
