using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lampa.Desktop.Models;
using Lampa.Desktop.Services;

internal static class HostReliabilityTests
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lampa-host-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var fakeExe = Path.Combine(AppContext.BaseDirectory, "lampa-reliability-fake-core.exe");
        File.Copy(Environment.ProcessPath!, fakeExe, true);
        var mixed = FreePort();
        var clash = FreePort();
        var settings = new AppSettings {
            CorePath = fakeExe, UseTun = false, LocalHttpPort = mixed, ClashApiPort = clash,
            AutoReconnect = true, LogLevel = "warn", AccessLogEnabled = false,
            Profiles = [new ProxyProfile { Name = "isolated test", ConfigJson =
                "{\"outbounds\":[{\"type\":\"direct\",\"tag\":\"proxy\"}]}" }]
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(settings, JsonText.Compact));
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe")) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Lampa.Desktop.SmokeTest.runtimeconfig.json"),
                     typeof(ConnectionSupervisor).Assembly.Location, "--connection-host", "--test-data-directory", directory })
            start.ArgumentList.Add(arg);
        using var host = Process.Start(start)!;
        int? corePid = null;
        try
        {
            var ready = await ConnectionHostProtocol.SendAsync(new(), directory: directory, timeoutSeconds: 15);
            if (ready.HostPid != host.Id) throw new Exception("Host process identity mismatch");
            Console.WriteLine("PASS independent host started on isolated settings and ports");
            var clientStart = new ProcessStartInfo(Environment.ProcessPath!) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            clientStart.ArgumentList.Add("--host-test-client");
            clientStart.ArgumentList.Add(directory);
            using var client = Process.Start(clientStart)!;
            var connected = await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (connected != "CLIENT_CONNECTED") throw new Exception("Client could not connect: " + connected);
            var status = await ConnectionHostProtocol.SendAsync(new(), directory: directory);
            if (status.State != ConnectionState.Degraded || status.CorePid is null) throw new Exception("Listening test core must be degraded until an HTTPS probe succeeds");
            corePid = status.CorePid;
            client.Kill(); // Simulate an abruptly terminated interface, without a graceful disconnect.
            await client.WaitForExitAsync();
            await Task.Delay(1000);
            status = await ConnectionHostProtocol.SendAsync(new(), directory: directory);
            if (status.CorePid != corePid || status.State != ConnectionState.Degraded || host.HasExited)
                throw new Exception("VPN did not survive client termination");
            Console.WriteLine("PASS core and host survive forced termination of the client");
            using (var tcp = new TcpClient()) await tcp.ConnectAsync(IPAddress.Loopback, mixed);
            Console.WriteLine("PASS loopback VPN endpoint stays available without a client");
            settings.AppUpdateDays = 30;
            AppSettings.DataDirectoryOverride = directory;
            settings.Save();
            AppSettings.DataDirectoryOverride = null;
            await ConnectionHostProtocol.SendAsync(new HostRequest { Command = "log-settings" }, directory: directory);
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "settings.json")))!;
            if (saved["AppUpdateDays"]!.GetValue<int>() != 30) throw new Exception("Host overwrote a UI preference");
            Console.WriteLine("PASS host runtime writes preserve changed UI preferences");

            Process.GetProcessById(corePid.Value).Kill();
            var deadline = DateTime.UtcNow.AddSeconds(18);
            Console.WriteLine("Waiting for the exit-triggered watchdog to restore the killed test core...");
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
                status = await ConnectionHostProtocol.SendAsync(new(), directory: directory);
                if (status.CorePid is not null && status.CorePid != corePid && status.State == ConnectionState.Degraded) break;
            }
            if (status.CorePid is null || status.CorePid == corePid || status.State != ConnectionState.Degraded)
                throw new Exception("Watchdog did not restore the core without a UI client");
            corePid = status.CorePid;
            Console.WriteLine("PASS watchdog restores a killed core with no UI client running");
            var disconnected = await ConnectionHostProtocol.SendAsync(new HostRequest { Command = "disconnect" }, directory: directory);
            if (disconnected.State != ConnectionState.Disconnected || disconnected.CorePid is not null || disconnected.DesiredConnected)
                throw new Exception("Explicit disconnect failed");
            Console.WriteLine("PASS explicit disconnect still stops the VPN");
            await ConnectionHostProtocol.SendAsync(new HostRequest { Command = "shutdown" }, directory: directory);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine("HOST_RELIABILITY_TESTS=OK");
        }
        finally
        {
            if (!host.HasExited)
            {
                try { await ConnectionHostProtocol.SendAsync(new HostRequest { Command = "shutdown" }, directory: directory, timeoutSeconds: 5); }
                catch { }
                if (!host.WaitForExit(3000)) host.Kill();
            }
            if (corePid is not null)
            {
                try { using var core = Process.GetProcessById(corePid.Value); if (core.ProcessName == "lampa-reliability-fake-core") core.Kill(); }
                catch (ArgumentException) { }
            }
            if (host.ExitCode != 0) Console.WriteLine(await host.StandardError.ReadToEndAsync());
        }
    }

    public static async Task ClientAsync(string directory)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(await File.ReadAllTextAsync(Path.Combine(directory, "settings.json")), JsonText.Compact)!;
        var reply = await ConnectionHostProtocol.SendAsync(new HostRequest { Command = "connect", Settings = settings }, directory: directory);
        if (reply.State != ConnectionState.Degraded) throw new Exception(reply.Error ?? reply.Message);
        Console.WriteLine("CLIENT_CONNECTED");
        await Task.Delay(Timeout.Infinite);
    }

    public static async Task FakeCoreAsync(string configPath)
    {
        var config = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!;
        var port = config["inbounds"]!.AsArray().First(i => i?["type"]?.GetValue<string>() == "mixed")!["listen_port"]!.GetValue<int>();
        var api = config["experimental"]!["clash_api"]!["external_controller"]!.GetValue<string>();
        var apiPort = int.Parse(api.Split(':').Last());
        await Task.WhenAll(Listen(port), Listen(apiPort));
    }

    private static async Task Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(async () => {
                using (client)
                {
                    try {
                        var buffer = new byte[4096];
                        if (await client.GetStream().ReadAsync(buffer) == 0) return;
                        var body = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"direct\"}");
                        var headers = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await client.GetStream().WriteAsync(headers);
                        await client.GetStream().WriteAsync(body);
                    } catch (IOException) { }
                }
            });
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
