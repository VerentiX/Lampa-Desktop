using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using Lampa.Desktop.Models;

namespace Lampa.Desktop.Services;

/// <summary>Owns the VPN independently of the interactive window/process.</summary>
internal sealed class ConnectionHost : IDisposable
{
    private readonly AppSettings _settings;
    private readonly LocalConnectionSupervisor _engine;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private string _message = "РћС‚РєР»СЋС‡РµРЅРѕ";

    public ConnectionHost()
    {
        _settings = AppSettings.Load();
        _settings.PersistRuntimeOnly = true;
        _settings.DesiredConnected = false;
        _engine = new LocalConnectionSupervisor(_settings);
        _engine.StateChanged += (_, message) => _message = message;
        _ = ServeAsync();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(ConnectionHostProtocol.PipeName(),
                    PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false); }
                catch { pipe.Dispose(); throw; }
                _ = HandleAsync(pipe);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogStore.Instance.WriteApp(AppLogLevel.Error, $"host-server: {ex.Message}"); }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var shutdown = false;
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is null || line.Length > 4 * 1024 * 1024) return;
                var request = JsonSerializer.Deserialize<HostRequest>(line, JsonText.Compact);
                if (request is null) return;
                string? error = null;
                if (request.Command != "status")
                {
                    await _commands.WaitAsync(timeout.Token).ConfigureAwait(false);
                    try
                    {
                        if (request.Settings is not null)
                        {
                            // Keep the same object: the supervisor and access monitor share it.
                            foreach (var property in typeof(AppSettings).GetProperties()
                                .Where(p => p.CanWrite && p.GetMethod?.IsStatic == false && p.Name != nameof(AppSettings.DesiredConnected)))
                                property.SetValue(_settings, property.GetValue(request.Settings));
                        }
                        switch (request.Command)
                        {
                            case "connect": await _engine.ConnectAsync().ConfigureAwait(false); break;
                            case "reload": await _engine.ReloadAsync().ConfigureAwait(false); break;
                            case "disconnect": await _engine.DisconnectAsync(request.UserInitiated).ConfigureAwait(false); break;
                            case "log-settings": _engine.NotifyLogSettingsChanged(); _settings.Save(); break;
                            case "shutdown":
                                await _engine.DisconnectAsync().ConfigureAwait(false);
                                shutdown = true;
                                break;
                            default: throw new InvalidOperationException("РќРµРёР·РІРµСЃС‚РЅР°СЏ РєРѕРјР°РЅРґР° VPN");
                        }
                    }
                    catch (Exception ex) { error = ex.Message; }
                    finally { _commands.Release(); }
                }
                var reply = Snapshot(request.AfterLog);
                reply.Error = error;
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply, JsonText.Compact).AsMemory(), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
            finally
            {
                if (shutdown) _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    System.Windows.Application.Current.Shutdown());
            }
        }
    }

    private HostReply Snapshot(long afterLog)
    {
        var logs = LogStore.Instance.Snapshot().Where(e => e.Sequence > afterLog).TakeLast(200).ToArray();
        return new HostReply {
            State = _engine.State, Message = _message,
            ActiveRouteName = _engine.ActiveRouteName, ActivePriority = _settings.ActivePriority,
            LastProxyOutbound = _settings.LastProxyOutbound, LocalHttpPort = _settings.LocalHttpPort,
            ClashApiPort = _settings.ClashApiPort, DesiredConnected = _settings.DesiredConnected,
            HostPid = Environment.ProcessId, CorePid = _engine.CoreProcessId,
            Logs = logs, LogCursor = logs.LastOrDefault()?.Sequence ?? afterLog
        };
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _engine.Dispose();
        // In-flight pipe handlers observe cancellation before their next request.
    }
}
