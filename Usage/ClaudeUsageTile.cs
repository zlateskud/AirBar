using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AirBar.Usage;

/// <summary>
/// Claude usage in AirBar's taskbar strip: one row per limit, a label, a crisp bar and the percentage with
/// the time to reset (left out in the compact layout):
///   5h    ▬▬▬▭▭ 33% · 2h
///   7d    ▬▬▬▭▭ 33% · 4d
///   Fable ▭▭▭▭▭  0% · 4d   (a model's own weekly limit, when Anthropic reports one)
/// Bars warn in amber from 70% or when the current pace would hit the session limit before it resets,
/// in red from 90%.
/// </summary>
internal sealed class ClaudeUsageTile : ITaskbarTile
{
    private const double CardCornerRadius = 8;
    private const double WarningPercent = 70;
    private const double CriticalPercent = 90;
    private static readonly CultureInfo TimeCulture = CultureInfo.GetCultureInfo("en-GB");

    private readonly Grid rootGrid;
    private readonly Border card;
    private readonly LimitRow sessionRow;
    private readonly LimitRow weeklyRow;
    private readonly LimitRow modelRow;

    private TaskbarPalette palette = new(IsLight: false);
    private ClaudeUsageSnapshot? lastSnapshot;
    private bool isCompact;

    public event Action? RefreshRequested;
    public event Action? MenuRequested;

    public ClaudeUsageTile()
    {
        sessionRow = new LimitRow("5h");
        weeklyRow = new LimitRow("7d");
        modelRow = new LimitRow(string.Empty);
        card = new Border
        {
            CornerRadius = new CornerRadius(CardCornerRadius),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children = { sessionRow.Panel, weeklyRow.Panel, modelRow.Panel },
            },
        };

        // Whole-pixel layout keeps the 3-pixel bars crisp at any taskbar position and scaling.
        rootGrid = new Grid
        {
            Margin = new Thickness(0, 4, 0, 4),
            Children = { card },
            Cursor = Cursors.Hand,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        rootGrid.MouseEnter += (_, _) => ApplyCardBrush(isHovered: true);
        rootGrid.MouseLeave += (_, _) => ApplyCardBrush(isHovered: false);
        rootGrid.MouseLeftButtonUp += (_, _) => RefreshRequested?.Invoke();
        rootGrid.MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        ApplyPalette(palette);
    }

    public FrameworkElement View => rootGrid;

    public double FullWidthDips => 126;

    public double MinimumWidthDips => 118;

    public double CompactWidthDips => 78;

    public void SetCompact(bool shouldBeCompact)
    {
        isCompact = shouldBeCompact;
        Render();
    }

    public void ApplyPalette(TaskbarPalette taskbarPalette)
    {
        palette = taskbarPalette;
        sessionRow.ApplyPalette(palette);
        weeklyRow.ApplyPalette(palette);
        modelRow.ApplyPalette(palette);
        ApplyCardBrush(rootGrid.IsMouseOver);
        Render();
    }

    public void HandleHostStopped()
    {
    }

    public void UpdateSnapshot(ClaudeUsageSnapshot usageSnapshot)
    {
        lastSnapshot = usageSnapshot;
        Render();
    }

    private void Render()
    {
        ClaudeUsageSnapshot? usageSnapshot = lastSnapshot;
        ClaudeUsageReading? usageReading = usageSnapshot?.Reading;
        DateTimeOffset now = DateTimeOffset.Now;
        bool isSessionHeadingForLimit = usageSnapshot?.SessionLimitProjectedAt is not null;
        bool isStale = usageSnapshot?.IsStale ?? false;
        // A third row for a model's own weekly limit (Fable today); three rows sit closer together than two.
        UsageLimit? modelLimit = usageReading is { ModelWeeklyLimits.Count: > 0 } ? usageReading.ModelWeeklyLimits[0] : null;
        bool hasModelRow = modelLimit is not null;
        double rowHeight = hasModelRow ? 12 : 15;
        sessionRow.Show(usageReading?.Session, now, isCompact, isStale, LimitColor(usageReading?.Session, isSessionHeadingForLimit), rowHeight);
        weeklyRow.Show(usageReading?.Weekly, now, isCompact, isStale, LimitColor(usageReading?.Weekly, isHeadingForLimit: false), rowHeight);
        modelRow.Panel.Visibility = hasModelRow ? Visibility.Visible : Visibility.Collapsed;
        if (modelLimit is not null)
        {
            modelRow.SetLabel(modelLimit.Label);
            modelRow.Show(modelLimit, now, isCompact, isStale, LimitColor(modelLimit, isHeadingForLimit: false), rowHeight);
        }

        double labelWidth = hasModelRow ? Math.Min(30, 6 + 5.2 * modelLimit!.Label.Length) : 13;
        sessionRow.SetLabelWidth(labelWidth);
        weeklyRow.SetLabelWidth(labelWidth);
        modelRow.SetLabelWidth(labelWidth);

        // One value column for all rows, as wide as the widest text, so every bar has the same length.
        double valueWidth = Math.Max(sessionRow.MeasureValueWidth(), weeklyRow.MeasureValueWidth());
        if (hasModelRow)
        {
            valueWidth = Math.Max(valueWidth, modelRow.MeasureValueWidth());
        }

        sessionRow.SetValueWidth(valueWidth);
        weeklyRow.SetValueWidth(valueWidth);
        modelRow.SetValueWidth(valueWidth);
        rootGrid.ToolTip = BuildTooltip(usageSnapshot, now);
    }

