using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using UniversalRGB.Core.Usage;
using Forms = System.Windows.Forms;

namespace UniversalRGB.Desktop.Views;

/// <summary>
/// The on-screen overlay: a separate, small, non-activating window that stays on top. It never touches games (no
/// injection, no hooks, no game memory). Clicks pass through unless you turn that off or are moving it. Positions are
/// kept in screen pixels relative to the chosen monitor, so they stay right with per-monitor scaling.
/// </summary>
public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoActivate = 0x10;
    private const uint WdaNone = 0, WdaExcludeFromCapture = 0x11;
    private const int GridPixels = 8;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly DispatcherTimer _keepOnTop = new() { Interval = TimeSpan.FromSeconds(3) };
    private OverlayConfig _config = new();
    private bool _editing;

    public OverlayWindow(object viewModel)
    {
        InitializeComponent();
        Panel.DataContext = viewModel;
        SourceInitialized += (_, _) =>
        {
            var handle = Handle;
            SetWindowLong(handle, GwlExStyle, GetWindowLong(handle, GwlExStyle) | WsExToolWindow | WsExNoActivate);
            ApplyStyles();
        };
        SizeChanged += (_, _) => Place();
        Loaded += (_, _) => Place();
        MouseLeftButtonDown += OnMouseDown;
        _keepOnTop.Tick += (_, _) => KeepOnTop();
        _keepOnTop.Start();
        Closed += (_, _) => _keepOnTop.Stop();
    }

    /// <summary>Raised after the overlay was dragged: monitor device name and pixel offset from its work area.</summary>
    public event Action<string, int, int>? Moved;

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    public void ApplyConfig(OverlayConfig config)
    {
        _config = config;
        ApplyStyles();
        Place();
    }

    public void SetEditMode(bool editing)
    {
        _editing = editing;
        IsHitTestVisible = editing;
        Cursor = editing ? Cursors.SizeAll : null;
        ApplyStyles();
    }

    private void ApplyStyles()
    {
        var handle = Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var style = GetWindowLong(handle, GwlExStyle);
        style = _config.ClickThrough && !_editing ? style | WsExTransparent : style & ~WsExTransparent;
        SetWindowLong(handle, GwlExStyle, style);
        SetWindowDisplayAffinity(handle, _config.HideFromCapture ? WdaExcludeFromCapture : WdaNone);
    }

    private Forms.Screen TargetScreen() =>
        Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _config.Monitor) ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];

    /// <summary>Puts the overlay in its corner (or saved spot) on the chosen monitor, in physical pixels.</summary>
    private void Place()
    {
        var handle = Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
        {
            return;
        }

        var area = TargetScreen().WorkingArea;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        const int margin = 14;
        int x, y;
        if (_config.Position == "custom" && _config.X is { } cx && _config.Y is { } cy)
        {
            x = area.Left + (int)Math.Clamp(cx, 0, Math.Max(0, area.Width - width));
            y = area.Top + (int)Math.Clamp(cy, 0, Math.Max(0, area.Height - height));
        }
        else
        {
            x = _config.Position is "tr" or "br" ? area.Right - width - margin : area.Left + margin;
            y = _config.Position is "bl" or "br" ? area.Bottom - height - margin : area.Top + margin;
        }

        SetWindowPos(handle, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_editing || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        DragMove();
        var handle = Handle;
        if (!GetWindowRect(handle, out var rect))
        {
            return;
        }

        var screen = Forms.Screen.FromHandle(handle);
        var area = screen.WorkingArea;
        var x = rect.Left - area.Left;
        var y = rect.Top - area.Top;
        if (_config.SnapToGrid)
        {
            x = (int)Math.Round(x / (double)GridPixels) * GridPixels;
            y = (int)Math.Round(y / (double)GridPixels) * GridPixels;
        }

        Moved?.Invoke(screen.DeviceName, Math.Max(0, x), Math.Max(0, y));
    }

    /// <summary>Other windows can claim "topmost" too; quietly re-assert it without taking focus.</summary>
    private void KeepOnTop()
    {
        var handle = Handle;
        if (handle != IntPtr.Zero)
        {
            SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}
