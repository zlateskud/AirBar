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
/// Today's best exchange rate in AirBar's taskbar strip, one line per direction of the exchange:
///   lei→€ 20.10 ↗.01   (you give lei and get euros: the office's lowest "vânzare")
///   €→lei 20.08 ↘.01   (you give euros and get lei: the office's highest "cumpărare")
/// with the currency and a circle for tomorrow on the right: solid when BNM has set tomorrow's rate,
/// dashed while it is only a lean, a dash when there is no signal. The compact layout drops the changes.
/// </summary>
internal sealed class RatesTile : ITaskbarTile
{
    private const double CardCornerRadius = 8;
    private const double SideRowHeight = 15;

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

    /// <summary>Teal names the rates widget; blue stays free to mean "down".</summary>
    public Color AccentColor => palette.IsLight ? Color.FromRgb(0x0F, 0x80, 0x6B) : Color.FromRgb(0x5F, 0xD3, 0xB5);

    public RatesTile()
    {
        buyRow = new SideRow();
        sellRow = new SideRow();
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

    public double CompactWidthDips => 90;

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
        string currency = ratesSnapshot?.Currency ?? "EUR";
        currencyText.Text = currency;
        buyRow.SetDirection($"lei→{CurrencySymbol(currency)}");
        sellRow.SetDirection($"{CurrencySymbol(currency)}→lei");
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
        string currencySymbol = CurrencySymbol(ratesSnapshot.Currency);
        tooltipBuilder.Append($"lei→{currencySymbol}  you give ").Append(FormatRate(ratesSnapshot.Pay!.Rate, decimals)).Append($" lei for 1 {currencySymbol} (vânzare) at ").Append(ratesSnapshot.Pay.OfficeName)
            .Append(OthersSuffix(ratesSnapshot.Pay.OtherOfficesAtSameRate)).Append(ChangeSuffix(ratesSnapshot.PayChange, decimals)).AppendLine();
        tooltipBuilder.Append($"{currencySymbol}→lei  you get ").Append(FormatRate(ratesSnapshot.Get!.Rate, decimals)).Append($" lei for 1 {currencySymbol} (cumpărare) at ").Append(ratesSnapshot.Get.OfficeName)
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

    /// <summary>€, $ and £ read at a glance; RON keeps its code next to "lei".</summary>
    private static string CurrencySymbol(string currency) => currency switch
    {
        "EUR" => "€",
        "USD" => "$",
        "GBP" => "£",
        _ => currency,
    };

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

    /// <summary>The two directions are told apart by "lei→€" and "€→lei", so they stay neutral: colour is kept for up and down.</summary>
    private Color BuyColor() => palette.Secondary;

    private Color SellColor() => palette.Secondary;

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

    /// <summary>One side of the tile: which way the money goes ("lei→€"), the rate, and the change since yesterday.</summary>
    private sealed class SideRow
    {
        private readonly TextBlock directionText;
        private readonly TextBlock rateText;
        private readonly Path changeGlyph;
        private readonly TextBlock changeText;
        private readonly FrameworkElement changeGroup;
        private bool hasChange;

        public SideRow()
        {
            directionText = new TextBlock { FontSize = 9, FontWeight = FontWeights.SemiBold, MinWidth = 27, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
            rateText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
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
                Children = { directionText, rateText, changeGroup },
            };
        }

        public StackPanel Panel { get; }

        public void ApplyColors(Color directionColor, Color rateColor)
        {
            directionText.Foreground = new SolidColorBrush(directionColor);
            rateText.Foreground = new SolidColorBrush(rateColor);
        }

        public void SetDirection(string directionLabel) => directionText.Text = directionLabel;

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

        /// <summary>The direction stays even when compact: it is what tells the two rates apart.</summary>
        public void SetCompact(bool isCompact) =>
            changeGroup.Visibility = isCompact || !hasChange ? Visibility.Collapsed : Visibility.Visible;
    }
}
