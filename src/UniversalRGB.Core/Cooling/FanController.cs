namespace UniversalRGB.Core.Cooling;

/// <summary>The built-in fan curves and the safety limits every software-controlled fan obeys.</summary>
public static class FanCurves
{
    /// <summary>Lowest speed software ever sets on a fan.</summary>
    public const double MinimumPercent = 20;

    /// <summary>Lowest speed software ever sets on a pump.</summary>
    public const double PumpMinimumPercent = 60;

    /// <summary>A CPU or GPU at this temperature runs every controlled fan at 100%…</summary>
    public const double CriticalC = 90;

    /// <summary>…until it is back under this one.</summary>
    public const double CriticalReleaseC = 80;

    public const string Silent = "Silent";
    public const string Balanced = "Balanced";
    public const string Performance = "Performance";

    public static IReadOnlyList<string> Presets { get; } = [Silent, Balanced, Performance];

    private static readonly IReadOnlyList<CurvePoint> SilentCurve = [new(40, 20), new(55, 30), new(70, 55), new(80, 80), new(88, 100)];
    private static readonly IReadOnlyList<CurvePoint> BalancedCurve = [new(35, 25), new(50, 40), new(65, 60), new(75, 80), new(85, 100)];
    private static readonly IReadOnlyList<CurvePoint> PerformanceCurve = [new(30, 40), new(45, 55), new(60, 75), new(70, 90), new(80, 100)];

    public static IReadOnlyList<CurvePoint> Get(string? preset) => preset switch
    {
        Silent => SilentCurve,
        Performance => PerformanceCurve,
        _ => BalancedCurve,
    };

    /// <summary>Linear between points, flat beyond the first and last point.</summary>
    public static double Evaluate(IReadOnlyList<CurvePoint> curve, double temperatureC)
    {
        if (curve.Count == 0 || !double.IsFinite(temperatureC))
        {
            return 100;
        }

        if (temperatureC <= curve[0].TemperatureC)
        {
            return curve[0].Percent;
        }

        for (var i = 1; i < curve.Count; i++)
        {
            var (a, b) = (curve[i - 1], curve[i]);
            if (temperatureC <= b.TemperatureC)
            {
                var span = b.TemperatureC - a.TemperatureC;
                return span <= 0 ? b.Percent : a.Percent + ((b.Percent - a.Percent) * (temperatureC - a.TemperatureC) / span);
            }
        }

        return curve[^1].Percent;
    }

    public static bool IsPump(string name) => name.Contains("pump", StringComparison.OrdinalIgnoreCase);

    public static double MinimumFor(string fanName) => IsPump(fanName) ? PumpMinimumPercent : MinimumPercent;
}

