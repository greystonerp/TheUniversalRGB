namespace UniversalRGB.Core.Usage;

/// <summary>How the in-game overlay looks and behaves. Every option is set in the app (Overlay page), never on the overlay itself.</summary>
public sealed class OverlayConfig
{
    /// <summary>glass, dark, minimal or terminal.</summary>
    public string Theme { get; set; } = "glass";

    /// <summary>list (label and value rows), gauges, graphs, tiles or telemetry.</summary>
    public string Style { get; set; } = "list";

    /// <summary>Size in percent (50-200).</summary>
    public int Scale { get; set; } = 100;

    /// <summary>Background opacity in percent (0-100).</summary>
    public int Opacity { get; set; } = 85;

    /// <summary>tl, tr, bl, br, or custom (dragged to <see cref="X"/>, <see cref="Y"/>).</summary>
    public string Position { get; set; } = "tl";

    /// <summary>Custom position in screen pixels from the top-left of the chosen monitor's work area.</summary>
    public double? X { get; set; }

    public double? Y { get; set; }

    /// <summary>Monitor device name (e.g. \\.\DISPLAY2); empty for the primary monitor.</summary>
    public string? Monitor { get; set; }

    public string Accent { get; set; } = "#4ade80";

    /// <summary>Shown metrics, in order (see <see cref="OverlayMetrics.All"/>).</summary>
    public List<string> Metrics { get; set; } = ["FPS", "GPU", "CPU", "RAM", "Temperature"];

    public bool Horizontal { get; set; }

    public int CornerRadius { get; set; } = 8;

    /// <summary>Usage bars under values (list and tiles styles).</summary>
    public bool Bars { get; set; } = true;

    /// <summary>solid or segmented.</summary>
    public string BarStyle { get; set; } = "solid";

    /// <summary>both, c or f.</summary>
    public string TemperatureUnits { get; set; } = "both";

    /// <summary>Mouse clicks pass through to the game.</summary>
    public bool ClickThrough { get; set; } = true;

    public bool SnapToGrid { get; set; } = true;

    /// <summary>Leave the overlay out of screenshots, recordings and streams (where Windows supports it).</summary>
    public bool HideFromCapture { get; set; }

    /// <summary>Only show while the app in front is drawing frames (a game), so it stays off the desktop.</summary>
    public bool OnlyWhileGaming { get; set; }

    /// <summary>Hide while a strict competitive anti-cheat (FACEIT) runs.</summary>
    public bool HideForStrictAntiCheat { get; set; } = true;

    /// <summary>How often values refresh, in milliseconds (500, 1000 or 2000).</summary>
    public int RefreshMs { get; set; } = 1000;

    public OverlayConfig Clone()
    {
        var copy = (OverlayConfig)MemberwiseClone();
        copy.Metrics = [.. Metrics];
        return copy;
    }

    /// <summary>Keeps values inside their ranges (settings files can be edited by hand).</summary>
    public void Normalize()
    {
        Scale = Math.Clamp(Scale, 50, 200);
        Opacity = Math.Clamp(Opacity, 0, 100);
        CornerRadius = Math.Clamp(CornerRadius, 0, 24);
        RefreshMs = RefreshMs switch { <= 500 => 500, >= 2000 => 2000, _ => 1000 };
        Metrics = Metrics.Where(OverlayMetrics.All.Contains).Distinct().ToList();
        if (Metrics.Count == 0)
        {
            Metrics = ["FPS"];
        }

        Theme = OverlayPresets.Themes.Contains(Theme) ? Theme : "glass";
        Style = OverlayPresets.Styles.Contains(Style) ? Style : "list";
        Position = Position is "tl" or "tr" or "bl" or "br" or "custom" ? Position : "tl";
        TemperatureUnits = TemperatureUnits is "both" or "c" or "f" ? TemperatureUnits : "both";
        BarStyle = BarStyle == "segmented" ? "segmented" : "solid";
    }
}

/// <summary>Everything the overlay can show.</summary>
public static class OverlayMetrics
{
    public static IReadOnlyList<string> All { get; } =
    [
        "FPS", "FPS Average", "1% Low", "0.1% Low", "Frametime", "Stutters",
        "GPU", "GPU Temp", "GPU Hot Spot", "GPU Clock", "GPU Memory Clock", "GPU Power", "VRAM",
        "CPU", "CPU Temp", "CPU Clock", "CPU Power",
        "RAM", "Temperature",
        "Ping", "Jitter", "Packet Loss", "Download", "Upload",
        "Disk", "Battery", "Time",
    ];
}

public sealed record OverlayPreset(string Name, string Description, Action<OverlayConfig> Apply);

/// <summary>The ready-made looks; each one sets the style, theme and metrics, and everything stays adjustable afterwards.</summary>
public static class OverlayPresets
{
    public static IReadOnlyList<string> Themes { get; } = ["glass", "dark", "minimal", "terminal"];

    public static IReadOnlyList<string> Styles { get; } = ["list", "gauges", "graphs", "tiles", "telemetry"];

    public static IReadOnlyList<OverlayPreset> All { get; } =
    [
        new("Minimal Competitive", "Small footprint, clean text, minimal distractions.", c =>
        {
            c.Style = "list";
            c.Theme = "dark";
            c.Bars = false;
            c.Horizontal = false;
            c.Metrics = ["FPS", "GPU", "CPU", "RAM", "GPU Temp"];
        }),
        new("Hardware Monitor", "Color-coded utilization bars and live statistics.", c =>
        {
            c.Style = "list";
            c.Theme = "dark";
            c.Bars = true;
            c.BarStyle = "solid";
            c.Horizontal = false;
            c.Metrics = ["GPU", "CPU", "RAM", "VRAM"];
        }),
        new("Digital Dashboard", "Circular gauges and modern instrumentation.", c =>
        {
            c.Style = "gauges";
            c.Theme = "dark";
            c.Horizontal = true;
            c.Metrics = ["FPS", "GPU", "CPU", "Temperature"];
        }),
        new("Advanced Benchmark", "Live graphs, frame spikes and performance history.", c =>
        {
            c.Style = "graphs";
            c.Theme = "dark";
            c.Horizontal = false;
            c.Metrics = ["FPS", "Frametime", "1% Low", "GPU", "CPU"];
        }),
        new("Modern Glass", "Transparent panels, rounded corners and glass effects.", c =>
        {
            c.Style = "tiles";
            c.Theme = "glass";
            c.Horizontal = true;
            c.CornerRadius = 12;
            c.Metrics = ["FPS", "GPU", "CPU", "RAM"];
        }),
        new("Extreme Telemetry", "Maximum information for advanced troubleshooting.", c =>
        {
            c.Style = "telemetry";
            c.Theme = "terminal";
            c.Horizontal = false;
            c.Metrics = ["GPU", "CPU", "RAM", "VRAM", "FPS", "Ping"];
        }),
    ];
}
