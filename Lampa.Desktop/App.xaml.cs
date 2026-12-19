using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using Lampa.Desktop.Services;

namespace Lampa.Desktop;

public partial class App : System.Windows.Application
{
    private const string ShutdownEventName = @"Local\Lampa.Desktop.ShutdownForUninstall";
    private const string StoppedEventName = @"Local\Lampa.Desktop.StoppedForUninstall";
    private const string ShowEventName = @"Local\Lampa.Desktop.ShowWindow";
    private EventWaitHandle? _showEvent;
    private ConnectionHost? _connectionHost;
    private Mutex? _singleInstance;
    private EventWaitHandle? _shutdownEvent;
    private EventWaitHandle? _stoppedEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--connection-host"))
        {
            var dataIndex = Array.IndexOf(e.Args, "--test-data-directory");
            if (dataIndex >= 0 && dataIndex + 1 < e.Args.Length)
            {
                Lampa.Desktop.Models.AppSettings.DataDirectoryOverride = System.IO.Path.GetFullPath(e.Args[dataIndex + 1]);
                SystemProxy.SuppressChangesForTests = true;
            }
            LogStore.FileLabel = "host";
            _singleInstance = new Mutex(true, @"Local\" + ConnectionHostProtocol.PipeName() + ".Owner", out var hostCreated);
            if (!hostCreated) { Shutdown(); return; }
            base.OnStartup(e);
            _connectionHost = new ConnectionHost();
            return;
        }

        if (e.Args.Any(arg => arg.Equals("--shutdown-for-uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            SignalRunningInstanceAndWait();
            try { ConnectionHostProtocol.SendAsync(new HostRequest { Command = "shutdown" }, timeoutSeconds: 10).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException) { }
            Shutdown();
            return;
        }

        if (!IsAdministrator())
        {
            RelaunchElevated(e.Args);
            Shutdown();
            return;
        }

        _singleInstance = new Mutex(true, "Lampa.Desktop.SingleInstance", out var created);
        if (!created)
        {
            try { using var show = EventWaitHandle.OpenExisting(ShowEventName); show.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        base.OnStartup(e);
        _shutdownEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShutdownEventName);
        _stoppedEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StoppedEventName);
        var startInTray = e.Args.Any(arg => arg.Equals("--background", StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow();
        window.Show();
        if (startInTray)
        {
            window.Hide();
            window.ShowInTaskbar = false;
        }
        if (e.Args.Contains("--connect")) _ = window.ConnectFromCommandAsync();
        _ = Task.Run(() => WaitForUninstallSignal(window));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _connectionHost?.Dispose();
        try { _stoppedEvent?.Set(); } catch { }
        _showEvent?.Dispose();
        _shutdownEvent?.Dispose();
        _stoppedEvent?.Dispose();
        _singleInstance?.Dispose();
        try { LogStore.Instance.Flush(); } catch { }
        base.OnExit(e);
    }

    private void WaitForUninstallSignal(MainWindow window)
    {
        try
        {
            while (true)
            {
                var signal = WaitHandle.WaitAny([_shutdownEvent!, _showEvent!]);
                if (signal == 0)
                {
                    Dispatcher.BeginInvoke(window.ExitApplicationForUninstall);
                    return;
                }
                Dispatcher.BeginInvoke(window.ShowFromTray);
            }
        }
        catch (ObjectDisposedException) { }
    }

    private static void SignalRunningInstanceAndWait()
    {
        try
        {
            using var stopped = EventWaitHandle.OpenExisting(StoppedEventName);
            using var shutdown = EventWaitHandle.OpenExisting(ShutdownEventName);
            shutdown.Set();
            stopped.WaitOne(TimeSpan.FromSeconds(15));
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Lampa is not running.
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void RelaunchElevated(string[] args)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName,
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(' ', args.Select(QuoteArg))
            };
            if (string.IsNullOrWhiteSpace(start.FileName)) return;
            Process.Start(start);
        }
        catch (Win32Exception)
        {
            // User cancelled the UAC prompt.
        }
        catch
        {
        }
    }

    private static string QuoteArg(string value)
    {
        if (value.Length == 0) return "\"\"";
        if (value.IndexOfAny([' ', '\t', '"']) < 0) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
