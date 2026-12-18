# Testing

## Automated (197 tests, xUnit)
`dotnet test NetworkBeast.slnx -c Release` → **197 passed, 0 failed**, 0 build warnings (2026-11-30, 0.12.0).

Fixtures use artificial addresses (10.20.30.0/24, 198.51.100.0/24, 10.123.45.0/24 for demo) — never the developer's real network.

| Area | Covered |
|---|---|
| RTT statistics | loss, min/max/avg, median (odd/even), p95 nearest-rank, jitter proxy, cancelled probes excluded, empty input |
| Throughput | first sample, bits/s math, counter reset/wrap, adapter switch, implausible rate vs link speed, zero interval |
| Route selection | Windows best route, lowest metric, preferred adapter, manual gateway = UserSupplied, virtual adapters deprioritised, no adapters |
| Scan pipeline | phase order, ProbeSent→ProbeReply ordering, offline skips, ICMP-blocked → TCP fallback = Inconclusive, gateway silent but forwarding, unreachable target, DNS failure, cancel mid-probe, route change mid-scan, simulated flag, UI sink exceptions |
| Rules | unconfigured plan speed, configured plan, Healthy needs target evidence, thresholds, severity ordering |
| Map | placeholders when offline, router identity unknown unless user-supplied, traffic only on local edges, measured hops only, reducer transitions, cancel cleanup, full scan → no "testing" left, live ICMP-blocked = inconclusive, RTL layout mirroring, vertical layout |
| Animation | motion policy matrix (system setting, pause, gaming, minimized, hidden, CPU back-off), particle mapping monotonic & capped, pulse tracker sent/reply/prune/bounded/cancel |
| Gaming | enter/exit with hysteresis, Always on / Off, spike detection, engine mode transitions & longer intervals, session + events persisted |
| Engine | adapter switch / network lost events, clean start/stop with history flush, minute boundaries |
| Persistence | settings defaults contain no user-specific values, roundtrip + normalisation, corrupt file → defaults + backup, SQLite roundtrip/purge/clear, demo isolation, hour-of-day minimum data, comparison with previous scan |
| Actions | apply/verify, failed verification → rollback, already-in-state, real HKCU Run action in an isolated test key (cleaned up) |
| Privacy/export | MAC masking, secret scrubbing, non-public ranges, export masked by default, CSV injection |
| Localization | every key has EN+AR, matching placeholders, every enum value localized, every key used in XAML/C# exists, live switch event, invariant digits |
| Infrastructure | NDIS filter bindings excluded, live snapshot consistent with the routing table (read-only), traceroute hops never overlap (8/14/20 hops) |
| Metrics (V4) | bands per profile, Wi-Fi gateway tolerance, minimum samples → "not enough data", all-lost → inconclusive, single loss capped at Fair, staleness → low confidence, usage never graded, link vs plan, speed test vs plan, "<1 ms" wording, monotonic bands, overall health needs trustworthy evidence |
| Devices (V4) | scope math and sweep limits, MAC normalisation/randomised MAC, DHCP change keeps one device with history (current IP never in history), IP moving to another MAC, IPv6 folding, provisional IP-only records, mDNS codec (incl. pointer-loop guard), type hints, labels, purge, discovery forced passive while gaming, bounded ping concurrency |
| Remediation (V4) | evidence gating per fix, plan groups, validate → backup → apply → verify → keep/rollback, apply failure → rollback, honest before/after comparison, journal, Undo, postponed while gaming, denied UAC, circuit breaker (cooldown, daily limits, trip after unhelpful attempts), Auto-Heal confirmation count and allowlist, command-runner allowlist rejects anything else |

## Live checks on the development PC (2026-10-08)
Driven with Windows UI Automation + window capture (no mouse takeover):
- Launch, onboarding (3 steps), language/theme pickers.
- Real scan on Ethernet: discovered adapter and gateway from the route table, gateway avg ≈ 0.2 ms, DNS ≈ 1–11 ms, target 1.1.1.1 avg ≈ 3.6 ms → Healthy.
- Arabic switch in place: mirrored layout, map PC on the right, IPs/numbers/dates not reversed (bidi fixed with LRM marks — WPF ignores LRE/PDF).
- Windows "Animation effects" is off on this PC → map correctly used Reduced motion; Full motion verified by choosing it in Settings (particles + testing ring during probes).
- Cancel mid-scan: remaining phases "Cancelled by user", target "Skipped", animation stopped.
- Gaming Mode with a stand-in process: badge, 5 s / 3 s sampling, animation paused, live session stats, exit → summary in Gaming Center.
- App cost (16 logical cores, 60 s windows): ≈ 0.18 % total CPU normal with Overview visible, ≈ 0.03 % in Gaming Mode; ≈ 176–200 MB working set.
- Published self-contained build launched, scanned, and wrote its SQLite history with no errors in the log.

## V4 live checks (2026-10-08, isolated data folder via `NETWORKBEAST_DATA_DIR`)
- Overview: health banner and metric cards; early readings correctly show "Not enough data" and then "Excellent" once enough replies exist (wired, router <1 ms, 1.1.1.1 ≈ 4 ms, 0 % loss).
- Diagnose & Fix on a healthy network: the plan shows nothing to fix and Apply stays disabled. No fix was applied, because there was no evidence to justify one.
- Connected Devices after consent: 5 devices from the neighbor table, mDNS/SSDP and pings, with honest presence states; devices shown on the map.
- Bugs found and fixed live: status text frozen in the old language after a switch; Apply enabled with an empty plan; device names nearly invisible in the dark theme; misaligned device columns; the current IP listed under "Earlier IPs"; "Typical 0 ms" next to a "<1 ms" card.
- Interrupted: the Arabic visual pass of Overview/Devices, History, Gaming, the Profile virtual-adapter filter and small window sizes were not checked, because a game was running in the foreground and screenshots bring the app window forward.

## 0.12.0 live checks (2026-11-30, isolated data folder)
- Repeater: Windows showed the repeater's MAC for 4 other addresses. The first run exposed two bugs, both fixed and covered by regression tests: the repeater listed as "via a repeater" on first contact, and an IPv6 entry relayed by the repeater marking a device with its own MAC. After the fix, a refresh on the same data corrected the stored state: the repeater was shown at its own address as "relays others", and 4 devices as "via wifirepeater". English and Arabic were checked.
- The repeater test fails on the previous Merge, run in a temporary worktree; the stale-cache test passes on both, as a guard against false detection.
- Wi-Fi survey: with the radio off, the card explains this and offers "Open Wi-Fi settings", and the radio is untouched. With the radio briefly on (user-approved), the scanner returned the same 2 access points as a Windows WinRT scan. BSS-entry offsets are covered by a synthetic native-buffer test.

## Not verified
- Wi-Fi, VPN, multiple simultaneous routes, IPv6-only networks, sleep/resume and real adapter unplug (code paths exist and are unit-tested with fakes, but were not physically exercised).
- A real CS2 session (a stand-in process was used).
- Bounded speed test against a real URL (no URL was configured; the code path is unit-free and needs a URL you are allowed to use).
- UPnP description against the real router (requires your consent click).
- Screen readers (Narrator) beyond UI Automation names.
