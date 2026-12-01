using System.IO.Pipes;
using System.Text;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Core.Usage;
using UniversalRGB.Drivers.Detection;
using UniversalRGB.Hardware.Cooling;
using UniversalRGB.Hardware.Usage;

namespace UniversalRGB.Tests;

public class UsageTests
{
    [Fact]
    public void Rolling_series_keeps_the_newest_values_oldest_first()
    {
        var series = new RollingSeries(3);
        Assert.Empty(series.ToArray());
        series.Add(1);
        series.Add(null);
        Assert.Equal([1, null], series.ToArray());
        series.Add(3);
        series.Add(4);
        Assert.Equal([null, 3, 4], series.ToArray());
        Assert.Equal(4, series.Latest);
    }

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(8.0 * 1024 * 1024 * 1024, "8 GB")]
    public void Formats_bytes(double bytes, string expected) =>
        Assert.Equal(expected, UsageFormat.Bytes(bytes).Replace(',', '.'));

    [Fact]
    public void Formats_network_speeds_in_bits()
    {
        Assert.Equal("950 bps", UsageFormat.Bits(950));
        Assert.Equal("12.5 Mbps", UsageFormat.Bits(12_500_000).Replace(',', '.'));
        Assert.Equal("—", UsageFormat.Percent(null));
    }

    private static long Ms(double ms) => (long)(ms * TimeSpan.TicksPerMillisecond);

    [Fact]
    public void Frame_stats_measure_rate_lows_frametime_and_stutters()
    {
        var counter = new FpsCounter();
        var t = 0.0;
        for (var i = 0; i < 600; i++)
        {
            t += i % 100 == 99 ? 50 : 10; // 100 fps with a 50 ms hitch every 100 frames
            counter.Record(42, Ms(t), "DXGI");
        }

        var stats = counter.Stats(42, Ms(t))!;
        Assert.InRange(stats.Fps, 90, 101);
        Assert.InRange(stats.AverageFps, 85, 100);
        Assert.InRange(stats.FrameTimeMs, 9.9, 15);
        Assert.Equal(6, stats.Stutters);
        Assert.True(stats.Low1Fps < stats.AverageFps);
        Assert.InRange(stats.Low01Fps, 19, 21); // the 50 ms frames
        Assert.True(stats.MaxFps >= stats.MinFps);
        Assert.Equal("DXGI", stats.Api);

        Assert.Null(counter.Stats(7, Ms(t)));
        Assert.Null(counter.Stats(42, Ms(t + 5000))); // stopped presenting
        counter.Prune(Ms(t + 60_000));
        Assert.Null(counter.Stats(42, Ms(t + 60_000)));
    }

    [Fact]
    public void Jitter_and_packet_loss_come_from_recent_pings()
    {
        var (jitter, loss) = NetworkQuality.From([20, 24, null, 22, 30]);
        Assert.Equal(20, loss);
        Assert.Equal((4 + 2 + 8) / 3.0, jitter!.Value, 3);
        Assert.Equal((null, null), NetworkQuality.From([]));
    }

    [Fact]
    public void Overlay_defaults_match_the_requested_layout()
    {
        var c = new OverlayConfig();
        Assert.Equal("glass", c.Theme);
        Assert.Equal(100, c.Scale);
        Assert.Equal(85, c.Opacity);
        Assert.Equal("tl", c.Position);
        Assert.Equal("#4ade80", c.Accent);
        Assert.Equal(["FPS", "GPU", "CPU", "RAM", "Temperature"], c.Metrics);
        Assert.False(c.Horizontal);
        Assert.Equal(8, c.CornerRadius);
        Assert.True(c.Bars);
        Assert.True(c.ClickThrough);
        Assert.False(c.HideFromCapture);
        Assert.True(c.HideForStrictAntiCheat);
    }

    [Fact]
    public void Overlay_settings_are_kept_in_range_and_presets_apply()
    {
        var c = new OverlayConfig { Scale = 900, Opacity = -5, Theme = "neon", Metrics = ["Nope", "FPS", "FPS"], RefreshMs = 50, Position = "middle" };
        c.Normalize();
        Assert.Equal(200, c.Scale);
        Assert.Equal(0, c.Opacity);
        Assert.Equal("glass", c.Theme);
        Assert.Equal(["FPS"], c.Metrics);
        Assert.Equal(500, c.RefreshMs);
        Assert.Equal("tl", c.Position);

        var copy = c.Clone();
        copy.Metrics.Add("CPU");
        Assert.Single(c.Metrics);

        foreach (var preset in OverlayPresets.All)
        {
            var target = new OverlayConfig();
            preset.Apply(target);
            target.Normalize();
            Assert.NotEmpty(target.Metrics);
            Assert.All(target.Metrics, m => Assert.Contains(m, OverlayMetrics.All));
        }
    }

    [Fact]
    public void Only_directx_present_events_count_as_frames()
    {
        var dxgi = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        var d3d9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        Assert.True(FpsMonitor.IsPresent(dxgi, 42));
        Assert.True(FpsMonitor.IsPresent(dxgi, 55));
        Assert.True(FpsMonitor.IsPresent(d3d9, 1));
        Assert.False(FpsMonitor.IsPresent(dxgi, 43));
        Assert.False(FpsMonitor.IsPresent(Guid.NewGuid(), 42));
    }

    [Fact]
    public void Faceit_anti_cheat_is_recognized_by_its_process_names()
    {
        Assert.Equal("FACEIT anti-cheat", AntiCheatGuard.Match(["explorer", "faceitclient"]));
        Assert.Equal("FACEIT anti-cheat", AntiCheatGuard.Match(["FACEITService"]));
        Assert.Null(AntiCheatGuard.Match(["explorer", "cs2", "steam"]));
    }

    [Fact]
    public void Disk_names_are_readable()
    {
        Assert.Equal("Disk 0 (C:)", UsageSampler.DiskName("0 C:"));
        Assert.Equal("Disk 2", UsageSampler.DiskName("2"));
    }

    [Fact]
    public async Task Sampler_reads_this_pcs_counters()
    {
        var sampler = new UsageSampler();
        sampler.Sample(); // rates need two readings
        await Task.Delay(400);
        var usage = sampler.Sample();

        Assert.True(usage.RamTotalBytes > 0);
        Assert.InRange(usage.RamPercent, 0, 100);
        if (usage.CpuPercent is { } cpu)
        {
            Assert.InRange(cpu, 0, 100);
            Assert.NotEmpty(usage.CpuCores);
        }

        Assert.All(usage.Disks, d => Assert.InRange(d.ActivePercent, 0, 100));
    }

    [Fact]
    public async Task Helper_adds_the_frame_rate_to_every_reading()
    {
        var name = "UniversalRGB.Test." + Guid.NewGuid().ToString("N");
        var host = new HardwareHost(new FakeHardwareSource(), NullLog.Instance, name, clientAllowed: _ => true)
        {
            Tick = TimeSpan.FromMilliseconds(40),
            FrameRate = () => (new FrameStats { Fps = 144, AverageFps = 140, Api = "DXGI" }, "game"),
        }.RunAsync(CancellationToken.None);

        await using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(5000);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            var snapshot = HostProtocol.Parse((await reader.ReadLineAsync())!)!.Snapshot!;
            Assert.Equal(144, snapshot.Fps);
            Assert.Equal(140, snapshot.Frames!.AverageFps);
            Assert.Equal("game", snapshot.FpsProcess);
        }

        await host.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
