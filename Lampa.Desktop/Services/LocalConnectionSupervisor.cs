using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.IO;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Lampa.Desktop.Models;

namespace Lampa.Desktop.Services;



public sealed class LocalConnectionSupervisor : IDisposable
{
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly System.Threading.Timer _watchdog;
    private readonly SleepPowerMonitor _sleep;
    private readonly ClashConnectionMonitor _connections;
    private Process? _core;
    private DateTimeOffset _coreStartedAt = DateTimeOffset.MinValue;
    private volatile bool _suspended;
    private bool _disposed;
    private int _failedHealthChecks;
    private int _watchdogRunning;
    private readonly CoreRecoveryPolicy _recoveryPolicy = new();
    private int _resumeGeneration;
    private DateTimeOffset _connectedAt = DateTimeOffset.MinValue;
    private string _readyConfigFingerprint = "";
    private string _priorityCandidate = "";
    private int _priorityConfirmations;
    private DateTimeOffset _lastStartAttempt = DateTimeOffset.MinValue;
    private int _consecutiveStartFails;
    private readonly List<string> _recentCoreErrors = [];
    public int? CoreProcessId
    {
        get { try { return _core is { HasExited: false } core ? core.Id : null; } catch (InvalidOperationException) { return null; } }
    }
    public ConnectionState State { get; private set; }
    public string ActiveRouteName { get; private set; } = "";
    private string ClashApiRoot => $"http://127.0.0.1:{(_settings.ClashApiPort is > 1024 and < 65534 ? _settings.ClashApiPort : 19090)}";
    public ClashConnectionMonitor Connections => _connections;
    public event Action<ConnectionState, string>? StateChanged;

