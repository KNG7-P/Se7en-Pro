using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Se7enPro.Models;

namespace Se7enPro.Services;

public abstract class LocalSocksEngineBase : IConnectionEngine, IDisposable
{
    protected readonly ILogger _logger;
    protected readonly ISettingsService _settings;
    private readonly IChildProcessGuard _childGuard;

    private Process? _process;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _retryDelayCts;
    private volatile bool _userWantsConnection;

    private int _consecutiveFastFailures;
    private DateTime _lastStartUtc;
    private const int MaxConsecutiveFastFailures = 6;
    private static readonly TimeSpan FastFailWindow = TimeSpan.FromSeconds(20);

    private volatile bool _readyProbeTimedOut;
    private int _consecutiveReadyTimeouts;
    private const int MaxConsecutiveReadyTimeouts = 3;

    private int _processGeneration;
    private int _readinessProbeGeneration;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly LocalProxyBridge _socksBridge = new();
    private readonly LocalProxyBridge _httpBridge = new();

    protected LocalSocksEngineBase(
        ILogger logger,
        ISettingsService settings,
        IChildProcessGuard childGuard)
    {
        _logger = logger;
        _settings = settings;
        _childGuard = childGuard;

        _socksBridge.BytesTransferredChanged += OnBridgeBytesChanged;
        _httpBridge.BytesTransferredChanged += OnBridgeBytesChanged;
    }

    private void OnBridgeBytesChanged(object? sender, EventArgs e) => RaiseBytesChanged();

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public int SocksProxyPort { get; private set; }

        public int HttpProxyPort { get; private set; }

    public string ClientRegion { get; protected set; } = "";
    public string ConnectedServerRegion { get; protected set; } = "";
    public string CurrentRouteIp { get; protected set; } = "";
    public string CurrentRouteSni { get; protected set; } = "";
    public virtual string ServerEndpointAddress => "";

    public virtual IReadOnlyList<string> ServerEndpointAddresses => ServerEndpointAddress.Length > 0
        ? new[] { ServerEndpointAddress }
        : Array.Empty<string>();

    protected readonly List<string> _availableRegions = new();
    public virtual IReadOnlyList<string> AvailableEgressRegions => _availableRegions.AsReadOnly();

    protected void SetAvailableRegions(IEnumerable<string> regions)
    {
        _availableRegions.Clear();
        _availableRegions.AddRange(regions);
    }

    public long BytesSent => _socksBridge.BytesSent + _httpBridge.BytesSent;
    public long BytesReceived => _socksBridge.BytesReceived + _httpBridge.BytesReceived;

    public int ConnectProgressPercent { get; protected set; }
    public string ConnectProgressText { get; protected set; } = "";

    public event EventHandler<ConnectionState>? StateChanged;
    public event EventHandler<Notice>? NoticeReceived;
    public event EventHandler<string>? LogLineAppended;
    public event EventHandler? BytesTransferredChanged;
    public event EventHandler? RouteChanged;
    public event EventHandler? ConnectProgressChanged;

