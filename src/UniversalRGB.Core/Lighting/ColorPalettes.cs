using UniversalRGB.Core.Devices;

namespace UniversalRGB.Core.Lighting;

public sealed record ColorPalette(string Name, IReadOnlyList<RgbColor> Colors);

/// <summary>
/// Ready-made color themes for multi-color effects (Color Cycle, Gradient, Breathing, ...). The colors are saturated or
/// mixed with white on purpose: RGB LEDs cannot show dark shades, so deep colors just look dim.
/// </summary>
public static class ColorPalettes
{
    public static IReadOnlyList<ColorPalette> All { get; } =
    [
        Palette("Sunset", "#FF5E00", "#FF1F4B", "#C2187A", "#6A0DAD"),
        Palette("Ocean", "#00F0FF", "#0090FF", "#0030FF", "#00FFB0"),
        Palette("Aurora", "#00FF87", "#00E5FF", "#7A00FF", "#FF00C8"),
        Palette("Fire", "#FF0000", "#FF4000", "#FF8C00", "#FFD000"),
        Palette("Ice", "#FFFFFF", "#BFF6FF", "#4FC3FF", "#1E5BFF"),
        Palette("Forest", "#00FF2A", "#6BFF00", "#00C060", "#B8FF4D"),
        Palette("Synthwave", "#FF00E6", "#8A00FF", "#00D9FF", "#FF2E6E"),
        Palette("Galaxy", "#3A00FF", "#8C00FF", "#FF00D0", "#00C8FF"),
        Palette("Lava", "#FF1500", "#FF3D00", "#C00000", "#FF7A00"),
        Palette("Candy", "#FF4FB3", "#FFB0E0", "#8FD8FF", "#FFF07A"),
        Palette("Neon", "#39FF14", "#FF073A", "#00F0FF", "#FFF000", "#FF00FF"),
        Palette("Pastel", "#FFB3BA", "#FFDFBA", "#FFFFBA", "#BAFFC9", "#BAE1FF"),
        Palette("Rainbow", "#FF0000", "#FF8000", "#FFFF00", "#00FF00", "#00FFFF", "#0000FF", "#8000FF", "#FF00FF"),
        Palette("Holiday", "#FF0010", "#00FF30", "#FFD700"),
        Palette("Police", "#FF0000", "#0030FF"),
        Palette("Warm white", "#FFD8A8", "#FFB866"),
    ];

    /// <summary>
    /// Fits a palette to an effect's color range: extra colors are dropped, and a palette shorter than the effect's
    /// minimum is repeated.
    /// </summary>
    public static IReadOnlyList<RgbColor> Fit(IReadOnlyList<RgbColor> colors, int minimum, int maximum)
    {
        if (colors.Count == 0 || maximum <= 0)
        {
            return [];
        }

        var result = colors.Take(maximum).ToList();
        for (var i = 0; result.Count < Math.Min(minimum, maximum); i++)
        {
            result.Add(colors[i % colors.Count]);
        }

        return result;
    }

    private static ColorPalette Palette(string name, params string[] hex) => new(name, hex.Select(RgbColor.FromHex).ToList());
}
