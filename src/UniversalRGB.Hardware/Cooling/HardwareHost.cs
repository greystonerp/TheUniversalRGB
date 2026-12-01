using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;

namespace UniversalRGB.Hardware.Cooling;

/// <summary>
/// The hardware helper: the same EXE started with administrator rights and <see cref="HostProtocol.Argument"/>.
/// It reads sensors and runs the fan rules itself (so curves keep working even if the window is busy), sends a reading
/// to the app about once a second, and serves exactly one app connection. When the app says goodbye or disconnects,
/// every fan goes back to the BIOS and the helper exits, so it never outlives the app or blocks an update.
/// </summary>
public sealed partial class HardwareHost
{
    private const string InstanceMutexName = @"Local\UniversalRGB.HardwareHost";

    private readonly IHardwareSource _source;
    private readonly IAppLog _log;
    private readonly string _pipeName;
    private readonly Func<int, bool> _clientAllowed;
    private readonly FanController _controller = new();
    private IReadOnlyList<FanRule> _rules = [];

    public HardwareHost(IHardwareSource source, IAppLog log, string pipeName, Func<int, bool>? clientAllowed = null)
    {
        _source = source;
        _log = log;
        _pipeName = pipeName;
        _clientAllowed = clientAllowed ?? IsSameExecutable;
    }

    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Frame rate of the app in front (from <see cref="Usage.FpsMonitor"/>), added to every reading.</summary>
    public Func<(Core.Usage.FrameStats? Stats, string? Process)>? FrameRate { get; init; }

    public TimeSpan FirstClientTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Entry point of the helper process.</summary>
    public static async Task<int> RunProcessAsync(IAppLog log)
    {
        using var instance = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirst);
        if (!isFirst)
        {
            log.Info("Hardware helper is already running.");
            return 0;
        }

        try
        {
            using var source = new LhmHardwareSource(log);
            using var frameRate = new Usage.FpsMonitor(log);
            var counting = frameRate.Start();
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("No user SID.");
            await new HardwareHost(source, log, HostProtocol.PipeName(sid))
            {
                FrameRate = counting ? frameRate.Foreground : null,
            }.RunAsync(CancellationToken.None).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("Hardware helper failed.", ex);
            return 1;
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _log.Info("Hardware helper started.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await using var server = CreateServer(_pipeName);
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                wait.CancelAfter(FirstClientTimeout);
                try
                {
                    await server.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    _log.Warn("Hardware helper: the app did not connect; exiting.");
                    return;
                }
            }

            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var clientPid) || !_clientAllowed((int)clientPid))
            {
                _log.Warn($"Hardware helper: refused a connection from process {clientPid}.");
                return;
            }

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var writer = new StreamWriter(server, encoding, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            using var reader = new StreamReader(server, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var loop = RunLoopAsync(writer, stop.Token);
            var listen = ListenAsync(reader, stop.Token);
            await Task.WhenAny(loop, listen).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(Quietly(loop), Quietly(listen)).ConfigureAwait(false);
        }
        finally
        {
            _source.RestoreAll();
            _log.Info("Hardware helper stopped; fans are on the BIOS settings.");
        }
    }

    private async Task RunLoopAsync(StreamWriter writer, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var last = TimeSpan.Zero;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        while (!token.IsCancellationRequested)
        {
            var snapshot = _source.Read();
            var now = clock.Elapsed;
            var targets = _controller.Step(Volatile.Read(ref _rules), snapshot, (now - last).TotalSeconds);
            last = now;
            foreach (var (controlId, percent) in targets)
            {
                try
                {
                    _source.Apply(controlId, percent);
                }
                catch (Exception ex)
                {
                    if (failed.Add(controlId))
                    {
                        _log.Warn($"Setting fan control {controlId} failed.", ex);
                    }
                }
            }

            var (frames, fpsProcess) = FrameRate?.Invoke() ?? (null, null);
            snapshot = snapshot with { CriticalSource = _controller.CriticalSource, Fps = frames?.Fps, FpsProcess = fpsProcess, Frames = frames };
            await writer.WriteLineAsync(HostProtocol.Serialize(new HostMessage { Type = HostMessage.SnapshotType, Snapshot = snapshot }).AsMemory(), token)
                .ConfigureAwait(false);
            await Task.Delay(Tick, token).ConfigureAwait(false);
        }
    }

    private async Task ListenAsync(StreamReader reader, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null)
            {
                _log.Info("Hardware helper: the app disconnected.");
                return;
            }

            var message = HostProtocol.Parse(line);
            switch (message?.Type)
            {
                case HostMessage.RulesType:
                    var rules = HostProtocol.Sanitize(message.Rules);
                    Volatile.Write(ref _rules, rules);
                    _log.Info($"Fan rules: {(rules.Count == 0 ? "none (BIOS)" : string.Join(", ", rules.Select(Describe)))}.");
                    break;

                case HostMessage.ExitType:
                    _log.Info("Hardware helper: the app is closing.");
                    return;
            }
        }
    }

    private static string Describe(FanRule rule) => rule.Mode switch
    {
        FanMode.Fixed => $"{rule.ControlId} fixed {rule.FixedPercent:0}%",
        FanMode.Curve => $"{rule.ControlId} {rule.Preset} curve on {rule.SourceSensorId}",
        _ => $"{rule.ControlId} BIOS",
    };

    private static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Only this Windows user (and administrators) may open the pipe; the app runs without elevation.</summary>
    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No user SID.");
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    /// <summary>Only Universal RGB itself (the same EXE) may drive the fans.</summary>
    private static bool IsSameExecutable(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
