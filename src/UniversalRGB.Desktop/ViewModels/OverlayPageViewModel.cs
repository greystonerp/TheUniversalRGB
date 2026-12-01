using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using UniversalRGB.Core.Devices;
using UniversalRGB.Core.Usage;
using UniversalRGB.Desktop.Services;
using Forms = System.Windows.Forms;

namespace UniversalRGB.Desktop.ViewModels;

public sealed record MonitorOption(string DeviceName, string Label);

public sealed record AccentOption(string Hex, string Name)
{
    public System.Windows.Media.Brush Brush { get; } = NamedSwatch.From(Name, RgbColor.FromHex(Hex)).Brush;
}

/// <summary>One metric in the Overlay page's list: on/off plus moving it up or down the overlay.</summary>
public sealed partial class MetricToggle(string key, bool isOn, OverlayPageViewModel owner) : ObservableObject
{
    [ObservableProperty] private bool _isOn = isOn;

    public string Key { get; } = key;

    [RelayCommand]
    private void MoveUp() => owner.MoveMetric(Key, -1);

    [RelayCommand]
    private void MoveDown() => owner.MoveMetric(Key, +1);

    partial void OnIsOnChanged(bool value) => owner.SetMetric(Key, value);
}

/// <summary>
/// The Overlay page (simple mode): every look and behavior option, presets, undo/redo, import/export of overlay
/// themes, and moving the overlay on screen. Changes apply to the live overlay and the preview at once.
/// </summary>
public sealed partial class OverlayPageViewModel : ObservableObject
{
    private const int MaxHistory = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly OverlayService _service;
    private readonly UsageMonitor _usage;
    private readonly Stack<OverlayConfig> _undo = new();
    private readonly Stack<OverlayConfig> _redo = new();
    private IDisposable? _lease;
    private bool _rebuilding;
    private string? _lastSetting;
    private DateTime _lastChange;

    public OverlayPageViewModel(OverlayService service, UsageMonitor usage)
    {
        _service = service;
        _usage = usage;
        service.PropertyChanged += OnServiceChanged;
        RebuildMetrics();
    }

    private OverlayConfig C => _service.Config;

    public OverlayViewModel Preview => _service.Model;

    public IReadOnlyList<OverlayPreset> Presets => OverlayPresets.All;

    public IReadOnlyList<AccentOption> Accents { get; } =
    [
        new("#4ADE80", "Green"), new("#22D3EE", "Cyan"), new("#60A5FA", "Blue"), new("#A78BFA", "Purple"), new("#F472B6", "Pink"),
        new("#F87171", "Red"), new("#FB923C", "Orange"), new("#FACC15", "Yellow"), new("#FFFFFF", "White"),
    ];

    public ObservableCollection<MetricToggle> Metrics { get; } = [];

    public IReadOnlyList<MonitorOption> Monitors { get; } = Forms.Screen.AllScreens
        .Select((s, i) => new MonitorOption(s.DeviceName, $"Display {i + 1}{(s.Primary ? " (main)" : "")} · {s.Bounds.Width}×{s.Bounds.Height}"))
        .ToList();

    public bool Enabled
    {
        get => _service.IsEnabled;
        set => _service.SetEnabled(value);
    }

    public bool IsMoving => _service.IsEditing;

    public string? HiddenReason => _service.HiddenReason;

    public string HotkeyHint => _service.HotkeyAvailable
        ? $"Toggle it anywhere with {OverlayService.HotkeyText}, or from the tray icon."
        : $"{OverlayService.HotkeyText} is taken by another app, so use this switch or the tray icon.";

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public string Theme { get => C.Theme; set => Change(c => c.Theme = value); }

    public string Style { get => C.Style; set => Change(c => c.Style = value); }

    public double Scale { get => C.Scale; set => Change(c => c.Scale = (int)Math.Round(value)); }

    public double Opacity { get => C.Opacity; set => Change(c => c.Opacity = (int)Math.Round(value)); }

    public double CornerRadius { get => C.CornerRadius; set => Change(c => c.CornerRadius = (int)Math.Round(value)); }

    public bool Horizontal { get => C.Horizontal; set => Change(c => c.Horizontal = value); }

    public bool Bars { get => C.Bars; set => Change(c => c.Bars = value); }

    public string BarStyle { get => C.BarStyle; set => Change(c => c.BarStyle = value); }

    public string TemperatureUnits { get => C.TemperatureUnits; set => Change(c => c.TemperatureUnits = value); }

