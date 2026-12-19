using System.Net.NetworkInformation;

namespace Lampa.Desktop.Services;

/// <summary>WinTun keeps the Lampa adapter until the previous core has fully released it.</summary>
internal static class TunAdapter
{
    public const string InterfaceName = "Lampa";

    public static bool IsOurs(string name, string description) =>
        name.Equals(InterfaceName, StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith(InterfaceName, StringComparison.OrdinalIgnoreCase)
            && description.Contains("Wintun", StringComparison.OrdinalIgnoreCase));

    public static bool IsPresent() => Find() is not null;

    public static bool IsUp() => Find() is { OperationalStatus: OperationalStatus.Up };

    public static bool WaitUntilGone(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsPresent()) return true;
            Thread.Sleep(200);
        }
        return !IsPresent();
    }

    public static async Task<bool> WaitUntilUpAsync(TimeSpan timeout, Func<bool> coreAlive)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!coreAlive()) return false;
            if (IsUp()) return true;
            await Task.Delay(200).ConfigureAwait(false);
        }
        return coreAlive() && IsUp();
    }

    private static NetworkInterface? Find()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (IsOurs(nic.Name, nic.Description)) return nic;
        }
        return null;
    }
}