    public void SetConnectProgress(int percent, string text)
    {
        percent = Math.Clamp(percent, 0, 100);
        ConnectProgressPercent = percent;
        ConnectProgressText = text;
        try { ConnectProgressChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }

    protected void RaiseNotice(Notice n) => NoticeReceived?.Invoke(this, n);
    protected void RaiseRouteChanged() => RouteChanged?.Invoke(this, EventArgs.Empty);
    protected void RaiseBytesChanged() => BytesTransferredChanged?.Invoke(this, EventArgs.Empty);

    public abstract ConnectionMethod Method { get; }
    public abstract IReadOnlyList<string> CoreProcessNames { get; }

        protected abstract string EngineDisplayName { get; }

        protected abstract string WorkSubdirectory { get; }

        protected virtual TimeSpan ReadyTimeout => TimeSpan.FromSeconds(45);

        protected virtual bool SupportsNativeLanExposure => false;

        protected void AdoptChildProcess(Process proc) => _childGuard.Adopt(proc);

        public TimeSpan? ReadyTimeoutOverride { get; set; }

    private TimeSpan EffectiveReadyTimeout => ReadyTimeoutOverride ?? ReadyTimeout;

    protected sealed record PreparedLaunch(
        string ExePath,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
                string? StdinPrimer = null,
                int HttpProxyPort = 0,
                int? SocksPortOverride = null,
                IDictionary<string, string>? EnvironmentVariables = null);

        protected abstract PreparedLaunch Prepare(string workDir, int socksPort, int httpPort);

    protected sealed class MissingSetupException(string message) : InvalidOperationException(message);

        protected virtual Task BeforeStartAsync(string workDir, CancellationToken ct) => Task.CompletedTask;

    internal string WorkDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        BuildIdentity.AppFolderName,
        WorkSubdirectory);

    public virtual Task<bool> RecoverFromMissingPrerequisitesAsync(CancellationToken ct)
        => Task.FromResult(false);

        protected virtual void OnCoreLine(string line) { }

    protected string AppDir => AppContext.BaseDirectory;

    public Task StartAsync() => RunGatedAsync(StartAsyncCoreAsync);

