using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Hardware.Cooling;

namespace UniversalRGB.Tests;

internal static class CoolingData
{
    public const string CpuTemp = "/amdcpu/0/temperature/2";
    public const string GpuTemp = "/gpu-nvidia/0/temperature/0";
    public const string CaseFan = "/lpc/nct6798d/0/control/1";
    public const string Pump = "/lpc/nct6798d/0/control/5";

    public static HardwareSnapshot Snapshot(double? cpu = 50, double? gpu = 45) => new()
    {
        Hardware =
        [
            new HardwareReading("/amdcpu/0", "AMD Ryzen 5 5500", HardwareKind.Cpu,
                [new SensorReading("/amdcpu/0/temperature/3", "Core (CCD1)", cpu - 3, null), new SensorReading(CpuTemp, "Core (Tctl/Tdie)", cpu, null)]),
            new HardwareReading("/gpu-nvidia/0", "NVIDIA GeForce GTX 1060 3GB", HardwareKind.Gpu,
                [new SensorReading(GpuTemp, "GPU Core", gpu, null), new SensorReading("/gpu-nvidia/0/temperature/2", "GPU Hot Spot", gpu + 12, null)]),
        ],
        Fans =
        [
            new FanReading { Id = "/lpc/nct6798d/0/fan/1", Name = "Chassis Fan #1", HardwareName = "Board", HardwareKind = HardwareKind.Motherboard, Rpm = 900, ControlId = CaseFan },
            new FanReading { Id = "/lpc/nct6798d/0/fan/5", Name = "AIO Pump", HardwareName = "Board", HardwareKind = HardwareKind.Motherboard, Rpm = 2400, ControlId = Pump },
        ],
    };
}

public class FanCurveTests
{
    [Fact]
    public void Curves_interpolate_between_points_and_stay_flat_beyond_the_ends()
    {
        IReadOnlyList<CurvePoint> curve = [new(40, 30), new(60, 50), new(80, 100)];
        Assert.Equal(30, FanCurves.Evaluate(curve, 20));
        Assert.Equal(40, FanCurves.Evaluate(curve, 50));
        Assert.Equal(75, FanCurves.Evaluate(curve, 70));
        Assert.Equal(100, FanCurves.Evaluate(curve, 95));
        Assert.Equal(100, FanCurves.Evaluate(curve, double.NaN));
    }

    [Fact]
    public void Presets_never_slow_down_as_it_gets_hotter_and_reach_full_speed()
    {
        foreach (var preset in FanCurves.Presets)
        {
            var curve = FanCurves.Get(preset);
            var previous = 0.0;
            for (var t = 0; t <= 100; t++)
            {
                var duty = FanCurves.Evaluate(curve, t);
                Assert.True(duty >= previous, $"{preset} drops at {t} °C");
                previous = duty;
            }

            Assert.Equal(100, FanCurves.Evaluate(curve, FanCurves.CriticalC));
        }
    }

    [Fact]
    public void Key_temperatures_use_cpu_tctl_and_gpu_core_not_hot_spot()
    {
        var snapshot = CoolingData.Snapshot();
        var critical = KeyTemperatures.Critical(snapshot);
        Assert.Contains(critical, s => s.Id == CoolingData.CpuTemp);
        Assert.Contains(critical, s => s.Id == CoolingData.GpuTemp);
        Assert.DoesNotContain(critical, s => s.Name.Contains("Hot Spot"));

        Assert.Equal(CoolingData.CpuTemp, KeyTemperatures.DefaultSource(snapshot, snapshot.Fans[0]));
        Assert.Equal(CoolingData.GpuTemp, KeyTemperatures.DefaultSource(snapshot, snapshot.Fans[0] with { HardwareKind = HardwareKind.Gpu }));
    }
}

public class FanControllerTests
{
    private static FanRule Fixed(string id, double percent) => new() { ControlId = id, Mode = FanMode.Fixed, FixedPercent = percent };

    private static FanRule Curve(string id, string? source = CoolingData.CpuTemp) =>
        new() { ControlId = id, Mode = FanMode.Curve, Preset = FanCurves.Balanced, SourceSensorId = source };

