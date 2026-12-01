namespace UniversalRGB.Core.Cooling;

public enum TemperatureLevel
{
    Normal,
    Warm,
    Hot,
}

/// <summary>What is normal for one sensor: under <see cref="WarmAtC"/> is fine, from <see cref="HotAtC"/> it is too hot.</summary>
public sealed record TemperatureRange(double WarmAtC, double HotAtC)
{
    public TemperatureLevel Assess(double celsius) =>
        celsius >= HotAtC ? TemperatureLevel.Hot : celsius >= WarmAtC ? TemperatureLevel.Warm : TemperatureLevel.Normal;

    public string Describe() => $"Normal under {TemperatureText.Both(WarmAtC)} · too hot from {TemperatureText.Both(HotAtC)}";
}

/// <summary>
/// Typical safe temperatures per kind of hardware, so readings can be judged at a glance. These are conservative,
/// general figures (each model's exact limit differs); when a drive reports its own warning limit, that is used.
/// </summary>
public static class TemperatureGuide
{
    public static TemperatureRange For(HardwareReading hardware, SensorReading sensor) => hardware.Kind switch
    {
        // Ryzen CPUs slow themselves down at about 90-95 °C, Intel CPUs at about 100 °C.
        HardwareKind.Cpu when hardware.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase) => new(85, 95),
        HardwareKind.Cpu => new(80, 90),

        // A GPU's hot spot and memory normally run 10-20 °C above the core.
        HardwareKind.Gpu when Has(sensor, "Hot Spot") || Has(sensor, "Junction") || Has(sensor, "Memory") => new(95, 105),
        HardwareKind.Gpu => new(83, 90),

        HardwareKind.Storage => ForDrive(hardware),

        // System, chipset and power-delivery sensors.
        HardwareKind.Motherboard => new(60, 80),
        _ => new(70, 85),
    };

    /// <summary>The range shown under a hardware name (its main sensor's range).</summary>
    public static TemperatureRange For(HardwareReading hardware)
    {
        var sensor = KeyTemperatures.Primary(hardware) ?? hardware.Temperatures.FirstOrDefault() ?? new SensorReading("", "", null, null);
        return For(hardware, sensor);
    }

    public static string Advice(HardwareKind kind) => kind switch
    {
        HardwareKind.Cpu => "Check that the CPU cooler's fan spins and the case gets fresh air.",
        HardwareKind.Gpu => "Check that the graphics card's fans spin and aren't clogged with dust.",
        HardwareKind.Storage => "Give the drive some airflow (NVMe drives may need a heatsink).",
        HardwareKind.Motherboard => "Check the case fans and airflow.",
        _ => "Check cooling and airflow.",
    };

    private static TemperatureRange ForDrive(HardwareReading drive)
    {
        if (drive.WarningC is { } warning and > 40)
        {
            return new(Math.Min(65, warning - 5), warning);
        }

        // NVMe drives run warmer than SATA SSDs; hard disks like it cooler still.
        if (drive.Id.Contains("nvme", StringComparison.OrdinalIgnoreCase))
        {
            return new(65, 75);
        }

        return drive.Name.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? new(60, 70) : new(50, 60);
    }

    private static bool Has(SensorReading sensor, string text) => sensor.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
}
