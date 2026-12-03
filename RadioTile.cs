using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AirBar;

internal sealed record PlayerStatus(
    string StationTitle,
    string TrackLabel,
    string Source,
    bool IsPlaying,
    bool IsLoading,
    int VolumePercent,
    bool IsMuted,
    string AccentHex,
    string ArtworkUrl,
    bool ArtworkIsLogo,
    int NewReleaseCount,
    string NewReleaseLabel);

/// <summary>
/// The radio in AirBar's taskbar strip.
/// Row 1: live equalizer + station name (scrolls on hover when too long).
/// Row 2: a capsule with previous / play-pause / next, and an R | K switch between Radio Record and Kiss FM
/// (left out in the compact layout).
/// Bottom: a thin volume line in the station's colour.
/// </summary>
internal sealed class RadioTile : ITaskbarTile
{
    private const double StationRowHeight = 13;
    private const double ControlRowHeight = 17;
    private const double CardCornerRadius = 8;
    private const double VolumeLineThickness = 2;
    private const double MarqueeSpeedDipsPerSecond = 28;

    private static readonly Geometry PlayGeometry = Geometry.Parse("M1.5,0 L9.5,5 L1.5,10 Z");
    private static readonly Geometry PauseGeometry = Geometry.Parse("M1,0 H3.8 V10 H1 Z M6.2,0 H9 V10 H6.2 Z");
    private static readonly Geometry PreviousGeometry = Geometry.Parse("M0,0 H1.8 V10 H0 Z M10,0 L2.8,5 L10,10 Z");
    private static readonly Geometry NextGeometry = Geometry.Parse("M8.2,0 H10 V10 H8.2 Z M0,0 L7.2,5 L0,10 Z");
    private static readonly double[] EqualizerRestHeights = [3, 5, 4];
    private static readonly Color NewReleaseColor = Color.FromRgb(0xFF, 0x4F, 0x7A);

    private readonly Grid rootGrid;
    private readonly Border card;
    private readonly Rectangle[] equalizerBars;
    private readonly Canvas stationViewport;
    private readonly TextBlock stationText;
    private readonly Border capsule;
    private readonly Path previousGlyph;
    private readonly Path playGlyph;
    private readonly Path nextGlyph;
    private readonly Border sourceSwitch;
    private readonly Border recordSourceButton;
    private readonly Border kissSourceButton;
    private readonly Border volumeTrack;
    private readonly Border volumeFill;
    private readonly DispatcherTimer equalizerTimer;
    private readonly DispatcherTimer volumeFlashTimer;
    private readonly DispatcherTimer newReleaseFlashTimer;
    private readonly Ellipse newReleaseDot;
    private readonly Random equalizerRandom = new();
    private string lastFlashedReleaseLabel = string.Empty;

    private PlayerStatus? lastStatus;
    private Color accentColor = Color.FromRgb(0xE6, 0xE6, 0xE6);
    private TaskbarPalette palette = new(IsLight: false);

    public event Action? ToggleRequested;
    public event Action<string>? CommandRequested;
    public event Action<int>? VolumeStepRequested;
    public event Action? MenuRequested;

    public event Action? AccentChanged;

    public RadioTile()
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
        stationViewport = new Canvas { ClipToBounds = true, Height = StationRowHeight + 2, Children = { stationText } };
        stationViewport.SizeChanged += (_, _) => ResetMarquee();
        // A quiet dot after the station name while there are new songs nobody has looked at yet.
        newReleaseDot = new Ellipse
        {
            Width = 5,
            Height = 5,
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(NewReleaseColor),
            Visibility = Visibility.Collapsed,
        };
        var stationRow = new DockPanel { LastChildFill = true, Height = StationRowHeight };
        DockPanel.SetDock(equalizerPanel, Dock.Left);
        DockPanel.SetDock(newReleaseDot, Dock.Right);
        stationRow.Children.Add(equalizerPanel);
        stationRow.Children.Add(newReleaseDot);
        stationRow.Children.Add(stationViewport);