    public string Accent
    {
        get => C.Accent.ToUpperInvariant();
        set
        {
            if (RgbColor.TryParseHex(value, out var color))
            {
                Change(c => c.Accent = $"#{color.R:X2}{color.G:X2}{color.B:X2}");
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public string Position { get => C.Position; set => Change(c => c.Position = value); }

    public bool IsCustomPosition => C.Position == "custom";

    public MonitorOption? Monitor
    {
        get => Monitors.FirstOrDefault(m => m.DeviceName == C.Monitor) ?? Monitors.FirstOrDefault(m => m.Label.Contains("(main)")) ?? Monitors.FirstOrDefault();
        set => Change(c => c.Monitor = value?.DeviceName);
    }

    public bool SnapToGrid { get => C.SnapToGrid; set => Change(c => c.SnapToGrid = value); }

    public bool ClickThrough { get => C.ClickThrough; set => Change(c => c.ClickThrough = value); }

    public bool HideFromCapture { get => C.HideFromCapture; set => Change(c => c.HideFromCapture = value); }

    public bool OnlyWhileGaming { get => C.OnlyWhileGaming; set => Change(c => c.OnlyWhileGaming = value); }

    public bool HideForStrictAntiCheat { get => C.HideForStrictAntiCheat; set => Change(c => c.HideForStrictAntiCheat = value); }

    public string RefreshMs { get => C.RefreshMs.ToString(); set => Change(c => c.RefreshMs = int.TryParse(value, out var ms) ? ms : 1000); }

    /// <summary>Keeps the preview live while the page is open.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            _lease ??= _usage.Acquire();
        }
        else
        {
            _lease?.Dispose();
            _lease = null;
            if (_service.IsEditing)
            {
                _service.StopMoving();
            }
        }
    }

    [RelayCommand]
    private void ApplyPreset(OverlayPreset preset) => Change(preset.Apply);

    [RelayCommand]
    private void PickAccent(AccentOption accent) => Accent = accent.Hex;

    [RelayCommand]
    private void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        _redo.Push(C.Clone());
        _service.ReplaceConfig(_undo.Pop());
        RaiseAll();
    }

    [RelayCommand]
    private void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        _undo.Push(C.Clone());
        _service.ReplaceConfig(_redo.Pop());
        RaiseAll();
    }

    [RelayCommand]
    private void ResetDefaults()
    {
        Remember();
        _service.ReplaceConfig(new OverlayConfig());
        RaiseAll();
    }

    [RelayCommand]
    private void ToggleMoving()
    {
        if (_service.IsEditing)
        {
            _service.StopMoving();
        }
        else
        {
            Remember();
            _service.StartMoving();
        }
    }

    [RelayCommand]
    private void ResetPosition()
    {
        Remember();
        _service.ResetPosition();
        RaiseAll();
    }

    [RelayCommand]
    private void Export()
    {
        var dialog = new SaveFileDialog { Filter = "Overlay theme (*.json)|*.json", FileName = "UniversalRGB-overlay.json" };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(C, JsonOptions));
        }
    }

    [RelayCommand]
    private void Import()
    {
        var dialog = new OpenFileDialog { Filter = "Overlay theme (*.json)|*.json" };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var imported = JsonSerializer.Deserialize<OverlayConfig>(File.ReadAllText(dialog.FileName), JsonOptions)
                           ?? throw new JsonException("The file is empty.");
            imported.Normalize();
            Remember();
            _service.ReplaceConfig(imported);
            RaiseAll();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Views.DialogWindow.Alert("Couldn't import that overlay theme", ex.Message, error: true);
        }
    }

    internal void SetMetric(string key, bool on)
    {
        if (_rebuilding)
        {
            return;
        }

        Change(c =>
        {
            if (on && !c.Metrics.Contains(key))
            {
                c.Metrics.Add(key);
            }
            else if (!on && c.Metrics.Count > 1)
            {
                c.Metrics.Remove(key);
            }
        });
    }

    internal void MoveMetric(string key, int direction)
    {
        var index = C.Metrics.IndexOf(key);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= C.Metrics.Count)
        {
            return;
        }

        Change(c => (c.Metrics[index], c.Metrics[target]) = (c.Metrics[target], c.Metrics[index]));
    }

    /// <summary>Applies an edit; quick repeats of the same setting (dragging a slider) count as one undo step.</summary>
    private void Change(Action<OverlayConfig> edit, [System.Runtime.CompilerServices.CallerMemberName] string? setting = null)
    {
        var now = DateTime.UtcNow;
        if (setting != _lastSetting || now - _lastChange > TimeSpan.FromMilliseconds(800))
        {
            Remember();
        }

        _lastSetting = setting;
        _lastChange = now;
        edit(C);
        _service.ConfigChanged();
        RaiseAll();
    }

    private void Remember()
    {
        _undo.Push(C.Clone());
        while (_undo.Count > MaxHistory)
        {
            var kept = _undo.Take(MaxHistory).Reverse().ToList();
            _undo.Clear();
            kept.ForEach(_undo.Push);
        }

        _redo.Clear();
    }

    /// <summary>Shown metrics first, in overlay order, then the rest.</summary>
    private void RebuildMetrics()
    {
        _rebuilding = true;
        Metrics.Clear();
        foreach (var key in C.Metrics.Concat(OverlayMetrics.All.Where(m => !C.Metrics.Contains(m))))
        {
            Metrics.Add(new MetricToggle(key, C.Metrics.Contains(key), this));
        }

        _rebuilding = false;
    }

    private void RaiseAll()
    {
        RebuildMetrics();
        OnPropertyChanged(string.Empty);
    }

    private void OnServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OverlayService.IsEnabled):
                OnPropertyChanged(nameof(Enabled));
                break;
            case nameof(OverlayService.IsEditing):
                OnPropertyChanged(nameof(IsMoving));
                break;
            case nameof(OverlayService.HiddenReason):
                OnPropertyChanged(nameof(HiddenReason));
                break;
            case nameof(OverlayService.HotkeyAvailable):
                OnPropertyChanged(nameof(HotkeyHint));
                break;
            case nameof(OverlayService.Config):
                RaiseAll();
                break;
        }
    }
}
