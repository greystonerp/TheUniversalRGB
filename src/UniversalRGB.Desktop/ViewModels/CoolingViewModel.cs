using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Desktop.Services;
using UniversalRGB.Drivers.Detection;

namespace UniversalRGB.Desktop.ViewModels;

public sealed record SourceOption(string Id, string Label);

/// <summary>The Cooling page: every temperature, every fan, and a speed setting for each fan that can be controlled.</summary>
public sealed partial class CoolingViewModel : ObservableObject
{
    private readonly ControlCenter _center;
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _sendTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _syncing;

    [ObservableProperty] private string? _criticalText;
    [ObservableProperty] private string _healthText = "";
    [ObservableProperty] private string _healthLevel = "Normal";
    [ObservableProperty] private bool _pawnIoMissing;

    public CoolingViewModel(ControlCenter center, HardwareMonitor monitor, MainViewModel main)
    {
        _center = center;
        _main = main;
        Monitor = monitor;
        monitor.PropertyChanged += OnMonitorChanged;
        _pawnIoMissing = DependencyChecker.GetPawnIoStatus() != PawnIoStatus.Running;
        _sendTimer.Tick += (_, _) => SendRules();
    }

    public HardwareMonitor Monitor { get; }

    public ObservableCollection<TemperatureGroupViewModel> Groups { get; } = [];

    public ObservableCollection<FanViewModel> Fans { get; } = [];

    public ObservableCollection<SourceOption> Sources { get; } = [];

    public bool IsRunning => Monitor.State == HardwareMonitorState.Running;

    public bool IsStarting => Monitor.State == HardwareMonitorState.Starting;

    public bool IsOff => Monitor.State == HardwareMonitorState.Off;

    public bool HasFans => Fans.Count > 0;

    public bool NoFans => IsRunning && Fans.Count == 0;

