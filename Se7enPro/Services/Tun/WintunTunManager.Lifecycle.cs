using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Se7enPro.Models;

namespace Se7enPro.Services;

public sealed partial class WintunTunManager
{
    private async Task StopSupervisorAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lock)
        {
            cts = _supervisorCts;
            task = _supervisorTask;
            _supervisorCts = null;
            _supervisorTask = null;
        }

        SetState(TunState.Stopping, error: null);
        var startedAt = DateTime.UtcNow;

        try { cts?.Cancel(); } catch { }

        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException) { WriteDiag("supervisor did not exit within 15s after cancel"); }
            catch { }
        }
        try { cts?.Dispose(); } catch { }

        await KillTunAsync().ConfigureAwait(false);
        _activeSocksPort = 0;
        _activeSplitHash = "";
        WriteDiag($"stop completed in {(DateTime.UtcNow - startedAt).TotalMilliseconds:0} ms");
        SetState(TunState.Off, error: null);
    }

    private async Task WaitForProcessExitAsync(CancellationToken ct, PathRecovery recovery)
    {
        Process? proc;
        lock (_lock) proc = _process;
        if (proc is null) return;

        try
        {
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var exit = proc.WaitForExitAsync(watch.Token);
            try
            {
                int failures = 0;
                while (!exit.IsCompleted)
                {
                    var delay = Task.Delay(TimeSpan.FromSeconds(failures == 0 ? 60 : 15), watch.Token);
                    if (await Task.WhenAny(exit, delay) == exit) break;
                    ct.ThrowIfCancellationRequested();
                    var settings = _settings.Settings;

                    if (settings.SplitTunnelEnabled || _tunnel.State != ConnectionState.Connected)
                    {
                        failures = 0;
                        continue;
                    }
                    var probe = CheckTunPathAsync(watch.Token);
                    if (await Task.WhenAny(exit, probe) == exit) break;
                    var healthy = await probe;
                    if (healthy == true) recovery.Restarted = false;
                    if (healthy != false)
                    {
                        failures = 0;
                        continue;
                    }
                    WriteDiag($"TUN HTTPS path failed while SOCKS worked ({++failures}/3)");
                    if (failures < 3) continue;
                    failures = 0;
                    if (recovery.Restarted || !_settings.Settings.AutoReconnect ||
                        _settings.Settings.SplitTunnelEnabled || _tunnel.State != ConnectionState.Connected)
                        continue;
                    recovery.Restarted = true;
                    return;
                }
                await exit;
            }
            finally { watch.Cancel(); }
            WriteDiag($"tun core exited (code={proc.ExitCode}) while supervisor was watching");
        }
        catch (OperationCanceledException) { }
    }

    private sealed class PathRecovery
    {
        public bool Restarted { get; set; }
    }

    private async Task<bool?> CheckTunPathAsync(CancellationToken ct)
    {
        var settings = _settings.Settings;
        var auth = RequiresLocalSocksAuth(settings);
        bool upstreamWorks = false;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {

                    socket.Bind(new IPEndPoint(TunAddressV4, 0));
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        foreach (var url in SocksProbe.HttpsTargets)
        {
            if (ct.IsCancellationRequested) return null;
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.NoContent) return true;
            }
            catch (Exception ex) { if (!ct.IsCancellationRequested) WriteDiag($"TUN probe: {ex.Message}"); }
            if (ct.IsCancellationRequested) return null;
            try
            {
                upstreamWorks |= await SocksProbe.ProbeHttpsAsync(_activeSocksPort, url, ct,
                    auth ? settings.LanProxyUsername : null, auth ? settings.LanProxyPassword : null);
            }
            catch (Exception) {  }
        }
        return upstreamWorks ? false : null;
    }

    private async Task KillTunAsync(bool restoreProxy = true)
    {
        Process? proc;
        StreamWriter? writer;
        lock (_lock)
        {
            proc = _process;
            writer = _logWriter;
            _process = null;
            _logWriter = null;
        }

        WintunRouteApi.RouteEntry[] routes;
        SocksDnsForwarder? forwarder;
        bool dnsSet;
        CancellationTokenSource? refresherCts;
        Task? refresherTask;
        CancellationTokenSource? processSplitCts;
        Task? processSplitTask;
        var realIf = 0;
        lock (_routeLock)
        {
            _routeGeneration++;
            realIf = _realIfIndex;
            routes = _appliedRoutes.ToArray();
            _appliedRoutes.Clear();
            _dynamicRoutes.Clear();
            forwarder = _dnsForwarder;
            _dnsForwarder = null;
            dnsSet = _adapterDnsSet;
            _adapterDnsSet = false;
            refresherCts = _refresherCts;
            refresherTask = _refresherTask;
            _refresherCts = null;
            _refresherTask = null;
            processSplitCts = _processSplitCts;
            processSplitTask = _processSplitTask;
            _processSplitCts = null;
            _processSplitTask = null;
            _realRouteKnown = false;
            _realIfIndex = 0;
            _realGateway = IPAddress.Any;
            _tunIfIndex = 0;
        }

        try { refresherCts?.Cancel(); } catch { }
        try { processSplitCts?.Cancel(); } catch { }
        if (refresherTask is not null)
        {
            try { await refresherTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        if (processSplitTask is not null)
        {
            try { await processSplitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        
        try { refresherCts?.Dispose(); } catch { }
        try { processSplitCts?.Dispose(); } catch { }

        if (dnsSet)
        {
            try { await WintunDnsShell.ClearAdapterDnsAsync(TunInterfaceName); } catch { }
        }
        try { WintunDnsShell.DisableNrptPolicy(); } catch { }
        try { _dnsLeakProtector.Disarm(); } catch { }

        try { await WintunDnsShell.ResetAdapterMetricAsync(TunInterfaceName); } catch { }

        try { forwarder?.Stop(); } catch { }
        try { forwarder?.Dispose(); } catch { }

        var undeleted = new List<TunRouteJournal.Entry>();
        foreach (var r in routes)
        {
            try { WintunRouteApi.DeleteRoute(r); }
            catch
            {
                if (r.IfIndex == realIf)
                {
                    undeleted.Add(new TunRouteJournal.Entry(
                        r.Destination.ToString(), r.Prefix, r.NextHop.ToString(), r.Metric));
                }
            }
        }

        if (undeleted.Count == 0)
        {
            TunRouteJournal.Clear();
        }
        else
        {
            TunRouteJournal.Save(realIf, undeleted);
            WriteDiag($"{undeleted.Count} route(s) could not be removed; journal kept for the next start");
        }

        WintunRouteApi.FlushDnsCache();

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await proc.WaitForExitAsync(timeout.Token); } catch { }
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "tun core kill failed"); }
            finally { proc.Dispose(); }
        }

        for (var i = 0; i < (int)(AdapterDownWait.TotalSeconds * 10); i++)
        {
            if (!WintunRouteApi.IsAdapterUp(TunInterfaceName)) break;
            await Task.Delay(100);
        }

        try { writer?.Dispose(); } catch { }

        if (restoreProxy) RestoreSystemProxyAfterTun();
    }

        private void SuppressSystemProxy()
    {
        if (!_settings.Settings.SetSystemProxy) return;
        if (_proxySuppressedByTun) return;
        try
        {
            _systemProxy.Clear();
            _proxySuppressedByTun = true;
            WriteDiag("system proxy suppressed while the TUN owns system-wide traffic");
        }
        catch (Exception ex)
        {
            WriteDiag($"proxy suppress failed: {ex.Message}");
        }
    }

        private void RestoreSystemProxyAfterTun()
    {
        if (!_proxySuppressedByTun) return;
        _proxySuppressedByTun = false;
        try
        {
            if (_settings.Settings.SetSystemProxy
                && _tunnel.State == ConnectionState.Connected
                && _tunnel.HttpProxyPort > 0)
            {
                _systemProxy.Set(_tunnel.HttpProxyPort);
                WriteDiag("system proxy restored — the tunnel still holds the connection");
            }
            else
            {
                _systemProxy.Clear();
                WriteDiag("system proxy restored to its pre-TUN state");
            }
        }
        catch (Exception ex)
        {
            WriteDiag($"proxy restore failed: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _tunnel.StateChanged -= OnTunnelStateChanged;
        _tunnel.RouteChanged -= OnTunnelRouteChanged;
        _settings.SettingsChanged -= OnSettingsChanged;

        CancellationTokenSource? cts;
        Task? task;
        lock (_lock)
        {
            cts = _supervisorCts;
            task = _supervisorTask;
            _supervisorCts = null;
            _supervisorTask = null;
        }

        try { cts?.Cancel(); } catch { }
        if (task is not null)
        {
            
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        }
        try { await KillTunAsync().ConfigureAwait(false); } catch { }
        cts?.Dispose();

        try { _splitRouter.Dispose(); } catch { }
    }

    private void SetState(TunState s, string? error)
    {
        if (State == s && LastError == error) return;
        State = s;
        LastError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetError(string message)
    {
        WriteDiag("ERROR: " + message);
        _logger.LogWarning("WintunTunManager: {Message}", message);
        SetState(TunState.Error, message);
    }
}
