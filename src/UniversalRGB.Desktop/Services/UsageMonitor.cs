using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Core.Storage;
using UniversalRGB.Core.Usage;
using UniversalRGB.Hardware.Usage;

namespace UniversalRGB.Desktop.Services;

/// <summary>
/// Live usage for the Usage tab and the overlay: CPU, GPU, RAM, disks and network from Windows' counters, ping, and
/// (when the hardware helper runs) temperatures and the frame rate. It only samples while someone is looking.
/// </summary>
public sealed partial class UsageMonitor : ObservableObject, IDisposable
{
    public const int HistoryLength = 60;

    private readonly UsageSampler _sampler = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly AppSettings _settings;
    private readonly HardwareMonitor _hardware;
    private readonly IAppLog _log;
    private int _users;
    private bool _busy;
    private bool _warned;

    [ObservableProperty] private UsageSnapshot? _snapshot;

    public UsageMonitor(AppSettings settings, HardwareMonitor hardware, IAppLog log)
    {
        _settings = settings;
        _hardware = hardware;
        _log = log;
        _timer.Tick += async (_, _) => await TickAsync();
    }

    public event EventHandler? Updated;

    public RollingSeries CpuHistory { get; } = new(HistoryLength);

    public RollingSeries GpuHistory { get; } = new(HistoryLength);

    public RollingSeries RamHistory { get; } = new(HistoryLength);

    public RollingSeries FpsHistory { get; } = new(HistoryLength);

    public RollingSeries PingHistory { get; } = new(HistoryLength);

    public RollingSeries FrameTimeHistory { get; } = new(HistoryLength);

    public HardwareMonitor Hardware => _hardware;

    public string PingHost => _settings.PingHost;

    public double? CpuTemperature => Primary(HardwareKind.Cpu);

    public double? GpuTemperature => Primary(HardwareKind.Gpu);

    public double? Fps => _hardware.Snapshot?.Fps;

    public string? FpsProcess => _hardware.Snapshot?.FpsProcess;

    public FrameStats? Frames => _hardware.Snapshot?.Frames;

    public double? GpuHotSpot => Temperature(HardwareKind.Gpu, "Hot Spot");

    public double? CpuClockMhz => Sensors(HardwareKind.Cpu, "Clock").Where(s => s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase)).Select(s => (double?)s.Value).Max();

    public double? CpuPowerW => Sensor(HardwareKind.Cpu, "Power", "Package") ?? Sensors(HardwareKind.Cpu, "Power").Select(s => (double?)s.Value).FirstOrDefault();

    public double? GpuClockMhz => Sensor(HardwareKind.Gpu, "Clock", "Core");

    public double? GpuMemoryClockMhz => Sensor(HardwareKind.Gpu, "Clock", "Memory");

    public double? GpuPowerW => Sensor(HardwareKind.Gpu, "Power", "Package") ?? Sensors(HardwareKind.Gpu, "Power").Select(s => (double?)s.Value).FirstOrDefault();

    /// <summary>Video memory size in bytes, when the GPU reports it.</summary>
    public double? VramTotalBytes => Sensor(HardwareKind.Gpu, "SmallData", "Memory Total") * 1024 * 1024;

    /// <summary>Refresh rate of the readings (Overlay page setting).</summary>
    public void SetInterval(int milliseconds) => _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 250, 5000));

    private IEnumerable<SensorValue> Sensors(HardwareKind kind, string type) =>
        _hardware.Snapshot?.Hardware.Where(h => h.Kind == kind).SelectMany(h => h.Sensors).Where(s => s.Type == type) ?? [];

    private double? Sensor(HardwareKind kind, string type, string nameContains) =>
        Sensors(kind, type).Where(s => s.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase)).Select(s => (double?)s.Value).FirstOrDefault();

    private double? Temperature(HardwareKind kind, string nameContains) =>
        _hardware.Snapshot?.Hardware.Where(h => h.Kind == kind).SelectMany(h => h.Temperatures)
            .FirstOrDefault(t => t.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>Keeps sampling while the returned lease is alive (the Usage tab is open or the overlay is shown).</summary>
    public IDisposable Acquire()
    {
        if (_users++ == 0)
        {
            _timer.Start();
            _ = TickAsync();
        }

        return new Lease(this);
    }

    public void Dispose() => _timer.Stop();

    private void Release()
    {
        if (--_users <= 0)
        {
            _users = 0;
            _timer.Stop();
        }
    }

    private double? Primary(HardwareKind kind) =>
        _hardware.Snapshot?.Hardware.Where(h => h.Kind == kind).Select(KeyTemperatures.Primary).FirstOrDefault(s => s is not null)?.Value;

    private async Task TickAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            var sample = Task.Run(_sampler.Sample);
            var ping = PingProbe.RoundTripAsync(_settings.PingHost);
            await Task.WhenAll(sample, ping);
            PingHistory.Add(ping.Result);
            var (jitter, loss) = NetworkQuality.From(PingHistory.ToArray().TakeLast(30).ToList());
            var snapshot = sample.Result with { PingMs = ping.Result, JitterMs = jitter, PacketLossPercent = loss };
            Snapshot = snapshot;
            CpuHistory.Add(snapshot.CpuPercent);
            GpuHistory.Add(snapshot.GpuPercent);
            RamHistory.Add(snapshot.RamPercent);
            FpsHistory.Add(Fps);
            FrameTimeHistory.Add(Frames?.FrameTimeMs);
            Updated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (!_warned)
            {
                _warned = true;
                _log.Warn("Reading usage counters failed.", ex);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private sealed class Lease(UsageMonitor owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.Release();
            }
        }
    }
}
