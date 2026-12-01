using LibreHardwareMonitor.Hardware;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;
using SensorValue = UniversalRGB.Core.Cooling.SensorValue;

namespace UniversalRGB.Hardware.Cooling;

/// <summary>Where the hardware helper reads sensors and sets fan speeds (LibreHardwareMonitor, or a fake in tests).</summary>
public interface IHardwareSource : IDisposable
{
    HardwareSnapshot Read();

    /// <summary>Sets a fan's speed in percent, or hands it back to the BIOS when <paramref name="percent"/> is null.</summary>
    void Apply(string controlId, double? percent);

    /// <summary>Hands every fan this source changed back to the BIOS.</summary>
    void RestoreAll();
}

/// <summary>
/// Reads CPU, GPU, motherboard (Super I/O) and drive temperatures and fan speeds with LibreHardwareMonitor, which uses
/// the PawnIO driver for CPU and motherboard access. Needs administrator rights.
/// <para>RAM (SMBus) and USB fan controllers are left out on purpose: OpenRGB drives those for lighting, and two programs
/// talking to the same SMBus or HID device at once can garble both.</para>
/// </summary>
public sealed class LhmHardwareSource : IHardwareSource
{
    private readonly Computer _computer;
    private readonly IAppLog _log;
    private readonly Dictionary<string, IControl> _controls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _software = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedUpdates = new(StringComparer.Ordinal);

