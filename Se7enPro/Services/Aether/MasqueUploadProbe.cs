using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Se7enPro.Services;

internal static class MasqueUploadProbe
{
    internal sealed record Options(string Peer, string IpVersion, bool H3, string Opener,
        string Noise, int Mtu, bool Fragment, string Size, string Delay, string Scan, string Dns);

    internal enum Stage { Engine, Tunnel, Upload }
    internal sealed record Result(Stage Stage, long? Milliseconds, string Detail = "");

    private static string Identity => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), BuildIdentity.AppFolderName, "aether", "aether-masque.toml");
    internal static bool HasIdentity => File.Exists(Identity);

    internal static async Task<Result> MeasureAsync(Options options, string name, CancellationToken ct, IProgress<Stage>? progress = null)
    {
        if (!HasIdentity || Uri.CheckHostName(name) != UriHostNameType.Dns) return new(Stage.Engine, null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var stage = Stage.Engine;
        var token = deadline.Token;
        using var ephemeral = new TcpListener(IPAddress.Loopback, 0);
        ephemeral.Start();
        int port = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
        ephemeral.Stop();
        var dir = Directory.CreateTempSubdirectory("Se7enSni");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Resources", "aether", "aether.exe"))
        {
            WorkingDirectory = dir.FullName, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--masque", "--masque-config", Identity, "--bind", $"127.0.0.1:{port}",
                options.H3 ? "--h3" : "--h2", "--masque-sni", name, "--no-quick-reconnect",
                "--startup-secs", "22", "--log-level", "error" }
        };
        void Option(string flag, string value)
        {
            start.ArgumentList.Add(flag);
            start.ArgumentList.Add(value);
        }
        start.ArgumentList.Add(options.IpVersion switch { "6" => "-6", "dual" or "both" => "--dual", _ => "-4" });
        if (options.Peer.Length > 0) Option("--peer", options.Peer);
        else Option("--scan", AetherEngine.NormalizeScan(options.Scan));
        Option("--dns", options.Dns);
        Option("--validate-secs", AetherExtras.DefaultValidateSecs.ToString());
        if (options.H3)
        {
            var opener = AetherExtras.NormalizeOpener(options.Opener);
            if (opener != "auto") Option("--opener", opener);
        }
        else if (options.Fragment)
        {
            start.ArgumentList.Add("--fragment");
            Option("--fragment-size", string.IsNullOrEmpty(options.Size) ? "16-32" : options.Size);
            Option("--fragment-delay", string.IsNullOrEmpty(options.Delay) ? "2-10" : options.Delay);
        }
        if (options.Noise is not ("" or "default")) Option("--noize", options.Noise);
        start.Environment["AETHER_MASQUE_MTU"] = options.Mtu.ToString();
        start.Environment["AETHER_MASQUE_SNI"] = name;
        using var process = new Process { StartInfo = start };
        bool started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) return new(stage, null);
            while (!process.HasExited)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (WintunRouteApi.GetActiveTcpConnections(listeners: true).Any(x =>
                    x.Pid == process.Id && x.Raw.LocalAddr == 0x0100007F &&
                    (ushort)IPAddress.NetworkToHostOrder((short)x.Raw.LocalPort) == port)) break;
            }
            if (process.HasExited) return new(stage, null, $"exit {process.ExitCode}");
            using var client = new HttpClient(new SocketsHttpHandler
            {
                Proxy = new WebProxy($"socks5://127.0.0.1:{port}"), AllowAutoRedirect = false
            });

            stage = Stage.Tunnel;
            progress?.Report(stage);
            using (var warm = await client.GetAsync("https://speed.cloudflare.com/__down?bytes=1", token).ConfigureAwait(false))
            {
                if (!warm.IsSuccessStatusCode) return new(stage, null, $"HTTP {(int)warm.StatusCode}");
            }
            token.ThrowIfCancellationRequested();
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            stage = Stage.Upload;
            progress?.Report(stage);
            using var body = new ByteArrayContent(RandomNumberGenerator.GetBytes(1024 * 1024));
            var watch = Stopwatch.StartNew();
            using var response = await client.PostAsync("https://speed.cloudflare.com/__up", body, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new(stage, null, $"HTTP {(int)response.StatusCode}");
            if (process.HasExited) return new(stage, null, $"exit {process.ExitCode}");
            return new(stage, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(stage, null, "timeout"); }
        catch (HttpRequestException ex) { return new(stage, null, ex.HttpRequestError.ToString()); }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            try { dir.Delete(false); } catch (IOException) { }
        }
    }
}
