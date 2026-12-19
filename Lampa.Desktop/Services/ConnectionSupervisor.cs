using System.Diagnostics;
using System.IO;
using Lampa.Desktop.Models;

namespace Lampa.Desktop.Services;

public enum ConnectionState { Disconnected, Connecting, Connected, Recovering, Paused, Error, Degraded }

/// <summary>UI-side client. Disposing or crashing this client never kills the VPN.</summary>
public sealed class ConnectionSupervisor : IDisposable
{
    private readonly AppSettings _settings;
    private readonly ClashConnectionMonitor _connections;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly System.Threading.Timer _timer;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private int _polling;
    private long _logCursor;
    private string? _pendingCommand;
    private string _message = "Отключено";
    private bool _disposed;
    public ConnectionState State { get; private set; }
    public string ActiveRouteName { get; private set; } = "";
    public ClashConnectionMonitor Connections => _connections;
    public event Action<ConnectionState, string>? StateChanged;

    public ConnectionSupervisor(AppSettings settings)
    {
        _settings = settings;
        LogStore.Instance.ApplySettings(settings);
        _connections = new ClashConnectionMonitor(settings, persistHistory: false);
        _connections.Start();
        _timer = new System.Threading.Timer(_ => _ = PollAsync(), null, 200, 2000);
    }

    public Task ConnectAsync() => CommandAsync("connect", startHost: true);
    public Task ReloadAsync() => CommandAsync("reload", startHost: true);
    public Task DisconnectAsync(bool userInitiated = true) => CommandAsync("disconnect", userInitiated: userInitiated);
    public Task ShutdownAsync() => CommandAsync("shutdown");

    private async Task EnsureHostAsync()
    {
        try
        {
            // A status reply here is the state before the command. Applying it
            // would flash "НЕ В СЕТИ" after the button has already shown "СОЕДИНЕНИЕ".
            await ConnectionHostProtocol.SendAsync(new(), _lifetime.Token, timeoutSeconds: 2).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        var exe = Path.Combine(AppContext.BaseDirectory, "Lampa.ConnectionHost.exe");
        Process.Start(new ProcessStartInfo(exe, "--connection-host") {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory
        })?.Dispose();
        // The host has its own mutex; simultaneous starts cannot create two VPN owners.
        await ConnectionHostProtocol.SendAsync(new(), _lifetime.Token, timeoutSeconds: 15).ConfigureAwait(false);
    }

    private async Task CommandAsync(string command, bool startHost = false, bool userInitiated = true)
    {
        await _commands.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        Volatile.Write(ref _pendingCommand, command);
        try
        {
            if (startHost) await EnsureHostAsync().ConfigureAwait(false);
            var reply = await ConnectionHostProtocol.SendAsync(new HostRequest {
                Command = command, Settings = startHost || command == "log-settings" ? _settings : null,
                UserInitiated = userInitiated, AfterLog = Interlocked.Read(ref _logCursor)
            }, _lifetime.Token, timeoutSeconds: startHost ? 90 : 10).ConfigureAwait(false);
            Apply(reply, fromPoll: false);
            if (reply.Error is not null) throw new InvalidOperationException(reply.Error);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // An already stopped host needs no disconnect/shutdown operation.
            if (!startHost && command is "disconnect" or "shutdown")
            {
                _settings.DesiredConnected = false;
                State = ConnectionState.Disconnected;
                StateChanged?.Invoke(State, "Отключено");
                return;
            }
            throw;
        }
        finally
        {
            Volatile.Write(ref _pendingCommand, null);
            _commands.Release();
        }
    }

    private async Task PollAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
        try
        {
            Apply(await ConnectionHostProtocol.SendAsync(new HostRequest {
                AfterLog = Interlocked.Read(ref _logCursor)
            }, _lifetime.Token, timeoutSeconds: 2).ConfigureAwait(false), fromPoll: true);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private void Apply(HostReply reply, bool fromPoll)
    {
        if (_disposed) return;
        var pending = Volatile.Read(ref _pendingCommand);
        // The host is still disconnected until it accepts connect, and a poll in
        // that gap must not replace the button's "СОЕДИНЕНИЕ" with "НЕ В СЕТИ".
        var stale = fromPoll && (
            pending is "connect" or "reload" && reply.State is ConnectionState.Disconnected or ConnectionState.Paused or ConnectionState.Error
            || pending is "disconnect" or "shutdown" && reply.State is not (ConnectionState.Disconnected or ConnectionState.Error));
        if (!stale) _settings.DesiredConnected = reply.DesiredConnected;
        _settings.ActivePriority = reply.ActivePriority;
        _settings.LastProxyOutbound = reply.LastProxyOutbound;
        _settings.LocalHttpPort = reply.LocalHttpPort;
        _settings.ClashApiPort = reply.ClashApiPort;
        ActiveRouteName = reply.ActiveRouteName;
        lock (_connections)
        {
            foreach (var log in reply.Logs.Where(e => e.Sequence > _logCursor))
            {
                LogStore.Instance.ImportRemote(log);
                _logCursor = log.Sequence;
            }
        }
        if (stale || State == reply.State && _message == reply.Message) return;
        State = reply.State;
        _message = reply.Message;
        StateChanged?.Invoke(State, _message);
    }

    public void NotifyLogSettingsChanged()
    {
        LogStore.Instance.ApplySettings(_settings);
        _connections.RefreshMode();
        _ = UpdateLogSettingsAsync();
    }

    private async Task UpdateLogSettingsAsync()
    {
        try { await CommandAsync("log-settings").ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        _lifetime.Cancel();
        _connections.Dispose();
    }
}