    public LocalConnectionSupervisor(AppSettings settings)
    {
        _settings = settings;
        LogStore.Instance.ApplySettings(settings);
        _sleep = new SleepPowerMonitor();
        _connections = new ClashConnectionMonitor(settings);
        _sleep.SleepRequested += OnSleepRequested;
        _sleep.WakeRequested += OnWakeRequested;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _watchdog = new System.Threading.Timer(_ => _ = WatchdogAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    public Task ConnectAsync() => Task.Run(() => ConnectInBackgroundAsync());

    private Task ConnectInBackgroundAsync()
    {
        _suspended = false;
        _settings.DesiredConnected = true;
        _settings.Save();
        SetState(ConnectionState.Connecting, "Подключаемся…");
        return EnsureConnectedAsync(false);
    }

    public Task ReloadAsync() => Task.Run(ReloadInBackgroundAsync);

    private async Task ReloadInBackgroundAsync()
    {
        _suspended = false;
        _settings.DesiredConnected = true;
        _settings.Save();
        _readyConfigFingerprint = "";
        await _gate.WaitAsync();
        try
        {
            SetState(ConnectionState.Recovering, "Обновляем маршруты…");
            StopCore();
            SystemProxy.Disable();
        }
        finally { _gate.Release(); }
        if (_settings.UseTun) await Task.Delay(1200);
        await EnsureConnectedAsync(true);
    }

    public Task DisconnectAsync(bool userInitiated = true) =>
        Task.Run(() => DisconnectInBackgroundAsync(userInitiated));

    private async Task DisconnectInBackgroundAsync(bool userInitiated)
    {
        if (userInitiated)
        {
            _settings.DesiredConnected = false;
            _settings.Save();
            _suspended = false;
        }
        await _gate.WaitAsync();
        try { StopCore(); SystemProxy.Disable(); SetState(ConnectionState.Disconnected, "Отключено"); }
        finally { _gate.Release(); }
    }

    private async Task EnsureConnectedAsync(bool recovering, int? wakeGeneration = null, Stopwatch? wake = null, bool forceRestart = false)
    {
        if (!_settings.DesiredConnected || (_suspended && wakeGeneration is null) || _disposed) return;
        await _gate.WaitAsync();
        try
        {
            if (!_settings.DesiredConnected || _disposed) return;
            if (wakeGeneration is int generation)
            {
                if (generation != Volatile.Read(ref _resumeGeneration) || !_suspended) return;
                _suspended = false;
            }
            else if (_suspended) return;
            if (wake is null && !forceRestart && _core is { HasExited: false } && await IsPortOpenAsync()) {
                if (_settings.UseTun) SystemProxy.Disable(); else SystemProxy.Enable(_settings.LocalHttpPort);
                await ConfirmTunnelAsync(wake);
                return;
            }
            SetState(recovering ? ConnectionState.Recovering : ConnectionState.Connecting, recovering ? "Восстанавливаем соединение…" : "Подключаемся…");
            WriteSupervisorLog($"start-core recovering={recovering}", AppLogLevel.Info);
            _lastStartAttempt = DateTimeOffset.Now;
            await Task.Yield();
            var stopTimer = Stopwatch.StartNew();
            var stoppedOwnedCore = _core is not null && StopCore();
            SystemProxy.Disable();
            if (wake is not null) LogWake($"stop durationMs={stopTimer.ElapsedMilliseconds}", wake);
            if (_settings.UseTun && !TunAdapter.WaitUntilGone(TimeSpan.FromSeconds(10)))
                WriteSupervisorLog("tun-adapter-still-present before launch", AppLogLevel.Warn);
            var profile = _settings.Profiles.ElementAtOrDefault(_settings.SelectedProfile) ?? throw new InvalidOperationException("Добавьте подписку и выберите сервер");
            var corePath = Path.GetFullPath(Path.IsPathRooted(_settings.CorePath) ? _settings.CorePath : Path.Combine(AppContext.BaseDirectory, _settings.CorePath));
            if (!File.Exists(corePath)) throw new FileNotFoundException("Компонент подключения отсутствует. Переустановите Lampa VPN.", corePath);
            if (!stoppedOwnedCore) StopStaleCoreProcesses(corePath);
            await Task.Delay(150);
            EnsureLocalPorts();
            Directory.CreateDirectory(AppSettings.DataDirectory);
            var configPath = Path.Combine(AppSettings.DataDirectory, "config.json");
            var configTimer = Stopwatch.StartNew();
            var reusedConfig = await WriteCoreConfigAsync(profile, configPath);
            if (wake is not null)
            {
                var cacheExists = File.Exists(Path.Combine(AppSettings.DataDirectory, "sing-box-cache.db"));
                LogWake($"config reused={reusedConfig} cacheExists={cacheExists} durationMs={configTimer.ElapsedMilliseconds}", wake);
            }
            var launchTimer = Stopwatch.StartNew();
            ClearCoreErrors();
            if (!string.IsNullOrWhiteSpace(_settings.LastProxyOutbound))
                ActiveRouteName = _settings.LastProxyOutbound;
            var ready = await LaunchCoreAsync(corePath, configPath);
            if (!ready && IsLocalBindFailure())
            {
                WriteSupervisorLog($"start-failed bind {LastCoreError()}", AppLogLevel.Warn);
                StopCore();
                await Task.Delay(400);
                EnsureLocalPorts(skipCurrent: true);
                await WriteCoreConfigAsync(profile, configPath);
                ClearCoreErrors();
                ready = await LaunchCoreAsync(corePath, configPath);
            }
            if (!ready && _settings.UseTun)
            {
                WriteSupervisorLog($"start-failed tun {LastCoreError()}", AppLogLevel.Warn);
                StopCore();
                TunAdapter.WaitUntilGone(TimeSpan.FromSeconds(10));
                ClearCoreErrors();
                ready = await LaunchCoreAsync(corePath, configPath);
            }
            if (_suspended || _disposed || !_settings.DesiredConnected) return;
            if (!ready)
                throw new InvalidOperationException(StartFailureMessage());
            if (_settings.UseTun) SystemProxy.Disable(); else SystemProxy.Enable(_settings.LocalHttpPort);
            _connectedAt = DateTimeOffset.Now;
            _failedHealthChecks = 0;
            _recoveryPolicy.Reset();
            _consecutiveStartFails = 0;
            _connections.Start();
            if (wake is not null)
                LogWake($"core-ready pid={CoreProcessId} launchMs={launchTimer.ElapsedMilliseconds}", wake);
            await ConfirmTunnelAsync(wake);
            _ = ProbeUrlTestAsync();
        }
        catch (Exception ex)
        {
            _consecutiveStartFails++;
            WriteSupervisorLog($"start-core failed: {ex.Message}", AppLogLevel.Error);
            StopCore(); SystemProxy.Disable(); SetState(ConnectionState.Error, ex.Message);
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> WriteCoreConfigAsync(ProxyProfile profile, string configPath)
    {
        var fingerprint = ConfigFingerprint(profile);
        var reuseConfig = fingerprint == _readyConfigFingerprint && File.Exists(configPath);
        if (reuseConfig) return true;
        var routing = RoutingBundle.RefreshFromBundled(RoutingBundle.Resolve(_settings.ProfileRouting));
        var configJson = await Task.Run(() => SingBoxConfigBuilder.Build(profile, _settings.LocalHttpPort,
            _settings.UseTun, routing, _settings.BypassApplications, _settings.ActivePriority,
            _settings.CustomProxyDomains, _settings.CustomDirectDomains, _settings.UseFullBlockList,
            _settings.RouteExceptRussia, _settings.GeoUpdateDays, _settings.WhitelistMode,
            _settings.LogLevel, _settings.LastProxyOutbound,
            _settings.ClashApiPort, _settings.AppsOnlyThroughVpn)).ConfigureAwait(false);
        await File.WriteAllTextAsync(configPath, configJson).ConfigureAwait(false);
        _readyConfigFingerprint = fingerprint;
        return false;
    }

    private void EnsureLocalPorts(bool skipCurrent = false)
    {
        var mixedPreferred = _settings.LocalHttpPort is > 1024 and < 65534 ? _settings.LocalHttpPort : 10809;
        var clashPreferred = _settings.ClashApiPort is > 1024 and < 65534 ? _settings.ClashApiPort : 19090;
        int[] skip = skipCurrent ? [mixedPreferred, clashPreferred] : [];
        var mixed = LocalPortGuard.Pick(mixedPreferred, skip);
        var clash = LocalPortGuard.Pick(clashPreferred, [.. skip, mixed]);
        if (mixed == _settings.LocalHttpPort && clash == clashPreferred) return;
        WriteSupervisorLog($"local-ports mixed={mixed} clash={clash} previous={_settings.LocalHttpPort}/{clashPreferred}", AppLogLevel.Warn);
        _settings.LocalHttpPort = mixed;
        _settings.ClashApiPort = clash;
        _settings.Save();
        _readyConfigFingerprint = "";
    }

    private bool IsLocalBindFailure()
    {
        var text = LastCoreError();
        return text.Contains("forbidden by its access permissions", StringComparison.OrdinalIgnoreCase)
            || text.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bind", StringComparison.OrdinalIgnoreCase) && text.Contains("listen", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> LaunchCoreAsync(string corePath, string configPath)
    {
        var startInfo = new ProcessStartInfo(corePath, $"run -c \"{configPath}\"") {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(corePath)!,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        _core = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _core.OutputDataReceived += OnCoreLog; _core.ErrorDataReceived += OnCoreLog;
        _core.Exited += OnCoreExited;
        var timer = Stopwatch.StartNew();
        _core.Start();
        _core.BeginOutputReadLine();
        _core.BeginErrorReadLine();
        _coreStartedAt = DateTimeOffset.Now;
        var pid = _core.Id;
        WriteSupervisorLog($"core-launch pid={pid} spawnMs={timer.ElapsedMilliseconds}", AppLogLevel.Warn);
        while (timer.Elapsed < TimeSpan.FromSeconds(45) && _core is { HasExited: false } &&
            !_suspended && !_disposed && _settings.DesiredConnected)
        {
            if (await IsPortOpenAsync(250))
            {
                if (_settings.UseTun && !await TunAdapter.WaitUntilUpAsync(TimeSpan.FromSeconds(40), () => _core is { HasExited: false }))
                {
                    WriteSupervisorLog($"core-tun-failed pid={pid} durationMs={timer.ElapsedMilliseconds} error={LastCoreError()}", AppLogLevel.Warn);
                    return false;
                }
                WriteSupervisorLog($"core-listening pid={pid} durationMs={timer.ElapsedMilliseconds}", AppLogLevel.Warn);
                return true;
            }
            await Task.Delay(200);
        }
        WriteSupervisorLog($"core-listen-failed pid={pid} durationMs={timer.ElapsedMilliseconds}", AppLogLevel.Warn);
        return false;
    }

    private void OnCoreLog(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data)) return;
        LogStore.Instance.WriteCore(e.Data);
        NoteCoreError(e.Data);

        var match = Regex.Match(e.Data, @"\[(?:auto-proxy-in|chain-in-s\d+)\s*->\s*route-p0*(\d+)", RegexOptions.IgnoreCase);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var priority)) return;
        _settings.ActivePriority = priority; _settings.Save();
    }

    private void OnCoreExited(object? sender, EventArgs e)
    {
        try
        {
            if (sender is Process process)
                WriteSupervisorLog($"core-exit pid={process.Id} code={process.ExitCode} state={State} desired={_settings.DesiredConnected}", AppLogLevel.Warn);
            if (!_disposed && !_suspended && _settings.DesiredConnected &&
                State is ConnectionState.Connected or ConnectionState.Degraded)
                _watchdog.Change(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20));
        }
        catch (InvalidOperationException) { }
    }

    private async Task WatchdogAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0) return;
        try { await CheckConnectionAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (!_disposed) WriteSupervisorLog($"watchdog-error {ex.GetType().Name}: {ex.Message}", AppLogLevel.Error);
        }
        finally { Volatile.Write(ref _watchdogRunning, 0); }
    }

    private async Task CheckConnectionAsync()
    {
        if (!_settings.DesiredConnected || !_settings.AutoReconnect || _suspended) return;
        if (State is ConnectionState.Connecting or ConnectionState.Recovering) return;
        if (_gate.CurrentCount == 0) return;
        var processAlive = CoreProcessId.HasValue;
        if ((processAlive || State == ConnectionState.Error) && _lastStartAttempt > DateTimeOffset.MinValue)
        {
            var wait = State == ConnectionState.Error
                ? Math.Min(120, 20 * Math.Max(1, _consecutiveStartFails))
                : 25;
            if (DateTimeOffset.Now - _lastStartAttempt < TimeSpan.FromSeconds(wait)) return;
        }
        if (processAlive && _connectedAt > DateTimeOffset.MinValue &&
            DateTimeOffset.Now - _connectedAt < TimeSpan.FromSeconds(State == ConnectionState.Degraded ? 8 : 45)) return;
        var generation = Volatile.Read(ref _resumeGeneration);
        var priorityChanged = processAlive && await RefreshActivePriorityAsync();
        if (_suspended || generation != Volatile.Read(ref _resumeGeneration)) return;
        if (priorityChanged)
        {
            WriteSupervisorLog($"watchdog-restart reason=priority-change route={ActiveRouteName} p={_settings.ActivePriority}", AppLogLevel.Warn);
            await EnsureConnectedAsync(true, forceRestart: true);
            return;
        }
        var portReady = processAlive && await IsPortOpenAsync();
        var processDead = _recoveryPolicy.ShouldRestart(processAlive, portReady);
        if (processAlive && !portReady && !processDead)
        {
            WriteSupervisorLog($"watchdog-local-port-slow failures={_recoveryPolicy.PortFailures}/3 pid={_core?.Id}; keeping live core", AppLogLevel.Warn);
            return;
        }
        var tunnelDead = !processDead && !await IsTunnelHealthyAsync();
        if (_suspended || _disposed || !_settings.DesiredConnected || State == ConnectionState.Recovering ||
            generation != Volatile.Read(ref _resumeGeneration)) return;
        _failedHealthChecks = tunnelDead ? _failedHealthChecks + 1 : 0;
        if (!processDead && !tunnelDead && State == ConnectionState.Degraded)
            SetState(ConnectionState.Connected, "Соединение с VPN подтверждено");
        if (!processDead && _failedHealthChecks >= 2 && State == ConnectionState.Connected)
            SetState(ConnectionState.Degraded, "Ядро запущено, проверка связи не прошла");
        if (processDead || (_failedHealthChecks >= 5 && NetworkInterface.GetIsNetworkAvailable())) {
            WriteSupervisorLog($"watchdog-restart reason={(processDead ? (processAlive ? "local-port-unresponsive-x3" : "process-exited") : "health-fail-x5")} failedHealth={_failedHealthChecks} pid={_core?.Id}",
                State == ConnectionState.Error ? AppLogLevel.Warn : AppLogLevel.Error);
            _failedHealthChecks = 0;
            await EnsureConnectedAsync(true, forceRestart: true);
        }
    }

    private async Task<bool> RefreshActivePriorityAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "lampa");
            var current = "proxy";
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var depth = 0; depth < 16 && seen.Add(current); depth++)
            {
                var match = Regex.Match(current, @"(?:^|[^a-z0-9])p(\d+)(?=[^0-9]|$)", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var priority))
                {
                    ActiveRouteName = current;
                    if (!string.Equals(_priorityCandidate, current, StringComparison.Ordinal))
                    {
                        _priorityCandidate = current;
                        _priorityConfirmations = 1;
                        return false;
                    }
                    if (++_priorityConfirmations < 2 || priority == _settings.ActivePriority)
                    {
                        RememberOutbound(current);
                        return false;
                    }
                    _settings.ActivePriority = priority;
                    RememberOutbound(current);
                    _settings.Save();
                    _readyConfigFingerprint = "";
                    return true;
                }

                var url = $"{ClashApiRoot}/proxies/{Uri.EscapeDataString(current)}";
                var json = JsonNode.Parse(await client.GetStringAsync(url)) as JsonObject;
                var next = json?["now"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(next) || string.Equals(next, current, StringComparison.Ordinal)) return false;
                current = next;
            }
        }
        catch { }
        return false;
    }

    private void OnSleepRequested(bool classicSuspend)
    {
        var generation = Interlocked.Increment(ref _resumeGeneration);
        _suspended = true;
        var keepCore = _settings.KeepVpnCoreOnSleep;
        WriteSupervisorLog($"sleep-requested classic={classicSuspend} keepCore={keepCore} pid={CoreProcessId}", AppLogLevel.Warn);
        if (!keepCore) _ = PauseForSleepAsync(generation);
    }

    private async Task PauseForSleepAsync(int generation)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed || !_suspended || generation != Volatile.Read(ref _resumeGeneration)) return;
            StopCore();
            SystemProxy.Disable();
            if (_settings.DesiredConnected)
                SetState(ConnectionState.Paused, "VPN остановлен на время сна");
        }
        finally { _gate.Release(); }
    }

    private void OnWakeRequested()
    {
        if (!_suspended || _disposed) return;
        var generation = Interlocked.Increment(ref _resumeGeneration);
        _ = RecoverFromSleepAsync(generation);
    }

    private async Task RecoverFromSleepAsync(int generation)
    {
        var wake = Stopwatch.StartNew();
        bool IsCurrent() => !_disposed && generation == Volatile.Read(ref _resumeGeneration);
        try
        {
            // Give a simultaneous suspend/stop operation time to release the core.
            await _gate.WaitAsync();
            try
            {
                if (!IsCurrent() || !_suspended) return;
                LogWake($"received pid={CoreProcessId} desired={_settings.DesiredConnected}", wake);
                if (!_settings.DesiredConnected)
                {
                    _suspended = false;
                    return;
                }
                _failedHealthChecks = 0;
                SetState(ConnectionState.Recovering, "Проверяем VPN после сна…");
            }
            finally { _gate.Release(); }

            while (wake.ElapsedMilliseconds < 8000 && !NetworkInterface.GetIsNetworkAvailable())
            {
                await Task.Delay(250);
                if (!IsCurrent() || !_settings.DesiredConnected) return;
            }
            LogWake($"network available={NetworkInterface.GetIsNetworkAvailable()}", wake);

            var retainedPid = CoreProcessId;
            if (retainedPid.HasValue)
            {
                var probe = Stopwatch.StartNew();
                var portReady = await IsPortOpenAsync();
                var healthy = portReady && await IsTunnelHealthyAsync(wake);
                // Right after sleep the route and DNS are often not ready yet.
                // Killing a live core here races the WinTun adapter and the next start fails.
                for (var attempt = 0; !healthy && portReady && attempt < 4; attempt++)
                {
                    await Task.Delay(2000);
                    if (!IsCurrent() || !_settings.DesiredConnected) return;
                    portReady = CoreProcessId == retainedPid && await IsPortOpenAsync();
                    healthy = portReady && await IsTunnelHealthyAsync(wake);
                }
                LogWake($"probe pid={retainedPid} port={portReady} healthy={healthy} durationMs={probe.ElapsedMilliseconds}", wake);
                await _gate.WaitAsync();
                try
                {
                    if (!IsCurrent() || !_suspended || !_settings.DesiredConnected) return;
                    if (healthy && CoreProcessId == retainedPid)
                    {
                        _suspended = false;
                        _connectedAt = DateTimeOffset.Now;
                        _recoveryPolicy.Reset();
                        SetState(ConnectionState.Connected, "VPN восстановлен после сна");
                        LogWake($"reused-core pid={retainedPid}", wake);
                        return;
                    }
                }
                finally { _gate.Release(); }
            }

            if (!IsCurrent() || !_settings.DesiredConnected) return;
            LogWake($"restart reason={(retainedPid.HasValue ? "probe-failed" : "no-core")}", wake);
            await EnsureConnectedAsync(true, generation, wake);
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            _suspended = false;
            LogWake($"error {ex.GetType().Name}: {ex.Message}", wake);
            if (_settings.DesiredConnected) SetState(ConnectionState.Error, ex.Message);
        }
    }

    private static void LogWake(string stage, Stopwatch wake) =>
        WriteSupervisorLog($"wake {stage} elapsedMs={wake.ElapsedMilliseconds}", AppLogLevel.Warn);

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || !_settings.DesiredConnected || _suspended || _disposed ||
            State is ConnectionState.Recovering or ConnectionState.Connecting) return;
        _ = RecoverNetworkAsync();
    }

    private async Task RecoverNetworkAsync()
    {
        var generation = Volatile.Read(ref _resumeGeneration);
        await Task.Delay(1500);
        if (_suspended || _disposed || generation != Volatile.Read(ref _resumeGeneration)) return;
        await EnsureConnectedAsync(true);
    }

    private async Task<bool> IsPortOpenAsync(int timeoutMs = 2000)
    {
        try
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _settings.LocalHttpPort, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }

    private async Task ConfirmTunnelAsync(Stopwatch? wake)
    {
        var healthy = await IsTunnelHealthyAsync(wake);
        if (_suspended || _disposed || !_settings.DesiredConnected) return;
        SetState(healthy ? ConnectionState.Connected : ConnectionState.Degraded,
            healthy ? "Соединение с VPN подтверждено" : "Ядро запущено, проверка связи не прошла");
        if (wake is not null)
            LogWake($"post-restart-probe healthy={healthy} pid={CoreProcessId}", wake);
    }

    private async Task<bool> IsTunnelHealthyAsync(Stopwatch? wake = null)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy(IPAddress.Loopback.ToString(), _settings.LocalHttpPort),
            UseProxy = true,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };
        using var client = new HttpClient(handler);
        async Task<bool> ProbeAsync(string url)
        {
            var host = new Uri(url).Host;
            string result;
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                if (response.IsSuccessStatusCode) return true;
                result = $"http={(int)response.StatusCode}";
            }
            catch (OperationCanceledException) { result = "timeout-or-canceled"; }
            catch (HttpRequestException ex) { result = ex.HttpRequestError.ToString(); }
            if (wake is not null)
                LogWake($"probe-target host={host} result={result}", wake);
            return false;
        }

        var pending = new List<Task<bool>>
        {
            ProbeAsync("https://www.gstatic.com/generate_204"),
            ProbeAsync("https://api.github.com/zen"),
        };
        while (pending.Count > 0)
        {
            var probe = await Task.WhenAny(pending);
            pending.Remove(probe);
            if (!await probe) continue;
            budget.Cancel();
            return true;
        }
        return false;
    }

    private async Task ProbeUrlTestAsync()
    {
        try
        {
            // Do not call /delay here. That endpoint waits until every node is
            // measured. The core already dials the remembered node at once and
            // keeps testing the rest in the background.
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "lampa");
            var json = JsonNode.Parse(await client.GetStringAsync($"{ClashApiRoot}/proxies/proxy")) as JsonObject;
            RememberOutbound(json?["now"]?.GetValue<string>());
        }
        catch (Exception ex)
        {
            WriteSupervisorLog($"urltest-probe failed: {ex.Message}", AppLogLevel.Info);
        }
    }

    private void RememberOutbound(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        if (tag is "proxy" or "direct" or "block") return;
        ActiveRouteName = tag;
        if (string.Equals(_settings.LastProxyOutbound, tag, StringComparison.OrdinalIgnoreCase)) return;
        _settings.LastProxyOutbound = tag;
        _settings.Save();
        WriteSupervisorLog($"remember-node {tag}", AppLogLevel.Info);
    }

    private void NoteCoreError(string line)
    {
        if (line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) < 0 &&
            line.IndexOf("FATAL", StringComparison.OrdinalIgnoreCase) < 0 &&
            line.IndexOf("panic", StringComparison.OrdinalIgnoreCase) < 0)
            return;
        lock (_recentCoreErrors)
        {
            _recentCoreErrors.Add(line);
            if (_recentCoreErrors.Count > 16) _recentCoreErrors.RemoveAt(0);
        }
    }

    private void ClearCoreErrors()
    {
        lock (_recentCoreErrors) _recentCoreErrors.Clear();
    }

    private string LastCoreError()
    {
        lock (_recentCoreErrors) return _recentCoreErrors.Count == 0 ? "" : _recentCoreErrors[^1];
    }

    private string StartFailureMessage()
    {
        var detail = LastCoreError();
        if (string.IsNullOrWhiteSpace(detail)) return "VPN core не смог запуститься";
        var cut = detail.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase);
        if (cut >= 0) detail = detail[cut..];
        if (detail.Length > 180) detail = detail[..180];
        return $"VPN core не смог запуститься: {detail.Trim()}";
    }

    private string ConfigFingerprint(ProxyProfile profile) =>
        string.Join('|',
            _settings.SelectedProfile,
            profile.ConfigJson.Length,
            profile.Link,
            _settings.UseTun,
            _settings.LocalHttpPort,
            _settings.ActivePriority,
            _settings.UseFullBlockList,
            _settings.RouteExceptRussia,
            _settings.WhitelistMode,
            _settings.GeoUpdateDays,
            _settings.LogLevel,
            _settings.ClashApiPort,
            _settings.AppsOnlyThroughVpn,
            string.Join(',', _settings.BypassApplications),
            string.Join(',', _settings.CustomProxyDomains),
            string.Join(',', _settings.CustomDirectDomains));

    private bool StopCore()
    {
        _connections.Stop();
        var stopped = true;
        try
        {
            if (_core is { HasExited: false } core)
            {
                core.Kill();
                stopped = core.WaitForExit(8000);
            }
        }
        catch (Exception ex)
        {
            stopped = false;
            WriteSupervisorLog($"core-stop failed: {ex.GetType().Name}", AppLogLevel.Warn);
        }
        _core?.Dispose(); _core = null;
        _coreStartedAt = DateTimeOffset.MinValue;
        _connectedAt = DateTimeOffset.MinValue;
        if (_settings.UseTun && !TunAdapter.WaitUntilGone(TimeSpan.FromSeconds(8)))
            WriteSupervisorLog("tun-adapter-still-present after stop", AppLogLevel.Warn);
        return stopped;
    }

    private void StopStaleCoreProcesses(string corePath)
    {
        var expectedPath = Path.GetFullPath(corePath);
        var processName = Path.GetFileNameWithoutExtension(expectedPath);
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (_core is not null && process.Id == _core.Id) continue;
                    var runningPath = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(runningPath) ||
                        !Path.GetFullPath(runningPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill();
                    process.WaitForExit(1500);
                }
                catch
                {
                    // It may exit between enumeration and inspection. Never
                    // terminate a sing-box process from another application.
                }
            }
        }
    }
    private void SetState(ConnectionState state, string message) { State = state; StateChanged?.Invoke(state, message); }

    private static void WriteSupervisorLog(string message, AppLogLevel level = AppLogLevel.Info) =>
        LogStore.Instance.WriteApp(level, message);

    public void NotifyLogSettingsChanged()
    {
        LogStore.Instance.ApplySettings(_settings);
        _connections.RefreshMode();
    }
    public void Dispose()
    {
        _disposed = true;
        _sleep.SleepRequested -= OnSleepRequested;
        _sleep.WakeRequested -= OnWakeRequested;
        _sleep.Dispose();
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _watchdog.Dispose();
        _connections.Dispose();
        StopCore();
        _gate.Dispose();
    }
}
