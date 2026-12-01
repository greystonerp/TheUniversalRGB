using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniversalRGB.Core.Cooling;

[JsonConverter(typeof(JsonStringEnumConverter<FanMode>))]
public enum FanMode
{
    /// <summary>The BIOS controls the fan (nothing is changed).</summary>
    Auto,
    Fixed,
    Curve,
}

public sealed record CurvePoint(double TemperatureC, double Percent);

/// <summary>How one fan header is driven. Saved in settings and sent to the hardware helper.</summary>
public sealed record FanRule
{
    /// <summary>The fan's control identifier (a LibreHardwareMonitor identifier such as "/lpc/nct6798d/0/control/1").</summary>
    public required string ControlId { get; init; }

    public FanMode Mode { get; init; }

    public double FixedPercent { get; init; } = 60;

    public string Preset { get; init; } = FanCurves.Balanced;

    /// <summary>The temperature sensor a curve follows.</summary>
    public string? SourceSensorId { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<HardwareKind>))]
public enum HardwareKind
{
    Cpu,
    Gpu,
    Motherboard,
    Storage,
    Memory,
    Controller,
    Other,
}

public sealed record SensorReading(string Id, string Name, double? Value, double? Max);

/// <summary>Any other sensor: clocks (MHz), power (W), voltage (V), load (%), data (GB/MB), throughput (B/s), …</summary>
public sealed record SensorValue(string Id, string Name, string Type, double Value, string Unit);

public sealed record HardwareReading(string Id, string Name, HardwareKind Kind, IReadOnlyList<SensorReading> Temperatures)
{
    /// <summary>The temperature at which the device itself starts warning (NVMe drives report it).</summary>
    public double? WarningC { get; init; }

    /// <summary>The device's own critical temperature, when it reports one.</summary>
    public double? CriticalC { get; init; }

    /// <summary>Clocks, power, voltages, loads and other non-temperature sensors.</summary>
    public IReadOnlyList<SensorValue> Sensors { get; init; } = [];
}

public sealed record FanReading
{
    /// <summary>The speed sensor's identifier (or the control's, for fans without a speed sensor).</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string HardwareName { get; init; }

    public HardwareKind HardwareKind { get; init; }

    public double? Rpm { get; init; }

    /// <summary>Set when this fan's speed can be changed.</summary>
    public string? ControlId { get; init; }

    /// <summary>The speed the fan is currently driven at, in percent.</summary>
    public double? DutyPercent { get; init; }

    public bool SoftwareControlled { get; init; }
}

/// <summary>One reading of every temperature and fan, sent by the helper about once a second.</summary>
public sealed record HardwareSnapshot
{
    public IReadOnlyList<HardwareReading> Hardware { get; init; } = [];

    public IReadOnlyList<FanReading> Fans { get; init; } = [];

    /// <summary>Set while the overheat override runs every controlled fan at 100% (e.g. "CPU Core (Tctl/Tdie) 91 °C").</summary>
    public string? CriticalSource { get; init; }

    /// <summary>Frames per second of the app in front, when it draws with DirectX.</summary>
    public double? Fps { get; init; }

    /// <summary>The app the frame rate belongs to (process name).</summary>
    public string? FpsProcess { get; init; }

    /// <summary>Full frame statistics of the app in front (average, lows, frame time, stutters, API).</summary>
    public Usage.FrameStats? Frames { get; init; }
}

/// <summary>A line of the app ↔ helper protocol (newline-delimited JSON over a named pipe).</summary>
public sealed record HostMessage
{
    public const string RulesType = "rules";
    public const string ExitType = "exit";
    public const string SnapshotType = "snapshot";

    public string Type { get; init; } = "";

    public IReadOnlyList<FanRule>? Rules { get; init; }

    public HardwareSnapshot? Snapshot { get; init; }
}

public static class HostProtocol
{
    /// <summary>Starts the EXE as the hardware helper instead of the app.</summary>
    public const string Argument = "--hardware-host";

    public const int MaxMessageLength = 4 * 1024 * 1024;

    public const int MaxRules = 64;

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>One pipe per Windows user; the elevated helper runs as the same user, so both sides agree on it.</summary>
    public static string PipeName(string userSid) => "UniversalRGB.Hardware." + userSid;

    public static string Serialize(HostMessage message) => JsonSerializer.Serialize(message, Options);

    public static HostMessage? Parse(string line)
    {
        if (line.Length > MaxMessageLength)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HostMessage>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Drops malformed rules, duplicates and anything beyond <see cref="MaxRules"/>.</summary>
    public static IReadOnlyList<FanRule> Sanitize(IReadOnlyList<FanRule>? rules) =>
        (rules ?? [])
        .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.ControlId) && Enum.IsDefined(r.Mode))
        .GroupBy(r => r.ControlId, StringComparer.Ordinal)
        .Select(g => g.Last() with { FixedPercent = double.IsFinite(g.Last().FixedPercent) ? Math.Clamp(g.Last().FixedPercent, 0, 100) : 100 })
        .Take(MaxRules)
        .ToList();
}
