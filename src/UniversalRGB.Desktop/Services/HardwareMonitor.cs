using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversalRGB.Core.Cooling;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Core.Storage;

namespace UniversalRGB.Desktop.Services;

public enum HardwareMonitorState
{
    Off,
    Starting,
    Running,
}

/// <summary>
/// The app's side of temperatures and fan control. Reading CPU/motherboard sensors and setting fan speeds needs
/// administrator rights, so this starts the same EXE as an elevated helper (Windows asks for approval), sends it the
/// saved fan rules and receives a reading about once a second. Closing the app hands every fan back to the BIOS.
/// </summary>
public sealed partial class HardwareMonitor : ObservableObject, IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly IAppLog _log;
    private readonly Dispatcher _ui;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;

    [ObservableProperty] private HardwareMonitorState _state;
    [ObservableProperty] private HardwareSnapshot? _snapshot;
    [ObservableProperty] private string _status = "Off.";

    public HardwareMonitor(AppSettings settings, Action saveSettings, IAppLog log, Dispatcher ui)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        _log = log;
        _ui = ui;
    }

    public IReadOnlyList<FanRule> Rules => _settings.FanRules;

    public bool IsRunning => State == HardwareMonitorState.Running;

    /// <summary>Starts (or reconnects to) the hardware helper. Windows shows its approval prompt.</summary>
    public async Task<bool> StartAsync()
    {
        if (State != HardwareMonitorState.Off)
        {
            return State == HardwareMonitorState.Running;
        }

        State = HardwareMonitorState.Starting;
        Status = "Waiting for Windows to approve the hardware helper…";
        var pipeName = HostProtocol.PipeName(WindowsIdentity.GetCurrent().User?.Value ?? "");
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate Universal RGB.");
            Process.Start(new ProcessStartInfo(exe, HostProtocol.Argument)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });

            Status = "Starting the hardware helper…";
            await pipe.ConnectAsync(ConnectTimeout, CancellationToken.None);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            await pipe.DisposeAsync();
            State = HardwareMonitorState.Off;
            Status = "Windows didn't get approval, so temperatures and fan control are off.";
            _log.Info("Hardware helper: elevation declined.");
            return false;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync();
            State = HardwareMonitorState.Off;
            Status = "The hardware helper did not start: " + ex.Message;
            _log.Warn("Hardware helper did not start.", ex);
            return false;
        }

        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        _cts = new CancellationTokenSource();
        var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _ = ReadLoopAsync(reader, _cts.Token);
        State = HardwareMonitorState.Running;
        Status = "Running.";
        _log.Info("Hardware helper connected.");
        await SendAsync(new HostMessage { Type = HostMessage.RulesType, Rules = Rules });
        return true;
    }

    /// <summary>Stops the helper; every fan goes back to the BIOS settings.</summary>
    public async Task StopAsync()
    {
        if (State != HardwareMonitorState.Running)
        {
            return;
        }

        // Stop listening first, so the helper closing the pipe is not reported as an unexpected disconnect.
        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }

        await SendAsync(new HostMessage { Type = HostMessage.ExitType });
        await DisconnectAsync("Stopped. Fans are back on your BIOS settings.");
    }

    /// <summary>Saves the fan rules and applies them right away when the helper runs.</summary>
    public async Task SetRulesAsync(IReadOnlyList<FanRule> rules)
    {
        _settings.FanRules = HostProtocol.Sanitize(rules).ToList();
        _saveSettings();
        if (State == HardwareMonitorState.Running)
        {
            await SendAsync(new HostMessage { Type = HostMessage.RulesType, Rules = _settings.FanRules });
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _writeGate.Dispose();
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(token);
                if (line is null)
                {
                    break;
                }

                if (HostProtocol.Parse(line) is { Type: HostMessage.SnapshotType, Snapshot: { } snapshot })
                {
                    await _ui.InvokeAsync(() => Snapshot = snapshot);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            reader.Dispose();
        }

        if (!token.IsCancellationRequested)
        {
            _log.Warn("Hardware helper disconnected.");
            await _ui.InvokeAsync(() => DisconnectAsync("The hardware helper stopped. Fans are back on your BIOS settings.")).Task.Unwrap();
        }
    }

    private async Task SendAsync(HostMessage message)
    {
        if (_writer is null)
        {
            return;
        }

        await _writeGate.WaitAsync();
        try
        {
            await _writer.WriteLineAsync(HostProtocol.Serialize(message));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.Warn("Sending to the hardware helper failed.", ex);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task DisconnectAsync(string status)
    {
        if (State == HardwareMonitorState.Off)
        {
            return;
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }

        _writer = null;
        if (_pipe is not null)
        {
            await _pipe.DisposeAsync();
            _pipe = null;
        }

        Snapshot = null;
        State = HardwareMonitorState.Off;
        Status = status;
    }

    partial void OnStateChanged(HardwareMonitorState value) => OnPropertyChanged(nameof(IsRunning));
}