    public bool AutoStart
    {
        get => _center.Services.Settings.HardwareMonitorAutoStart;
        set
        {
            _center.Services.Settings.HardwareMonitorAutoStart = value;
            _center.Services.SaveSettings();
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private async Task Start()
    {
        PawnIoMissing = DependencyChecker.GetPawnIoStatus() != PawnIoStatus.Running;
        await Monitor.StartAsync();
    }

    [RelayCommand]
    private Task Stop() => Monitor.StopAsync();

    [RelayCommand]
    private void OpenDrivers() => _main.NavigateCommand.Execute("drivers");

    /// <summary>A fan setting changed; send them all shortly (dragging a slider sends once, not for every step).</summary>
    internal void RulesChanged()
    {
        if (_syncing)
        {
            return;
        }

        _sendTimer.Stop();
        _sendTimer.Start();
    }

    /// <summary>Sends every fan's setting to the helper (fans left on BIOS have no rule).</summary>
    private void SendRules()
    {
        _sendTimer.Stop();
        var rules = Fans.Select(f => f.ToRule()).OfType<FanRule>().ToList();

        // Keep rules for fans that are not visible right now (e.g. hardware that did not report this time).
        rules.AddRange(Monitor.Rules.Where(r => Fans.All(f => f.ControlId != r.ControlId)));
        _ = Monitor.SetRulesAsync(rules);
    }

    private void OnMonitorChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HardwareMonitor.State):
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsStarting));
                OnPropertyChanged(nameof(IsOff));
                OnPropertyChanged(nameof(NoFans));
                break;

            case nameof(HardwareMonitor.Snapshot):
                Apply(Monitor.Snapshot);
                break;
        }
    }

    private void Apply(HardwareSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            Groups.Clear();
            Fans.Clear();
            CriticalText = null;
            Notify();
            return;
        }

        CriticalText = snapshot.CriticalSource is { } source
            ? $"{source}: every fan you control runs at 100% until it is back under {TemperatureText.Both(FanCurves.CriticalReleaseC)}."
            : null;

        Sync(Groups, snapshot.Hardware.Where(h => h.Temperatures.Count > 0).ToList(), h => h.Id, h => new TemperatureGroupViewModel(h), (vm, h) => vm.Update(h));
        UpdateHealth(snapshot);

        var options = snapshot.Hardware
            .SelectMany(h => h.Temperatures.Select(t => new SourceOption(t.Id, $"{Short(h)} · {t.Name}")))
            .ToList();
        if (!options.SequenceEqual(Sources))
        {
            Sources.Clear();
            foreach (var option in options)
            {
                Sources.Add(option);
            }
        }

        _syncing = true;
        try
        {
            var rules = Monitor.Rules.ToDictionary(r => r.ControlId, StringComparer.Ordinal);
            Sync(Fans, snapshot.Fans.OrderBy(f => f.ControlId is null).ThenBy(f => f.HardwareKind).ToList(), f => f.Id,
                f => new FanViewModel(this, f, f.ControlId is { } c && rules.TryGetValue(c, out var r) ? r : null, KeyTemperatures.DefaultSource(snapshot, f)),
                (vm, f) => vm.Update(f));
        }
        finally
        {
            _syncing = false;
        }

        Notify();
    }

    /// <summary>One line that says whether anything runs hotter than it should, and what to check.</summary>
    private void UpdateHealth(HardwareSnapshot snapshot)
    {
        var readings = snapshot.Hardware
            .SelectMany(h => h.Temperatures.Where(t => t.Value.HasValue).Select(t => (Hardware: h, Sensor: t, Range: TemperatureGuide.For(h, t))))
            .Select(r => (r.Hardware, r.Sensor, r.Range, Level: r.Range.Assess(r.Sensor.Value!.Value)))
            .ToList();
        var hot = readings.Where(r => r.Level == TemperatureLevel.Hot).ToList();
        var warm = readings.Where(r => r.Level == TemperatureLevel.Warm).ToList();

        static string Describe((HardwareReading Hardware, SensorReading Sensor, TemperatureRange Range, TemperatureLevel Level) r, double limit) =>
            $"{r.Hardware.Name} {r.Sensor.Name} is {TemperatureText.Both(r.Sensor.Value!.Value)} (should stay under {TemperatureText.Both(limit)})";

        if (hot.Count > 0)
        {
            var worst = hot.MaxBy(r => r.Sensor.Value! - r.Range.HotAtC);
            HealthLevel = "Hot";
            HealthText = $"Too hot: {Describe(worst, worst.Range.HotAtC)}. {TemperatureGuide.Advice(worst.Hardware.Kind)}"
                         + (hot.Count > 1 ? $" ({hot.Count} readings are too hot.)" : "");
        }
        else if (warm.Count > 0)
        {
            var worst = warm.MaxBy(r => r.Sensor.Value! - r.Range.WarmAtC);
            HealthLevel = "Warm";
            HealthText = $"Running warm: {Describe(worst, worst.Range.WarmAtC)}. That's fine under heavy load; if it stays there when idle, {TemperatureGuide.Advice(worst.Hardware.Kind).ToLowerInvariant()}";
        }
        else
        {
            HealthLevel = "Normal";
            HealthText = readings.Count == 0 ? "" : "Everything is at a normal temperature.";
        }
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(HasFans));
        OnPropertyChanged(nameof(NoFans));
    }

    private static string Short(HardwareReading hardware) => hardware.Kind switch
    {
        HardwareKind.Cpu => "CPU",
        HardwareKind.Gpu => "GPU",
        HardwareKind.Motherboard => "Motherboard",
        _ => hardware.Name,
    };

    /// <summary>Updates a list in place (keeps the rows, and any slider being dragged, alive between readings).</summary>
    private static void Sync<TVm, TModel>(ObservableCollection<TVm> target, IReadOnlyList<TModel> source, Func<TModel, string> key,
        Func<TModel, TVm> create, Action<TVm, TModel> update) where TVm : class, IKeyed
    {
        var keys = source.Select(key).ToHashSet(StringComparer.Ordinal);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(target[i].Key))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < source.Count; i++)
        {
            var k = key(source[i]);
            var existing = target.FirstOrDefault(t => t.Key == k);
            if (existing is null)
            {
                target.Insert(Math.Min(i, target.Count), create(source[i]));
            }
            else
            {
                update(existing, source[i]);
                var at = target.IndexOf(existing);
                if (at != i && i < target.Count)
                {
                    target.Move(at, i);
                }
            }
        }
    }
}

