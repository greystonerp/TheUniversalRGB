using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Usage;
using UniversalRGB.Desktop.Services;

namespace UniversalRGB.Desktop.ViewModels;

/// <summary>The Usage tab: live CPU, GPU, RAM, FPS, ping, frame performance, disks, network, battery and every sensor.</summary>
public sealed partial class UsageViewModel : ObservableObject
{
    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

    private readonly UsageMonitor _usage;
    private readonly ControlCenter _center;
    private readonly Action<string> _navigate;
    private IDisposable? _lease;

    [ObservableProperty] private string _cpuValue = "—";
    [ObservableProperty] private string _cpuSub = "";
    [ObservableProperty] private double?[]? _cpuHistory;
    [ObservableProperty] private string _gpuValue = "—";
    [ObservableProperty] private string _gpuSub = "";
    [ObservableProperty] private double?[]? _gpuHistory;
    [ObservableProperty] private string _ramValue = "—";
    [ObservableProperty] private string _ramSub = "";
    [ObservableProperty] private double?[]? _ramHistory;
    [ObservableProperty] private string _fpsValue = "—";
    [ObservableProperty] private string _fpsSub = "";
    [ObservableProperty] private double?[]? _fpsHistory;
    [ObservableProperty] private string _pingValue = "—";
    [ObservableProperty] private string _pingSub = "";
    [ObservableProperty] private double?[]? _pingHistory;
    [ObservableProperty] private string _downText = "—";
    [ObservableProperty] private string _upText = "—";
    [ObservableProperty] private string _jitterText = "—";
    [ObservableProperty] private string _lossText = "—";

    [ObservableProperty] private string _frameAvg = "—";
    [ObservableProperty] private string _frameMinMax = "—";
    [ObservableProperty] private string _frameLow1 = "—";
    [ObservableProperty] private string _frameLow01 = "—";
    [ObservableProperty] private string _frameTime = "—";
    [ObservableProperty] private string _frameStutters = "—";
    [ObservableProperty] private string _frameApi = "";
    [ObservableProperty] private double?[]? _frameTimeHistory;

    [ObservableProperty] private string _ramSpeedText = "—";
    [ObservableProperty] private string _pagefileText = "—";
    [ObservableProperty] private string _vramText = "—";
    [ObservableProperty] private string _sharedGpuText = "—";
    [ObservableProperty] private string _encodeText = "—";
    [ObservableProperty] private string _decodeText = "—";
    [ObservableProperty] private string _gpuPowerText = "—";
    [ObservableProperty] private string _cpuPowerText = "—";

    [ObservableProperty] private bool _hasBattery;
    [ObservableProperty] private string _batteryText = "";

    public UsageViewModel(ControlCenter center, UsageMonitor usage, OverlayService overlay, Action<string> navigate)
    {
        _center = center;
        _usage = usage;
        _navigate = navigate;
        Overlay = overlay;
        usage.Updated += (_, _) => Refresh();
        usage.Hardware.PropertyChanged += OnHardwareChanged;
        overlay.PropertyChanged += OnOverlayChanged;
    }

    public OverlayService Overlay { get; }

    public ObservableCollection<BarViewModel> Cores { get; } = [];

    public ObservableCollection<BarViewModel> Disks { get; } = [];

    public ObservableCollection<BarViewModel> Drives { get; } = [];

    public ObservableCollection<SensorGroupViewModel> SensorGroups { get; } = [];

    public bool HardwareOff => !_usage.Hardware.IsRunning;

    public bool HasSensors => SensorGroups.Count > 0;

    public string PingHost
    {
        get => _center.Services.Settings.PingHost;
        set
        {
            var host = (value ?? "").Trim();
            if (host.Length == 0 || host == _center.Services.Settings.PingHost)
            {
                return;
            }

            _center.Services.Settings.PingHost = host;
            _center.Services.SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OverlayOn
    {
        get => Overlay.IsEnabled;
        set => Overlay.SetEnabled(value);
    }

    public string HotkeyHint => Overlay.HotkeyAvailable
        ? $"Toggle it anywhere with {OverlayService.HotkeyText}."
        : $"{OverlayService.HotkeyText} is taken by another app, so use this switch or the tray menu.";

    public string? HiddenText => Overlay.HiddenReason;

    /// <summary>Samples only while the tab is open (the overlay keeps its own lease).</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            _lease ??= _usage.Acquire();
        }
        else
        {
            _lease?.Dispose();
            _lease = null;
        }
    }

    [RelayCommand]
    private Task StartMonitor() => _usage.Hardware.StartAsync();

    [RelayCommand]
    private void OpenOverlaySettings() => _navigate("overlay");

