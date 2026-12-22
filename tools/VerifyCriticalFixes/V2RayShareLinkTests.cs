using Se7enPro.Models;
using Se7enPro.Services;
using Se7enPro.ViewModels;

namespace VerifyCriticalFixes;

internal static class V2RayShareLinkTests
{
    internal static void Run()
    {
        Program.Section("V2Ray share links — protocol round trips");

        Program.Check(!SocksProbe.ProbeDue(44999, 44999, 44999, 0) &&
                      SocksProbe.ProbeDue(45000, 45000, 45000, 0), "idle probe after 45 seconds without inbound traffic");
        Program.Check(SocksProbe.ProbeDue(0, 180000, 180000, 0), "probe despite continuous inbound traffic");
        Program.Check(!SocksProbe.ProbeDue(0, 10000, 3999, 2) &&
                      SocksProbe.ProbeDue(0, 10000, 4000, 2), "retry failure after four seconds despite traffic");
        Program.Check(SocksProbe.IsNoContent("HTTP/1.1 204 No Content") &&
                      !SocksProbe.IsNoContent("HTTP/1.1 200 OK") &&
                      !SocksProbe.IsNoContent("HTTP/1.1 302 Found") &&
                      !SocksProbe.IsNoContent("HTTP/1.1 2040"), "reject captive portals and malformed status codes");

        foreach (var scheme in new[] { "tuic", "hysteria2", "vless", "trojan" })
        {
            var user = "11111111-2222-3333-4444-555555555555";
            if (scheme == "tuic") user += ":a%3Ab%40c%23";
            var link = $"{scheme}://{user}@example.org:443?security=tls&alpn=h2%2Chttp%2F1.1&type=grpc&path=&serviceName=demo";
            var original = V2RayLinkParser.ParseSingleLink(link)!;
            var parsed = V2RayLinkParser.ParseSingleLink(V2RayLinkParser.ToShareLink(original))!;
            Program.Check(parsed.Alpn == "h2,http/1.1", $"{scheme} preserves ALPN");
            if (scheme == "tuic")
                Program.Check(parsed.Password == "a:b@c#", "TUIC preserves escaped password");
            if (scheme is "vless" or "trojan")
                Program.Check(parsed.Path == "demo", $"{scheme} gRPC prefers serviceName over empty path");
        }
        var xhttp = V2RayLinkParser.ParseSingleLink(
            "vless://11111111-2222-3333-4444-555555555555@example.org:443?type=xhttp&mode=packet-up")!;
        Program.Check(V2RayLinkParser.ParseSingleLink(V2RayLinkParser.ToShareLink(xhttp))?.XHttpMode == "packet-up",
            "XHTTP preserves explicit transfer mode");

        RoundTrip(new V2RayConfigEntry
        {
            Name = "Reality / تست",
            Protocol = "vless",
            Address = "vless.example.com",
            Port = 443,
            UserId = "11111111-2222-3333-4444-555555555555",
            Security = "reality",
            Network = "ws",
            Path = "/socket path?x=1",
            Host = "ws.example.com",
            Sni = "sni.example.com",
            PublicKey = "public-key",
            ShortId = "ab12",
            Flow = "xtls-rprx-vision",
        }, "VLESS Reality/WebSocket");

        RoundTrip(new V2RayConfigEntry
        {
            Name = "VMess gRPC",
            Protocol = "vmess",
            Address = "vmess.example.com",
            Port = 8443,
            UserId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            Security = "tls",
            Network = "grpc",
            Path = "service name",
            Host = "vmess.example.com",
            Sni = "vmess.example.com",
        }, "VMess TLS/gRPC");

        RoundTrip(new V2RayConfigEntry
        {
            Name = "Trojan node",
            Protocol = "trojan",
            Address = "trojan.example.com",
            Port = 443,
            UserId = "p@ss:word/?",
            Security = "tls",
            Network = "ws",
            Path = "/trojan",
            Host = "trojan.example.com",
            Sni = "trojan.example.com",
        }, "Trojan TLS/WebSocket");

        RoundTrip(new V2RayConfigEntry
        {
            Name = "Shadowsocks node",
            Protocol = "shadowsocks",
            Address = "ss.example.com",
            Port = 8388,
            UserId = "p:ss word",
            Security = "aes-256-gcm",
            Network = "tcp",
        }, "Shadowsocks SIP002");

        RoundTrip(new V2RayConfigEntry
        {
            Name = "Hysteria2 node",
            Protocol = "hysteria2",
            Address = "hy2.example.com",
            Port = 443,
            UserId = "hy2 password",
            Security = "tls",
            Network = "udp",
            Host = "hy2.example.com",
            Sni = "hy2.example.com",
        }, "Hysteria2 TLS");

        var unsupported = new V2RayConfigEntry { Protocol = "unknown" };
        Program.Check(V2RayLinkParser.ToShareLink(unsupported).Length == 0,
            "an unknown protocol does not produce a misleading generic link");
    }

    private static void RoundTrip(V2RayConfigEntry source, string label)
    {
        var item = new V2RayConfigItemViewModel(source.Clone());
        var link = item.ShareLink;
        var parsed = V2RayLinkParser.ParseSingleLink(link);
        Program.Check(parsed is not null, $"{label}: exported link parses", link);
        if (parsed is null) return;

        CheckEqual(source.Protocol, parsed.Protocol, label, "protocol");
        CheckEqual(source.Name, parsed.Name, label, "name");
        CheckEqual(source.Address, parsed.Address, label, "address");
        CheckEqual(source.Port, parsed.Port, label, "port");
        CheckEqual(source.UserId, parsed.UserId, label, "user ID/password");
        CheckEqual(source.Security, parsed.Security, label, "security/method");
        CheckEqual(source.Network, parsed.Network, label, "network");
        CheckEqual(source.Path, parsed.Path, label, "path/service name");
        CheckEqual(source.Host, parsed.Host, label, "host");
        CheckEqual(source.Sni, parsed.Sni, label, "SNI");
        CheckEqual(source.PublicKey, parsed.PublicKey, label, "Reality public key");
        CheckEqual(source.ShortId, parsed.ShortId, label, "Reality short ID");
        CheckEqual(source.Flow, parsed.Flow, label, "flow");
    }

    private static void CheckEqual<T>(T expected, T actual, string label, string field) =>
        Program.Check(EqualityComparer<T>.Default.Equals(expected, actual),
            $"{label}: {field} survives export/import", $"expected={expected}; actual={actual}");
}
