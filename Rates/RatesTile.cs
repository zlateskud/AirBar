using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AirBar.Rates;

/// <summary>
/// Today's best exchange rate in AirBar's taskbar strip, one line per side:
///   ⤓ buy  20.10 ↗.01   (arrow in: you buy, the office's lowest "vânzare")
///   ⤒ sell 20.08 ↘.01   (arrow out: you sell, the office's highest "cumpărare")
/// with the currency and a circle for tomorrow on the right: solid when BNM has set tomorrow's rate,
/// dashed while it is only a lean, a dash when there is no signal. The compact layout keeps the icons,
/// the rates and the circle, and drops the words and the changes.
/// </summary>
internal sealed class RatesTile : ITaskbarTile
{
    private const double CardCornerRadius = 8;
    private const double SideRowHeight = 15;

    private static readonly Geometry BuyGeometry = Geometry.Parse("M8,2.5 V10 M4.5,6.5 L8,10 L11.5,6.5 M2.5,11 V13.5 H13.5 V11");
    private static readonly Geometry SellGeometry = Geometry.Parse("M8,10 V2.5 M4.5,6 L8,2.5 L11.5,6 M2.5,11 V13.5 H13.5 V11");
    private static readonly Geometry TrendUpGeometry = Geometry.Parse("M2.5,11.5 L6.5,7.5 L9,10 L13.5,5.5 M9.5,5.5 H13.5 V9.5");
    private static readonly Geometry TrendDownGeometry = Geometry.Parse("M2.5,4.5 L6.5,8.5 L9,6 L13.5,10.5 M9.5,10.5 H13.5 V6.5");
    private static readonly Geometry TrendFlatGeometry = Geometry.Parse("M2.5,8 H13.5");
    private static readonly Geometry ArrowUpGeometry = Geometry.Parse("M8,12.5 V3.5 M4,7.5 L8,3.5 L12,7.5");
    private static readonly Geometry ArrowDownGeometry = Geometry.Parse("M8,3.5 V12.5 M4,8.5 L8,12.5 L12,8.5");
    private static readonly Geometry DashGeometry = Geometry.Parse("M4.5,8 H11.5");

    private readonly Grid rootGrid;
    private readonly Border card;
    private readonly SideRow buyRow;
    private readonly SideRow sellRow;
    private readonly TextBlock currencyText;
    private readonly Ellipse forecastRing;
    private readonly Path forecastGlyph;
    private readonly FrameworkElement forecastBadge;

    private TaskbarPalette palette = new(IsLight: false);
    private RatesSnapshot? lastSnapshot;
    private bool isCompact;

    public event Action? ToggleRequested;
    public event Action<int>? CurrencyStepRequested;
    public event Action? MenuRequested;

    public event Action? AccentChanged;

    public Color AccentColor => palette.IsLight ? Color.FromRgb(0x16, 0x62, 0xC4) : Color.FromRgb(0x6C, 0xB6, 0xFF);

    public RatesTile()
    {
        buyRow = new SideRow(BuyGeometry, "buy");
        sellRow = new SideRow(SellGeometry, "sell");
        var sidesPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { buyRow.Panel, sellRow.Panel },
        };

        currencyText = new TextBlock { FontSize = 9, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        forecastRing = new Ellipse { Width = 12, Height = 12, StrokeThickness = 1.2 };
        forecastGlyph = CreateIconPath(strokeThickness: 2.6);
        forecastBadge = new Grid
        {
            Width = 12,
            Height = 12,
            Margin = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { forecastRing, new Viewbox { Width = 8, Height = 8, Child = WrapInIconCanvas(forecastGlyph) } },
        };
        var currencyColumn = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Children = { currencyText, forecastBadge },
        };

        var cardContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(currencyColumn, Dock.Right);
        cardContent.Children.Add(currencyColumn);
        cardContent.Children.Add(sidesPanel);

        card = new Border
        {
            CornerRadius = new CornerRadius(CardCornerRadius),
            Padding = new Thickness(6, 1, 5, 1),
            Child = cardContent,
        };

