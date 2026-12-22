using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Se7enPro.Services;

internal static class VpnGateConfig
{
    internal static string Build(string directory, int warpPort, int socksPort, int httpPort, bool preferPort443 = false)
    {
        if (warpPort is < 1 or > 65535 || warpPort == socksPort || warpPort == httpPort)
            throw new InvalidOperationException("Invalid WARP upstream port.");
        var proxies = new List<object>
        {
            new { name = "warp", type = "socks5", server = "127.0.0.1", port = warpPort }
        };

        var parsed = new List<(string Ip, string Prefix, bool IsPublicVpn, int Port, Dictionary<string, object> Proxy)>();
        var rows = directory.Split('\n', StringSplitOptions.TrimEntries)
            .Where(row => row.Length is >= 100 and <= 65536 && row[0] is not ('#' or '*'));
        foreach (var row in rows)
        {
            var fields = row.Split(',');
            if (fields.Length < 15 || !IsPublicV4(fields[1])) continue;
            var prefix = fields[1][..fields[1].LastIndexOf('.')];
            string profile;
            try { profile = Encoding.ASCII.GetString(Convert.FromBase64String(fields[^1])); }
            catch (FormatException) { continue; }
            var proxy = Parse(profile, fields[1], "candidate");
            if (proxy == null) continue;
            var port = (int)proxy["port"];
            var isPublicVpn = row.StartsWith("public-vpn", StringComparison.OrdinalIgnoreCase);
            parsed.Add((fields[1], prefix, isPublicVpn, port, proxy));
        }

        var ordered = preferPort443
            ? parsed.OrderBy(p => p.Port == 443 ? 0 : 1).ThenBy(p => p.IsPublicVpn ? 1 : 0)
            : parsed.OrderBy(p => p.IsPublicVpn ? 1 : 0);

        var exits = new List<string>();
        var prefixes = new HashSet<string>();
        foreach (var item in ordered)
        {
            if (exits.Count == 8) break;
            if (!prefixes.Add(item.Prefix)) continue;
            var name = $"relay-{exits.Count + 1}";
            item.Proxy["name"] = name;
            proxies.Add(item.Proxy);
            exits.Add(name);
        }
        if (exits.Count == 0) throw new InvalidDataException("No usable VPN Gate TCP relay. WARP-only fallback disabled.");
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["socks-port"] = socksPort, ["port"] = httpPort, ["allow-lan"] = false,
            ["mode"] = "rule", ["log-level"] = "warning", ["ipv6"] = false,
            ["proxies"] = proxies,
            ["proxy-groups"] = new[] { new
            {

                name = "exit", type = "url-test", proxies = exits, tolerance = 250,
                url = "https://www.gstatic.com/generate_204", interval = 30, timeout = 10000, lazy = false
            }},
            ["rules"] = new[] { "MATCH,exit" }
        });
    }

    internal static string DescribeSelectedRelays(string configJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            var ports = new List<int>();
            foreach (var proxy in doc.RootElement.GetProperty("proxies").EnumerateArray())
            {
                if (proxy.TryGetProperty("type", out var t) && t.GetString() == "openvpn"
                    && proxy.TryGetProperty("port", out var p))
                {
                    ports.Add(p.GetInt32());
                }
            }
            return ports.Count > 0
                ? $"{ports.Count} relay(s), ports: {string.Join(", ", ports)}"
                : "0 relays";
        }
        catch
        {
            return "unknown relays";
        }
    }

    private static bool IsPublicV4(string value)
    {
        if (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value) return false;
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] is > 0 and < 224 and not 10 and not 127 &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
            !(b[0] == 192 && b[1] is 0 or 168) && !(b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) &&
            !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    private static Dictionary<string, object>? Parse(string profile, string ip, string name)
    {
        var lines = profile.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries);
        string[] Directive(string key) => lines.FirstOrDefault(l => l.StartsWith(key + " ", StringComparison.Ordinal))
            ?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
        string? Block(string tag)
        {
            int start = Array.IndexOf(lines, $"<{tag}>"), end = Array.IndexOf(lines, $"</{tag}>");
            if (start < 0 || end <= start + 1) return null;
            var pem = string.Join("\n", lines[(start + 1)..end]).Trim();
            return pem.StartsWith("-----BEGIN ", StringComparison.Ordinal) && pem.EndsWith("-----", StringComparison.Ordinal)
                ? pem + "\n" : null;
        }
        var remote = Directive("remote");
        if (Directive("proto") is not [_, "tcp" or "tcp-client"] || remote.Length < 3 ||
            remote[1] != ip || !int.TryParse(remote[2], out var port) || port is < 1 or > 65535 ||
            Block("ca") is not { } ca || Block("cert") is not { } cert || Block("key") is not { } key)
            return null;
        var proxy = new Dictionary<string, object>
        {
            ["type"] = "openvpn", ["name"] = name, ["server"] = ip, ["port"] = port,
            ["proto"] = "tcp", ["dev"] = "tun", ["dialer-proxy"] = "warp",
            ["ca"] = ca, ["cert"] = cert, ["key"] = key, ["handshake-timeout"] = 30,
            ["remote-dns-resolve"] = true, ["dns"] = new[] { "1.1.1.1", "9.9.9.9" },
            ["ping"] = 10, ["ping-restart"] = 60, ["udp"] = false
        };
        foreach (var field in new[] { "cipher", "auth" })
            if (Directive(field) is [_, var value]) proxy[field] = value;
        if (Directive("data-ciphers") is [_, var ciphers]) proxy["data-ciphers"] = ciphers.Split(':');
        return proxy;
    }
}