    private void Refresh()
    {
        var s = _usage.Snapshot;
        if (s is null)
        {
            return;
        }

        CpuValue = UsageFormat.Percent(s.CpuPercent);
        CpuSub = Join(_usage.CpuTemperature is { } ct ? TemperatureText.Both(ct) : null, _usage.CpuClockMhz is { } cc ? $"{cc:0} MHz" : null,
            s.CpuCores.Count > 0 && _usage.CpuClockMhz is null ? $"{s.CpuCores.Count} threads" : null);
        CpuHistory = _usage.CpuHistory.ToArray();

        GpuValue = UsageFormat.Percent(s.GpuPercent);
        GpuSub = Join(_usage.GpuTemperature is { } gt ? TemperatureText.Both(gt) : null, _usage.GpuClockMhz is { } gc ? $"{gc:0} MHz" : null);
        GpuHistory = _usage.GpuHistory.ToArray();

        RamValue = UsageFormat.Percent(s.RamPercent);
        RamSub = s.RamTotalBytes > 0 ? $"{UsageFormat.Bytes(s.RamUsedBytes)} of {UsageFormat.Bytes(s.RamTotalBytes)}" : "";
        RamHistory = _usage.RamHistory.ToArray();

        var frames = _usage.Frames;
        FpsValue = _usage.Fps is { } fps ? fps.ToString("0", Culture) : "—";
        FpsSub = _usage.FpsProcess ?? (HardwareOff ? "needs the hardware monitor" : "the app in front isn't drawing with DirectX");
        FpsHistory = _usage.FpsHistory.ToArray();
        FrameAvg = frames is null ? "—" : frames.AverageFps.ToString("0", Culture);
        FrameMinMax = frames is null ? "—" : $"{frames.MinFps:0} / {frames.MaxFps:0}";
        FrameLow1 = frames is null ? "—" : frames.Low1Fps.ToString("0", Culture);
        FrameLow01 = frames is null ? "—" : frames.Low01Fps.ToString("0", Culture);
        FrameTime = frames is null ? "—" : $"{frames.FrameTimeMs:0.00} ms";
        FrameStutters = frames is null ? "—" : frames.Stutters.ToString(Culture);
        FrameApi = frames?.Api ?? "";
        FrameTimeHistory = _usage.FrameTimeHistory.ToArray();

        PingValue = s.PingMs is { } ping ? $"{ping:0} ms" : "—";
        PingSub = s.PingMs is null ? $"{_usage.PingHost} didn't answer" : _usage.PingHost;
        PingHistory = _usage.PingHistory.ToArray();
        JitterText = s.JitterMs is { } jitter ? $"{jitter:0.0} ms" : "—";
        LossText = s.PacketLossPercent is { } loss ? $"{loss:0}%" : "—";

        DownText = s.NetworkDownBitsPerSecond is { } down ? UsageFormat.Bits(down) : "—";
        UpText = s.NetworkUpBitsPerSecond is { } up ? UsageFormat.Bits(up) : "—";

        RamSpeedText = s.RamSpeedMts is { } mts ? $"{mts:0} MT/s" : "—";
        PagefileText = s.PagefileUsedPercent is { } pf ? $"{pf:0}%" : "—";
        VramText = s.GpuMemoryUsedBytes is { } vram ? UsageFormat.Bytes(vram) + (_usage.VramTotalBytes is { } total ? " of " + UsageFormat.Bytes(total) : "") : "—";
        SharedGpuText = s.GpuSharedMemoryUsedBytes is { } shared ? UsageFormat.Bytes(shared) : "—";
        EncodeText = UsageFormat.Percent(s.GpuEncodePercent);
        DecodeText = UsageFormat.Percent(s.GpuDecodePercent);
        GpuPowerText = _usage.GpuPowerW is { } gw ? $"{gw:0} W" : "—";
        CpuPowerText = _usage.CpuPowerW is { } cw ? $"{cw:0} W" : "—";

        HasBattery = s.Battery is not null;
        BatteryText = s.Battery is { } b
            ? Join($"{b.Percent:0}%", b.Charging ? "charging" : b.PluggedIn ? "plugged in" : "on battery",
                b.Remaining is { } left ? $"{(int)left.TotalHours} h {left.Minutes} min left" : null)
            : "";

        Sync(Cores, s.CpuCores.Select((v, i) => ($"Thread {i + 1}", v, "")).ToList());
        Sync(Disks, s.Disks.Select(d => (d.Name, d.ActivePercent,
            Join($"read {UsageFormat.Rate(d.ReadBytesPerSecond)}", $"write {UsageFormat.Rate(d.WriteBytesPerSecond)}", d.LatencyMs is { } ms ? $"{ms:0.0} ms" : null))).ToList());
        Sync(Drives, s.Drives.Select(d => ($"{d.Name} {d.Label}".Trim(), d.UsedPercent, $"{UsageFormat.Bytes(d.FreeBytes)} free of {UsageFormat.Bytes(d.TotalBytes)}")).ToList());
        SyncSensors(_usage.Hardware.Snapshot);
    }