/// <summary>Picks the temperatures that guard against overheating and that curves follow by default.</summary>
public static class KeyTemperatures
{
    /// <summary>CPU: the package / Tctl reading (or the hottest sensor). GPU: the core (not the hot spot, which runs well above it by design).</summary>
    public static SensorReading? Primary(HardwareReading hardware) => hardware.Kind switch
    {
        HardwareKind.Cpu => hardware.Temperatures.FirstOrDefault(s => Has(s, "Tctl") || Has(s, "Package"))
                            ?? hardware.Temperatures.Where(s => s.Value.HasValue).MaxBy(s => s.Value),
        HardwareKind.Gpu => hardware.Temperatures.FirstOrDefault(s => s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
                            ?? hardware.Temperatures.FirstOrDefault(s => !Has(s, "Hot") && !Has(s, "Memory")),
        _ => null,
    };

    public static IReadOnlyList<SensorReading> Critical(HardwareSnapshot snapshot) =>
        snapshot.Hardware.Where(h => h.Kind is HardwareKind.Cpu or HardwareKind.Gpu).Select(Primary).OfType<SensorReading>().ToList();

    /// <summary>The sensor a new curve follows: GPU fans follow the GPU, every other fan the CPU.</summary>
    public static string? DefaultSource(HardwareSnapshot snapshot, FanReading fan)
    {
        var kind = fan.HardwareKind == HardwareKind.Gpu ? HardwareKind.Gpu : HardwareKind.Cpu;
        return snapshot.Hardware.Where(h => h.Kind == kind).Select(Primary).FirstOrDefault(s => s is not null)?.Id
               ?? snapshot.Hardware.SelectMany(h => h.Temperatures).FirstOrDefault()?.Id;
    }

    private static bool Has(SensorReading sensor, string text) => sensor.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Decides every controlled fan's speed once per tick. Pure logic, so the safety rules are testable without hardware:
/// <list type="bullet">
/// <item>Software never sets a fan below 20% (a pump below 60%).</item>
/// <item>A curve whose temperature sensor stops reporting runs its fan at 100%.</item>
/// <item>If a CPU or GPU reaches 90 °C, every controlled fan runs at 100% until it is back under 80 °C.</item>
/// <item>Curves speed fans up at once but slow them down gradually, so fans don't pulse.</item>
/// </list>
/// </summary>
public sealed class FanController
{
    public const double FallPercentPerSecond = 3;

    private readonly Dictionary<string, double> _last = new(StringComparer.Ordinal);

    /// <summary>Set while the overheat override is active.</summary>
    public string? CriticalSource { get; private set; }

    /// <returns>Speed in percent per control id; null means "hand the fan back to the BIOS".</returns>
    public IReadOnlyDictionary<string, double?> Step(IReadOnlyList<FanRule> rules, HardwareSnapshot snapshot, double elapsedSeconds)
    {
        UpdateCritical(KeyTemperatures.Critical(snapshot));

        var temperatures = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var sensor in snapshot.Hardware.SelectMany(h => h.Temperatures))
        {
            if (sensor.Value is { } value && double.IsFinite(value))
            {
                temperatures.TryAdd(sensor.Id, value);
            }
        }

        var fanNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fan in snapshot.Fans)
        {
            if (fan.ControlId is not null)
            {
                fanNames.TryAdd(fan.ControlId, fan.Name);
            }
        }

        var result = new Dictionary<string, double?>(StringComparer.Ordinal);
        var ruled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            ruled.Add(rule.ControlId);
            if (rule.Mode == FanMode.Auto)
            {
                _last.Remove(rule.ControlId);
                result[rule.ControlId] = null;
                continue;
            }

            if (!fanNames.TryGetValue(rule.ControlId, out var name))
            {
                continue; // not present on this machine (right now): leave it alone
            }

            double target;
            if (CriticalSource is not null)
            {
                target = 100;
            }
            else if (rule.Mode == FanMode.Fixed)
            {
                target = rule.FixedPercent;
            }
            else if (rule.SourceSensorId is { } source && temperatures.TryGetValue(source, out var temperature))
            {
                target = FanCurves.Evaluate(FanCurves.Get(rule.Preset), temperature);
                if (_last.TryGetValue(rule.ControlId, out var previous) && target < previous)
                {
                    target = Math.Max(target, previous - (FallPercentPerSecond * Math.Max(elapsedSeconds, 0)));
                }
            }
            else
            {
                target = 100; // the curve's sensor stopped reporting
            }

            target = Math.Clamp(double.IsFinite(target) ? target : 100, FanCurves.MinimumFor(name), 100);
            _last[rule.ControlId] = target;
            result[rule.ControlId] = target;
        }

        // Fans that were controlled but have no rule any more go back to the BIOS.
        foreach (var id in _last.Keys.Where(id => !ruled.Contains(id)).ToList())
        {
            _last.Remove(id);
            result[id] = null;
        }

        return result;
    }

    private void UpdateCritical(IReadOnlyList<SensorReading> critical)
    {
        var hottest = critical.Where(s => s.Value is { } v && double.IsFinite(v)).MaxBy(s => s.Value);
        if (CriticalSource is null)
        {
            if (hottest?.Value >= FanCurves.CriticalC)
            {
                CriticalSource = $"{hottest.Name} {TemperatureText.Both(hottest.Value!.Value)}";
            }
        }
        else if (hottest?.Value < FanCurves.CriticalReleaseC)
        {
            CriticalSource = null;
        }
    }
}
