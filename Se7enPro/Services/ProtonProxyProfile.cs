using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Se7enPro.Services;

internal static class ProtonProxyProfile
{
    internal static string Build(int upstream, int socks, int http)
    {
        if (upstream is < 1 or > 65535 || upstream == socks || upstream == http)
            throw new InvalidDataException("Invalid Proton endpoint.");
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["socks-port"] = socks, ["port"] = http, ["allow-lan"] = false,
            ["mode"] = "rule", ["log-level"] = "warning", ["ipv6"] = false,
            ["proxies"] = new[] { new { name = "proton-aether", type = "socks5", server = "127.0.0.1", port = upstream, udp = true } },
            ["rules"] = new[] { "MATCH,proton-aether" }
        });
    }
}