    private async Task StartAsyncCoreAsync()
    {
        
        var existingProcess = _process;
        if (existingProcess is not null && !existingProcess.HasExited)
        {
            _cts ??= new CancellationTokenSource();
            if (SocksProxyPort > 0)
            {
                StartReadinessProbe(existingProcess, _processGeneration, SocksProxyPort, _cts.Token);
            }
            return;
        }

        var wasWanting = _userWantsConnection;
        _userWantsConnection = true;
        if (!wasWanting)
        {
            _consecutiveFastFailures = 0;
            _consecutiveReadyTimeouts = 0;
        }
        _readyProbeTimedOut = false;
        CancelPendingRestart();
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var startToken = _cts.Token;

        SetState(ConnectionState.Connecting);
        Log($"Starting {EngineDisplayName}...");

        HttpProxyPort = 0;
        ConnectedServerRegion = "";
        CurrentRouteIp = "";
        CurrentRouteSni = "";
        RaiseBytesChanged();
        RaiseRouteChanged();

        try
        {
            var workDir = WorkDirectory;
            Directory.CreateDirectory(workDir);

            var s = _settings.Settings;
            var bindAddr = s.AllowLanConnections ? IPAddress.Any : IPAddress.Loopback;

            var useCustom = s.UseCustomProxyPorts &&
                !(this is TorEngine && ConnectionMethodExtensions.ParseConnectionMethod(s.ConnectionMethod) == ConnectionMethod.PsiphonOverTor) &&
                !(this is AetherEngine && AetherEngine.SocksPortOverride.HasValue);
            var requestedSocks = useCustom ? SanitizeListenPort(s.LocalSocksProxyPort) : 0;
            var requestedHttp = useCustom ? SanitizeListenPort(s.LocalHttpProxyPort) : 0;

            if (requestedSocks != 0 && requestedHttp != 0 && requestedSocks == requestedHttp)
            {
                throw new InvalidOperationException(
                    $"SOCKS and HTTP proxy ports cannot both be set to {requestedSocks}. " +
                    "Give them different ports or set them to 0 (auto) in Settings.");
            }

            int publishedSocks;
            if (requestedSocks > 0)
            {
                if (!IsPortBindable(bindAddr, requestedSocks, out var reason))
                {
                    throw new InvalidOperationException(
                        $"The SOCKS port {requestedSocks} can't be opened ({reason}). " +
                        "Pick a different port or set it to 0 (auto) in Settings.");
                }
                publishedSocks = requestedSocks;
            }
            else
            {
                publishedSocks = PickFreeLoopbackPort();
            }

            int publishedHttp;
            if (requestedHttp > 0)
            {
                if (!IsPortBindable(bindAddr, requestedHttp, out var reason))
                {
                    throw new InvalidOperationException(
                        $"The HTTP port {requestedHttp} can't be opened ({reason}). " +
                        "Pick a different port or set it to 0 (auto) in Settings.");
                }
                publishedHttp = requestedHttp;
            }
            else
            {
                publishedHttp = PickFreeLoopbackPort(publishedSocks);
            }

            var canExposeLan = LanPolicy.CanExpose(s);
            var useDirectLanBind = canExposeLan && SupportsNativeLanExposure;
            var avoidList = new List<int> { publishedSocks, publishedHttp };
            var coreSocks = useDirectLanBind ? publishedSocks : PickFreeLoopbackPort(avoidList.ToArray());
            avoidList.Add(coreSocks);
            var coreHttp = useDirectLanBind ? publishedHttp : PickFreeLoopbackPort(avoidList.ToArray());

            await BeforeStartAsync(workDir, startToken);

            var launch = Prepare(workDir, coreSocks, coreHttp);
            var actualCoreSocks = launch.SocksPortOverride ?? coreSocks;
            var actualCoreHttp = launch.HttpProxyPort;

            var hasExplicitPortOverride = launch.SocksPortOverride.HasValue && launch.SocksPortOverride.Value != coreSocks;
            if (hasExplicitPortOverride || useDirectLanBind)
            {
                SocksProxyPort = actualCoreSocks;
                HttpProxyPort = actualCoreHttp;
            }
            else
            {
                if (s.AllowLanConnections && !canExposeLan)
                {
                    Log($"LAN sharing requires a username and password; {EngineDisplayName} stays on 127.0.0.1.");
                }
                _socksBridge.Start(publishedSocks, actualCoreSocks, IPAddress.Loopback);
                if (actualCoreHttp > 0)
                {
                    _httpBridge.Start(publishedHttp, actualCoreHttp, IPAddress.Loopback);
                    HttpProxyPort = publishedHttp;
                }
                else
                {
                    HttpProxyPort = 0;
                }
                SocksProxyPort = publishedSocks;

                Log($"SOCKS running on port {publishedSocks}");
                if (HttpProxyPort > 0)
                {
                    Log($"HTTP proxy running on port {HttpProxyPort}");
                }
            }
            var socksPort = SocksProxyPort;

            var psi = new ProcessStartInfo
            {
                FileName = launch.ExePath,
                WorkingDirectory = launch.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                
                RedirectStandardInput = true,
            };
            psi.EnvironmentVariables["GOMEMLIMIT"] = "128MiB";
            psi.EnvironmentVariables["GODEBUG"] = "madvdontneed=1";
            if (launch.EnvironmentVariables is not null)
            {
                foreach (var (k, v) in launch.EnvironmentVariables)
                {
                    psi.EnvironmentVariables[k] = v;
                }
            }
            foreach (var arg in launch.Arguments) psi.ArgumentList.Add(arg);

            _processGeneration++;
            var generation = _processGeneration;

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => OnLineReceived(e.Data);
            proc.ErrorDataReceived += (_, e) => OnLineReceived(e.Data);
            proc.Exited += (_, _) => OnProcessExited(generation);

            if (!proc.Start())
            {
                throw new InvalidOperationException($"Failed to start {EngineDisplayName} core");
            }

            _process = proc;
            _childGuard.Adopt(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            try
            {
                if (!string.IsNullOrEmpty(launch.StdinPrimer))
                {
                    proc.StandardInput.Write(launch.StdinPrimer);
                    proc.StandardInput.Flush();
                }
            }
            catch {  }
            try { proc.StandardInput.Close(); } catch { }

            _lastStartUtc = DateTime.UtcNow;
            _logger.LogInformation("{Engine} core started (pid {Pid}) socks={Port} http={HttpPort}",
                EngineDisplayName, proc.Id, socksPort, HttpProxyPort);

            StartReadinessProbe(proc, generation, socksPort, startToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start {Engine}", EngineDisplayName);
            Log($"Failed to start {EngineDisplayName}: {ex.Message}");
            DisposeProcessQuietly(_process);
            _process = null;
            StopBridges();
            if (ex is MissingSetupException)
            {
                _userWantsConnection = false;
                CancelPendingRestart();
                SetState(ConnectionState.Error);
                return;
            }
            NoteFailureAndMaybeRestart(ranLongEnough: false);
        }
    }

    private async Task RunGatedAsync(Action action)
    {
        await _lifecycleGate.WaitAsync();
        try { await Task.Run(action); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task RunGatedAsync(Func<Task> action)
    {
        await _lifecycleGate.WaitAsync();
        try { await Task.Run(action); }
        finally { _lifecycleGate.Release(); }
    }

    private void ReleaseLifecycleGateIfHeld() {  }

    public Task StopAsync() => RunGatedAsync(() => StopAsyncCoreAsync());

    protected Task FailCurrentSessionAsync(CancellationToken session) => RunGatedAsync(() =>
        _cts != null && _cts.Token == session && !session.IsCancellationRequested
            ? StopAsyncCoreAsync(failed: true) : Task.CompletedTask);

    private async Task StopAsyncCoreAsync(bool failed = false)
    {
        _userWantsConnection = false;
        _consecutiveFastFailures = 0;
        CancelPendingRestart();

        _processGeneration++;

        var proc = _process;
        _cts?.Cancel();

        if (proc is null || proc.HasExited)
        {
            DisposeProcessQuietly(proc);
            _process = null;
            StopBridges();
            SocksProxyPort = 0;
            HttpProxyPort = 0;
            SetState(failed ? ConnectionState.Error : ConnectionState.Disconnected);
            return;
        }

        if (!failed) SetState(ConnectionState.Disconnecting);
        Log($"Stopping {EngineDisplayName}...");

        try
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        finally
        {
            _process = null;
            _ = Task.Run(() => DisposeProcessQuietly(proc));
            StopBridges();
            _socksBridge.ResetCounters();
            _httpBridge.ResetCounters();
            SocksProxyPort = 0;
            HttpProxyPort = 0;
            ConnectedServerRegion = "";
            CurrentRouteIp = "";
            CurrentRouteSni = "";
            RaiseBytesChanged();
            RaiseRouteChanged();
            SetState(failed ? ConnectionState.Error : ConnectionState.Disconnected);
            Log($"Stopped {EngineDisplayName}");
        }
    }

    private void OnProcessExited(int generation)
    {
        
        if (generation != _processGeneration)
        {
            _logger.LogInformation(
                "Ignoring stale {Engine} core exit (generation {Generation} ≠ {Current})",
                EngineDisplayName, generation, _processGeneration);
            return;
        }

        var proc = _process;
        var exitCode = -1;
        try { if (proc is not null && proc.HasExited) exitCode = proc.ExitCode; } catch { }

        var ranFor = DateTime.UtcNow - _lastStartUtc;
        _process = null;
        SocksProxyPort = 0;
        HttpProxyPort = 0;

        StopBridges();

        var toDispose = proc;
        _ = Task.Run(() => DisposeProcessQuietly(toDispose));

        if (State == ConnectionState.Disconnecting) return;

        var readyTimedOut = _readyProbeTimedOut;
        _readyProbeTimedOut = false;

        if (readyTimedOut)
        {
            Log($"{EngineDisplayName} core stopped after the readiness probe gave up.");
        }
        else
        {
            Log($"{EngineDisplayName} core exited unexpectedly (code {exitCode}).");
        }
        NoteFailureAndMaybeRestart(ranLongEnough: ranFor >= FastFailWindow, readyTimedOut);
    }

    private void NoteFailureAndMaybeRestart(bool ranLongEnough, bool readyTimedOut = false)
    {
        
        _ = RunGatedAsync(() => NoteFailureAndMaybeRestartCore(ranLongEnough, readyTimedOut));
    }

    private void NoteFailureAndMaybeRestartCore(bool ranLongEnough, bool readyTimedOut)
    {
        if (!_userWantsConnection)
        {
            if (State == ConnectionState.Connecting) SetState(ConnectionState.Disconnected);
            return;
        }

        if (readyTimedOut) _consecutiveReadyTimeouts++;

        if (ranLongEnough && !readyTimedOut)
        {
            _consecutiveFastFailures = 0;
            Log($"Auto-restarting {EngineDisplayName}...");
            SetState(ConnectionState.Connecting);
            ScheduleAutoRestart(TimeSpan.FromSeconds(3));
            return;
        }

        if (readyTimedOut && _consecutiveReadyTimeouts < MaxConsecutiveReadyTimeouts)
        {
            Log($"{EngineDisplayName} never carried traffic; retrying "
              + $"(attempt {_consecutiveReadyTimeouts}/{MaxConsecutiveReadyTimeouts})...");
            SetState(ConnectionState.Connecting);
            ScheduleAutoRestart(TimeSpan.FromSeconds(3));
            return;
        }

        if (readyTimedOut)
        {
            _userWantsConnection = false;
            CancelPendingRestart();
            Log($"{EngineDisplayName} started {_consecutiveReadyTimeouts} times without ever "
              + "carrying traffic — the exit node or endpoint is unreachable. Stop, change the "
              + "protocol or endpoint in Settings, then press Connect to retry.");
            SetState(ConnectionState.Error);
            return;
        }

        _consecutiveFastFailures++;
        if (_consecutiveFastFailures >= MaxConsecutiveFastFailures)
        {
            _userWantsConnection = false;
            CancelPendingRestart();
            Log($"{EngineDisplayName} failed {_consecutiveFastFailures} times in a row without staying up. "
              + "Giving up to avoid a restart loop — check your settings and network, then press Connect to retry.");
            SetState(ConnectionState.Error);
            return;
        }

        var delaySeconds = Math.Min(60, 3 * (1 << (_consecutiveFastFailures - 1)));
        Log($"{EngineDisplayName} exited too quickly; retrying in {delaySeconds}s "
          + $"(attempt {_consecutiveFastFailures}/{MaxConsecutiveFastFailures})...");
        SetState(ConnectionState.Connecting);
        ScheduleAutoRestart(TimeSpan.FromSeconds(delaySeconds));
    }

    private void ScheduleAutoRestart(TimeSpan delay)
    {
        CancelPendingRestart();
        var cts = new CancellationTokenSource();
        _retryDelayCts = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay, cts.Token); }
            catch (OperationCanceledException) { return; }
            if (!_userWantsConnection)
            {
                
                if (State == ConnectionState.Connecting) SetState(ConnectionState.Disconnected);
                return;
            }
            try { await StartAsync(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Engine} auto-restart failed", EngineDisplayName);
                if (_userWantsConnection) ScheduleAutoRestart(TimeSpan.FromSeconds(10));
            }
        });
    }

