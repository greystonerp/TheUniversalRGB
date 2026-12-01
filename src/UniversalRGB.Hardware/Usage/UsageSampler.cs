using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using UniversalRGB.Core.Usage;

namespace UniversalRGB.Hardware.Usage;

/// <summary>
/// Reads how busy the PC is from the same Windows performance counters Task Manager uses (CPU, GPU engines, GPU
/// memory, disks) plus network byte counts and memory status. No administrator rights and no drivers are needed, and
/// nothing here opens or touches other processes. Call <see cref="Sample"/> about once a second; rates need two samples.
/// </summary>
public sealed partial class UsageSampler
{
    private readonly Dictionary<string, CounterSample> _previous = new(StringComparer.Ordinal);
    private (long Received, long Sent, long Ticks)? _network;

    private static readonly Lazy<double?> RamSpeed = new(ReadRamSpeed);

    public UsageSnapshot Sample()
    {
        var cpu = ReadCpu();
        var gpu = ReadGpu();
        var (ramUsed, ramTotal) = ReadMemory();
        var (down, up) = ReadNetwork();
        var pagefile = Calculate("Paging File", "% Usage");
        return new UsageSnapshot
        {
            CpuPercent = cpu.Total,
            CpuCores = cpu.Cores,
            GpuPercent = gpu.Percent,
            GpuMemoryUsedBytes = gpu.Dedicated,
            GpuSharedMemoryUsedBytes = gpu.Shared,
            GpuEncodePercent = gpu.Encode,
            GpuDecodePercent = gpu.Decode,
            RamUsedBytes = ramUsed,
            RamTotalBytes = ramTotal,
            RamSpeedMts = RamSpeed.Value,
            PagefileUsedPercent = pagefile.TryGetValue("_Total", out var pf) ? Math.Clamp(pf, 0, 100) : null,
            Disks = ReadDisks(),
            Drives = ReadDrives(),
            NetworkDownBitsPerSecond = down,
            NetworkUpBitsPerSecond = up,
            Battery = ReadBattery(),
        };
    }

    private (double? Total, IReadOnlyList<double> Cores) ReadCpu()
    {
        var values = Calculate("Processor Information", "% Processor Utility");
        double? total = values.TryGetValue("_Total", out var t) ? Math.Clamp(t, 0, 100) : null;
        var cores = values
            .Select(v => (Match: CoreName().Match(v.Key), v.Value))
            .Where(v => v.Match.Success)
            .OrderBy(v => int.Parse(v.Match.Groups[1].Value)).ThenBy(v => int.Parse(v.Match.Groups[2].Value))
            .Select(v => Math.Clamp(v.Value, 0, 100))
            .ToList();
        return (total, cores);
    }

    /// <summary>GPU use like Task Manager: per adapter, the busiest engine type (3D, copy, video, …); the busiest adapter wins.</summary>
    private (double? Percent, double? Encode, double? Decode, double? Dedicated, double? Shared) ReadGpu()
    {
        var engines = Calculate("GPU Engine", "Utilization Percentage");
        double? percent = null, encode = null, decode = null;
        if (engines.Count > 0)
        {
            var perType = engines
                .Select(e => (Match: EngineName().Match(e.Key), e.Value))
                .Where(e => e.Match.Success)
                .GroupBy(e => (Adapter: e.Match.Groups[1].Value, Type: e.Match.Groups[2].Value))
                .Select(g => (g.Key.Adapter, g.Key.Type, Sum: Math.Clamp(g.Sum(e => e.Value), 0, 100)))
                .ToList();
            percent = perType.GroupBy(e => e.Adapter).Select(g => g.Max(e => e.Sum)).DefaultIfEmpty(0).Max();
            encode = perType.Where(e => e.Type.Contains("Encode", StringComparison.OrdinalIgnoreCase)).Select(e => e.Sum).DefaultIfEmpty(0).Max();
            decode = perType.Where(e => e.Type.Contains("Decode", StringComparison.OrdinalIgnoreCase)).Select(e => e.Sum).DefaultIfEmpty(0).Max();
        }

        var dedicated = Raw("GPU Adapter Memory", "Dedicated Usage");
        var shared = Raw("GPU Adapter Memory", "Shared Usage");
        return (percent, encode, decode, dedicated.Count > 0 ? dedicated.Values.Max() : null, shared.Count > 0 ? shared.Values.Max() : null);
    }

