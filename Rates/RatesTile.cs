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
///   20.07 · 20.10 ↘.02     (cumpărare · vânzare: the smaller first, so the bigger one is what a euro costs)
///   Protanir                (the best office of the day, or ★ the user's own office)
/// with the currency and a circle for tomorrow on the right: solid when BNM has set tomorrow's rate,
/// dashed while it is only a lean, a dash when there is no signal. Both rates always come from the same office,
/// and the change is that office's own since yesterday. The compact layout drops the change.
/// </summary>
internal sealed class RatesTile : ITaskbarTile
{
    private const double CardCornerRadius = 8;

    private static readonly Geometry TrendUpGeometry = Geometry.Parse("M2.5,11.5 L6.5,7.5 L9,10 L13.5,5.5 M9.5,5.5 H13.5 V9.5");
    private static readonly Geometry TrendDownGeometry = Geometry.Parse("M2.5,4.5 L6.5,8.5 L9,6 L13.5,10.5 M9.5,10.5 H13.5 V6.5");
    private static readonly Geometry TrendFlatGeometry = Geometry.Parse("M2.5,8 H13.5");
    private static readonly Geometry ArrowUpGeometry = Geometry.Parse("M8,12.5 V3.5 M4,7.5 L8,3.5 L12,7.5");
    private static readonly Geometry ArrowDownGeometry = Geometry.Parse("M8,3.5 V12.5 M4,8.5 L8,12.5 L12,8.5");
    private static readonly Geometry DashGeometry = Geometry.Parse("M4.5,8 H11.5");
    private static readonly Geometry StarGeometry = Geometry.Parse("M8,2.2 L9.8,5.9 L13.8,6.5 L10.9,9.3 L11.6,13.3 L8,11.4 L4.4,13.3 L5.1,9.3 L2.2,6.5 L6.2,5.9 Z");

    private readonly Grid rootGrid;
    private readonly Border card;
    private readonly TextBlock buyText;
    private readonly TextBlock separatorText;
    private readonly TextBlock sellText;
    private readonly Path changeGlyph;
    private readonly TextBlock changeText;
    private readonly FrameworkElement changeGroup;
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
        separatorText = new TextBlock { Text = "·", FontSize = 11, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        sellText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        changeGlyph = CreateIconPath(strokeThickness: 2.2);
        changeText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        changeGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(4, 0, 0, 0),
            Children =
            {
                new Viewbox { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Child = WrapInIconCanvas(changeGlyph) },
                changeText,
            },
        };
        var ratesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = 17,
            Children = { buyText, separatorText, sellText, changeGroup },
        };

        myOfficeStar = new Path { Data = StarGeometry, Stretch = Stretch.Uniform, Width = 8, Height = 8, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
        officeText = new TextBlock { FontSize = 9, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var officeRow = new DockPanel { Height = 13, LastChildFill = true };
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

    public double FullWidthDips => 142;

    public double MinimumWidthDips => 136;

    public double CompactWidthDips => 118;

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
            changeGroup.Visibility = Visibility.Collapsed;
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

        // The change of what a euro costs at this office, since yesterday. An unchanged rate shows nothing
        // rather than a flat dash and ".00", which read as a minus sign.
        decimal? sellChange = shownOffice.SellChange is null ? null : Math.Round(shownOffice.SellChange.Value, decimals);
        bool isChangeShown = !isCompact && sellChange is not null && sellChange.Value != 0;
        int changeDirection = isChangeShown ? Math.Sign(sellChange!.Value) : 0;
        Color changeColor = DirectionColor(changeDirection);
        changeGlyph.Data = changeDirection > 0 ? TrendUpGeometry : changeDirection < 0 ? TrendDownGeometry : TrendFlatGeometry;
        changeGlyph.Stroke = new SolidColorBrush(changeColor);
        changeText.Foreground = new SolidColorBrush(changeColor);
        changeText.Text = isChangeShown ? FormatChange(sellChange!.Value, decimals) : string.Empty;
        changeGroup.Visibility = isChangeShown ? Visibility.Visible : Visibility.Collapsed;

        officeText.Text = shownOffice.Name;
        myOfficeStar.Visibility = ratesSnapshot.IsMyOfficeShown ? Visibility.Visible : Visibility.Collapsed;
        forecastBadge.Visibility = Visibility.Visible;
        RenderForecast(ratesSnapshot.Forecast);
        rootGrid.ToolTip = TileToolTip.Create(BuildTooltip(ratesSnapshot, shownOffice), palette);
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
        if (shownOffice.SellChange is not null)
        {
            decimal sellChange = Math.Round(shownOffice.SellChange.Value, decimals);
            tooltipBuilder.Append(sellChange == 0
                ? "Vânzare same as yesterday."
                : $"Vânzare {(sellChange > 0 ? "up" : "down")} {FormatRate(Math.Abs(sellChange), decimals)} since yesterday.").AppendLine();
        }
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

    /// <summary>Up is amber, down is blue: they differ in lightness too, not just hue.</summary>
    private Color DirectionColor(int direction) => direction switch
    {
        > 0 => palette.IsLight ? Color.FromRgb(0xA8, 0x5A, 0x00) : Color.FromRgb(0xFF, 0xB4, 0x4D),
        < 0 => palette.IsLight ? Color.FromRgb(0x16, 0x62, 0xC4) : Color.FromRgb(0x6C, 0xB6, 0xFF),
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
}
