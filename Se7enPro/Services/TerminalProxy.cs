using System;

namespace Se7enPro.Services;

internal static class TerminalProxy
{

    internal static string Preview(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var proxy = $"http://127.0.0.1:{port}";
        return string.Join(Environment.NewLine,
            $"$env:HTTP_PROXY = '{proxy}'",
            $"$env:HTTPS_PROXY = '{proxy}'",
            $"$env:ALL_PROXY = '{proxy}'",
            "$env:NO_PROXY = 'localhost,127.0.0.1,::1'",
            $"$env:GRADLE_OPTS += ' -Dhttp.proxyHost=127.0.0.1 -Dhttp.proxyPort={port}" +
            $" -Dhttps.proxyHost=127.0.0.1 -Dhttps.proxyPort={port}'");
    }
}
