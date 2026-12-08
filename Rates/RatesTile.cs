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
/// Today's exchange rate in AirBar's taskbar strip, one office at a time, as on its exchange board:
///   20.07       20.12         (yesterday's two rates, small, each right above today's)
///   20.07 = · 20.10 ▼.02      (cumpărare · vânzare: the smaller first, so the bigger one is what a euro costs)
///   Protanir                    (the best office of the day, or ★ the user's own office)
/// with the currency and a circle for tomorrow on the right: solid when BNM has set tomorrow's rate,
/// dashed while it is only a lean, "=" when there is no signal. Both rates always come from the same office,
/// and after each rate comes its own change since yesterday, in colour: red ▲ up, green ▼ down, grey = the same.
/// The compact layout drops yesterday's row and the changes.
/// </summary>
internal sealed class RatesTile : ITaskbarTile
{
    private const double CardCornerRadius = 8;

    private static readonly Geometry TriangleUpGeometry = Geometry.Parse("M8,3 L13.5,12.5 H2.5 Z");
    private static readonly Geometry TriangleDownGeometry = Geometry.Parse("M2.5,3.5 H13.5 L8,13 Z");
    private static readonly Geometry ArrowUpGeometry = Geometry.Parse("M8,12.5 V3.5 M4,7.5 L8,3.5 L12,7.5");
    private static readonly Geometry ArrowDownGeometry = Geometry.Parse("M8,3.5 V12.5 M4,8.5 L8,12.5 L12,8.5");
    private static readonly Geometry EqualsGeometry = Geometry.Parse("M4.5,6 H11.5 M4.5,10 H11.5");
    private static readonly Geometry StarGeometry = Geometry.Parse("M8,2.2 L9.8,5.9 L13.8,6.5 L10.9,9.3 L11.6,13.3 L8,11.4 L4.4,13.3 L5.1,9.3 L2.2,6.5 L6.2,5.9 Z");

    private readonly Grid rootGrid;
    private readonly Border card;
    private readonly TextBlock buyText;
    private readonly TextBlock separatorText;
    private readonly TextBlock sellText;
    private readonly TextBlock yesterdayBuyText;
    private readonly TextBlock yesterdaySellText;
    private readonly RowDefinition yesterdayRowDefinition;
    private readonly ChangeChip buyChangeChip;
    private readonly ChangeChip sellChangeChip;
    private readonly Path myOfficeStar;
    private readonly TextBlock officeText;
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
        buyText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        separatorText = new TextBlock { Text = "·", FontSize = 11, Margin = new Thickness(3, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
        sellText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        buyChangeChip = new ChangeChip();
        sellChangeChip = new ChangeChip();
        // Yesterday's two rates sit small right above today's, so the eye compares by looking down.
        yesterdayBuyText = new TextBlock { FontSize = 8.5, VerticalAlignment = VerticalAlignment.Bottom };
        yesterdaySellText = new TextBlock { FontSize = 8.5, VerticalAlignment = VerticalAlignment.Bottom };
        yesterdayRowDefinition = new RowDefinition { Height = new GridLength(YesterdayRowHeightDips) };
        var ratesRow = new Grid
        {
            RowDefinitions = { yesterdayRowDefinition, new RowDefinition { Height = new GridLength(15) } },
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Auto },
            },
        };
        PlaceInRatesRow(ratesRow, yesterdayBuyText, 0, 0);
        PlaceInRatesRow(ratesRow, yesterdaySellText, 0, 3);
        PlaceInRatesRow(ratesRow, buyText, 1, 0);
        PlaceInRatesRow(ratesRow, buyChangeChip.View, 1, 1);
        PlaceInRatesRow(ratesRow, separatorText, 1, 2);
        PlaceInRatesRow(ratesRow, sellText, 1, 3);
        PlaceInRatesRow(ratesRow, sellChangeChip.View, 1, 4);