    public LhmHardwareSource(IAppLog log)
    {
        _log = log;
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
        };
        _computer.Open();
        _log.Info("Hardware sensors: " + string.Join(", ", _computer.Hardware.Select(h => $"{h.HardwareType} \"{h.Name}\"")));
    }

    public HardwareSnapshot Read()
    {
        var hardware = new List<HardwareReading>();
        var fans = new List<FanReading>();
        foreach (var item in _computer.Hardware)
        {
            Collect(item, item, hardware, fans);
        }

        return new HardwareSnapshot { Hardware = hardware, Fans = fans };
    }

    public void Apply(string controlId, double? percent)
    {
        if (!_controls.TryGetValue(controlId, out var control))
        {
            return;
        }

        if (percent is null)
        {
            if (_software.Remove(controlId))
            {
                control.SetDefault();
                _log.Info($"Fan control {controlId} handed back to the BIOS.");
            }

            return;
        }

        var value = (float)Math.Clamp(percent.Value, control.MinSoftwareValue, control.MaxSoftwareValue);
        if (control.ControlMode != ControlMode.Software || Math.Abs(control.SoftwareValue - value) >= 0.5f)
        {
            control.SetSoftware(value);
        }

        if (_software.Add(controlId))
        {
            _log.Info($"Fan control {controlId} set by Universal RGB ({value:0}%).");
        }
    }

    public void RestoreAll()
    {
        foreach (var id in _software.ToList())
        {
            try
            {
                _controls[id].SetDefault();
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not hand fan control {id} back to the BIOS.", ex);
            }
        }

        if (_software.Count > 0)
        {
            _log.Info($"{_software.Count} fan(s) handed back to the BIOS.");
        }

        _software.Clear();
    }

    public void Dispose()
    {
        RestoreAll();
        _computer.Close();
    }

    private void Collect(IHardware item, IHardware top, List<HardwareReading> hardware, List<FanReading> fans)
    {
        var id = item.Identifier.ToString();
        try
        {
            item.Update();
        }
        catch (Exception ex)
        {
            if (_failedUpdates.Add(id))
            {
                _log.Warn($"Reading {item.Name} failed.", ex);
            }
        }

        var kind = KindOf(top.HardwareType);
        var name = ReferenceEquals(item, top) || top.HardwareType != HardwareType.Motherboard ? item.Name : top.Name;
        var sensors = item.Sensors.Where(s => !s.IsDefaultHidden).ToList();

        var temperatures = sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 125 && !IsThreshold(s.Name))
            .Select(s => new SensorReading(s.Identifier.ToString(), s.Name, Round(s.Value), Round(s.Max)))
            .ToList();
        var others = sensors
            .Where(s => s.SensorType is not (SensorType.Temperature or SensorType.Fan or SensorType.Control) && s.Value is { } v && float.IsFinite(v))
            .Select(s => new SensorValue(s.Identifier.ToString(), s.Name, s.SensorType.ToString(), Math.Round(s.Value!.Value, 2), UnitOf(s.SensorType)))
            .ToList();
        if (temperatures.Count > 0 || others.Count > 0)
        {
            double? Limit(string limitName) => Round(item.Sensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Temperature && s.Name.Equals(limitName, StringComparison.OrdinalIgnoreCase))?.Value);

            hardware.Add(new HardwareReading(id, name, kind, temperatures)
            {
                WarningC = Limit("Warning Temperature"),
                CriticalC = Limit("Critical Temperature"),
                Sensors = others,
            });
        }

        var speeds = sensors.Where(s => s.SensorType == SensorType.Fan).ToList();
        var controls = item.Sensors.Where(s => s.SensorType == SensorType.Control && s.Control is not null).ToList();
        foreach (var control in controls)
        {
            _controls[control.Control.Identifier.ToString()] = control.Control;
        }

        foreach (var (speed, control) in Pair(speeds, controls))
        {
            if (speed is not null)
            {
                fans.Add(ToFan(speed.Identifier.ToString(), control?.Name ?? speed.Name, name, kind, speed.Value, control));
            }
            else
            {
                // A control without a speed sensor is still shown, so it can be set.
                fans.Add(ToFan(control!.Identifier.ToString(), control.Name, name, kind, null, control));
            }
        }

        foreach (var sub in item.SubHardware)
        {
            Collect(sub, top, hardware, fans);
        }
    }

    /// <summary>
    /// Matches each speed sensor with its control: by index (Super I/O channels), then one-to-one leftovers in order
    /// (e.g. a GPU whose speed sensor and fan control use different indexes).
    /// </summary>
    internal static IEnumerable<(ISensor? Speed, ISensor? Control)> Pair(IReadOnlyList<ISensor> speeds, IReadOnlyList<ISensor> controls)
    {
        var unmatchedControls = controls.ToList();
        var unmatchedSpeeds = new List<ISensor>();
        var pairs = new List<(ISensor? Speed, ISensor? Control)>();
        foreach (var speed in speeds)
        {
            var control = unmatchedControls.FirstOrDefault(c => c.Index == speed.Index);
            if (control is null)
            {
                unmatchedSpeeds.Add(speed);
                continue;
            }

            unmatchedControls.Remove(control);
            pairs.Add((speed, control));
        }

        if (unmatchedSpeeds.Count == unmatchedControls.Count)
        {
            pairs.AddRange(unmatchedSpeeds.Zip(unmatchedControls, (s, c) => ((ISensor?)s, (ISensor?)c)));
        }
        else
        {
            pairs.AddRange(unmatchedSpeeds.Select(s => ((ISensor?)s, (ISensor?)null)));
            pairs.AddRange(unmatchedControls.Select(c => ((ISensor?)null, (ISensor?)c)));
        }

        return pairs;
    }

    /// <summary>NVMe drives report their warning and critical limits as "temperatures"; they are not readings.</summary>
    private static bool IsThreshold(string name) =>
        name.Equals("Warning Temperature", StringComparison.OrdinalIgnoreCase) || name.Equals("Critical Temperature", StringComparison.OrdinalIgnoreCase);

    private FanReading ToFan(string id, string name, string hardwareName, HardwareKind kind, float? rpm, ISensor? control)
    {
        var controlId = control?.Control.Identifier.ToString();
        return new FanReading
        {
            Id = id,
            Name = name,
            HardwareName = hardwareName,
            HardwareKind = kind,
            Rpm = rpm is { } r ? Math.Round(r) : null,
            ControlId = controlId,
            DutyPercent = Round(control?.Value),
            SoftwareControlled = controlId is not null && _software.Contains(controlId),
        };
    }

    private static string UnitOf(SensorType type) => type switch
    {
        SensorType.Voltage => "V",
        SensorType.Current => "A",
        SensorType.Clock => "MHz",
        SensorType.Load or SensorType.Level or SensorType.Humidity => "%",
        SensorType.Frequency => "Hz",
        SensorType.Power => "W",
        SensorType.Data => "GB",
        SensorType.SmallData => "MB",
        SensorType.Throughput => "B/s",
        SensorType.Energy => "mWh",
        SensorType.Flow => "L/h",
        SensorType.Noise => "dBA",
        SensorType.TimeSpan => "s",
        _ => "",
    };

    private static double? Round(float? value) => value is { } v && float.IsFinite(v) ? Math.Round(v, 1) : null;

    private static HardwareKind KindOf(HardwareType type) => type switch
    {
        HardwareType.Cpu => HardwareKind.Cpu,
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => HardwareKind.Gpu,
        HardwareType.Motherboard or HardwareType.SuperIO or HardwareType.EmbeddedController => HardwareKind.Motherboard,
        HardwareType.Storage => HardwareKind.Storage,
        HardwareType.Memory => HardwareKind.Memory,
        HardwareType.Cooler => HardwareKind.Controller,
        _ => HardwareKind.Other,
    };
}
