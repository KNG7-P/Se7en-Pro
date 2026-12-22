using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Se7enPro.Services;

public sealed class ProtonAetherEngine(ILogger<ProtonAetherEngine> logger, ISettingsService settings,
    IChildProcessGuard guard) : LocalSocksEngineBase(logger, settings, guard)
{
    public override ConnectionMethod Method => ConnectionMethod.UsqueProton;
    public override IReadOnlyList<string> CoreProcessNames { get; } = new[] { "mihomo.exe", "proton-aether.exe" };
    protected override string EngineDisplayName => $"Proton via {OuterName}";
    protected override string WorkSubdirectory => "proton-aether";
    internal int WarpPort { get; set; }
    internal string OuterName { get; set; } = "Aether";
    private Process? _guest;
    private int _port;
    private const string Digest = "A85D319EA00D3702C0E1AEFBD5E40EE4E9305B97BF06BB651623DC15ED045272";

    protected override void ReleaseCompanion()
    {
        var child = Interlocked.Exchange(ref _guest, null);
        if (child == null) return;
        try
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(1500)) child.Kill();
        }
        catch (InvalidOperationException) { }
        catch (IOException) { if (!child.HasExited) child.Kill(); }
        finally { child.Dispose(); }
    }

    private static bool OwnsPort(int port, int pid)
    {
        foreach (var row in WintunRouteApi.GetActiveTcpConnections(listeners: true))
            if (row.Pid == pid && row.Raw.LocalAddr == 0x0100007F &&
                (ushort)IPAddress.NetworkToHostOrder((short)row.Raw.LocalPort) == port) return true;
        return false;
    }

    protected override async Task BeforeStartAsync(string workDir, CancellationToken ct)
    {
        ReleaseCompanion();
        if (WarpPort <= 0 || !Environment.Is64BitOperatingSystem)
            throw new MissingSetupException("Proton requires a live outer SOCKS proxy and 64-bit Windows.");
        var path = Path.Combine(AppDir, "Resources", "proton-aether", "proton-aether.exe");
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != Digest)
            throw new MissingSetupException("Proton Aether engine integrity check failed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        var child = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { WarpPort.ToString() }
        }) ?? throw new MissingSetupException("Cannot start Proton Aether engine.");
        _guest = child;
        try
        {
            AdoptChildProcess(child);
            while (await child.StandardOutput.ReadLineAsync(timeout.Token) is string line)
            {
                if (line.StartsWith("READY ", StringComparison.Ordinal))
                {
                    if (!int.TryParse(line[6..], out _port) || _port == WarpPort || !OwnsPort(_port, child.Id))
                        throw new MissingSetupException("Invalid Proton proxy listener.");
                    Log($"Proton agent authorized. Checking traffic through {OuterName}.");
                    _ = WatchAsync(child, ct);
                    return;
                }
                Log(line);
            }
            throw new MissingSetupException("Proton guest failed. No direct fallback.");
        }
        catch
        {
            ReleaseCompanion();
            throw;
        }
    }

    private async Task WatchAsync(Process child, CancellationToken ct)
    {
        try
        {
            while (await child.StandardOutput.ReadLineAsync(ct) is string line)
                if (child == _guest && (line.StartsWith("ERROR ", StringComparison.Ordinal) || line.StartsWith("Aether UDP relay ", StringComparison.Ordinal))) Log(line);
            await child.WaitForExitAsync(ct);
            if (ct.IsCancellationRequested || child != _guest) return;
            Log("Proton guest stopped. Closing the proxy.");
            await FailCurrentSessionAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (InvalidOperationException) when (child != _guest) { }
        catch (IOException)
        {
            if (child == _guest && !ct.IsCancellationRequested) await FailCurrentSessionAsync(ct);
        }
    }

    protected override PreparedLaunch Prepare(string workDir, int socksPort, int httpPort) =>
        new(Path.Combine(AppDir, "Resources", "mihomo", "mihomo.exe"),
            new[] { "-d", workDir, "-f", "-" }, workDir,
            StdinPrimer: ProtonProxyProfile.Build(_port, socksPort, httpPort), HttpProxyPort: httpPort);
}
