# 📝 Se7en Pro — Changelog

## [1.1.0]

Added Proton (via Aether) & Proton over WARP, VPN Gate & VPN Gate over Lantern/Foxy, Tor over Lantern, WireGuard over MASQUE upload stabilization, opt-in public NAT64, and Foxy/Aether/Logs improvements.

### 🚀 Highlights & Features
- **Proton via Aether & Proton over WARP**: Added `proton-aether` engine and `Proton over WARP` chained tunnel with per-chain WARP transport memory.
- **VPN Gate & New Chains**: Added `VPN Gate` engine alongside `VPN Gate over Lantern`, `VPN Gate over Foxy`, and `Tor over Lantern` chained modes.
- **MASQUE Upload Stabilization & Opt-In NAT64**: Added `MasqueUploadProbe` to stabilize WireGuard over MASQUE uploads and made public NAT64 opt-in.

### 🔧 Fixes & Improvements
- **Aether & Foxy Reliability**: Fixed Aether identity fallback, updated ChatGPT SNI defaults, and kept Foxy credential submission responsive.
- **Logs & UI Polish**: Added `LogRow`, `TerminalProxy`, and `LogTags` improvements for clearer connection diagnostics.

---

## [1.0.9]

Upgraded runtime to .NET 10, updated Aether core to 2.5.0 (HTTP/3 handshake-via, gool NAT64, multi-SNI presets & auto-scanner), redesigned profile-based Split Tunneling (PR #58), added Persian UI with Vazirmatn & RTL, standalone V2Ray mode, and major Foxy/Lantern/TUN stability fixes.

### 🚀 Highlights & Features
- **.NET 10 Runtime Upgrade**: Upgraded the entire WPF client and test suite to `.NET 10.0`.
- **Aether Core 2.5.0**: Added HTTP/3 `handshake-via`, gool NAT64 exit picker on the Home page for WireGuard over MASQUE, and multi-SNI presets with auto-scanner.
- **Profile-Based Split Tunneling (PR #58, thanks to [@ddanialb](https://github.com/ddanialb))**: Redesigned Split Tunnel UX with isolated profile modes, relevant exception tabs per outbound, gateway pinning, and TUN socket reset for per-app Direct bypass.
- **Persian Language & Full RTL**: Added complete Persian (`fa`) localization with Vazirmatn font and RTL layout propagation across main views and standalone dialogs.
- **Standalone V2Ray Mode**: Added standalone V2Ray connection mode alongside chained V2Ray transports.

### 🔧 Fixes & Improvements
- **Foxy & Aether Stability**: Fixed Fastly edge TLS race, eliminated post-bootstrap server-list stall, tightened direct Guardian timeout, added spare Fastly edge race, auto Aether Guardian bootstrap, Foxy MTU, and anti-censorship settings.
- **Lantern Live Refresh**: Cleared stale daemon config cache before refresh so live nodes update reliably and always auto-select optimal region.
- **UI & DI Fixes**: Broke circular DI dependency between `FoxyEngine` and `AetherEngine`, fixed language ComboBox initialization, and resolved WFP/TUN data-flow stalls and UI leaks.

### 🚀 Highlights & Features
- **Three Independent Modes**: Bypass (direct), Through Tunnel (proxy) and Block (no network) each keep their own list per profile. The previous single global mode plus one shared entry list is gone — that shared list was the reason adding an app to Through Tunnel also pulled every previously added Bypass app into the tunnel.
- **Profiles**: create, rename, delete and switch profiles; each profile carries its own default outbound (Tunnel / Direct / Block) for unmatched traffic. Profiles are fully isolated and the active one is restored on start.
- **Explicit Moves Only**: an app, domain or IP range belongs to exactly one mode per profile. Changing its mode is an explicit remove-and-add performed by the store, so a target can never be duplicated or silently moved. Selections survive mode and profile switches.
- **Real Enforcement**: Through Tunnel is owned by the TUN catch-all; Bypass cancels the redirect at the WFP redirect layer (falling back to route pinning when that layer is unavailable); Block is dropped at `ALE_AUTH_CONNECT` **and** `DATAGRAM_DATA`, so even an already-open UDP socket stops. mihomo TUN emits the same three lists as native rules in a fixed order — Block, then Bypass, then Through Tunnel, then `MATCH` from the profile default.
- **Domain and IP Rules Follow Their Mode**: only Bypass domains/CIDRs are resolved locally and pinned to the physical gateway. Through Tunnel entries stay on the tunnel path and Block entries are rejected before they are dialled.

### 🔧 Fixes & Improvements
- **Application Management**: real names and icons, search, live mode badges, duplicate prevention, and stable path-based identifiers so a renamed application keeps its rule.
- **UI Redesign**: one compact status strip, a profile bar, three clearly separated mode tabs with counts, an inline custom-rule panel (process / domain / IP), and a permanent searchable application pane.
- **One-Time Migration**: an existing install's old flat split list is converted into one profile exactly once, then the legacy keys are dropped.
- **No Unrelated Changes**: split-tunnel-only diff; the routing, DNS and process-monitor changes are scoped to plan-driven behaviour.

---

## [1.0.8]

Major protocol expansion (Foxy, Lantern, Veep), Aether 2.4.0 update, 2 new TUN engines (Zeptun & Mihomo), new multi-hop Chain modes, MTU scanner, and major stability/performance optimizations.

### 🚀 Highlights & Features
- **Foxy Method**: Added Firefox VPN (Fastly MASQUE HTTP/2) protocol with HelloSplit TLS bypass, multi-account management & automatic quota failover, plus direct in-app sign-in without requiring a separate VPN.
- **Lantern & Veep Methods**: Added Lantern and Veep protocol engines with automatic server selection and resilient health checks.
- **Aether Core 2.4.0 & WARP Key Fetching**: Updated Aether core to `2.4.0` and added standalone WARP key acquisition directly through any active app protocol.
- **2 New TUN Engines**: Added `Zeptun` and `Mihomo` alongside `tun2socks` for system-wide Wintun routing.
- **New Chain Methods**: Added multiple new multi-hop chained methods (including Psiphon over Foxy, Psiphon over Lantern, Lantern over WARP, Veep over WARP, and more).
- **MTU Configuration & Scanner**: Added MTU tuning and live MTU scanning for Shard and Aether methods.

### 🔧 Fixes & Improvements
- **Split Tunneling Fixes**: Resolved per-app/domain split tunneling routing and DNS leaks across TUN modes.
- **Lag & Performance Optimizations**: Reduced UI/data-plane lag, batched HTTP/2 `WINDOW_UPDATE`s, eliminated 600s chained drops, and fixed reported stability issues.

---

## [1.0.7]

Automatic egress endpoint and geo-location resolution, live country flag indicator in dashboard, Tor pluggable transport path space fixes, and DNS resolver diagnostics UI repair.

### 🚀 Highlights & Features
- **Dynamic Egress Location & IP Resolver**: Multi-provider egress probe (`EndpointProbeHelper`) automatically querying via the active local SOCKS port (Cloudflare trace, Country.is, Ipwho.is, Ip-api.com) upon connection.
- **Live Country Flag Indicator**: Connected exit node's country flag and localized country name are now displayed directly inside the dashboard endpoint tile and telemetry badge.
- **Protocol-Adaptive Region Selector**: The region selection box in the dashboard now dynamically appears only for protocols supporting exit region customization (e.g. Psiphon, Tor).

### 🔧 Fixes & Improvements
- **Tor Pluggable Transport Path Fix**: Resolved issues with pluggable transport executable paths containing spaces on Windows by normalizing to 8.3 short paths without illegal manual quotes in `torrc`.
- **Custom DNS Diagnostics Button**: Fixed the `Test Resolvers` button in DNS settings which was previously disabled due to an incorrect inverse boolean converter binding.
- **Multi-Protocol Exit Synchronization**: Seamless exit endpoint probing wired into V2Ray, Tor, Psiphon, and Local SOCKS engine workflows.
- **In-App Updater ACL & Staging Fallback**: Hardened update staging directory permissions to include active user SID alongside Administrators and SYSTEM, adding reliable fallback staging directories for non-elevated downloads.
- **Accurate Update Flavor Selection**: In-app updater now accurately detects and downloads the exact runtime flavor matching the currently running instance (Setup vs Portable, x64 vs x86, with vs without bundled .NET runtime).
