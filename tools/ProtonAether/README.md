# Proton via Aether

This Windows x64 helper runs only for the optional Proton via Aether setting.
The parent starts Aether with its own existing WARP profile. The helper gets
only a loopback SOCKS port. It never imports the WARP keys or the built-in
engine's guest credentials. It uses the Windows user's DPAPI to persist its
own guest session in the private working directory.

All Proton API traffic uses the outer SOCKS transport. The WireGuard bind
accepts only the selected Proton peer over SOCKS UDP. An in-memory network
provides IPv4, DNS and the TLS control channel. The parent accepts READY only
for a loopback listener owned by the launched helper. Closing stdin terminates
the helper. No OS routes, DNS or system proxy are set here.

The guest API and control protocol follow the compatibility behavior of
GeorgeXie2333/usque-app v0.4.0. The public trust roots in vpn_ca.pem come
from its crates/usque-transport/src/proton_vpn directory. See NOTICE for
attribution. Third-party licenses accompany the distributed executable.

## Build from this directory on Windows x64

Run go test ./... and go vet ./... with the Go version in go.mod, then run
the following PowerShell commands. Update Digest in ProtonAetherEngine.cs to
the verified SHA-256 before publishing the Windows client.

    $exe = "../../Se7enPro/Resources/proton-aether/proton-aether.exe"
    go build -buildvcs=false -trimpath -ldflags="-s -w" -o $exe .
    Get-FileHash $exe -Algorithm SHA256

## Limitations

A guest registration challenge, an expired refresh token or an unavailable
Proton service may prevent login. There is no direct egress fallback.
Aether must support SOCKS5 UDP. The inner interface is IPv4 only.
