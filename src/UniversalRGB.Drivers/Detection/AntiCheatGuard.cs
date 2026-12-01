using System.Diagnostics;

namespace UniversalRGB.Drivers.Detection;

/// <summary>
/// Competitive platforms whose anti-cheat is strict about anything drawn over the game. FACEIT (mainly Counter-Strike 2
/// matches played through the FACEIT client) blocks unrecognized software, so the overlay steps aside while it runs.
/// Detection only reads the system process list by name; no process is opened or touched.
/// </summary>
public static class AntiCheatGuard
{
    private static readonly (string Platform, string[] Fragments)[] StrictPlatforms =
    [
        ("FACEIT anti-cheat", ["faceit"]),
    ];

    /// <summary>The strict platform that is running right now, or null.</summary>
    public static string? Detect()
    {
        try
        {
            var names = Process.GetProcesses()
                .Select(p =>
                {
                    using (p)
                    {
                        return p.ProcessName;
                    }
                })
                .ToList();
            return Match(names);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static string? Match(IEnumerable<string> processNames)
    {
        var names = processNames.ToList();
        foreach (var (platform, fragments) in StrictPlatforms)
        {
            if (names.Any(n => fragments.Any(f => n.Contains(f, StringComparison.OrdinalIgnoreCase))))
            {
                return platform;
            }
        }

        return null;
    }
}
