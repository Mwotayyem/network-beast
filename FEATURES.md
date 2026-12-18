# Feature matrix — NETWORK BEAST 0.9.0

Legend: **Implemented** = works and was exercised (tests and/or live run). **Partial** = works with a stated limitation. **Not supported** = intentionally unavailable, with the reason.

| Area | Feature | Status | Notes / evidence |
|---|---|---|---|
| Discovery | Dynamic adapters, IPv4/IPv6, gateways, DNS, DHCP, link speed, counters | Implemented | `NetworkInterface` + iphlpapi `GetIpForwardTable2` / `GetBestInterface`; refreshed on launch, on `NetworkChange`, every 30 s. NDIS filter bindings excluded. |
| Discovery | Active route selection (preferred → Windows best route → lowest metric → fallback) | Implemented | Unit-tested; reason shown in UI. |
| Discovery | Manual gateway / adapter override | Implemented | Labelled "User supplied". |
| Discovery | Router brand / model / firmware / ISP | Partial | Unknown unless user-supplied or reported by opt-in UPnP device description. Never inferred from IP/MAC. |
| Discovery | Public IP | Not supported | Would need an external service; not collected by design. |
| Map | Live clickable map PC → adapter → gateway → internet → target | Implemented | Real WPF buttons (Tab/Enter/arrows/Escape), details panel, list fallback, zoom/reset, responsive horizontal/vertical, RTL mirroring. |
| Map | Scan-driven pulses and node states | Implemented | Only from `ScanEvent`s (ProbeSent/ProbeReply/PhaseCompleted). No sleeps to imitate progress. |
| Map | Aggregate traffic particles (download/upload) | Implemented | Only on PC↔adapter↔gateway; log-scaled; legend states "not individual packets". |
| Map | Measured traceroute hops | Implemented | Manual, ≤ 20 hops, timeouts shown as unknown. Postponed in Gaming Mode. |
| Map | Motion policy (Full / Reduced / Static) | Implemented | Follows Windows "Animation effects"; paused by user, gaming, minimized, hidden, CPU back-off. ≤ 30 fps, ticks only while something moves. |
| Map | Demo mode | Implemented | Off by default, labelled `DEMO — SIMULATED`, blocked from history (`GuardedHistoryStore`, tested), applies after restart. |
| Diagnostics | 6-phase scan with cancel/retry | Implemented | Offline, DNS failure, ICMP-blocked (TCP fallback), route change, cancel — all unit-tested; cancel verified live. |
| Diagnostics | RTT stats (min/max/avg/median/p95, loss, jitter proxy) | Implemented | p95 nearest-rank; jitter = mean |Δ| of consecutive RTTs (not RFC 3550). |
| Diagnostics | Rules engine with evidence, caveats, actions | Implemented | Deterministic thresholds (user-configurable). |
| Diagnostics | Bounded speed test + loaded latency | Partial | Download only, from a URL you configure (no third-party service assumed). Upload: manual import only. |
| Diagnostics | Per-process traffic | Not supported | No documented low-overhead, non-elevated API gives accurate per-process rates; not faked. |
| Gaming | Game detection (read-only process list) | Implemented | Default `cs2`; editable; hysteresis on exit. Verified live with a stand-in process. |
| Gaming | Low-impact profile, postponed heavy tests, session summaries & spikes | Implemented | Measured app CPU ≈ 0.03 % (of all cores) in Gaming Mode vs ≈ 0.18 % normal on the dev PC. |
| Gaming | CS2 server identity / real in-game ping / FPS | Not supported | No supported read-only API; game traffic is UDP. Shown as "cannot determine". |
| Router | Capability matrix | Implemented | Shows Unknown / Unsupported instead of dummy toggles. |
| Router | Router login, QoS/SQM, port forwarding, reboot, DNS change | Not supported | No documented interface verified; never attempted. |
| Actions | Safe action pipeline (capture → apply → verify → rollback) | Implemented | Used by "Start with Windows" (HKCU Run, preview dialog). Rollback tested. |
| History | SQLite (WAL) minute aggregates, scans, events, sessions, speed tests | Implemented | Retention purge, delete-all, schema version table. |
| History | Daily summary, hour-of-day pattern, comparison with previous scan | Implemented | Hour pattern only with ≥ 10 min in ≥ 3 hours. |
| Export | CSV / JSON, masked identifiers by default | Implemented | CSV formula-injection neutralised. |
| UI | English / Arabic, instant switch, RTL mirroring, bidi-safe numbers | Implemented | Verified live; all UI keys checked by a test. |
| UI | Dark / light themes, high DPI (PerMonitorV2), keyboard access | Implemented | |
| UI | Tray (opt-in), start with Windows (opt-in) | Implemented | Both off by default. |
| Release | Self-contained win-x64 portable build + ZIP | Implemented | `scripts\publish.ps1`. |
| Release | Installer, code signing | Not supported | No installer tooling or certificate in this environment. |