    private IReadOnlyList<DiskUsage> ReadDisks()
    {
        var idle = Calculate("PhysicalDisk", "% Idle Time");
        var read = Calculate("PhysicalDisk", "Disk Read Bytes/sec");
        var write = Calculate("PhysicalDisk", "Disk Write Bytes/sec");
        var latency = Calculate("PhysicalDisk", "Avg. Disk sec/Transfer");
        return idle.Keys
            .Where(k => k != "_Total")
            .OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => new DiskUsage(DiskName(k), Math.Clamp(100 - idle[k], 0, 100), read.GetValueOrDefault(k), write.GetValueOrDefault(k))
            {
                LatencyMs = latency.TryGetValue(k, out var seconds) ? seconds * 1000 : null,
            })
            .ToList();
    }

    private static IReadOnlyList<DriveSpace> ReadDrives()
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => new DriveSpace(d.Name.TrimEnd('\\'), d.VolumeLabel, d.AvailableFreeSpace, d.TotalSize))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static BatteryStatus? ReadBattery()
    {
        if (!GetSystemPowerStatus(out var status) || status.BatteryFlag == 128 || status.BatteryFlag == 255 || status.BatteryLifePercent > 100)
        {
            return null;
        }

        return new BatteryStatus(
            status.BatteryLifePercent,
            Charging: (status.BatteryFlag & 8) != 0,
            PluggedIn: status.AcLineStatus == 1,
            Remaining: status.BatteryLifeTime == uint.MaxValue ? null : TimeSpan.FromSeconds(status.BatteryLifeTime));
    }

    /// <summary>Configured memory speed in MT/s, read once from Windows (WMI).</summary>
    private static double? ReadRamSpeed()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
            var speeds = searcher.Get().Cast<System.Management.ManagementObject>()
                .Select(m => Convert.ToDouble(m["ConfiguredClockSpeed"] ?? m["Speed"] ?? 0, System.Globalization.CultureInfo.InvariantCulture))
                .Where(v => v > 0)
                .ToList();
            return speeds.Count > 0 ? speeds.Max() : null;
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>"0 C:" → "Disk 0 (C:)".</summary>
    internal static string DiskName(string instance)
    {
        var space = instance.IndexOf(' ');
        return space > 0 ? $"Disk {instance[..space]} ({instance[(space + 1)..]})" : $"Disk {instance}";
    }

    private static (double Used, double Total) ReadMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (status.TotalPhys - status.AvailPhys, status.TotalPhys) : (0, 0);
    }

    private (double? Down, double? Up) ReadNetwork()
    {
        long received = 0, sent = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var stats = nic.GetIPStatistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
        }
        catch (NetworkInformationException)
        {
            return (null, null);
        }

        var now = Stopwatch.GetTimestamp();
        var previous = _network;
        _network = (received, sent, now);
        if (previous is not { } p)
        {
            return (null, null);
        }

        var seconds = (now - p.Ticks) / (double)Stopwatch.Frequency;
        if (seconds <= 0)
        {
            return (null, null);
        }

        return (Math.Max(0, received - p.Received) * 8 / seconds, Math.Max(0, sent - p.Sent) * 8 / seconds);
    }

    /// <summary>Reads every instance of a counter at once and turns it into a value using the previous reading.</summary>
    private Dictionary<string, double> Calculate(string category, string counter)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (instance, sample) in ReadSamples(category, counter))
        {
            var key = category + "|" + counter + "|" + instance;
            if (_previous.TryGetValue(key, out var old))
            {
                try
                {
                    result[instance] = CounterSample.Calculate(old, sample);
                }
                catch (InvalidOperationException)
                {
                }
            }

            _previous[key] = sample;
        }

        return result;
    }

    private static Dictionary<string, double> Raw(string category, string counter) =>
        ReadSamples(category, counter).ToDictionary(s => s.Instance, s => (double)s.Sample.RawValue, StringComparer.Ordinal);

    private static IEnumerable<(string Instance, CounterSample Sample)> ReadSamples(string category, string counter)
    {
        InstanceDataCollection? data;
        try
        {
            data = new PerformanceCounterCategory(category).ReadCategory()[counter];
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or FormatException)
        {
            yield break;
        }

        if (data is null)
        {
            yield break;
        }

        foreach (InstanceData instance in data.Values)
        {
            yield return (instance.InstanceName, instance.Sample);
        }
    }

    [GeneratedRegex(@"^(\d+),(\d+)$")]
    private static partial Regex CoreName();

    [GeneratedRegex(@"(luid_0x[0-9a-fA-F]+_0x[0-9a-fA-F]+)_phys_\d+_eng_\d+_engtype_(.+)$")]
    private static partial Regex EngineName();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);
}