        rootGrid = new Grid { Margin = new Thickness(0, 4, 0, 4), Children = { card }, Cursor = Cursors.Hand };
        rootGrid.MouseEnter += (_, _) => ApplyCardBrush(isHovered: true);
        rootGrid.MouseLeave += (_, _) => ApplyCardBrush(isHovered: false);
        rootGrid.MouseLeftButtonUp += (_, _) => ToggleRequested?.Invoke();
        rootGrid.MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        rootGrid.MouseWheel += (_, wheelEventArgs) =>
        {
            wheelEventArgs.Handled = true;
            CurrencyStepRequested?.Invoke(wheelEventArgs.Delta > 0 ? -1 : 1);
        };

        ApplyPalette(palette);
    }

    public FrameworkElement View => rootGrid;

    public double FullWidthDips => 128;

    public double MinimumWidthDips => 122;

    public double CompactWidthDips => 80;

    public void SetCompact(bool shouldBeCompact)
    {
        isCompact = shouldBeCompact;
        buyRow.SetCompact(isCompact);
        sellRow.SetCompact(isCompact);
    }

    public void ApplyPalette(TaskbarPalette taskbarPalette)
    {
        palette = taskbarPalette;
        buyRow.ApplyColors(BuyColor(), palette.Primary);
        sellRow.ApplyColors(SellColor(), palette.Primary);
        currencyText.Foreground = new SolidColorBrush(palette.Secondary);
        ApplyCardBrush(rootGrid.IsMouseOver);
        Render();
        AccentChanged?.Invoke();
    }

    public void HandleHostStopped()
    {
    }

    public void UpdateSnapshot(RatesSnapshot ratesSnapshot)
    {
        lastSnapshot = ratesSnapshot;
        Render();
    }

    private void Render()
    {
        RatesSnapshot? ratesSnapshot = lastSnapshot;
        currencyText.Text = ratesSnapshot?.Currency ?? "EUR";
        if (ratesSnapshot?.Pay is null || ratesSnapshot.Get is null)
        {
            string placeholderText = ratesSnapshot?.ProblemText is null ? "…" : "—";
            buyRow.ShowRate(placeholderText, rateChange: null, ChangeGlyph(0), palette.Secondary);
            sellRow.ShowRate(placeholderText, rateChange: null, ChangeGlyph(0), palette.Secondary);
            forecastBadge.Visibility = Visibility.Hidden;
            rootGrid.ToolTip = TileToolTip.Create($"Exchange rates\n{ratesSnapshot?.ProblemText ?? "Loading today’s rates…"}", palette);
            return;
        }

        int decimals = ratesSnapshot.Decimals;
        buyRow.ShowRate(FormatRate(ratesSnapshot.Pay.Rate, decimals), FormatChange(ratesSnapshot.PayChange, decimals),
            ChangeGlyph(ratesSnapshot.PayChange), DirectionColor(Sign(ratesSnapshot.PayChange)));
        sellRow.ShowRate(FormatRate(ratesSnapshot.Get.Rate, decimals), FormatChange(ratesSnapshot.GetChange, decimals),
            ChangeGlyph(ratesSnapshot.GetChange), DirectionColor(Sign(ratesSnapshot.GetChange)));
        buyRow.SetCompact(isCompact);
        sellRow.SetCompact(isCompact);
        forecastBadge.Visibility = Visibility.Visible;
        RenderForecast(ratesSnapshot.Forecast);
        rootGrid.ToolTip = TileToolTip.Create(BuildTooltip(ratesSnapshot), palette);
    }

    private void RenderForecast(RatesForecast ratesForecast)
    {
        Color forecastColor = DirectionColor(ratesForecast.Direction);
        forecastGlyph.Data = ratesForecast.Direction > 0 ? ArrowUpGeometry : ratesForecast.Direction < 0 ? ArrowDownGeometry : DashGeometry;
        switch (ratesForecast.Kind)
        {
            case ForecastKind.Likely:
                forecastRing.Fill = new SolidColorBrush(forecastColor);
                forecastRing.Stroke = null;
                forecastGlyph.Stroke = new SolidColorBrush(palette.IsLight ? Colors.White : Color.FromRgb(0x1C, 0x1C, 0x22));
                break;
            case ForecastKind.Lean:
                forecastRing.Fill = null;
                forecastRing.Stroke = new SolidColorBrush(forecastColor);
                forecastRing.StrokeDashArray = new DoubleCollection([1.6, 1.4]);
                forecastGlyph.Stroke = new SolidColorBrush(forecastColor);
                break;
            default:
                forecastRing.Fill = null;
                forecastRing.Stroke = new SolidColorBrush(Color.FromArgb(0x90, palette.Secondary.R, palette.Secondary.G, palette.Secondary.B));
                forecastRing.StrokeDashArray = null;
                forecastGlyph.Stroke = new SolidColorBrush(palette.Secondary);
                break;
        }
    }

    private static string BuildTooltip(RatesSnapshot ratesSnapshot)
    {
        int decimals = ratesSnapshot.Decimals;
        var tooltipBuilder = new StringBuilder();
        tooltipBuilder.Append(ratesSnapshot.Currency).Append(" · ").Append(ratesSnapshot.TodayLabel)
            .Append(ratesSnapshot.IsBanksOnly ? " · banks only" : string.Empty).AppendLine();
        tooltipBuilder.Append("⤓ Buy for ").Append(FormatRate(ratesSnapshot.Pay!.Rate, decimals)).Append(" (vânzare) at ").Append(ratesSnapshot.Pay.OfficeName)
            .Append(OthersSuffix(ratesSnapshot.Pay.OtherOfficesAtSameRate)).Append(ChangeSuffix(ratesSnapshot.PayChange, decimals)).AppendLine();
        tooltipBuilder.Append("⤒ Sell for ").Append(FormatRate(ratesSnapshot.Get!.Rate, decimals)).Append(" (cumpărare) at ").Append(ratesSnapshot.Get.OfficeName)
            .Append(OthersSuffix(ratesSnapshot.Get.OtherOfficesAtSameRate)).Append(ChangeSuffix(ratesSnapshot.GetChange, decimals)).AppendLine();
        if (ratesSnapshot.OfficialToday is not null)
        {
            tooltipBuilder.Append("BNM ").Append(FormatRate(ratesSnapshot.OfficialToday.Value, 4));
            if (ratesSnapshot.OfficialTomorrow is not null)
            {
                tooltipBuilder.Append(" · tomorrow ").Append(FormatRate(ratesSnapshot.OfficialTomorrow.Value, 4));
            }

            tooltipBuilder.AppendLine();
        }

        RatesForecast ratesForecast = ratesSnapshot.Forecast;
        string forecastLine = ratesForecast.Kind switch
        {
            ForecastKind.Likely => $"Tomorrow: likely {(ratesForecast.Direction > 0 ? "up" : "down")} (right {ratesForecast.RightPercent}% in testing)",
            ForecastKind.Lean => $"Tomorrow: leaning {(ratesForecast.Direction > 0 ? "up" : "down")} (a weak hint, {ratesForecast.RightPercent}%)",
            _ => "Tomorrow: no clear lean yet",
        };
        tooltipBuilder.AppendLine(forecastLine);
        tooltipBuilder.AppendLine();
        tooltipBuilder.Append("Scroll: currency · Click: details · Right-click: menu");
        return tooltipBuilder.ToString();
    }

    private static int Sign(decimal? rateChange) => rateChange is null ? 0 : Math.Sign(rateChange.Value);

    private static Geometry ChangeGlyph(decimal? rateChange) => Sign(rateChange) switch
    {
        > 0 => TrendUpGeometry,
        < 0 => TrendDownGeometry,
        _ => TrendFlatGeometry,
    };

    /// <summary>".01" rather than "0.01": the change sits in a narrow column next to the rate.</summary>
    private static string? FormatChange(decimal? rateChange, int decimals)
    {
        if (rateChange is null)
        {
            return null;
        }

        string changeText = FormatRate(Math.Abs(rateChange.Value), decimals);
        return changeText.StartsWith("0.", StringComparison.Ordinal) ? changeText[1..] : changeText;
    }

    private static string OthersSuffix(int otherOfficeCount) => otherOfficeCount switch
    {
        0 => string.Empty,
        1 => " and 1 more",
        _ => $" and {otherOfficeCount} more",
    };

    private static string ChangeSuffix(decimal? rateChange, int decimals) => rateChange switch
    {
        null => string.Empty,
        > 0 => $" (up {FormatRate(rateChange.Value, decimals)})",
        < 0 => $" (down {FormatRate(-rateChange.Value, decimals)})",
        _ => " (unchanged)",
    };

    private static string FormatRate(decimal rate, int decimals) =>
        rate.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>Up is amber, down is blue: they differ in lightness too, not just hue.</summary>
    private Color DirectionColor(int direction) => direction switch
    {
        > 0 => palette.IsLight ? Color.FromRgb(0xA8, 0x5A, 0x00) : Color.FromRgb(0xFF, 0xB4, 0x4D),
        < 0 => palette.IsLight ? Color.FromRgb(0x16, 0x62, 0xC4) : Color.FromRgb(0x6C, 0xB6, 0xFF),
        _ => palette.Secondary,
    };

    /// <summary>The same teal and lilac as the popup's buy and sell icons, so they never read as up or down.</summary>
    private Color BuyColor() => palette.IsLight ? Color.FromRgb(0x0F, 0x80, 0x6B) : Color.FromRgb(0x7F, 0xD6, 0xC2);

    private Color SellColor() => palette.IsLight ? Color.FromRgb(0x6B, 0x52, 0xC8) : Color.FromRgb(0xC3, 0xB3, 0xFF);

    private void ApplyCardBrush(bool isHovered) =>
        // Alpha 1 when idle: fully transparent pixels of a layered window let clicks fall through.
        card.Background = isHovered ? palette.Tint(0x0D) : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    private static Path CreateIconPath(double strokeThickness) => new()
    {
        StrokeThickness = strokeThickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
    };

    /// <summary>Icons are drawn on a 16×16 grid; the canvas keeps that box so a flat dash does not stretch.</summary>
    private static Canvas WrapInIconCanvas(Path iconPath) => new() { Width = 16, Height = 16, Children = { iconPath } };

    /// <summary>One side of the tile: its icon and word, the rate, and the change since yesterday.</summary>
    private sealed class SideRow
    {
        private readonly Path sideGlyph;
        private readonly TextBlock sideWord;
        private readonly TextBlock rateText;
        private readonly Path changeGlyph;
        private readonly TextBlock changeText;
        private readonly FrameworkElement changeGroup;
        private bool hasChange;

        public SideRow(Geometry sideGeometry, string word)
        {
            sideGlyph = CreateIconPath(strokeThickness: 2);
            sideGlyph.Data = sideGeometry;
            sideWord = new TextBlock { Text = word, FontSize = 8.5, FontWeight = FontWeights.SemiBold, Width = 17, Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            rateText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(1, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            changeGlyph = CreateIconPath(strokeThickness: 2.2);
            changeText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
            changeGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(3, 0, 0, 0),
                Children =
                {
                    new Viewbox { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Child = WrapInIconCanvas(changeGlyph) },
                    changeText,
                },
            };
            Panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Height = SideRowHeight,
                Children =
                {
                    new Viewbox { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Child = WrapInIconCanvas(sideGlyph) },
                    sideWord,
                    rateText,
                    changeGroup,
                },
            };
        }

        public StackPanel Panel { get; }

        public void ApplyColors(Color sideColor, Color rateColor)
        {
            var sideBrush = new SolidColorBrush(sideColor);
            sideGlyph.Stroke = sideBrush;
            sideWord.Foreground = sideBrush;
            rateText.Foreground = new SolidColorBrush(rateColor);
        }

        public void ShowRate(string rateLabel, string? rateChange, Geometry changeGeometry, Color changeColor)
        {
            rateText.Text = rateLabel;
            hasChange = rateChange is not null;
            changeText.Text = rateChange ?? string.Empty;
            changeGlyph.Data = changeGeometry;
            var changeBrush = new SolidColorBrush(changeColor);
            changeGlyph.Stroke = changeBrush;
            changeText.Foreground = changeBrush;
        }

        public void SetCompact(bool isCompact)
        {
            sideWord.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;
            changeGroup.Visibility = isCompact || !hasChange ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