    [Fact]
    public void Fixed_speeds_are_kept_above_the_fan_and_pump_minimums()
    {
        var result = new FanController().Step([Fixed(CoolingData.CaseFan, 5), Fixed(CoolingData.Pump, 30)], CoolingData.Snapshot(), 1);
        Assert.Equal(FanCurves.MinimumPercent, result[CoolingData.CaseFan]);
        Assert.Equal(FanCurves.PumpMinimumPercent, result[CoolingData.Pump]);
    }

    [Fact]
    public void A_curve_follows_its_sensor_and_runs_full_speed_when_the_sensor_stops_reporting()
    {
        var controller = new FanController();
        var balanced = FanCurves.Evaluate(FanCurves.Get(FanCurves.Balanced), 50);
        Assert.Equal(balanced, controller.Step([Curve(CoolingData.CaseFan)], CoolingData.Snapshot(cpu: 50), 1)[CoolingData.CaseFan]);
        Assert.Equal(100, controller.Step([Curve(CoolingData.CaseFan)], CoolingData.Snapshot(cpu: null), 1)[CoolingData.CaseFan]);
        Assert.Equal(100, new FanController().Step([Curve(CoolingData.CaseFan, source: "/gone")], CoolingData.Snapshot(), 1)[CoolingData.CaseFan]);
    }

    [Fact]
    public void Curves_speed_up_at_once_but_slow_down_gradually()
    {
        var controller = new FanController();
        var hot = controller.Step([Curve(CoolingData.CaseFan)], CoolingData.Snapshot(cpu: 80), 1)[CoolingData.CaseFan]!.Value;
        var oneSecondLater = controller.Step([Curve(CoolingData.CaseFan)], CoolingData.Snapshot(cpu: 30), 1)[CoolingData.CaseFan]!.Value;
        Assert.Equal(hot - FanController.FallPercentPerSecond, oneSecondLater, 3);

        var cool = FanCurves.Evaluate(FanCurves.Get(FanCurves.Balanced), 30);
        Assert.Equal(cool, controller.Step([Curve(CoolingData.CaseFan)], CoolingData.Snapshot(cpu: 30), 60)[CoolingData.CaseFan]);
    }

    [Fact]
    public void Overheating_runs_every_controlled_fan_at_full_speed_until_it_cools_below_the_release_point()
    {
        var controller = new FanController();
        IReadOnlyList<FanRule> rules = [Fixed(CoolingData.CaseFan, 30), new FanRule { ControlId = CoolingData.Pump, Mode = FanMode.Auto }];

        var hot = controller.Step(rules, CoolingData.Snapshot(gpu: 91), 1);
        Assert.Equal(100, hot[CoolingData.CaseFan]);
        Assert.Null(hot[CoolingData.Pump]); // fans left on Auto stay with the BIOS
        Assert.Contains("GPU Core", controller.CriticalSource);

        Assert.Equal(100, controller.Step(rules, CoolingData.Snapshot(gpu: 85), 1)[CoolingData.CaseFan]); // still above 80 °C
        Assert.Equal(30, controller.Step(rules, CoolingData.Snapshot(gpu: 79), 1)[CoolingData.CaseFan]);
        Assert.Null(controller.CriticalSource);
    }

    [Fact]
    public void Removing_a_rule_hands_the_fan_back_to_the_bios_once()
    {
        var controller = new FanController();
        controller.Step([Fixed(CoolingData.CaseFan, 50)], CoolingData.Snapshot(), 1);
        var removed = controller.Step([], CoolingData.Snapshot(), 1);
        Assert.True(removed.ContainsKey(CoolingData.CaseFan));
        Assert.Null(removed[CoolingData.CaseFan]);
        Assert.Empty(controller.Step([], CoolingData.Snapshot(), 1));
    }

    [Fact]
    public void Rules_for_fans_that_are_not_present_are_ignored()
    {
        Assert.Empty(new FanController().Step([Fixed("/lpc/other/0/control/9", 50)], CoolingData.Snapshot(), 1));
    }