    private void CancelPendingRestart()
    {
        var cts = _retryDelayCts;
        _retryDelayCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private void StartReadinessProbe(Process proc, int generation, int socksPort, CancellationToken ct)
    {
        if (generation != Volatile.Read(ref _processGeneration) || !ReferenceEquals(proc, _process)) return;

        while (true)
        {
            var runningGeneration = Volatile.Read(ref _readinessProbeGeneration);
            if (runningGeneration >= generation) return;
            if (Interlocked.CompareExchange(
                    ref _readinessProbeGeneration, generation, runningGeneration) == runningGeneration) break;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var s = _settings.Settings;
                var needAuth = SupportsNativeLanExposure && LanPolicy.CanExpose(s);
                var verdict = await SocksProbe.WaitForTunnelAsync(
                    socksPort, DateTime.UtcNow + EffectiveReadyTimeout, ct,
                    username: needAuth ? s.LanProxyUsername : null,
                    password: needAuth ? s.LanProxyPassword : null,

                    httpsOnly: Method.IsVpnGate() || Method.IsProton());
                await _lifecycleGate.WaitAsync(ct);
                try
                {
                    if (generation != Volatile.Read(ref _processGeneration) || !ReferenceEquals(proc, _process)) return;

                    if (verdict is null)
                    {
                        if (ct.IsCancellationRequested) return;

                        Log($"{EngineDisplayName} did not establish a working tunnel within "
                          + $"{EffectiveReadyTimeout.TotalSeconds:0}s; restarting.");
                        try
                        {
                            if (proc.HasExited) return;
                            _readyProbeTimedOut = true;
                            proc.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                            _readyProbeTimedOut = false;
                        }
                        return;
                    }

                    _consecutiveFastFailures = 0;
                    _consecutiveReadyTimeouts = 0;
                    Log($"{EngineDisplayName} tunnel is up (verified via {verdict}).");
                    SetState(ConnectionState.Connected);
                    OnTunnelConnected(socksPort, HttpProxyPort, ct);
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (generation == Volatile.Read(ref _processGeneration) && ReferenceEquals(proc, _process))
                {
                    _logger.LogWarning(ex, "{Engine} readiness probe failed", EngineDisplayName);
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _readinessProbeGeneration, 0, generation);
            }
        });
    }

