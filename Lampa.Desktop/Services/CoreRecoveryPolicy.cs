namespace Lampa.Desktop.Services;

/// <summary>A slow loopback probe is not evidence that a running core died.</summary>
public sealed class CoreRecoveryPolicy
{
    public int PortFailures { get; private set; }
    public void Reset() => PortFailures = 0;
    public bool ShouldRestart(bool processAlive, bool portReady)
    {
        if (!processAlive) return true;
        if (portReady) { Reset(); return false; }
        return ++PortFailures >= 3;
    }
}