    private Color LimitColor(UsageLimit? usageLimit, bool isHeadingForLimit)
    {
        double limitPercent = usageLimit?.Percent ?? 0;
        if (limitPercent >= CriticalPercent)
        {
            return palette.IsLight ? Color.FromRgb(0xC4, 0x2B, 0x2B) : Color.FromRgb(0xFF, 0x6B, 0x6B);
        }

        if (limitPercent >= WarningPercent || isHeadingForLimit)
        {
            return palette.IsLight ? Color.FromRgb(0xA8, 0x5A, 0x00) : Color.FromRgb(0xFF, 0xB4, 0x4D);
        }

        return palette.IsLight ? Color.FromRgb(0xB5, 0x5A, 0x3C) : Color.FromRgb(0xE0, 0x8A, 0x6C);
    }

    private static string BuildTooltip(ClaudeUsageSnapshot? usageSnapshot, DateTimeOffset now)
    {
        var tooltipBuilder = new StringBuilder("Claude usage");
        ClaudeUsageReading? usageReading = usageSnapshot?.Reading;
        if (usageReading is null)
        {
            tooltipBuilder.AppendLine().Append(ProblemText(usageSnapshot?.Problem ?? UsageProblem.None) ?? "Loading…");
            return tooltipBuilder.ToString();
        }

        AppendLimitLine(tooltipBuilder, "Session (5 hours)", usageReading.Session, now);
        AppendLimitLine(tooltipBuilder, "Week", usageReading.Weekly, now);
        foreach (UsageLimit modelWeeklyLimit in usageReading.ModelWeeklyLimits)
        {
            AppendLimitLine(tooltipBuilder, $"{modelWeeklyLimit.Label}, this week", modelWeeklyLimit, now);
        }

        if (usageSnapshot!.SessionLimitProjectedAt is { } projectedLimitAt)
        {
            tooltipBuilder.AppendLine().Append("At this pace the session runs out around ")
                .Append(projectedLimitAt.ToLocalTime().ToString("HH:mm", TimeCulture)).Append('.');
        }

        string? problemText = ProblemText(usageSnapshot.Problem);
        if (usageSnapshot.ReadAt is { } readAt)
        {
            tooltipBuilder.AppendLine().Append(usageSnapshot.IsStale ? "Last read at " : "Read at ")
                .Append(readAt.ToLocalTime().ToString("HH:mm", TimeCulture))
                .Append(problemText is null ? string.Empty : $" · {problemText}");
        }

        tooltipBuilder.AppendLine().AppendLine().Append("Click: refresh · Right-click: menu");
        return tooltipBuilder.ToString();
    }

    private static void AppendLimitLine(StringBuilder tooltipBuilder, string limitName, UsageLimit? usageLimit, DateTimeOffset now)
    {
        if (usageLimit is null)
        {
            return;
        }

        tooltipBuilder.AppendLine().Append(limitName).Append(": ").Append(Math.Round(usageLimit.Percent).ToString(CultureInfo.InvariantCulture)).Append('%');
        if (usageLimit.ResetsAt is { } resetsAt)
        {
            DateTimeOffset localReset = resetsAt.ToLocalTime();
            string resetText = localReset.Date == now.ToLocalTime().Date
                ? localReset.ToString("HH:mm", TimeCulture)
                : localReset.ToString("ddd HH:mm", TimeCulture);
            tooltipBuilder.Append(" · resets ").Append(resetText).Append(" (in ").Append(FormatTimeLeft(resetsAt - now)).Append(')');
        }
    }

    private static string? ProblemText(UsageProblem usageProblem) => usageProblem switch
    {
        UsageProblem.NotSignedIn => "Sign in to Claude Code to see usage.",
        UsageProblem.SignInExpired => "The sign-in has expired; using Claude Code renews it.",
        UsageProblem.SignInRejected => "Anthropic did not accept the sign-in; sign in to Claude Code again.",
        UsageProblem.RateLimited => "Anthropic asked to slow down; trying again in 10 minutes.",
        UsageProblem.Unreachable => "Couldn’t reach Anthropic; trying again shortly.",
        UsageProblem.UnexpectedReply => "Anthropic answered in an unexpected way.",
        _ => null,
    };

