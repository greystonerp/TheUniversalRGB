using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UniversalRGB.Core.Devices;
using UniversalRGB.Desktop.Services;

namespace UniversalRGB.Desktop.Controls;

/// <summary>HSV color picker: saturation/value square, hue slider, HEX/RGB entry and presets.</summary>
public partial class ColorPicker : UserControl
{
    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(
        nameof(Color), typeof(Color), typeof(ColorPicker),
        new FrameworkPropertyMetadata(Colors.Cyan, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnColorPropertyChanged));

    /// <summary>
    /// Vivid colors first, then softer and white tones. LEDs cannot show dark shades (they just look dim), so the
    /// palette sticks to saturated colors and colors mixed with white.
    /// </summary>
    private static readonly (string Name, string Hex)[] Palette =
    [
        ("Red", "#FF1E1E"), ("Orange", "#FF6A00"), ("Amber", "#FFAA00"), ("Yellow", "#FFE600"),
        ("Lime", "#9BFF00"), ("Green", "#00FF3C"), ("Spring green", "#00FFA2"), ("Cyan", "#00E5FF"),
        ("Sky blue", "#009DFF"), ("Blue", "#1F3BFF"), ("Purple", "#8A2BFF"), ("Magenta", "#FF00D4"),
        ("Hot pink", "#FF3D7F"), ("Coral", "#FF7F6B"), ("Peach", "#FFB48A"), ("Gold", "#FFC94A"),
        ("Pale green", "#A8FF9E"), ("Aqua", "#7DFFE0"), ("Ice", "#BDF4FF"), ("Periwinkle", "#8FA2FF"),
        ("Lavender", "#C9A7FF"), ("Pink", "#FFB3E6"), ("Warm white", "#FFD8A8"), ("White", "#FFFFFF"),
    ];

    private static readonly IReadOnlyList<NamedSwatch> PaletteSwatches =
        Palette.Select(p => NamedSwatch.From(p.Name, RgbColor.FromHex(p.Hex))).ToList();

    private double _hue;
    private double _saturation;
    private double _value;
    private bool _updating;
    private bool _dragging;

    public ColorPicker()
    {
        InitializeComponent();
        Presets.ItemsSource = PaletteSwatches;
        SavedList.ItemsSource = ColorLibrary.Saved;
        ColorLibrary.Saved.CollectionChanged += OnSavedChanged;
        Unloaded += (_, _) => ColorLibrary.Saved.CollectionChanged -= OnSavedChanged;
        Loaded += (_, _) =>
        {
            ColorLibrary.Saved.CollectionChanged -= OnSavedChanged;
            ColorLibrary.Saved.CollectionChanged += OnSavedChanged;
            UpdateSavedHint();
            SyncFromColor(Color);
        };
    }

    public Color Color
    {
        get => (Color)GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    private static void OnColorPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var picker = (ColorPicker)d;
        if (!picker._updating)
        {
            picker.SyncFromColor((Color)e.NewValue);
        }
    }

    private void SyncFromColor(Color color)
    {
        var (h, s, v) = new RgbColor(color.R, color.G, color.B).ToHsv();

        // Keep the current hue for greys/black so the square does not jump to red.
        if (s > 0.001 && v > 0.001)
        {
            _hue = h;
        }

        _saturation = s;
        _value = v;
        _updating = true;
        try
        {
            HueSlider.Value = _hue * 360;
            UpdateVisuals(color);
        }
        finally
        {
            _updating = false;
        }
    }

    private void Commit()
    {
        var rgb = RgbColor.FromHsv(_hue, _saturation, _value);
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        _updating = true;
        try
        {
            Color = color;
            UpdateVisuals(color);
        }
        finally
        {
            _updating = false;
        }
    }

    private void UpdateVisuals(Color color)
    {
        var hueColor = RgbColor.FromHsv(_hue, 1, 1);
        HueLayer.Background = new SolidColorBrush(Color.FromRgb(hueColor.R, hueColor.G, hueColor.B));
        Preview.Background = new SolidColorBrush(color);
        HexBox.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        RBox.Text = color.R.ToString(CultureInfo.InvariantCulture);
        GBox.Text = color.G.ToString(CultureInfo.InvariantCulture);
        BBox.Text = color.B.ToString(CultureInfo.InvariantCulture);
        PlaceThumb();
    }

    private void PlaceThumb()
    {
        var w = SvArea.ActualWidth;
        var h = SvArea.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        Canvas.SetLeft(SvThumb, (_saturation * w) - (SvThumb.Width / 2));
        Canvas.SetTop(SvThumb, ((1 - _value) * h) - (SvThumb.Height / 2));
    }

    private void OnSvSizeChanged(object sender, SizeChangedEventArgs e) => PlaceThumb();

    private void OnSvDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        SvArea.CaptureMouse();
        PickAt(e.GetPosition(SvArea));
    }

    private void OnSvMove(object sender, MouseEventArgs e)
    {
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            PickAt(e.GetPosition(SvArea));
        }
    }

    private void OnSvUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        SvArea.ReleaseMouseCapture();
    }

    private void PickAt(Point p)
    {
        _saturation = Math.Clamp(p.X / Math.Max(1, SvArea.ActualWidth), 0, 1);
        _value = Math.Clamp(1 - (p.Y / Math.Max(1, SvArea.ActualHeight)), 0, 1);
        Commit();
    }

    private void OnHueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating)
        {
            return;
        }

        _hue = e.NewValue / 360.0;
        if (_saturation < 0.05)
        {
            _saturation = 1;
        }

        if (_value < 0.05)
        {
            _value = 1;
        }

        Commit();
    }

    private void OnHexKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnHexCommit(sender, null!);
        }
    }

    private void OnHexCommit(object sender, KeyboardFocusChangedEventArgs? e)
    {
        if (RgbColor.TryParseHex(HexBox.Text, out var rgb))
        {
            Color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        }
        else
        {
            HexBox.Text = $"#{Color.R:X2}{Color.G:X2}{Color.B:X2}";
        }
    }

    private void OnRgbKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnRgbCommit(sender, null!);
        }
    }

    private void OnRgbCommit(object sender, KeyboardFocusChangedEventArgs? e)
    {
        static byte Parse(string text, byte fallback) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? (byte)Math.Clamp(v, 0, 255) : fallback;

        var current = Color;
        Color = Color.FromRgb(Parse(RBox.Text, current.R), Parse(GBox.Text, current.G), Parse(BBox.Text, current.B));
        SyncFromColor(Color);
    }

    private void OnPreset(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SolidColorBrush brush })
        {
            Color = brush.Color;
        }
    }

    private void OnSaveColor(object sender, RoutedEventArgs e) => ColorLibrary.Add(Color);

    private void OnRemoveSaved(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NamedSwatch swatch })
        {
            ColorLibrary.Remove(swatch.Name);
            e.Handled = true;
        }
    }

    private void OnSavedChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateSavedHint();

    private void UpdateSavedHint()
    {
        SavedList.Visibility = ColorLibrary.Saved.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedHint.Visibility = ColorLibrary.Saved.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