    public virtual void UpdateExitLocation(string ip, string countryCode, string? cityOrColo = null)
    {
        ConnectedServerRegion = countryCode;
        CurrentRouteIp = ip;
        var locationDetail = !string.IsNullOrEmpty(cityOrColo)
            ? $"{CountryHelper.FullName(countryCode)} ({cityOrColo})"
            : CountryHelper.FullName(countryCode);
        Log($"[Location] Exit route confirmed: {ip} — {locationDetail}");
        RaiseRouteChanged();
    }

    protected virtual void OnTunnelConnected(int socksPort, int httpPort, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, ct);

                var s = _settings.Settings;
                var needAuth = SupportsNativeLanExposure && LanPolicy.CanExpose(s);
                var user = needAuth ? s.LanProxyUsername : null;
                var pass = needAuth ? s.LanProxyPassword : null;

                var result = await EndpointProbeHelper.ProbeAsync(socksPort, ct, user, pass);
                if (result != null && !string.IsNullOrEmpty(result.Ip))
                {
                    UpdateExitLocation(result.Ip, result.CountryCode ?? "", result.CityOrColo);
                }
                else if (!ct.IsCancellationRequested)
                {
                    ConnectedServerRegion = "";
                    CurrentRouteIp = "";
                    RaiseRouteChanged();
                }