        // Row 2 — capsule with transport buttons
        previousGlyph = CreateGlyph(PreviousGeometry);
        playGlyph = CreateGlyph(PlayGeometry);
        nextGlyph = CreateGlyph(NextGeometry);
        capsule = new Border
        {
            Height = ControlRowHeight,
            CornerRadius = new CornerRadius(ControlRowHeight / 2),
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    CreateCapsuleButton(previousGlyph, "previous", "Previous station"),
                    CreateCapsuleButton(playGlyph, "toggle", "Play / Pause"),
                    CreateCapsuleButton(nextGlyph, "next", "Next station"),
                },
            },
        };

        // Row 2 — R | K source switch
        recordSourceButton = CreateSourceButton("R", "record", "Radio Record");
        kissSourceButton = CreateSourceButton("K", "kiss", "Kiss FM");
        sourceSwitch = new Border
        {
            Height = ControlRowHeight,
            CornerRadius = new CornerRadius(ControlRowHeight / 2),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { recordSourceButton, kissSourceButton } },
        };

        var controlRow = new DockPanel { LastChildFill = false, Height = ControlRowHeight, Margin = new Thickness(0, 1, 0, 0) };
        DockPanel.SetDock(capsule, Dock.Left);
        DockPanel.SetDock(sourceSwitch, Dock.Right);
        controlRow.Children.Add(capsule);
        controlRow.Children.Add(sourceSwitch);

        var rowsPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Children = { stationRow, controlRow } };

        card = new Border
        {
            CornerRadius = new CornerRadius(CardCornerRadius),
            Padding = new Thickness(5, 1, 5, 0),
            Child = rowsPanel,
        };

        // Bottom — the volume line, clear of the buttons
        volumeFill = new Border
        {
            Height = VolumeLineThickness,
            CornerRadius = new CornerRadius(VolumeLineThickness / 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        volumeTrack = new Border
        {
            Height = VolumeLineThickness,
            CornerRadius = new CornerRadius(VolumeLineThickness / 2),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 6, 2),
            IsHitTestVisible = false,
            Child = volumeFill,
        };
        volumeTrack.SizeChanged += (_, _) => RenderVolume();

        rootGrid = new Grid { Margin = new Thickness(0, 4, 0, 4), Children = { card, volumeTrack } };
        rootGrid.MouseEnter += (_, _) =>
        {
            ApplyCardBrush(isHovered: true);
            StartMarquee();
        };
        rootGrid.MouseLeave += (_, _) =>
        {
            ApplyCardBrush(isHovered: false);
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

        equalizerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        equalizerTimer.Tick += (_, _) => AnimateEqualizer();
        volumeFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        volumeFlashTimer.Tick += (_, _) =>
        {
            volumeFlashTimer.Stop();
            RenderStatus();
        };
        newReleaseFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        newReleaseFlashTimer.Tick += (_, _) =>
        {
            newReleaseFlashTimer.Stop();
            ResetMarquee();
            RenderStatus();
        };

        ApplyPalette(palette);
    }

    public FrameworkElement View => rootGrid;

    /// <summary>A fixed violet for the card edge: it names the widget, so it does not follow the station (stations come in every colour).</summary>
    public Color AccentColor => palette.IsLight ? Color.FromRgb(0x6D, 0x4F, 0xD8) : Color.FromRgb(0xA7, 0x8B, 0xFA);

    public double FullWidthDips => 118;

    public double MinimumWidthDips => 112;

    public double CompactWidthDips => 76;

    public void SetCompact(bool isCompact) =>
        sourceSwitch.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;

    public void ApplyPalette(TaskbarPalette taskbarPalette)
    {
        palette = taskbarPalette;
        playGlyph.Fill = new SolidColorBrush(palette.Primary);
        previousGlyph.Fill = new SolidColorBrush(palette.Secondary);
        nextGlyph.Fill = new SolidColorBrush(palette.Secondary);
        capsule.Background = palette.Tint(0x16);
        sourceSwitch.Background = palette.Tint(0x0F);
        volumeTrack.Background = palette.Tint(0x1F);
        ApplyCardBrush(rootGrid.IsMouseOver);
        RenderStatus();
        AccentChanged?.Invoke();
    }

    public void HandleHostStopped() => equalizerTimer.Stop();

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

        // Announce each new song once: swap the station name for "New · Artist – Song" for a few seconds.
        bool hasNewReleaseToAnnounce = playerStatus.NewReleaseCount > 0
            && !string.IsNullOrEmpty(playerStatus.NewReleaseLabel)
            && playerStatus.NewReleaseLabel != lastFlashedReleaseLabel;
        if (hasNewReleaseToAnnounce)
        {
            lastFlashedReleaseLabel = playerStatus.NewReleaseLabel;
            newReleaseFlashTimer.Stop();
            newReleaseFlashTimer.Start();
        }

        RenderStatus();
        if (hasNewReleaseToAnnounce)
        {
            ResetMarquee();
            StartMarquee();
        }
        else if (hasStationChanged)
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

        volumeFill.Background = accentBrush;
        RenderSourceSwitch(playerStatus?.Source);

        bool isVolumeFlashing = playerStatus is not null && volumeFlashTimer.IsEnabled;
        bool isNewReleaseFlashing = playerStatus is not null && !isVolumeFlashing && newReleaseFlashTimer.IsEnabled;
        string stationLabel = playerStatus is null
            ? "AirBar"
            : isVolumeFlashing
                ? (playerStatus.IsMuted ? "Volume · muted" : $"Volume · {playerStatus.VolumePercent}%")
                : isNewReleaseFlashing
                    ? $"New · {lastFlashedReleaseLabel}"
                    : playerStatus.StationTitle;
        if (stationText.Text != stationLabel)
        {
            stationText.Text = stationLabel;
            if (isVolumeFlashing)
            {
                ResetMarquee();
            }
        }

        stationText.Foreground = new SolidColorBrush(isVolumeFlashing ? accentColor : isNewReleaseFlashing ? NewReleaseColor : palette.Primary);
        int newReleaseCount = playerStatus?.NewReleaseCount ?? 0;
        newReleaseDot.Visibility = newReleaseCount > 0 && !isNewReleaseFlashing ? Visibility.Visible : Visibility.Collapsed;

        string trackLabel = playerStatus is null || string.IsNullOrEmpty(playerStatus.TrackLabel) ? "Live" : playerStatus.TrackLabel;
        string newReleaseLine = newReleaseCount switch
        {
            0 => string.Empty,
            1 => "\n1 new song · open the player's New tab",
            _ => $"\n{newReleaseCount} new songs · open the player's New tab",
        };
        string tooltipText = playerStatus is null
            ? "AirBar"
            : $"{playerStatus.StationTitle}\n{trackLabel}\nVolume {(playerStatus.IsMuted ? "muted" : playerStatus.VolumePercent + "%")}{newReleaseLine}\n\n"
              + "Scroll: volume · Click: stations · Right-click: menu";
        rootGrid.ToolTip = TileToolTip.Create(tooltipText, palette);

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

    private void RenderSourceSwitch(string? activeSource)
    {
        foreach ((Border sourceButton, string source) in new[] { (recordSourceButton, "record"), (kissSourceButton, "kiss") })
        {
            bool isActive = source == activeSource;
            sourceButton.Background = isActive
                ? new SolidColorBrush(Color.FromArgb(0x60, accentColor.R, accentColor.G, accentColor.B))
                : Brushes.Transparent;
            ((TextBlock)sourceButton.Child).Foreground = new SolidColorBrush(isActive ? palette.Primary : palette.Secondary);
        }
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
        volumeFill.Width = Math.Max(0, volumeTrack.ActualWidth * volumePercent / 100.0);
        volumeFill.Visibility = volumePercent > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Idle: the name sits still and ends in "…" when it does not fit.</summary>
    private void ResetMarquee()
    {
        stationText.BeginAnimation(Canvas.LeftProperty, null);
        Canvas.SetLeft(stationText, 0);
        Canvas.SetTop(stationText, -1);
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

    private void ApplyCardBrush(bool isHovered) =>
        // Alpha 1 when idle: fully transparent pixels of a layered window let clicks fall through.
        card.Background = isHovered ? palette.Tint(0x0D) : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    /// <summary>The station colour, nudged so it stays legible against the taskbar.</summary>
    private Color ReadableAccent(string? accentHex)
    {
        Color stationColor;
        try
        {
            stationColor = string.IsNullOrEmpty(accentHex) ? palette.Primary : (Color)ColorConverter.ConvertFromString(accentHex);
        }
        catch (Exception colorException) when (colorException is FormatException or NotSupportedException)
        {
            return palette.Primary;
        }

        // Adjust lightness in HSL and keep (or lift) saturation, so the colour stays vivid.
        // Mixing with white instead washed every station out to a pale grey-pink.
        (double hue, double saturation, double lightness) = ToHsl(stationColor);
        bool isChromatic = saturation > 0.15;
        double vividSaturation = isChromatic ? Math.Max(saturation, 0.62) : saturation;
        double readableLightness = palette.IsLight ? Math.Clamp(lightness, 0.30, 0.45) : Math.Clamp(lightness, 0.64, 0.76);
        return FromHsl(hue, vividSaturation, readableLightness);
    }

    private static (double Hue, double Saturation, double Lightness) ToHsl(Color sourceColor)
    {
        double red = sourceColor.R / 255.0;
        double green = sourceColor.G / 255.0;
        double blue = sourceColor.B / 255.0;
        double maximum = Math.Max(red, Math.Max(green, blue));
        double minimum = Math.Min(red, Math.Min(green, blue));
        double lightness = (maximum + minimum) / 2;
        double chroma = maximum - minimum;
        if (chroma < 1e-6)
        {
            return (0, 0, lightness);
        }

        double saturation = chroma / (1 - Math.Abs(2 * lightness - 1));
        double hue = maximum == red ? (green - blue) / chroma % 6
            : maximum == green ? (blue - red) / chroma + 2
            : (red - green) / chroma + 4;
        hue = (hue * 60 + 360) % 360;
        return (hue, saturation, lightness);
    }

    private static Color FromHsl(double hue, double saturation, double lightness)
    {
        double chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        double secondary = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        double offset = lightness - chroma / 2;
        (double red, double green, double blue) = hue switch
        {
            < 60 => (chroma, secondary, 0.0),
            < 120 => (secondary, chroma, 0.0),
            < 180 => (0.0, chroma, secondary),
            < 240 => (0.0, secondary, chroma),
            < 300 => (secondary, 0.0, chroma),
            _ => (chroma, 0.0, secondary),
        };
        return Color.FromRgb(
            (byte)Math.Round((red + offset) * 255),
            (byte)Math.Round((green + offset) * 255),
            (byte)Math.Round((blue + offset) * 255));
    }

    private Border CreateCapsuleButton(Path glyph, string command, string tooltipText)
    {
        var capsuleButton = new Border
        {
            Width = 20,
            Height = ControlRowHeight - 2,
            CornerRadius = new CornerRadius((ControlRowHeight - 2) / 2),
            Background = Brushes.Transparent,
            Child = glyph,
            Cursor = Cursors.Hand,
            ToolTip = TileToolTip.Create(tooltipText, palette),
        };
        bool isPlayButton = command == "toggle";
        capsuleButton.MouseEnter += (_, _) =>
        {
            capsuleButton.Background = palette.Tint(0x22);
            glyph.Fill = new SolidColorBrush(palette.Primary);
        };
        capsuleButton.MouseLeave += (_, _) =>
        {
            capsuleButton.Background = Brushes.Transparent;
            glyph.Fill = new SolidColorBrush(isPlayButton ? palette.Primary : palette.Secondary);
        };
        WireClick(capsuleButton, command);
        return capsuleButton;
    }

    private Border CreateSourceButton(string letter, string source, string tooltipText)
    {
        var sourceButton = new Border
        {
            Width = 16,
            Height = ControlRowHeight - 4,
            CornerRadius = new CornerRadius((ControlRowHeight - 4) / 2),
            Margin = new Thickness(source == "kiss" ? 1 : 0, 0, 0, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = TileToolTip.Create(tooltipText, palette),
            Child = new TextBlock
            {
                Text = letter,
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        WireClick(sourceButton, $"source:{source}");
        return sourceButton;
    }

    private void WireClick(Border clickTarget, string command)
    {
        clickTarget.MouseLeftButtonDown += (_, mouseEventArgs) => mouseEventArgs.Handled = true;
        clickTarget.MouseLeftButtonUp += (_, mouseEventArgs) =>
        {
            mouseEventArgs.Handled = true;
            CommandRequested?.Invoke(command);
        };
    }

    private static Path CreateGlyph(Geometry glyphGeometry) => new()
    {
        Data = glyphGeometry,
        Width = 8,
        Height = 8,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
