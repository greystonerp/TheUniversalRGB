using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Devices;
using UniversalRGB.Core.Usage;
using UniversalRGB.Desktop.Services;

namespace UniversalRGB.Desktop.ViewModels;

/// <summary>One metric on the overlay, as text plus an optional 0-1 level (bars, gauges) and history (graphs).</summary>
public sealed record OverlayReading(string Key, string Label, string Value, double? Level, string Extra1, string Extra2, double?[]? History, double HistoryMax);

/// <summary>Turns the live readings into overlay metrics, honoring the chosen temperature units.</summary>
public static class OverlayReadings
{
    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;

    public static OverlayReading Read(string key, UsageMonitor u, OverlayConfig c)
    {
        var s = u.Snapshot;
        var f = u.Frames;
        string T(double? celsius) => celsius is { } v ? Temp(v, c.TemperatureUnits) : "—";
        string N(double? value, string format, string unit = "") => value is { } v ? v.ToString(format, Culture) + unit : "—";
        double? Level(double? value, double max) => value is { } v && max > 0 ? Math.Clamp(v / max, 0, 1) : null;

        return key switch
        {
            "FPS" => new(key, "FPS", N(u.Fps, "0"), Level(u.Fps, Math.Max(60, f?.MaxFps ?? 0)),
                f is null ? "" : $"1%: {f.Low1Fps:0}", f is null ? "" : $"{f.FrameTimeMs:0.00} ms", u.FpsHistory.ToArray(), 0),
            "FPS Average" => new(key, "AVG FPS", N(f?.AverageFps, "0"), Level(f?.AverageFps, Math.Max(60, f?.MaxFps ?? 0)), f is null ? "" : $"min {f.MinFps:0}", f is null ? "" : $"max {f.MaxFps:0}", null, 0),
            "1% Low" => new(key, "1% LOW", N(f?.Low1Fps, "0"), Level(f?.Low1Fps, Math.Max(60, f?.MaxFps ?? 0)), "", "", null, 0),
            "0.1% Low" => new(key, "0.1% LOW", N(f?.Low01Fps, "0"), Level(f?.Low01Fps, Math.Max(60, f?.MaxFps ?? 0)), "", "", null, 0),
            "Frametime" => new(key, "FRAMETIME", N(f?.FrameTimeMs, "0.00", " ms"), Level(f?.FrameTimeMs, 33.3), f?.Api ?? "", "", u.FrameTimeHistory.ToArray(), 0),
            "Stutters" => new(key, "STUTTERS", f is null ? "—" : f.Stutters.ToString(Culture), Level(f?.Stutters, 20), "last 10 s", "", null, 0),

            "GPU" => new(key, "GPU", Pct(s?.GpuPercent), Level(s?.GpuPercent, 100), T(u.GpuTemperature), N(u.GpuClockMhz, "0", " MHz"), u.GpuHistory.ToArray(), 100),
            "GPU Temp" => new(key, "GPU TEMP", T(u.GpuTemperature), Level(u.GpuTemperature, 100), "", "", null, 0),
            "GPU Hot Spot" => new(key, "HOT SPOT", T(u.GpuHotSpot), Level(u.GpuHotSpot, 110), "", "", null, 0),
            "GPU Clock" => new(key, "GPU CLOCK", N(u.GpuClockMhz, "0", " MHz"), Level(u.GpuClockMhz, 3000), "", "", null, 0),
            "GPU Memory Clock" => new(key, "MEM CLOCK", N(u.GpuMemoryClockMhz, "0", " MHz"), Level(u.GpuMemoryClockMhz, 12000), "", "", null, 0),
            "GPU Power" => new(key, "GPU POWER", N(u.GpuPowerW, "0", " W"), Level(u.GpuPowerW, 450), "", "", null, 0),
            "VRAM" => Vram(key, s, u),

            "CPU" => new(key, "CPU", Pct(s?.CpuPercent), Level(s?.CpuPercent, 100), T(u.CpuTemperature), N(u.CpuClockMhz, "0", " MHz"), u.CpuHistory.ToArray(), 100),
            "CPU Temp" => new(key, "CPU TEMP", T(u.CpuTemperature), Level(u.CpuTemperature, 100), "", "", null, 0),
            "CPU Clock" => new(key, "CPU CLOCK", N(u.CpuClockMhz, "0", " MHz"), Level(u.CpuClockMhz, 6000), "", "", null, 0),
            "CPU Power" => new(key, "CPU POWER", N(u.CpuPowerW, "0", " W"), Level(u.CpuPowerW, 250), "", "", null, 0),

            "RAM" => new(key, "RAM", s is null ? "—" : Pct(s.RamPercent), s is null ? null : s.RamPercent / 100,
                s is null ? "" : UsageFormat.Bytes(s.RamUsedBytes), s?.RamSpeedMts is { } mts ? $"{mts:0} MT/s" : "", u.RamHistory.ToArray(), 100),
            "Temperature" => new(key, "CPU/GPU", Pair(u.CpuTemperature, u.GpuTemperature, c.TemperatureUnits),
                Level(Math.Max(u.CpuTemperature ?? 0, u.GpuTemperature ?? 0), 100), "", "", null, 0),

            "Ping" => new(key, "PING", N(s?.PingMs, "0", " ms"), Level(s?.PingMs, 150), s?.JitterMs is { } j ? $"±{j:0} ms" : "", s?.PacketLossPercent is { } l ? $"{l:0}% loss" : "", u.PingHistory.ToArray(), 0),
            "Jitter" => new(key, "JITTER", N(s?.JitterMs, "0.0", " ms"), Level(s?.JitterMs, 30), "", "", null, 0),
            "Packet Loss" => new(key, "LOSS", N(s?.PacketLossPercent, "0", "%"), Level(s?.PacketLossPercent, 10), "", "", null, 0),
            "Download" => new(key, "DOWN", s?.NetworkDownBitsPerSecond is { } d ? UsageFormat.Bits(d) : "—", null, "", "", null, 0),
            "Upload" => new(key, "UP", s?.NetworkUpBitsPerSecond is { } up ? UsageFormat.Bits(up) : "—", null, "", "", null, 0),

            "Disk" => new(key, "DISK", s is null || s.Disks.Count == 0 ? "—" : Pct(s.Disks.Max(d => d.ActivePercent)),
                s is null || s.Disks.Count == 0 ? null : s.Disks.Max(d => d.ActivePercent) / 100, "", "", null, 0),
            "Battery" => new(key, "BATTERY", s?.Battery is { } b ? $"{b.Percent:0}%" + (b.Charging ? " +" : "") : "—", s?.Battery is { } bl ? bl.Percent / 100 : null, "", "", null, 0),
            "Time" => new(key, "TIME", DateTime.Now.ToString("t", Culture), null, "", "", null, 0),
            _ => new(key, key.ToUpperInvariant(), "—", null, "", "", null, 0),
        };
    }

