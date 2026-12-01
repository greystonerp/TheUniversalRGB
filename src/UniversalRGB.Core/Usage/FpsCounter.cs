namespace UniversalRGB.Core.Usage;

/// <summary>Frame performance of one app over the last few seconds.</summary>
public sealed record FrameStats
{
    /// <summary>Frames in the last second.</summary>
    public double Fps { get; init; }

    public double AverageFps { get; init; }

    /// <summary>Slowest and fastest full second in the window.</summary>
    public double MinFps { get; init; }

    public double MaxFps { get; init; }

    /// <summary>1% / 0.1% lows: the frame rate of the 99th / 99.9th percentile frame time.</summary>
    public double Low1Fps { get; init; }

    public double Low01Fps { get; init; }

    /// <summary>Average time between frames over the last second, in milliseconds.</summary>
    public double FrameTimeMs { get; init; }

    /// <summary>Frames that took over 2.5x the typical frame time (visible hitches) in the window.</summary>
    public int Stutters { get; init; }

    /// <summary>Graphics API the frames came from (DXGI covers Direct3D 10/11/12; D3D9 for older games).</summary>
    public string Api { get; init; } = "";
}

/// <summary>
/// Frame statistics per process from the timestamps of the frames it presents (Windows' DirectX "present" events).
/// Keeps the last 10 seconds; a process that has not presented for 2.5 s has no stats.
/// </summary>
public sealed class FpsCounter
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private static readonly long WindowTicks = Window.Ticks;
    private static readonly long SecondTicks = TimeSpan.TicksPerSecond;
    private static readonly long StaleTicks = TimeSpan.FromSeconds(2.5).Ticks;
    private static readonly long ForgetTicks = TimeSpan.FromSeconds(30).Ticks;

    private readonly Dictionary<int, (Queue<long> Frames, string Api)> _processes = [];
    private readonly Lock _gate = new();

    public void Record(int processId, long timestampTicks, string api)
    {
        lock (_gate)
        {
            if (!_processes.TryGetValue(processId, out var entry))
            {
                entry = (new Queue<long>(), api);
            }

            entry.Frames.Enqueue(timestampTicks);
            while (entry.Frames.Count > 0 && entry.Frames.Peek() <= timestampTicks - WindowTicks)
            {
                entry.Frames.Dequeue();
            }

            _processes[processId] = (entry.Frames, api);
        }
    }

    public FrameStats? Stats(int processId, long nowTicks)
    {
        long[] frames;
        string api;
        lock (_gate)
        {
            if (!_processes.TryGetValue(processId, out var entry) || entry.Frames.Count < 2)
            {
                return null;
            }

            frames = [.. entry.Frames];
            api = entry.Api;
        }

        var newest = frames[^1];
        if (nowTicks - newest > StaleTicks)
        {
            return null;
        }

        var times = new double[frames.Length - 1];
        for (var i = 1; i < frames.Length; i++)
        {
            times[i - 1] = (frames[i] - frames[i - 1]) / (double)TimeSpan.TicksPerMillisecond;
        }

        var lastSecond = frames.Count(t => t > newest - SecondTicks);
        var recent = Enumerable.Range(1, frames.Length - 1).Where(i => frames[i] > newest - SecondTicks).Select(i => times[i - 1]).ToList();
        var spanSeconds = (newest - frames[0]) / (double)SecondTicks;

        // Per full second, for min/max.
        var seconds = frames
            .GroupBy(t => (t - frames[0]) / SecondTicks)
            .Where(g => (g.Key + 1) * SecondTicks <= newest - frames[0])
            .Select(g => (double)g.Count())
            .ToList();

        var sorted = times.Order().ToArray();
        var median = sorted[sorted.Length / 2];
        return new FrameStats
        {
            Fps = lastSecond,
            AverageFps = spanSeconds > 0 ? (frames.Length - 1) / spanSeconds : lastSecond,
            MinFps = seconds.Count > 0 ? seconds.Min() : lastSecond,
            MaxFps = seconds.Count > 0 ? seconds.Max() : lastSecond,
            Low1Fps = ToFps(Percentile(sorted, 0.99)),
            Low01Fps = ToFps(Percentile(sorted, 0.999)),
            FrameTimeMs = recent.Count > 0 ? recent.Average() : times[^1],
            Stutters = times.Count(t => t > median * 2.5 && t > 8),
            Api = api,
        };
    }

    /// <summary>Forgets processes that stopped presenting a while ago.</summary>
    public void Prune(long nowTicks)
    {
        lock (_gate)
        {
            foreach (var (pid, entry) in _processes.ToList())
            {
                if (entry.Frames.Count == 0 || nowTicks - entry.Frames.Last() > ForgetTicks)
                {
                    _processes.Remove(pid);
                }
            }
        }
    }

    private static double Percentile(double[] sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double ToFps(double frameTimeMs) => frameTimeMs > 0 ? 1000 / frameTimeMs : 0;
}