    [Fact]
    public void Protocol_round_trips_and_sanitizes_rules()
    {
        var message = new HostMessage { Type = HostMessage.SnapshotType, Snapshot = CoolingData.Snapshot() with { CriticalSource = "GPU Core 91 °C" } };
        var parsed = HostProtocol.Parse(HostProtocol.Serialize(message))!;
        Assert.Equal(HostMessage.SnapshotType, parsed.Type);
        Assert.Equal("GPU Core 91 °C", parsed.Snapshot!.CriticalSource);
        Assert.Equal(CoolingData.CpuTemp, parsed.Snapshot.Hardware[0].Temperatures[1].Id);
        Assert.Equal(CoolingData.Pump, parsed.Snapshot.Fans[1].ControlId);

        var rules = HostProtocol.Sanitize([Fixed(CoolingData.CaseFan, 250), Fixed(CoolingData.CaseFan, 40), Fixed(" ", 50), Fixed(CoolingData.Pump, double.NaN)]);
        Assert.Equal(2, rules.Count);
        Assert.Equal(40, rules.Single(r => r.ControlId == CoolingData.CaseFan).FixedPercent);
        Assert.Equal(100, rules.Single(r => r.ControlId == CoolingData.Pump).FixedPercent);
        Assert.Null(HostProtocol.Parse("{ not json"));
    }
}

/// <summary>Records what the helper does to the fans instead of touching hardware.</summary>
internal sealed class FakeHardwareSource : IHardwareSource
{
    public ConcurrentQueue<(string Id, double? Percent)> Applied { get; } = new();

    public int Restores;

    public HardwareSnapshot Read() => CoolingData.Snapshot();

    public void Apply(string controlId, double? percent) => Applied.Enqueue((controlId, percent));

    public void RestoreAll() => Interlocked.Increment(ref Restores);

    public void Dispose()
    {
    }
}

public class HardwareHostTests
{
    private static async Task<(Task Host, FakeHardwareSource Source, NamedPipeClientStream Pipe, StreamReader Reader, StreamWriter Writer)> ConnectAsync()
    {
        var name = "UniversalRGB.Test." + Guid.NewGuid().ToString("N");
        var source = new FakeHardwareSource();
        var host = new HardwareHost(source, NullLog.Instance, name, clientAllowed: _ => true) { Tick = TimeSpan.FromMilliseconds(40) }.RunAsync(CancellationToken.None);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var encoding = new UTF8Encoding(false);
        return (host, source, pipe, new StreamReader(pipe, encoding), new StreamWriter(pipe, encoding) { AutoFlush = true, NewLine = "\n" });
    }

    [Fact]
    public async Task Helper_applies_rules_sends_readings_and_restores_the_bios_when_the_app_says_goodbye()
    {
        var (host, source, pipe, reader, writer) = await ConnectAsync();
        await using (pipe)
        {
            var first = HostProtocol.Parse((await reader.ReadLineAsync())!);
            Assert.Equal(HostMessage.SnapshotType, first!.Type);
            Assert.Equal(2, first.Snapshot!.Fans.Count);

            await writer.WriteLineAsync(HostProtocol.Serialize(new HostMessage
            {
                Type = HostMessage.RulesType,
                Rules = [new FanRule { ControlId = CoolingData.CaseFan, Mode = FanMode.Fixed, FixedPercent = 55 }],
            }));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!source.Applied.Contains((CoolingData.CaseFan, 55)) && DateTime.UtcNow < deadline)
            {
                await reader.ReadLineAsync();
            }

            Assert.Contains((CoolingData.CaseFan, (double?)55), source.Applied);
            Assert.DoesNotContain(source.Applied, a => a.Id == CoolingData.Pump);

            await writer.WriteLineAsync(HostProtocol.Serialize(new HostMessage { Type = HostMessage.ExitType }));
            await host.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(source.Restores >= 1);
    }

    [Fact]
    public async Task Helper_restores_the_bios_and_exits_when_the_app_disappears()
    {
        var (host, source, pipe, reader, _) = await ConnectAsync();
        await reader.ReadLineAsync();
        await pipe.DisposeAsync(); // app crashed or was killed

        await host.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Restores >= 1);
    }

    [Fact]
    public async Task Helper_exits_when_no_app_connects()
    {
        var source = new FakeHardwareSource();
        var host = new HardwareHost(source, NullLog.Instance, "UniversalRGB.Test." + Guid.NewGuid().ToString("N"))
        {
            FirstClientTimeout = TimeSpan.FromMilliseconds(200),
        };

        await host.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, source.Restores);
    }
}

