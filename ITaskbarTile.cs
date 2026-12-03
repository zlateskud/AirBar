using System;
using System.Windows;
using System.Windows.Media;

namespace AirBar;

/// <summary>
/// One widget in AirBar's taskbar strip: Claude usage, the radio, the exchange rate.
/// The <see cref="TaskbarHost"/> lines tiles up from left to right, gives each one its width,
/// and switches tiles to their compact layout when the taskbar runs out of room.
/// </summary>
internal interface ITaskbarTile
{
    /// <summary>The tile's visual; the host sizes and places it.</summary>
    FrameworkElement View { get; }

    /// <summary>Width of the full layout when there is plenty of room.</summary>
    double FullWidthDips { get; }

    /// <summary>The full layout may shrink down to this width before the tile goes compact.</summary>
    double MinimumWidthDips { get; }

    /// <summary>Width of the compact layout, used when even the minimum full layout does not fit.</summary>
    double CompactWidthDips { get; }

    /// <summary>The tile's own fixed colour, drawn as a short edge on top of its card so each widget is recognisable.</summary>
    Color AccentColor { get; }

    /// <summary>Raised when <see cref="AccentColor"/> changes, so the host repaints the edge.</summary>
    event Action? AccentChanged;

    void SetCompact(bool isCompact);

    void ApplyPalette(TaskbarPalette taskbarPalette);

    /// <summary>The tile left the taskbar (floating mode or exit): stop animations and timers that only draw.</summary>
    void HandleHostStopped();
}

/// <summary>Colours that stay legible on the current taskbar theme.</summary>
internal sealed record TaskbarPalette(bool IsLight)
{
    public Color Primary => IsLight ? Color.FromRgb(0x1F, 0x1F, 0x1F) : Color.FromRgb(0xEC, 0xEC, 0xEC);

    public Color Secondary => IsLight ? Color.FromRgb(0x5E, 0x5E, 0x5E) : Color.FromRgb(0xA4, 0xA4, 0xA8);

    /// <summary>A see-through wash of the text colour, for hover states and capsules.</summary>
    public Brush Tint(byte alpha) =>
        new SolidColorBrush(IsLight ? Color.FromArgb(alpha, 0, 0, 0) : Color.FromArgb(alpha, 255, 255, 255));
}
