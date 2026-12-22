using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace Se7enPro.Services;

internal static class MasqueSniProbe
{
    public sealed record SniProbeResult(string Sni, int LatencyMs);

    public static IReadOnlyList<string> ChatGptSnis { get; } =
    [
        "chatgpt.com",
        "www.chatgpt.com",
        "chat.openai.com",
        "ws.chatgpt.com",
        "android.chat.openai.com",
        "tcr9i.chat.openai.com",
    ];

    public static IReadOnlyList<string> DefaultAetherCloudflareSnis { get; } =
    [
        "www.cloudflare.com",
        "imagedelivery.net",
        "static.cloudflareinsights.com",
        "developers.cloudflare.com",
        "blog.cloudflare.com",
        "speed.cloudflare.com",
        "dash.cloudflare.com",
        "cdnjs.cloudflare.com",
    ];

    public static string DefaultMasqueSniList { get; } =
        string.Join(",", ChatGptSnis.Concat(DefaultAetherCloudflareSnis));

    public static string[] UploadCandidates(string? input, bool all)
    {
        var custom = (input ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var names = all
            ? custom.Concat(PresetSnis).Append("www.cloudflare.com")
            : custom.Concat(ChatGptSnis);
        var unique = names.Where(s => Uri.CheckHostName(s) == UriHostNameType.Dns)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return (all ? unique : unique.Take(ChatGptSnis.Count)).ToArray();
    }

    public static IReadOnlyList<string> PresetSnis { get; } =
    [
        .. ChatGptSnis,
        "github.com",
        "grok.com",
        "hcaptcha.com",
        "cloudflareinsights.com",
        "www.chess.com",
        "chess.com",
        "ilovepdf.com",
        "speedtest.net",
        "speedtest.org",
        "npmjs.com",
        "sourceforge.net",
        "app.hubspot.com",
        "elsevier.com",
        "sciencedirect.com",
        "researchgate.net",
        "scopus.com",
        "tandfonline.com",
        "hyundai.com",
        "verizon.com",
        "yahoo.com",
        "tgju.org",
        "qaraati.ir",
        "iranva.ir",
        "masterwow.ir",
        "consumer-masque.cloudflareclient.com",
    ];

    public static readonly IPAddress[] DefaultMasqueIpv4Edges =
    [
        IPAddress.Parse("162.159.198.1"),
        IPAddress.Parse("162.159.198.2"),
        IPAddress.Parse("162.159.197.1"),
        IPAddress.Parse("162.159.193.1"),
    ];

    public static (IPAddress Ip, int Port)? TryParseManualIpv4Endpoint(string? manualPeer)
    {
        if (string.IsNullOrWhiteSpace(manualPeer))
            return null;

        var trimmed = manualPeer.Trim();
        var port = 443;
        var hostPart = trimmed;

        var colon = trimmed.LastIndexOf(':');
        if (colon > 0 && !trimmed.Contains('['))
        {
            var maybeHost = trimmed[..colon].Trim();
            var maybePort = trimmed[(colon + 1)..].Trim();
            if (int.TryParse(maybePort, out var parsedPort) && parsedPort is > 0 and <= 65535)
            {
                hostPart = maybeHost;
                port = parsedPort;
            }
        }

        if (IPAddress.TryParse(hostPart, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            return (ip, port);

        return null;
    }

    public static async Task<IReadOnlyList<SniProbeResult>> ScanAsync(
        string? manualPeer = null,
        Action<int, int, SniProbeResult?>? onProgress = null,
        CancellationToken ct = default)
    {
        var edgeIp = await PickFastestReachableEdgeAsync(manualPeer, ct).ConfigureAwait(false);
        var port = TryParseManualIpv4Endpoint(manualPeer)?.Port ?? 443;
        var snis = PresetSnis;
        var total = snis.Count;
        var completed = 0;

        using var gate = new SemaphoreSlim(6, 6);
        var resultsLock = new object();
        var results = new List<SniProbeResult>();
        SniProbeResult? bestSoFar = null;

        var tasks = snis.Select(async sni =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var rtt = await ProbeSingleSniAsync(edgeIp, port, sni, ct).ConfigureAwait(false);
                SniProbeResult? found = rtt is { } ms ? new SniProbeResult(sni, ms) : null;
                SniProbeResult? currentBest;
                lock (resultsLock)
                {
                    if (found is not null)
                    {
                        results.Add(found);
                        if (bestSoFar is null || found.LatencyMs < bestSoFar.LatencyMs)
                            bestSoFar = found;
                    }
                    currentBest = bestSoFar;
                }

                var done = Interlocked.Increment(ref completed);
                onProgress?.Invoke(done, total, currentBest);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        lock (resultsLock)
        {
            return results.OrderBy(r => r.LatencyMs).ToList();
        }
    }

    private static async Task<IPAddress> PickFastestReachableEdgeAsync(string? manualPeer, CancellationToken ct)
    {
        if (TryParseManualIpv4Endpoint(manualPeer) is { } manual)
            return manual.Ip;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));

        var probes = DefaultMasqueIpv4Edges.Select(async ip =>
        {
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(ip, 443, cts.Token).ConfigureAwait(false);
                return ip;
            }
            catch
            {
                return null;
            }
        }).ToList();

        while (probes.Count > 0)
        {
            var finished = await Task.WhenAny(probes).ConfigureAwait(false);
            probes.Remove(finished);
            var ip = await finished.ConfigureAwait(false);
            if (ip is not null)
            {
                cts.Cancel();
                return ip;
            }
        }

        return DefaultMasqueIpv4Edges[0];
    }

    private static async Task<int?> ProbeSingleSniAsync(
        IPAddress edgeIp, int port, string sni, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromMilliseconds(3500));
        var token = probeCts.Token;

        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            var sw = Stopwatch.StartNew();
            await tcp.ConnectAsync(edgeIp, port, token).ConfigureAwait(false);

            await using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                static (_, cert, _, _) => cert is not null);

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = sni,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
            }, token).ConfigureAwait(false);

            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