public class TemperatureTextTests
{
    [Theory]
    [InlineData(0, 32)]
    [InlineData(100, 212)]
    [InlineData(-40, -40)]
    [InlineData(37, 98.6)]
    public void Converts_celsius_to_fahrenheit(double celsius, double fahrenheit) =>
        Assert.Equal(fahrenheit, TemperatureText.ToFahrenheit(celsius), 3);

    [Fact]
    public void Shows_both_units_celsius_first()
    {
        var text = TemperatureText.Both(54);
        Assert.Contains("54 °C", text);
        Assert.Contains("129 °F", text);
        Assert.True(text.IndexOf("°C", StringComparison.Ordinal) < text.IndexOf("°F", StringComparison.Ordinal));
    }

    [Fact]
    public void Overheat_message_names_the_sensor_in_both_units()
    {
        var controller = new FanController();
        controller.Step([], CoolingData.Snapshot(cpu: 92), 1);
        Assert.Contains("°C", controller.CriticalSource);
        Assert.Contains("°F", controller.CriticalSource);
    }
}

public class TemperatureGuideTests
{
    private static HardwareReading Hw(HardwareKind kind, string name, string id = "/x/0", double? warning = null) =>
        new(id, name, kind, []) { WarningC = warning };

    private static SensorReading Sensor(string name) => new("/x/0/temperature/0", name, null, null);

    [Fact]
    public void Each_kind_of_hardware_has_its_own_normal_range()
    {
        Assert.Equal(new TemperatureRange(80, 90), TemperatureGuide.For(Hw(HardwareKind.Cpu, "AMD Ryzen 5 5500"), Sensor("Core (Tctl/Tdie)")));
        Assert.Equal(new TemperatureRange(85, 95), TemperatureGuide.For(Hw(HardwareKind.Cpu, "Intel Core i7-12700K"), Sensor("CPU Package")));
        Assert.Equal(new TemperatureRange(83, 90), TemperatureGuide.For(Hw(HardwareKind.Gpu, "GTX 1060"), Sensor("GPU Core")));
        Assert.Equal(new TemperatureRange(95, 105), TemperatureGuide.For(Hw(HardwareKind.Gpu, "GTX 1060"), Sensor("GPU Hot Spot")));
        Assert.Equal(new TemperatureRange(60, 80), TemperatureGuide.For(Hw(HardwareKind.Motherboard, "Board"), Sensor("Temperature #1")));
    }

    [Fact]
    public void Drives_use_their_own_warning_limit_when_they_report_one()
    {
        Assert.Equal(new TemperatureRange(65, 74), TemperatureGuide.For(Hw(HardwareKind.Storage, "KINGSTON SNV3S1000G", "/nvme/0", warning: 74), Sensor("Composite Temperature")));
        Assert.Equal(new TemperatureRange(65, 75), TemperatureGuide.For(Hw(HardwareKind.Storage, "Some NVMe", "/nvme/1"), Sensor("Composite Temperature")));
        Assert.Equal(new TemperatureRange(60, 70), TemperatureGuide.For(Hw(HardwareKind.Storage, "PNY CS900 1TB SSD", "/hdd/1"), Sensor("Temperature")));
        Assert.Equal(new TemperatureRange(50, 60), TemperatureGuide.For(Hw(HardwareKind.Storage, "TOSHIBA DT01ACA100", "/hdd/2"), Sensor("Temperature")));
    }

    [Fact]
    public void Readings_are_judged_normal_warm_or_hot()
    {
        var cpu = new TemperatureRange(80, 90);
        Assert.Equal(TemperatureLevel.Normal, cpu.Assess(50));
        Assert.Equal(TemperatureLevel.Warm, cpu.Assess(80));
        Assert.Equal(TemperatureLevel.Hot, cpu.Assess(93));
        Assert.Contains("Normal under 80 °C · 176 °F", cpu.Describe());
        Assert.Contains("too hot from 90 °C · 194 °F", cpu.Describe());
    }
}