                await Task.Delay(3500, ct);
                if (State == ConnectionState.Connected && !ct.IsCancellationRequested)
                {
                    var verify = await EndpointProbeHelper.ProbeAsync(socksPort, ct, user, pass);
                    if (verify != null && !string.IsNullOrEmpty(verify.Ip) &&
                        (verify.Ip != CurrentRouteIp || verify.CountryCode != ConnectedServerRegion))
                    {
                        UpdateExitLocation(verify.Ip, verify.CountryCode ?? "", verify.CityOrColo);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve exit location via probe for {Engine}", EngineDisplayName);
            }
        }, ct);
    }

    private static int SanitizeListenPort(int port)
        => port is >= 1 and <= 65535 ? port : 0;

    private static bool IsPortBindable(IPAddress addr, int port, out string reason)
    {
        reason = "";
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(addr, port);
            listener.Start();
            return true;
        }
        catch (SocketException ex)
        {
            reason = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? "already in use"
                : ex.SocketErrorCode.ToString();
            return false;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
        finally
        {
            try { listener?.Stop(); } catch { }
        }
    }

    protected static int PickFreeLoopbackPort(params int[] avoid)
    {
        
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port;
            try { port = ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
            if (Array.IndexOf(avoid, port) < 0) return port;
        }
        throw new InvalidOperationException("Could not find a free loopback port");
    }

    protected static (TcpListener Listener, int Port) ReserveFreeLoopbackPort(params int[] avoid)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (Array.IndexOf(avoid, port) < 0) return (listener, port);
            listener.Stop();
        }
        throw new InvalidOperationException("Could not reserve a free loopback port");
    }

        protected string StageFile(string sourcePath, string destPath)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException(
                $"Bundled {EngineDisplayName} resource missing: {Path.GetFileName(sourcePath)}",
                sourcePath);
        }
        FileCacheHelper.EnsureCachedCopy(sourcePath, destPath, _logger);
        return destPath;
    }

    protected string StageExecutable(string sourcePath, string destPath)
    {
        if (EngineTrust.RunFromBundle && File.Exists(sourcePath)) return sourcePath;
        return StageFile(sourcePath, destPath);
    }

    private static readonly System.Text.RegularExpressions.Regex RustLogPrefixRegex = new(
        @"^\[\d{4}-\d{2}-\d{2}T[\d:.]+Z\s+(?:INFO|WARN|ERROR|DEBUG|TRACE)\s+[^\]]+\]\s*",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    protected virtual void Log(string line)
    {
        LogLineAppended?.Invoke(this, line);
    }

    private void OnLineReceived(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try { OnCoreLine(line); } catch { }

        var clean = RustLogPrefixRegex.Replace(line, "").Trim();
        if (string.IsNullOrEmpty(clean)) clean = line;

        Log(LogSanitizer.Scrub(clean));
    }

    private void SetState(ConnectionState s)
    {
        
        if (s == ConnectionState.Connected && !_userWantsConnection) return;
        if (State == s) return;
        State = s;

        if (s == ConnectionState.Connected)
        {
            SetConnectProgress(100, Loc.Of("Connected"));

        }
        else
        {

            if (s is ConnectionState.Disconnected or ConnectionState.Error)
            {
                SetConnectProgress(0, "");
                
                _socksBridge.ResetCounters();
                _httpBridge.ResetCounters();
            }
            else if (s == ConnectionState.Connecting && ConnectProgressPercent == 0)
            {
                SetConnectProgress(10, Loc.Of("Connecting..."));
            }
        }

        StateChanged?.Invoke(this, s);
    }

    private static async Task<bool> WaitForExitAsync(Process p, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await p.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException) { return p.HasExited; }
    }

    private void DisposeProcessQuietly(Process? proc)
    {
        if (proc is null) return;
        try { proc.CancelOutputRead(); } catch { }
        try { proc.CancelErrorRead(); } catch { }
        try { proc.Dispose(); } catch { }
    }

    protected virtual void ReleaseCompanion() { }

    private void StopBridges()
    {
        ReleaseCompanion();
        _socksBridge.Stop();
        _httpBridge.Stop();
    }

    public void CancelConnecting()
    {
        try { _cts?.Cancel(); } catch { }
        CancelPendingRestart();
    }

    public void Dispose()
    {
        
        _userWantsConnection = false;
        _processGeneration++;
        CancelPendingRestart();

        try { _cts?.Cancel(); } catch { }
        ReleaseCompanion();
        try { _cts?.Dispose(); } catch { }
        _cts = null;

        try { _socksBridge.Stop(); } catch { }
        try { _httpBridge.Stop(); } catch { }
        _socksBridge.BytesTransferredChanged -= OnBridgeBytesChanged;
        _httpBridge.BytesTransferredChanged -= OnBridgeBytesChanged;

        var proc = _process;
        _process = null;
        if (proc is not null)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.CancelOutputRead(); } catch { }
            try { proc.CancelErrorRead(); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }
}
