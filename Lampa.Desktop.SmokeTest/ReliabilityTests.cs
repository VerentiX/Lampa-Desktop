using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Lampa.Desktop.Services;

internal static class ReliabilityTests
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    public static void Run()
    {
        var policy = new CoreRecoveryPolicy();
        Check(!policy.ShouldRestart(true, false), "one slow probe keeps the live core");
        Check(!policy.ShouldRestart(true, false), "two slow probes keep the live core");
        Check(policy.ShouldRestart(true, false), "three consecutive failures recover a stuck core");
        Check(!policy.ShouldRestart(true, true), "successful probe resets the failure streak");
        Check(!policy.ShouldRestart(true, false), "an old failure streak cannot trigger another restart");
        Check(policy.ShouldRestart(false, false), "a genuinely exited core recovers immediately");
        Check(TunAdapter.IsOurs("Lampa", "Wintun Userspace Tunnel"), "the Lampa WinTun adapter is recognized");
        Check(!TunAdapter.IsOurs("Ethernet", "Realtek"), "a physical adapter is not treated as the VPN tunnel");

        var factory = typeof(ConnectionSupervisor).Assembly.GetType("Lampa.Desktop.AppIconFactory")!;
        var kind = factory.GetNestedType("StatusKind", BindingFlags.Public)!;
        var create = factory.GetMethod("CreateTrayIcon", BindingFlags.Public | BindingFlags.Static)!;
        var status = Enum.Parse(kind, "Connected");
        // Supply artwork without initialising the WPF pack URI scheme in a console test.
        using var artwork = new System.Drawing.Bitmap(32, 32);
        var sourceArt = factory.GetField("_sourceArt", BindingFlags.NonPublic | BindingFlags.Static)!;
        sourceArt.SetValue(null, artwork);
        void ReplaceIcon() { using var icon = (System.Drawing.Icon)create.Invoke(null, [status])!; }
        for (var i = 0; i < 10; i++) ReplaceIcon();
        using var process = Process.GetCurrentProcess();
        var beforeUser = GetGuiResources(process.Handle, 1);
        var beforeGdi = GetGuiResources(process.Handle, 0);
        for (var i = 0; i < 500; i++) ReplaceIcon();
        var userGrowth = (long)GetGuiResources(process.Handle, 1) - beforeUser;
        var gdiGrowth = (long)GetGuiResources(process.Handle, 0) - beforeGdi;
        Check(userGrowth < 8 && gdiGrowth < 8,
            $"500 tray icon replacements do not leak handles (USER delta={userGrowth}, GDI delta={gdiGrowth})");
        sourceArt.SetValue(null, null);
        Console.WriteLine("RELIABILITY_TESTS=OK");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
