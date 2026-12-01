using System.Globalization;

namespace UniversalRGB.Core.Cooling;

/// <summary>Temperatures are always shown in both units, Celsius first: "54 °C · 129 °F".</summary>
public static class TemperatureText
{
    public static double ToFahrenheit(double celsius) => (celsius * 9 / 5) + 32;

    public static string Both(double celsius) =>
        string.Create(CultureInfo.CurrentCulture, $"{celsius:0} °C · {ToFahrenheit(celsius):0} °F");
}