    public static string Temp(double celsius, string units) => units switch
    {
        "c" => $"{celsius:0}°C",
        "f" => $"{TemperatureText.ToFahrenheit(celsius):0}°F",
        _ => $"{celsius:0}°C·{TemperatureText.ToFahrenheit(celsius):0}°F",
    };

    /// <summary>Default color per metric for bars, gauges and graphs.</summary>
    public static Color ColorFor(string key, Color accent) => key switch
    {
        "GPU" or "GPU Temp" or "GPU Hot Spot" or "GPU Clock" or "GPU Memory Clock" or "GPU Power" => Color.FromRgb(0x38, 0xBD, 0xF8),
        "CPU" or "CPU Temp" or "CPU Clock" or "CPU Power" => Color.FromRgb(0x60, 0xA5, 0xFA),
        "RAM" => Color.FromRgb(0xC0, 0x84, 0xFC),
        "VRAM" => Color.FromRgb(0xFB, 0xBF, 0x24),
        "Temperature" => Color.FromRgb(0xFB, 0x92, 0x3C),
        "Ping" or "Jitter" or "Packet Loss" or "Download" or "Upload" => Color.FromRgb(0xF4, 0x72, 0xB6),
        "Frametime" or "Stutters" => Color.FromRgb(0x60, 0xA5, 0xFA),
        _ => accent,
    };

