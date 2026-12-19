using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Lampa.Desktop.Models;

namespace Lampa.Desktop.Services;

internal sealed class HostRequest
{
    public string Command { get; set; } = "status";
    public AppSettings? Settings { get; set; }
    public bool UserInitiated { get; set; } = true;
    public long AfterLog { get; set; }
}

internal sealed class HostReply
{
    public ConnectionState State { get; set; }
    public string Message { get; set; } = "РћС‚РєР»СЋС‡РµРЅРѕ";
    public string? Error { get; set; }
    public string ActiveRouteName { get; set; } = "";
    public int ActivePriority { get; set; }
    public string LastProxyOutbound { get; set; } = "";
    public int LocalHttpPort { get; set; }
    public int ClashApiPort { get; set; }
    public bool DesiredConnected { get; set; }
    public int HostPid { get; set; }
    public int? CorePid { get; set; }
    public long LogCursor { get; set; }
    public LogEntry[] Logs { get; set; } = [];
}

internal static class ConnectionHostProtocol
{
    public static string PipeName(string? dataDirectory = null)
    {
        using var user = WindowsIdentity.GetCurrent();
        var identity = user.User?.Value ?? Environment.UserName;
        var key = identity + "|" + Path.GetFullPath(dataDirectory ?? AppSettings.DataDirectory).ToUpperInvariant();
        return "Lampa.ConnectionHost." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
    }

    public static async Task<HostReply> SendAsync(HostRequest request,
        CancellationToken token = default, string? directory = null, int timeoutSeconds = 45)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var pipe = new NamedPipeClientStream(".", PipeName(directory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonText.Compact).AsMemory(), timeout.Token).ConfigureAwait(false);
        var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false)
            ?? throw new IOException("Р¤РѕРЅРѕРІС‹Р№ РїСЂРѕС†РµСЃСЃ VPN Р·Р°РєСЂС‹Р» СЃРѕРµРґРёРЅРµРЅРёРµ");
        return JsonSerializer.Deserialize<HostReply>(line, JsonText.Compact)
            ?? throw new IOException("РќРµРєРѕСЂСЂРµРєС‚РЅС‹Р№ РѕС‚РІРµС‚ С„РѕРЅРѕРІРѕРіРѕ РїСЂРѕС†РµСЃСЃР° VPN");
    }
}
