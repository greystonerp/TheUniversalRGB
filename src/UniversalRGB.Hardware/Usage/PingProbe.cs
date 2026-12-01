using System.Net.NetworkInformation;

namespace UniversalRGB.Hardware.Usage;

/// <summary>Measures the round trip to a host (ICMP ping, no administrator rights needed).</summary>
public static class PingProbe
{
    public static async Task<double?> RoundTripAsync(string host, int timeoutMs = 1000)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host.Trim(), timeoutMs).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