        myOfficeStar = new Path { Data = StarGeometry, Stretch = Stretch.Uniform, Width = 8, Height = 8, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
        officeText = new TextBlock { FontSize = 9, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var officeRow = new DockPanel { Height = 12, LastChildFill = true };
        DockPanel.SetDock(myOfficeStar, Dock.Left);
        officeRow.Children.Add(myOfficeStar);
        officeRow.Children.Add(officeText);

        var leftColumn = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { ratesRow, officeRow } };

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
            Margin = new Thickness(5, 0, 0, 0),
            Children = { currencyText, forecastBadge },
        };

        var cardContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(currencyColumn, Dock.Right);
        cardContent.Children.Add(currencyColumn);
        cardContent.Children.Add(leftColumn);

        card = new Border
        {
            CornerRadius = new CornerRadius(CardCornerRadius),
            Padding = new Thickness(8, 1, 6, 1),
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

    public double FullWidthDips => 166;

    public double MinimumWidthDips => 162;

    public double CompactWidthDips => 118;

    private const double YesterdayRowHeightDips = 10;

    private static void PlaceInRatesRow(Grid ratesRow, UIElement rowElement, int rowIndex, int columnIndex)
    {
        Grid.SetRow(rowElement, rowIndex);
        Grid.SetColumn(rowElement, columnIndex);
        ratesRow.Children.Add(rowElement);
    }

    public void SetCompact(bool shouldBeCompact)
    {
        isCompact = shouldBeCompact;
        Render();
    }

    public void ApplyPalette(TaskbarPalette taskbarPalette)
    {
        palette = taskbarPalette;
        // Cumpărare a shade softer than vânzare: the bigger, brighter number is what a euro costs.
        buyText.Foreground = new SolidColorBrush(palette.Secondary);
        separatorText.Foreground = new SolidColorBrush(Color.FromArgb(0x90, palette.Secondary.R, palette.Secondary.G, palette.Secondary.B));
        sellText.Foreground = new SolidColorBrush(palette.Primary);
        var yesterdayBrush = new SolidColorBrush(Color.FromArgb(0xB0, palette.Secondary.R, palette.Secondary.G, palette.Secondary.B));
        yesterdayBuyText.Foreground = yesterdayBrush;
        yesterdaySellText.Foreground = yesterdayBrush;
        officeText.Foreground = new SolidColorBrush(palette.Secondary);
        myOfficeStar.Fill = new SolidColorBrush(AccentColor);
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
        OfficeRates? shownOffice = ratesSnapshot?.ShownOffice;
        if (ratesSnapshot is null || shownOffice is null)
        {
            buyText.Text = ratesSnapshot?.ProblemText is null ? "…" : "—";
            sellText.Text = string.Empty;
            separatorText.Visibility = Visibility.Collapsed;
            buyChangeChip.View.Visibility = Visibility.Collapsed;
            sellChangeChip.View.Visibility = Visibility.Collapsed;
            yesterdayBuyText.Text = string.Empty;
            yesterdaySellText.Text = string.Empty;
            officeText.Text = string.Empty;
            myOfficeStar.Visibility = Visibility.Collapsed;
            forecastBadge.Visibility = Visibility.Hidden;
            rootGrid.ToolTip = TileToolTip.Create($"Exchange rates\n{ratesSnapshot?.ProblemText ?? "Loading today’s rates…"}", palette);
            return;
        }

        int decimals = ratesSnapshot.Decimals;
        buyText.Text = FormatRate(shownOffice.Buy, decimals);
        sellText.Text = FormatRate(shownOffice.Sell, decimals);
        separatorText.Visibility = Visibility.Visible;

        // Each rate's own change at this office since yesterday; the cumpărare and vânzare move on their own.
        RenderChangeChip(buyChangeChip, shownOffice.BuyChange, decimals);
        RenderChangeChip(sellChangeChip, shownOffice.SellChange, decimals);
        bool isYesterdayShown = !isCompact && shownOffice.BuyChange is not null && shownOffice.SellChange is not null;
        yesterdayRowDefinition.Height = new GridLength(isYesterdayShown ? YesterdayRowHeightDips : 0);
        yesterdayBuyText.Text = isYesterdayShown ? FormatRate(shownOffice.Buy - shownOffice.BuyChange!.Value, decimals) : string.Empty;
        yesterdaySellText.Text = isYesterdayShown ? FormatRate(shownOffice.Sell - shownOffice.SellChange!.Value, decimals) : string.Empty;

        officeText.Text = shownOffice.Name;
        myOfficeStar.Visibility = ratesSnapshot.IsMyOfficeShown ? Visibility.Visible : Visibility.Collapsed;
        forecastBadge.Visibility = Visibility.Visible;
        RenderForecast(ratesSnapshot.Forecast);
        rootGrid.ToolTip = TileToolTip.Create(BuildTooltip(ratesSnapshot, shownOffice), palette);
    }

    private void RenderChangeChip(ChangeChip changeChip, decimal? rateChange, int decimals)
    {
        if (isCompact || rateChange is null)
        {
            changeChip.View.Visibility = Visibility.Collapsed;
            return;
        }

        decimal roundedChange = Math.Round(rateChange.Value, decimals);
        int changeDirection = Math.Sign(roundedChange);
        Color changeColor = DirectionColor(changeDirection);
        // Plain coloured text now that yesterday's rate sits above: a pill as well would crowd three rows.
        Brush chipBackground = Brushes.Transparent;
        Geometry? triangleGeometry = changeDirection > 0 ? TriangleUpGeometry : changeDirection < 0 ? TriangleDownGeometry : null;
        changeChip.Show(triangleGeometry, changeDirection == 0 ? "=" : FormatChange(roundedChange, decimals), changeColor, chipBackground);
    }

    private void RenderForecast(RatesForecast ratesForecast)
    {
        Color forecastColor = DirectionColor(ratesForecast.Direction);
        forecastGlyph.Data = ratesForecast.Direction > 0 ? ArrowUpGeometry : ratesForecast.Direction < 0 ? ArrowDownGeometry : EqualsGeometry;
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

    private static string BuildTooltip(RatesSnapshot ratesSnapshot, OfficeRates shownOffice)
    {
        int decimals = ratesSnapshot.Decimals;
        string currencySymbol = CurrencySymbol(ratesSnapshot.Currency);
        var tooltipBuilder = new StringBuilder();
        tooltipBuilder.Append(shownOffice.Name).Append(ratesSnapshot.IsMyOfficeShown ? " · my office" : " · best today")
            .Append(" · ").Append(ratesSnapshot.Currency).AppendLine();
        tooltipBuilder.Append("cumpărare ").Append(FormatRate(shownOffice.Buy, decimals))
            .Append(" · vânzare ").Append(FormatRate(shownOffice.Sell, decimals)).AppendLine();
        tooltipBuilder.Append($"You give {FormatRate(shownOffice.Sell, decimals)} lei for 1 {currencySymbol}, or get {FormatRate(shownOffice.Buy, decimals)} lei for 1 {currencySymbol}.").AppendLine();
        AppendChangeLine(tooltipBuilder, "Cumpărare", shownOffice.BuyChange, decimals);
        AppendChangeLine(tooltipBuilder, "Vânzare", shownOffice.SellChange, decimals);
        if (ratesSnapshot.IsMyOfficeShown && ratesSnapshot.BestOfficeName is not null && ratesSnapshot.BestOfficeName != shownOffice.Name
            && ratesSnapshot.BoardOffices.Count > 0 && ratesSnapshot.BoardOffices[0].Sell < shownOffice.Sell)
        {
            decimal cheaperBy = shownOffice.Sell - ratesSnapshot.BoardOffices[0].Sell;
            tooltipBuilder.Append($"{ratesSnapshot.BestOfficeName} sells {FormatRate(cheaperBy, decimals)} cheaper today.").AppendLine();
        }

        if (ratesSnapshot.OfficialToday is not null)
        {
            tooltipBuilder.Append("BNM ").Append(FormatRate(ratesSnapshot.OfficialToday.Value, 4));
            if (ratesSnapshot.OfficialTomorrow is not null)
            {
                tooltipBuilder.Append(" · ").Append(ratesSnapshot.NextDayName.ToLowerInvariant()).Append(' ')
                    .Append(FormatRate(ratesSnapshot.OfficialTomorrow.Value, 4));
            }

            tooltipBuilder.AppendLine();
        }

        RatesForecast ratesForecast = ratesSnapshot.Forecast;
        string nextDayName = ratesSnapshot.NextDayName;
        string forecastLine = ratesForecast.Kind switch
        {
            ForecastKind.Likely => $"{nextDayName}: likely {(ratesForecast.Direction > 0 ? "up" : "down")} (right {ratesForecast.RightPercent}% in testing)",
            ForecastKind.Lean => $"{nextDayName}: leaning {(ratesForecast.Direction > 0 ? "up" : "down")} (a weak hint, {ratesForecast.RightPercent}%)",
            _ => $"{nextDayName}: no clear lean yet",
        };
        tooltipBuilder.AppendLine(forecastLine);
        tooltipBuilder.AppendLine();
        tooltipBuilder.Append("Scroll: currency · Click: details · Right-click: menu");
        return tooltipBuilder.ToString();
    }

    private static void AppendChangeLine(StringBuilder tooltipBuilder, string rateName, decimal? rateChange, int decimals)
    {
        if (rateChange is null)
        {
            return;
        }

        decimal roundedChange = Math.Round(rateChange.Value, decimals);
        tooltipBuilder.Append(roundedChange == 0
            ? $"{rateName} the same as yesterday."
            : $"{rateName} {(roundedChange > 0 ? "up" : "down")} {FormatRate(Math.Abs(roundedChange), decimals)} since yesterday.").AppendLine();
    }

    /// <summary>€, $ and £ read at a glance; RON keeps its code.</summary>
    private static string CurrencySymbol(string currency) => currency switch
    {
        "EUR" => "€",
        "USD" => "$",
        "GBP" => "£",
        _ => currency,
    };

    /// <summary>".02" rather than "0.02": the change sits in a narrow space next to the rates.</summary>
    private static string FormatChange(decimal rateChange, int decimals)
    {
        string changeText = FormatRate(Math.Abs(rateChange), decimals);
        return changeText.StartsWith("0.", StringComparison.Ordinal) ? changeText[1..] : changeText;
    }

    private static string FormatRate(decimal rate, int decimals) =>
        rate.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>
    /// Up is red (a euro is worth more lei), down is green; the ▲ ▼ shape beside the colour keeps it readable
    /// without colour too.
    /// </summary>
    private Color DirectionColor(int direction) => direction switch
    {
        > 0 => palette.IsLight ? Color.FromRgb(0xC6, 0x28, 0x28) : Color.FromRgb(0xFF, 0x6B, 0x6B),
        < 0 => palette.IsLight ? Color.FromRgb(0x1B, 0x7F, 0x3B) : Color.FromRgb(0x4A, 0xDE, 0x80),
        _ => palette.Secondary,
    };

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

    /// <summary>The change after a rate, in its colour: ▲.02, ▼.02, or = when the rate did not move.</summary>
    private sealed class ChangeChip
    {
        private readonly Path triangle;
        private readonly TextBlock amountText;
        private readonly Border chipBorder;

        public ChangeChip()
        {
            triangle = new Path { Width = 5, Height = 5, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
            amountText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
            chipBorder = new Border
            {
                CornerRadius = new CornerRadius(6.5),
                Height = 13,
                Padding = new Thickness(0),
                Margin = new Thickness(2.5, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { triangle, amountText } },
            };
        }

        public FrameworkElement View => chipBorder;

        public void Show(Geometry? triangleGeometry, string amount, Color changeColor, Brush chipBackground)
        {
            triangle.Data = triangleGeometry;
            triangle.Fill = new SolidColorBrush(changeColor);
            triangle.Visibility = triangleGeometry is null ? Visibility.Collapsed : Visibility.Visible;
            amountText.Text = amount;
            amountText.Foreground = new SolidColorBrush(changeColor);
            chipBorder.Background = chipBackground;
            chipBorder.Visibility = Visibility.Visible;
        }
    }
}
