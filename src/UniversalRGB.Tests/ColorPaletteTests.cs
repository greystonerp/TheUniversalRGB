using UniversalRGB.Core.Devices;
using UniversalRGB.Core.Lighting;

namespace UniversalRGB.Tests;

public class ColorPaletteTests
{
    [Fact]
    public void Every_theme_has_a_unique_name_and_at_least_two_colors()
    {
        Assert.Equal(ColorPalettes.All.Count, ColorPalettes.All.Select(p => p.Name).Distinct().Count());
        Assert.All(ColorPalettes.All, p => Assert.True(p.Colors.Count >= 2, p.Name));
    }

    [Fact]
    public void Themes_are_trimmed_to_the_effect_maximum_and_repeated_up_to_its_minimum()
    {
        IReadOnlyList<RgbColor> two = [new(255, 0, 0), new(0, 0, 255)];
        Assert.Equal(2, ColorPalettes.Fit(two, minimum: 1, maximum: 1 + 1).Count);
        Assert.Equal([two[0]], ColorPalettes.Fit(two, minimum: 1, maximum: 1));
        Assert.Equal([two[0], two[1], two[0]], ColorPalettes.Fit(two, minimum: 3, maximum: 12));
        Assert.Empty(ColorPalettes.Fit(two, minimum: 0, maximum: 0));

        var rainbow = ColorPalettes.All.Single(p => p.Name == "Rainbow").Colors;
        Assert.Equal(8, ColorPalettes.Fit(rainbow, 2, 12).Count);
        Assert.Equal(4, ColorPalettes.Fit(rainbow, 1, 4).Count);
    }
}