    private static OverlayReading Vram(string key, UsageSnapshot? s, UsageMonitor u)
    {
        var used = s?.GpuMemoryUsedBytes;
        var total = u.VramTotalBytes;
        double? level = used is { } a && total is { } t && t > 0 ? Math.Clamp(a / t, 0, 1) : null;
        var value = level is { } l ? $"{l * 100:0}%" : used is { } b ? UsageFormat.Bytes(b) : "—";
        return new(key, "VRAM", value, level, used is { } ub ? UsageFormat.Bytes(ub) : "", total is { } tb ? "of " + UsageFormat.Bytes(tb) : "", null, 0);
    }

    private static string Pct(double? value) => UsageFormat.Percent(value);

    private static string Pair(double? cpu, double? gpu, string units)
    {
        if (cpu is null && gpu is null)
        {
            return "—";
        }

        string C(double? v) => v is { } x ? x.ToString("0", Culture) : "—";
        string F(double? v) => v is { } x ? TemperatureText.ToFahrenheit(x).ToString("0", Culture) : "—";
        return units switch
        {
            "c" => $"{C(cpu)}/{C(gpu)}°C",
            "f" => $"{F(cpu)}/{F(gpu)}°F",
            _ => $"{C(cpu)}/{C(gpu)}°C·{F(cpu)}/{F(gpu)}°F",
        };
    }
}

/// <summary>The overlay as a whole: look (theme, style, scale, …) and its metrics. Shared by the real overlay and the in-app preview.</summary>
public sealed partial class OverlayViewModel : ObservableObject
{
    private readonly UsageMonitor _usage;
    private OverlayConfig _config = new();

    [ObservableProperty] private Brush _background = Brushes.Transparent;
    [ObservableProperty] private Brush _borderBrush = Brushes.Transparent;
    [ObservableProperty] private Thickness _borderThickness;
    [ObservableProperty] private Brush _tileBrush = Brushes.Transparent;
    [ObservableProperty] private CornerRadius _cornerRadius;
    [ObservableProperty] private double _scale = 1;
    [ObservableProperty] private Orientation _orientation = Orientation.Vertical;
    [ObservableProperty] private string _style = "list";
    [ObservableProperty] private bool _hasShadow;
    [ObservableProperty] private FontFamily _font = new("Segoe UI");
    [ObservableProperty] private bool _isEditing;

    public OverlayViewModel(UsageMonitor usage) => _usage = usage;

    public ObservableCollection<OverlayItemViewModel> Items { get; } = [];

    public void ApplyConfig(OverlayConfig config)
    {
        _config = config.Clone();
        var alpha = (byte)Math.Round(Math.Clamp(config.Opacity, 0, 100) * 2.55);
        (Background, BorderBrush, BorderThickness, TileBrush, HasShadow) = config.Theme switch
        {
            "dark" => (Brush(0x0F, 0x11, 0x15, alpha), Brush(0xFF, 0xFF, 0xFF, 0x22), new Thickness(1), Brush(0xFF, 0xFF, 0xFF, 0x0E), false),
            "minimal" => (Brush(0x00, 0x00, 0x00, (byte)(alpha * 0.35)), Brushes.Transparent, new Thickness(0), Brush(0xFF, 0xFF, 0xFF, 0x0A), true),
            "terminal" => (Brush(0x05, 0x06, 0x08, alpha), Brush(0x9C, 0xA3, 0xAF, 0xAA), new Thickness(1), Brush(0xFF, 0xFF, 0xFF, 0x08), false),
            _ => (Brush(0x2A, 0x30, 0x3C, alpha), Brush(0xFF, 0xFF, 0xFF, 0x55), new Thickness(1), Brush(0xFF, 0xFF, 0xFF, 0x1E), false),
        };
        CornerRadius = new CornerRadius(config.CornerRadius);
        Scale = config.Scale / 100.0;
        Style = config.Style;
        Orientation = config.Horizontal && config.Style != "telemetry" ? Orientation.Horizontal : Orientation.Vertical;
        Font = new FontFamily(config.Theme == "terminal" || config.Style == "telemetry" ? "Cascadia Mono, Consolas" : "Segoe UI");
        Items.Clear();
        Refresh();
    }

