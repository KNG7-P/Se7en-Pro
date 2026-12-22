using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Se7enPro.Services;

public sealed class VpnGateEngine : LocalSocksEngineBase
{
    public VpnGateEngine(ILogger<VpnGateEngine> logger, ISettingsService settings,
        IChildProcessGuard childGuard) : base(logger, settings, childGuard) { }

    public override ConnectionMethod Method => ConnectionMethod.VpnGateOverWarp;
    public override IReadOnlyList<string> CoreProcessNames { get; } = new[] { "mihomo.exe" };
    protected override string EngineDisplayName => "VPN Gate";
    protected override string WorkSubdirectory => "vpngate";
    protected override TimeSpan ReadyTimeout => TimeSpan.FromSeconds(80);
    internal int WarpPort { get; set; }
    internal string OuterName { get; set; } = "WARP";
    internal bool PreferPort443 { get; set; }
    private string? _directory;

    protected override async Task BeforeStartAsync(string workDir, CancellationToken ct)
    {
        _directory = null;
        if (WarpPort <= 0) throw new InvalidOperationException("VPN Gate requires a live outer SOCKS proxy.");
        Log($"Loading public VPN Gate TCP relays through {OuterName}...");
        var cachePath = Path.Combine(workDir, "directory-cache.csv");
        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"socks5://127.0.0.1:{WarpPort}"),
                UseProxy = true,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(20),
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60),
                MaxResponseContentBufferSize = 8 * 1024 * 1024
            };
            using var response = await client.GetAsync("https://www.vpngate.net/api/iphone/", ct);
            response.EnsureSuccessStatusCode();
            _directory = await response.Content.ReadAsStringAsync(ct);
            try
            {
                Directory.CreateDirectory(workDir);
                await File.WriteAllTextAsync(cachePath, _directory, ct);
            }
            catch { }
        }
        catch (Exception) when (!ct.IsCancellationRequested && IsFreshCacheAvailable(cachePath))
        {
            Log("Live VPN Gate directory fetch failed; using cached relay list.");
            _directory = await File.ReadAllTextAsync(cachePath, ct);
        }
    }

    private static bool IsFreshCacheAvailable(string cachePath)
    {
        try
        {
            var info = new FileInfo(cachePath);
            return info.Exists && info.Length > 100 && (DateTime.UtcNow - info.LastWriteTimeUtc) <= TimeSpan.FromHours(24);
        }
        catch
        {
            return false;
        }
    }

    protected override PreparedLaunch Prepare(string workDir, int socksPort, int httpPort)
    {
        var directory = _directory ?? throw new InvalidOperationException("Missing VPN Gate directory.");
        _directory = null;
        var config = VpnGateConfig.Build(directory, WarpPort, socksPort, httpPort, PreferPort443);
        Log($"VPN Gate selected {VpnGateConfig.DescribeSelectedRelays(config)}.");

        return new PreparedLaunch(Path.Combine(AppDir, "Resources", "mihomo", "mihomo.exe"),
            new[] { "-d", workDir, "-f", "-" }, workDir, StdinPrimer: config, HttpProxyPort: httpPort);
    }
}