    private void SyncSensors(HardwareSnapshot? snapshot)
    {
        var groups = snapshot?.Hardware
            .Select(h => (h.Id, h.Name, Rows: h.Temperatures.Where(t => t.Value.HasValue).Select(t => (t.Id, t.Name, Text: TemperatureText.Both(t.Value!.Value)))
                .Concat(h.Sensors.Select(v => (v.Id, $"{v.Name} ({Friendly(v.Type)})", Text: Format(v))))
                .ToList()))
            .Where(g => g.Rows.Count > 0)
            .ToList() ?? [];

        for (var i = SensorGroups.Count - 1; i >= 0; i--)
        {
            if (groups.All(g => g.Id != SensorGroups[i].Id))
            {
                SensorGroups.RemoveAt(i);
            }
        }

        foreach (var group in groups)
        {
            var target = SensorGroups.FirstOrDefault(g => g.Id == group.Id);
            if (target is null)
            {
                SensorGroups.Add(target = new SensorGroupViewModel(group.Id, group.Name));
            }

            target.Update(group.Rows);
        }

        OnPropertyChanged(nameof(HasSensors));
    }

    private static string Friendly(string type) => type switch
    {
        "SmallData" or "Data" => "memory",
        "Throughput" => "speed",
        "Load" => "load",
        "Clock" => "clock",
        "Power" => "power",
        "Voltage" => "voltage",
        "Current" => "current",
        "Level" => "level",
        "Factor" => "factor",
        "Frequency" => "frequency",
        _ => type.ToLowerInvariant(),
    };

    private static string Format(SensorValue v) => v.Unit switch
    {
        "B/s" => UsageFormat.Rate(v.Value),
        "V" => v.Value.ToString("0.000", Culture) + " V",
        "%" => v.Value.ToString("0.#", Culture) + "%",
        "" => v.Value.ToString("0.##", Culture),
        _ => v.Value.ToString(v.Value >= 100 ? "0" : "0.#", Culture) + " " + v.Unit,
    };

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    private static void Sync(ObservableCollection<BarViewModel> target, IReadOnlyList<(string Name, double Percent, string Detail)> source)
    {
        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }

        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count && target[i].Name == source[i].Name)
            {
                target[i].Update(source[i].Percent, source[i].Detail);
            }
            else if (i < target.Count)
            {
                target[i] = new BarViewModel(source[i].Name, source[i].Percent, source[i].Detail);
            }
            else
            {
                target.Add(new BarViewModel(source[i].Name, source[i].Percent, source[i].Detail));
            }
        }
    }

    private void OnHardwareChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HardwareMonitor.State))
        {
            OnPropertyChanged(nameof(HardwareOff));
        }
    }

    private void OnOverlayChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OverlayService.IsEnabled):
                OnPropertyChanged(nameof(OverlayOn));
                break;
            case nameof(OverlayService.HotkeyAvailable):
                OnPropertyChanged(nameof(HotkeyHint));
                break;
            case nameof(OverlayService.HiddenReason):
                OnPropertyChanged(nameof(HiddenText));
                break;
        }
    }
}

public sealed partial class BarViewModel : ObservableObject
{
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _detail;

    public BarViewModel(string name, double percent, string detail)
    {
        Name = name;
        _percent = percent;
        _detail = detail;
    }

    public string Name { get; }

    public string PercentText => UsageFormat.Percent(Percent);

    public GridLength Filled => new(Math.Max(Percent, 0.001), GridUnitType.Star);

    public GridLength Rest => new(Math.Max(100 - Percent, 0.001), GridUnitType.Star);

    public bool HasDetail => Detail.Length > 0;

    public void Update(double percent, string detail)
    {
        Percent = percent;
        Detail = detail;
    }

    partial void OnPercentChanged(double value)
    {
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(Filled));
        OnPropertyChanged(nameof(Rest));
    }

    partial void OnDetailChanged(string value) => OnPropertyChanged(nameof(HasDetail));
}

public sealed partial class SensorRowViewModel(string id, string name) : ObservableObject
{
    [ObservableProperty] private string _value = "";

    public string Id { get; } = id;

    public string Name { get; } = name;
}

public sealed class SensorGroupViewModel(string id, string name)
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    public ObservableCollection<SensorRowViewModel> Rows { get; } = [];

    public void Update(IReadOnlyList<(string Id, string Name, string Text)> rows)
    {
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (rows.All(r => r.Id != Rows[i].Id))
            {
                Rows.RemoveAt(i);
            }
        }

        foreach (var row in rows)
        {
            var target = Rows.FirstOrDefault(r => r.Id == row.Id);
            if (target is null)
            {
                Rows.Add(target = new SensorRowViewModel(row.Id, row.Name));
            }

            target.Value = row.Text;
        }
    }
}
