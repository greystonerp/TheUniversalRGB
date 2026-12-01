using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Core.Usage;

namespace UniversalRGB.Hardware.Usage;

/// <summary>
/// Frame rate of the app in front, counted the way PresentMon does: from Windows' own DirectX "present" events (ETW).
/// <para>Anti-cheat safe by design: nothing is injected into games, no game memory is read, no input is hooked and
/// no handle to the game process is opened (its name comes from the system process list). Starting an ETW session
/// needs administrator rights, so this runs inside the hardware helper.</para>
/// </summary>
public sealed partial class FpsMonitor : IDisposable
{
    private const string SessionName = "UniversalRGB-FrameRate";
    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    private readonly FpsCounter _counter = new();
    private readonly IAppLog _log;
    private TraceEventSession? _session;
    private Thread? _thread;
    private (int Pid, string Name)? _lastName;

    public FpsMonitor(IAppLog log) => _log = log;

    /// <summary>DXGI Present (42) and PresentMultiplaneOverlay (55); Direct3D 9 Present (1).</summary>
    internal static bool IsPresent(Guid provider, int eventId) =>
        (provider == DxgiProvider && eventId is 42 or 55) || (provider == D3D9Provider && eventId == 1);

    public bool Start()
    {
        try
        {
            _session = new TraceEventSession(SessionName) { StopOnDispose = true };
            _session.EnableProvider(DxgiProvider, TraceEventLevel.Informational);
            _session.EnableProvider(D3D9Provider, TraceEventLevel.Informational);
            _session.Source.AllEvents += OnEvent;
            _thread = new Thread(() =>
            {
                try
                {
                    _session.Source.Process();
                }
                catch (Exception ex)
                {
                    _log.Warn("Frame rate events stopped.", ex);
                }
            })
            { IsBackground = true, Name = "FrameRateEvents" };
            _thread.Start();
            _log.Info("Frame rate counter started (DirectX present events).");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn("Frame rate counter is unavailable.", ex);
            _session?.Dispose();
            _session = null;
            return false;
        }
    }

    /// <summary>Frame statistics of the foreground app, and its name; nulls when it is not drawing with DirectX.</summary>
    public (FrameStats? Stats, string? Process) Foreground()
    {
        var now = DateTime.Now.Ticks;
        _counter.Prune(now);
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var pid) == 0 || pid == Environment.ProcessId)
        {
            return (null, null);
        }

        var stats = _counter.Stats((int)pid, now);
        return stats is null ? (null, null) : (stats, NameOf((int)pid));
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }

    private void OnEvent(TraceEvent e)
    {
        if (IsPresent(e.ProviderGuid, (int)e.ID))
        {
            _counter.Record(e.ProcessID, e.TimeStamp.Ticks, e.ProviderGuid == D3D9Provider ? "Direct3D 9" : "DXGI (Direct3D 10-12)");
        }
    }

    /// <summary>From the system process list (no handle to the game is opened).</summary>
    private string? NameOf(int pid)
    {
        if (_lastName is { } cached && cached.Pid == pid)
        {
            return cached.Name;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            _lastName = (pid, process.ProcessName);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