public interface IKeyed
{
    string Key { get; }
}

public sealed partial class TemperatureGroupViewModel : ObservableObject, IKeyed
{
    [ObservableProperty] private string _rangeText = "";
    [ObservableProperty] private string _normalText = "";
    [ObservableProperty] private string _hotText = "";

    public TemperatureGroupViewModel(HardwareReading hardware)
    {
        Key = hardware.Id;
        Name = hardware.Name;
        Glyph = hardware.Kind switch
        {
            HardwareKind.Cpu => "",
            HardwareKind.Gpu => "",
            HardwareKind.Storage => "",
            _ => "",
        };
        Update(hardware);
    }

    public string Key { get; }

    public string Name { get; }

    public string Glyph { get; }

    public ObservableCollection<TemperatureViewModel> Items { get; } = [];

    public void Update(HardwareReading hardware)
    {
        var groupRange = TemperatureGuide.For(hardware);
        RangeText = groupRange.Describe();
        NormalText = "Normal: under " + TemperatureText.Both(groupRange.WarmAtC);
        HotText = "Too hot from " + TemperatureText.Both(groupRange.HotAtC);
        foreach (var sensor in hardware.Temperatures)
        {
            var range = TemperatureGuide.For(hardware, sensor);
            var item = Items.FirstOrDefault(i => i.Id == sensor.Id);
            if (item is null)
            {
                Items.Add(new TemperatureViewModel(sensor, range));
            }
            else
            {
                item.Update(sensor, range);
            }
        }

        foreach (var gone in Items.Where(i => hardware.Temperatures.All(s => s.Id != i.Id)).ToList())
        {
            Items.Remove(gone);
        }
    }
}

public sealed partial class TemperatureViewModel : ObservableObject
{
    [ObservableProperty] private double? _value;
    [ObservableProperty] private double? _max;
    [ObservableProperty] private TemperatureRange _range;

    public TemperatureViewModel(SensorReading sensor, TemperatureRange range)
    {
        Id = sensor.Id;
        Name = sensor.Name;
        _range = range;
        Update(sensor, range);
    }

    public string Id { get; }

    public string Name { get; }

    public string ValueText => Value is { } v ? TemperatureText.Both(v) : "—";

    /// <summary>"Normal", "Warm" or "Hot", judged against what is normal for this kind of sensor.</summary>
    public string Level => (Value is { } v ? Range.Assess(v) : TemperatureLevel.Normal).ToString();

    public string StatusText => Level switch
    {
        "Hot" => "Too hot",
        "Warm" => "Warm",
        _ => "Normal",
    };

    public string Details => Range.Describe() + (Max is { } m ? $".\nHighest since the monitor started: {TemperatureText.Both(m)}." : ".");

    private const double GaugeStartC = 20;

    private double GaugeEndC => Range.HotAtC + 15;

    public GridLength GreenWidth => Star(Range.WarmAtC - GaugeStartC);

    public GridLength AmberWidth => Star(Range.HotAtC - Range.WarmAtC);

    public GridLength RedWidth => Star(GaugeEndC - Range.HotAtC);

    public GridLength MarkerBefore => Star(1000 * Position);

    public GridLength MarkerAfter => Star(1000 * (1 - Position));

    public bool HasValue => Value.HasValue;

    private double Position => Value is { } v ? Math.Clamp((v - GaugeStartC) / (GaugeEndC - GaugeStartC), 0, 1) : 0;

    private static GridLength Star(double weight) => new(Math.Max(weight, 0.001), GridUnitType.Star);

    public void Update(SensorReading sensor, TemperatureRange range)
    {
        Range = range;
        Value = sensor.Value;
        Max = sensor.Max;
    }

    partial void OnValueChanged(double? value)
    {
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(Level));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(MarkerBefore));
        OnPropertyChanged(nameof(MarkerAfter));
        OnPropertyChanged(nameof(HasValue));
    }

    partial void OnMaxChanged(double? value) => OnPropertyChanged(nameof(Details));

    partial void OnRangeChanged(TemperatureRange value)
    {
        OnPropertyChanged(nameof(Level));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(GreenWidth));
        OnPropertyChanged(nameof(AmberWidth));
        OnPropertyChanged(nameof(RedWidth));
        OnPropertyChanged(nameof(MarkerBefore));
        OnPropertyChanged(nameof(MarkerAfter));
    }
}

