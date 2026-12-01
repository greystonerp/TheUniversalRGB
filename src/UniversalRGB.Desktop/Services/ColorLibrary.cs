using System.Collections.ObjectModel;
using System.Windows.Media;
using UniversalRGB.Core.Devices;
using UniversalRGB.Core.Storage;

namespace UniversalRGB.Desktop.Services;

public sealed record NamedSwatch(string Name, SolidColorBrush Brush)
{
    public static NamedSwatch From(string name, RgbColor color)
    {
        var brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        brush.Freeze();
        return new NamedSwatch(name, brush);
    }
}

/// <summary>"My colors": colors saved in any color picker, shared by every picker and kept in the settings.</summary>
public static class ColorLibrary
{
    public const int MaxSaved = 16;

    private static AppSettings? _settings;
    private static Action? _save;

    public static ObservableCollection<NamedSwatch> Saved { get; } = [];

    public static void Initialize(AppSettings settings, Action save)
    {
        _settings = settings;
        _save = save;
        Saved.Clear();
        foreach (var hex in settings.SavedColors.Take(MaxSaved))
        {
            if (RgbColor.TryParseHex(hex, out var color))
            {
                Saved.Add(NamedSwatch.From(Hex(color), color));
            }
        }
    }

    /// <summary>Saves a color at the front of the list (moving it there if it is already saved).</summary>
    public static void Add(Color color)
    {
        var rgb = new RgbColor(color.R, color.G, color.B);
        var hex = Hex(rgb);
        if (Saved.FirstOrDefault(s => s.Name == hex) is { } existing)
        {
            Saved.Remove(existing);
        }

        Saved.Insert(0, NamedSwatch.From(hex, rgb));
        while (Saved.Count > MaxSaved)
        {
            Saved.RemoveAt(Saved.Count - 1);
        }

        Persist();
    }

    public static void Remove(string hex)
    {
        if (Saved.FirstOrDefault(s => s.Name == hex) is { } existing)
        {
            Saved.Remove(existing);
            Persist();
        }
    }

    private static string Hex(RgbColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static void Persist()
    {
        if (_settings is null)
        {
            return;
        }

        _settings.SavedColors = Saved.Select(s => s.Name).ToList();
        _save?.Invoke();
    }
}
