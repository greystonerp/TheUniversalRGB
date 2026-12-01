using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversalRGB.Core.Diagnostics;
using UniversalRGB.Core.Storage;
using UniversalRGB.Core.Usage;
using UniversalRGB.Desktop.ViewModels;
using UniversalRGB.Desktop.Views;
using UniversalRGB.Drivers.Detection;

namespace UniversalRGB.Desktop.Services;

/// <summary>
/// Owns the stats overlay: shows and hides it (Overlay page, Usage tab, tray menu or Ctrl+Alt+O), applies its look,
/// lets it be dragged into place and saves where it was put. The hotkey uses the standard RegisterHotKey API, not a
/// keyboard hook. The overlay steps aside while a strict anti-cheat (FACEIT) runs, and optionally while no game runs.
/// </summary>
public sealed partial class OverlayService : ObservableObject, IDisposable
{
    public const string HotkeyText = "Ctrl+Alt+O";

    private const int HotkeyId = 0x5552;
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000, KeyO = 0x4F;

    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly UsageMonitor _usage;
    private readonly IAppLog _log;
    private readonly DispatcherTimer _guard = new() { Interval = TimeSpan.FromSeconds(2) };
    private OverlayWindow? _window;
    private IDisposable? _lease;
    private HwndSource? _hotkeyWindow;

    /// <summary>The user wants the overlay (saved).</summary>
    [ObservableProperty] private bool _isEnabled;

    /// <summary>The overlay is on screen right now.</summary>
    [ObservableProperty] private bool _isVisible;

    /// <summary>Why the overlay is hidden although it is on (e.g. "FACEIT anti-cheat is running").</summary>
    [ObservableProperty] private string? _hiddenReason;

    [ObservableProperty] private bool _hotkeyAvailable;

    /// <summary>The overlay can be dragged on screen.</summary>
    [ObservableProperty] private bool _isEditing;

    public OverlayService(AppSettings settings, Action saveSettings, UsageMonitor usage, IAppLog log)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        _usage = usage;
        _log = log;
        Config.Normalize();
        Model = new OverlayViewModel(usage);
        Model.ApplyConfig(Config);
        usage.Updated += (_, _) => Model.Refresh();
        _guard.Tick += (_, _) => Apply();
    }

    public OverlayConfig Config => _settings.Overlay;

    /// <summary>Shared by the overlay window and the live preview on the Overlay page.</summary>
    public OverlayViewModel Model { get; }

    /// <summary>Registers the hotkey and brings the overlay back if it was on when the app closed.</summary>
    public void Initialize()
    {
        _hotkeyWindow = new HwndSource(new HwndSourceParameters("UniversalRGB.Hotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _hotkeyWindow.AddHook(OnMessage);
        HotkeyAvailable = RegisterHotKey(_hotkeyWindow.Handle, HotkeyId, ModControl | ModAlt | ModNoRepeat, KeyO);
        if (!HotkeyAvailable)
        {
            _log.Warn($"{HotkeyText} is already used by another app; the overlay can still be toggled in Universal RGB or the tray.");
        }

        _usage.SetInterval(Config.RefreshMs);
        IsEnabled = _settings.OverlayEnabled;
        Apply();
    }

    public void Toggle() => SetEnabled(!IsEnabled);

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
        if (_settings.OverlayEnabled != enabled)
        {
            _settings.OverlayEnabled = enabled;
            _saveSettings();
        }

        if (!enabled)
        {
            IsEditing = false;
        }

        Apply();
    }

    /// <summary>Call after changing <see cref="Config"/>: saves it and updates the overlay and preview.</summary>
    public void ConfigChanged()
    {
        Config.Normalize();
        _saveSettings();
        _usage.SetInterval(Config.RefreshMs);
        Model.ApplyConfig(Config);
        _window?.ApplyConfig(Config);
        Apply();
    }

    /// <summary>Replaces the whole configuration (undo/redo, import, reset).</summary>
    public void ReplaceConfig(OverlayConfig config)
    {
        _settings.Overlay = config.Clone();
        ConfigChanged();
        OnPropertyChanged(nameof(Config));
    }

    /// <summary>Lets the overlay be dragged on screen (it is shown even if it would otherwise be hidden).</summary>
    public void StartMoving()
    {
        if (!IsEnabled)
        {
            SetEnabled(true);
        }

        IsEditing = true;
        Model.IsEditing = true;
        Apply();
        _window?.SetEditMode(true);
    }

    public void StopMoving()
    {
        IsEditing = false;
        Model.IsEditing = false;
        _window?.SetEditMode(false);
        Apply();
    }

    public void ResetPosition()
    {
        Config.Position = "tl";
        Config.X = null;
        Config.Y = null;
        Config.Monitor = null;
        ConfigChanged();
        OnPropertyChanged(nameof(Config));
    }

    public void Dispose()
    {
        _guard.Stop();
        HideWindow();
        if (_hotkeyWindow is not null)
        {
            UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
            _hotkeyWindow.Dispose();
            _hotkeyWindow = null;
        }
    }

    /// <summary>Shows the overlay when it is on and nothing says it should step aside; re-checked every 2 s.</summary>
    private void Apply()
    {
        if (!IsEnabled)
        {
            _guard.Stop();
            HiddenReason = null;
            HideWindow();
            return;
        }

        _guard.Start();
        string? reason = null;
        if (Config.HideForStrictAntiCheat && AntiCheatGuard.Detect() is { } platform)
        {
            reason = $"{platform} is running, so the overlay is hidden until it closes.";
        }
        else if (Config.OnlyWhileGaming && !IsEditing && _usage.Fps is null)
        {
            reason = _usage.Hardware.IsRunning
                ? "Waiting for a game: the overlay shows while the app in front is drawing frames."
                : "\"Only while a game runs\" needs the hardware monitor (it detects games by their frame rate).";
        }

        if (reason != HiddenReason)
        {
            HiddenReason = reason;
            if (reason is not null)
            {
                _log.Info("Overlay hidden: " + reason);
            }
        }

        if (reason is null)
        {
            ShowWindow();
        }
        else
        {
            HideWindow();
        }
    }

    private void ShowWindow()
    {
        if (_window is not null)
        {
            return;
        }

        _lease ??= _usage.Acquire();
        Model.Refresh();
        _window = new OverlayWindow(Model);
        _window.Moved += OnMoved;
        _window.ApplyConfig(Config);
        _window.Show();
        _window.SetEditMode(IsEditing);
        IsVisible = true;
    }

    private void HideWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Moved -= OnMoved;
        _window.Close();
        _window = null;
        _lease?.Dispose();
        _lease = null;
        IsVisible = false;
    }

    private void OnMoved(string monitor, int x, int y)
    {
        Config.Position = "custom";
        Config.Monitor = monitor;
        Config.X = x;
        Config.Y = y;
        ConfigChanged();
        OnPropertyChanged(nameof(Config));
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            Toggle();
            handled = true;
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