    /// <summary>"45m", "1.5h", "14h", "4d": as short as the tile needs, in half hours below ten hours.</summary>
    private static string FormatTimeLeft(TimeSpan timeLeft)
    {
        if (timeLeft <= TimeSpan.Zero)
        {
            return "now";
        }

        if (timeLeft.TotalHours < 1)
        {
            return $"{Math.Max(1, (int)Math.Ceiling(timeLeft.TotalMinutes))}m";
        }

        if (timeLeft.TotalHours < 10)
        {
            double halfHourSteps = Math.Round(timeLeft.TotalHours * 2, MidpointRounding.AwayFromZero) / 2;
            return $"{halfHourSteps.ToString("0.#", CultureInfo.InvariantCulture)}h";
        }

        return timeLeft.TotalHours < 24
            ? $"{(int)Math.Round(timeLeft.TotalHours, MidpointRounding.AwayFromZero)}h"
            : $"{(int)Math.Round(timeLeft.TotalDays, MidpointRounding.AwayFromZero)}d";
    }

    private void ApplyCardBrush(bool isHovered) =>
        // Alpha 1 when idle: fully transparent pixels of a layered window let clicks fall through.
        card.Background = isHovered ? palette.Tint(0x0D) : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    /// <summary>One limit: label, bar, and "33% · 2h".</summary>
    private sealed class LimitRow
    {
        private const double BarHeight = 3;

        private readonly TextBlock labelText;
        private readonly Border barTrack;
        private readonly Border barFill;
        private readonly TextBlock valueText;
        private readonly ColumnDefinition labelColumn;
        private readonly ColumnDefinition valueColumn;
        private TaskbarPalette rowPalette = new(IsLight: false);

        public LimitRow(string label)
        {
            labelText = new TextBlock
            {
                Text = label,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            barFill = new Border { Height = BarHeight, HorizontalAlignment = HorizontalAlignment.Left };
            barTrack = new Border
            {
                Height = BarHeight,
                Margin = new Thickness(4, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = barFill,
            };
            barTrack.SizeChanged += (_, _) => ResizeFill();
            valueText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };

            Panel = new Grid { Height = 15 };
            labelColumn = new ColumnDefinition { Width = new GridLength(13) };
            Panel.ColumnDefinitions.Add(labelColumn);
            Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            valueColumn = new ColumnDefinition { Width = GridLength.Auto };
            Panel.ColumnDefinitions.Add(valueColumn);
            Grid.SetColumn(barTrack, 1);
            Grid.SetColumn(valueText, 2);
            Panel.Children.Add(labelText);
            Panel.Children.Add(barTrack);
            Panel.Children.Add(valueText);
        }

        public Grid Panel { get; }

        private double FillShare { get; set; }

        public void ApplyPalette(TaskbarPalette taskbarPalette)
        {
            rowPalette = taskbarPalette;
            labelText.Foreground = new SolidColorBrush(rowPalette.Secondary);
            valueText.Foreground = new SolidColorBrush(rowPalette.Primary);
            barTrack.Background = rowPalette.Tint(0x30);
        }

        public void SetLabel(string label) => labelText.Text = label;

        public double MeasureValueWidth()
        {
            valueText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(valueText.DesiredSize.Width);
        }

        public void SetValueWidth(double valueWidth) => valueColumn.Width = new GridLength(valueWidth);

        /// <summary>Every row shares one label width, so the bars line up under each other.</summary>
        public void SetLabelWidth(double labelWidth) => labelColumn.Width = new GridLength(labelWidth);

        public void Show(UsageLimit? usageLimit, DateTimeOffset now, bool isCompact, bool isStale, Color barColor, double rowHeight)
        {
            Panel.Height = rowHeight;
            labelText.FontSize = rowHeight < 15 ? 9 : 9.5;
            valueText.FontSize = labelText.FontSize;
            if (usageLimit is null)
            {
                FillShare = 0;
                valueText.Text = "–";
                ResizeFill();
                return;
            }

            FillShare = Math.Clamp(usageLimit.Percent / 100, 0, 1);
            barFill.Background = new SolidColorBrush(barColor);
            string percentText = $"{Math.Round(usageLimit.Percent).ToString(CultureInfo.InvariantCulture)}%";
            bool showsTimeLeft = !isCompact && usageLimit.ResetsAt is not null;
            valueText.Text = showsTimeLeft ? $"{percentText} · {FormatTimeLeft(usageLimit.ResetsAt!.Value - now)}" : percentText;
            // Old numbers fade, so a stale reading never passes for a live one.
            Panel.Opacity = isStale ? 0.5 : 1;
            ResizeFill();
        }

        private void ResizeFill() => barFill.Width = Math.Max(0, Math.Round(barTrack.ActualWidth * FillShare));
    }
}
