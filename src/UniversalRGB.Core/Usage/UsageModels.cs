using System.Globalization;

namespace UniversalRGB.Core.Usage;

public sealed record DiskUsage(string Name, double ActivePercent, double ReadBytesPerSecond, double WriteBytesPerSecond)
{
    /// <summary>Average time per read or write, in milliseconds.</summary>
    public double? LatencyMs { get; init; }
}

public sealed record DriveSpace(string Name, string Label, double FreeBytes, double TotalBytes)
{
    public double UsedPercent => TotalBytes > 0 ? (TotalBytes - FreeBytes) / TotalBytes * 100 : 0;
}

public sealed record BatteryStatus(double Percent, bool Charging, bool PluggedIn, TimeSpan? Remaining);

/// <summary>One reading of how busy the PC is (the same counters Task Manager uses; no administrator rights needed).</summary>
public sealed record UsageSnapshot
{
    public double? CpuPercent { get; init; }

    public IReadOnlyList<double> CpuCores { get; init; } = [];

    public double? GpuPercent { get; init; }

    public double? GpuMemoryUsedBytes { get; init; }

    public double RamUsedBytes { get; init; }

    public double RamTotalBytes { get; init; }

    public IReadOnlyList<DiskUsage> Disks { get; init; } = [];

    public double? NetworkDownBitsPerSecond { get; init; }

    public double? NetworkUpBitsPerSecond { get; init; }

    /// <summary>Round trip to the ping host in milliseconds, or null when it did not answer.</summary>
    public double? PingMs { get; init; }

    /// <summary>Variation between consecutive pings over the last 30 s, in milliseconds.</summary>
    public double? JitterMs { get; init; }

    /// <summary>Share of pings over the last 30 s that got no answer.</summary>
    public double? PacketLossPercent { get; init; }

    public double? GpuSharedMemoryUsedBytes { get; init; }

    /// <summary>Video encoder and decoder use (busiest adapter).</summary>
    public double? GpuEncodePercent { get; init; }

    public double? GpuDecodePercent { get; init; }

    public double? PagefileUsedPercent { get; init; }

    /// <summary>Memory speed in MT/s, when Windows reports it.</summary>
    public double? RamSpeedMts { get; init; }

    public IReadOnlyList<DriveSpace> Drives { get; init; } = [];

    /// <summary>Null on PCs without a battery.</summary>
    public BatteryStatus? Battery { get; init; }

    public double RamPercent => RamTotalBytes > 0 ? RamUsedBytes / RamTotalBytes * 100 : 0;
}

/// <summary>Jitter and packet loss from a run of pings (null entries are pings that got no answer).</summary>
public static class NetworkQuality
{
    public static (double? JitterMs, double? LossPercent) From(IReadOnlyList<double?> pings)
    {
        if (pings.Count == 0)
        {
            return (null, null);
        }

        var loss = pings.Count(p => p is null) * 100.0 / pings.Count;
        var answered = pings.Where(p => p is not null).Select(p => p!.Value).ToList();
        double? jitter = answered.Count < 2 ? null : answered.Zip(answered.Skip(1), (a, b) => Math.Abs(b - a)).Average();
        return (jitter, loss);
    }
}

/// <summary>The last <see cref="Capacity"/> values of a reading, oldest first (for the live graphs).</summary>
public sealed class RollingSeries
{
    private readonly double?[] _values;
    private int _next;
    private int _count;

    public RollingSeries(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _values = new double?[capacity];
    }

    public int Capacity => _values.Length;

    public double? Latest => _count == 0 ? null : _values[(_next - 1 + _values.Length) % _values.Length];

    public void Add(double? value)
    {
        _values[_next] = value;
        _next = (_next + 1) % _values.Length;
        _count = Math.Min(_count + 1, _values.Length);
    }

    public double?[] ToArray()
    {
        var result = new double?[_count];
        var start = (_next - _count + _values.Length) % _values.Length;
        for (var i = 0; i < _count; i++)
        {
            result[i] = _values[(start + i) % _values.Length];
        }

        return result;
    }
}

public static class UsageFormat
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];
    private static readonly string[] BitUnits = ["bps", "Kbps", "Mbps", "Gbps"];

    public static string Bytes(double bytes) => Scale(bytes, 1024, ByteUnits);

    public static string Rate(double bytesPerSecond) => Scale(bytesPerSecond, 1024, ByteUnits) + "/s";

    public static string Bits(double bitsPerSecond) => Scale(bitsPerSecond, 1000, BitUnits);

    public static string Percent(double? value) => value is { } v ? string.Create(CultureInfo.CurrentCulture, $"{v:0}%") : "—";

    private static string Scale(double value, double step, string[] units)
    {
        var unit = 0;
        while (Math.Abs(value) >= step && unit < units.Length - 1)
        {
            value /= step;
            unit++;
        }

        var format = unit == 0 || value >= 100 ? "0" : value >= 10 ? "0.#" : "0.##";
        return value.ToString(format, CultureInfo.CurrentCulture) + " " + units[unit];
    }
}