    public void Refresh()
    {
        var accent = RgbColor.TryParseHex(_config.Accent, out var a) ? Color.FromRgb(a.R, a.G, a.B) : Color.FromRgb(0x4A, 0xDE, 0x80);
        var readings = _config.Metrics.Select(m => OverlayReadings.Read(m, _usage, _config)).ToList();
        while (Items.Count > readings.Count)
        {
            Items.RemoveAt(Items.Count - 1);
        }

        for (var i = 0; i < readings.Count; i++)
        {
            if (i < Items.Count && Items[i].Key == readings[i].Key)
            {
                Items[i].Update(readings[i]);
            }
            else
            {
                var item = new OverlayItemViewModel(readings[i].Key, accent, OverlayReadings.ColorFor(readings[i].Key, accent), _config);
                item.Update(readings[i]);
                if (i < Items.Count)
                {
                    Items[i] = item;
                }
                else
                {
                    Items.Add(item);
                }
            }
        }
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b, byte a)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed partial class OverlayItemViewModel : ObservableObject
{
    private const int SegmentCount = 14;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _value = "—";
    [ObservableProperty] private double _level;
    [ObservableProperty] private bool _hasLevel;
    [ObservableProperty] private string _extra1 = "";
    [ObservableProperty] private string _extra2 = "";
    [ObservableProperty] private double?[]? _history;
    [ObservableProperty] private double _historyMax;

    public OverlayItemViewModel(string key, Color accent, Color color, OverlayConfig config)
    {
        Key = key;
        ValueBrush = Freeze(new SolidColorBrush(config.Style == "telemetry" ? Color.FromRgb(0xE5, 0xE7, 0xEB) : accent));
        ColorBrush = Freeze(new SolidColorBrush(color));
        TrackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0x47, 0x55, 0x69)));
        ShowBars = config.Bars && config.BarStyle == "solid";
        ShowSegments = config.Bars && config.BarStyle == "segmented";
        Segments = new ObservableCollection<Brush>(Enumerable.Repeat<Brush>(TrackBrush, SegmentCount));
    }

    public string Key { get; }

    public Brush ValueBrush { get; }

    public Brush ColorBrush { get; }

    public Brush TrackBrush { get; }

    public bool ShowBars { get; }

    public bool ShowSegments { get; }

    public ObservableCollection<Brush> Segments { get; }

    public bool BarVisible => ShowBars && HasLevel;

    public bool SegmentsVisible => ShowSegments && HasLevel;

    public GridLength Filled => new(Math.Max(Level, 0.0001), GridUnitType.Star);

    public GridLength Rest => new(Math.Max(1 - Level, 0.0001), GridUnitType.Star);

    public void Update(OverlayReading reading)
    {
        Label = reading.Label;
        Value = reading.Value;
        HasLevel = reading.Level.HasValue;
        Level = reading.Level ?? 0;
        Extra1 = reading.Extra1;
        Extra2 = reading.Extra2;
        History = reading.History;
        HistoryMax = reading.HistoryMax;
        var lit = (int)Math.Round(Level * SegmentCount);
        for (var i = 0; i < SegmentCount; i++)
        {
            var brush = i < lit ? ColorBrush : TrackBrush;
            if (!ReferenceEquals(Segments[i], brush))
            {
                Segments[i] = brush;
            }
        }
    }

    partial void OnLevelChanged(double value)
    {
        OnPropertyChanged(nameof(Filled));
        OnPropertyChanged(nameof(Rest));
    }

    partial void OnHasLevelChanged(bool value)
    {
        OnPropertyChanged(nameof(BarVisible));
        OnPropertyChanged(nameof(SegmentsVisible));
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
