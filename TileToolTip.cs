using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace AirBar;

/// <summary>
/// The tiles' hover card, in the popups' look instead of the plain Windows tooltip: a rounded card with a hairline
/// edge and a soft shadow, above the tile. Built from plain text: the first line is the title, the following lines
/// the details, and a paragraph after a blank line becomes the dimmed hint ("Click: details · Right-click: menu").
/// </summary>
internal static class TileToolTip
{
    private const double MaximumCardWidth = 340;

    public static ToolTip Create(string tooltipText, TaskbarPalette palette)
    {
        string[] paragraphs = tooltipText.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        string[] mainLines = paragraphs.Length > 0 ? paragraphs[0].Split('\n') : [string.Empty];
        string? hintText = paragraphs.Length > 1 ? string.Join("\n", paragraphs.Skip(1)) : null;

        Color cardColor = palette.IsLight ? Color.FromRgb(0xFA, 0xFA, 0xFC) : Color.FromRgb(0x20, 0x20, 0x27);
        Color edgeColor = palette.IsLight ? Color.FromArgb(0x24, 0, 0, 0) : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
        Color titleColor = palette.IsLight ? Color.FromRgb(0x1C, 0x1C, 0x22) : Color.FromRgb(0xF4, 0xF3, 0xF8);
        Color detailColor = palette.IsLight ? Color.FromRgb(0x3E, 0x3E, 0x48) : Color.FromRgb(0xD3, 0xD1, 0xDB);
        Color hintColor = palette.IsLight ? Color.FromRgb(0x6A, 0x6A, 0x76) : Color.FromRgb(0x9C, 0x9A, 0xA6);

        var cardLines = new StackPanel();
        cardLines.Children.Add(new TextBlock
        {
            Text = mainLines[0],
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(titleColor),
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (string detailLine in mainLines.Skip(1))
        {
            cardLines.Children.Add(new TextBlock
            {
                Text = detailLine,
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = new SolidColorBrush(detailColor),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (hintText is not null)
        {
            cardLines.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(edgeColor),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(0, 6, 0, 0),
                Child = new TextBlock
                {
                    Text = hintText,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(hintColor),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        var tooltipCard = new Border
        {
            Background = new SolidColorBrush(cardColor),
            BorderBrush = new SolidColorBrush(edgeColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 13, 10),
            // Room around the card for its own shadow inside the transparent tooltip window.
            Margin = new Thickness(10),
            MaxWidth = MaximumCardWidth,
            Child = cardLines,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = palette.IsLight ? 0.18 : 0.45, Color = Colors.Black },
        };

        return new ToolTip
        {
            Content = tooltipCard,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HasDropShadow = false,
            Placement = PlacementMode.Top,
            Template = CreateBareTemplate(),
        };
    }

    /// <summary>Only the content: no system chrome around the card.</summary>
    private static ControlTemplate CreateBareTemplate()
    {
        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        return new ControlTemplate(typeof(ToolTip)) { VisualTree = contentFactory };
    }
}