public sealed partial class FanViewModel : ObservableObject, IKeyed
{
    private readonly CoolingViewModel _owner;

    [ObservableProperty] private double? _rpm;
    [ObservableProperty] private double? _duty;
    [ObservableProperty] private bool _softwareControlled;
    [ObservableProperty] private string _mode;
    [ObservableProperty] private double _fixedPercent;
    [ObservableProperty] private string _preset;
    [ObservableProperty] private SourceOption? _source;

    public FanViewModel(CoolingViewModel owner, FanReading fan, FanRule? rule, string? defaultSource)
    {
        _owner = owner;
        Key = fan.Id;
        Name = fan.Name;
        HardwareName = fan.HardwareName;
        ControlId = fan.ControlId;
        Minimum = FanCurves.MinimumFor(fan.Name);
        _mode = (rule?.Mode ?? FanMode.Auto).ToString().ToLowerInvariant();
        _fixedPercent = Math.Clamp(rule?.FixedPercent ?? Math.Max(fan.DutyPercent ?? 60, Minimum), Minimum, 100);
        _preset = rule?.Preset ?? FanCurves.Balanced;
        var sourceId = rule?.SourceSensorId ?? defaultSource;
        _source = owner.Sources.FirstOrDefault(s => s.Id == sourceId) ?? owner.Sources.FirstOrDefault();
        Update(fan);
    }

    public string Key { get; }

    public string Name { get; }

    public string HardwareName { get; }

    public string? ControlId { get; }

    public bool IsControllable => ControlId is not null;

    public bool IsReadOnly => ControlId is null;

    public bool IsPump => FanCurves.IsPump(Name);

    public double Minimum { get; }

    public IReadOnlyList<string> Presets => FanCurves.Presets;

    public ObservableCollection<SourceOption> Sources => _owner.Sources;

    public string RpmText => Rpm switch
    {
        null => "",
        0 => "not spinning",
        { } r => r.ToString("N0", CultureInfo.CurrentCulture) + " RPM",
    };

    public string DutyText => Duty is { } d ? (SoftwareControlled ? $"set to {d:0}%" : $"BIOS · {d:0}%") : (SoftwareControlled ? "set by Universal RGB" : "BIOS");

    public bool IsFixed => Mode == "fixed";

    public bool IsCurve => Mode == "curve";

    public string MinimumText => IsPump ? $"Pumps never go below {Minimum:0}%." : $"Never below {Minimum:0}%.";

    public FanRule? ToRule()
    {
        if (ControlId is null || Mode == "auto")
        {
            return null;
        }

        return new FanRule
        {
            ControlId = ControlId,
            Mode = Mode == "fixed" ? FanMode.Fixed : FanMode.Curve,
            FixedPercent = Math.Round(FixedPercent),
            Preset = Preset,
            SourceSensorId = Source?.Id,
        };
    }

    public void Update(FanReading fan)
    {
        Rpm = fan.Rpm;
        Duty = fan.DutyPercent;
        SoftwareControlled = fan.SoftwareControlled;
        if (Source is null && Sources.Count > 0)
        {
            Source = Sources[0];
        }
    }

    partial void OnRpmChanged(double? value) => OnPropertyChanged(nameof(RpmText));

    partial void OnDutyChanged(double? value) => OnPropertyChanged(nameof(DutyText));

    partial void OnSoftwareControlledChanged(bool value) => OnPropertyChanged(nameof(DutyText));

    partial void OnModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsFixed));
        OnPropertyChanged(nameof(IsCurve));
        _owner.RulesChanged();
    }

    partial void OnFixedPercentChanged(double value) => _owner.RulesChanged();

    partial void OnPresetChanged(string value) => _owner.RulesChanged();

    partial void OnSourceChanged(SourceOption? value) => _owner.RulesChanged();
}
