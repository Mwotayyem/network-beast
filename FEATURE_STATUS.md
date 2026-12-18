# Feature status — NETWORK BEAST 0.12.0

## Repeaters, Wi-Fi survey and verdict fixes (2026-11-30)

| Feature | Status | Notes |
|---|---|---|
| Devices behind a MAC-translating Wi-Fi repeater are listed separately ("via <repeater>"); the repeater is marked "relays others" | Working | Verified live on the dev network: the repeater answered ARP for 4 other addresses with its own MAC, and the old inventory merged them into it. They are now separate devices, tracked by IP only. A relay needs ≥ 2 addresses that answer now, so a stale cache entry after a DHCP change is not mistaken for one. The repeater's own address comes from its announced name. IPv6 entries relayed under its MAC are ignored. An earlier IP-only entry for the repeater is folded in, keeping user labels. A known repeater keeps its address during the 2-minute background refresh (which has no names); verified live, and covered by a test that failed before the fix. |
| Map: devices behind a repeater hang off the repeater node | Partially | Covered by a test (relay link when the relay is on the map, gateway link otherwise). Seen live: device nodes sit in one row, so the relay-to-device links run sideways across other device icons. Readable, but not tidy. |
| "Wi-Fi around you" survey (Network & Router) | Working | Read-only Native Wifi scan (WlanScan + BSS list) with channel crowding and advice: 2.4 GHz 1/6/11, non-DFS 5 GHz. Your router and repeater are recognised from known MACs and not counted as interference. It reports when a repeater re-broadcasts on the router's 5 GHz channel. Verified live in the app with the radio off: it explains the state and offers to open Windows settings, and never turns the radio or location on. With the radio on, the scanner was verified live from a test harness (same result as a Windows scan). Drawing the results card in the app (advice, rows, YOURS badge, shared-channel note) is covered by the analysis tests only, not seen live. Postponed during games, and nothing is stored. Vantage point: crowding is measured where the PC is, not at the router. |
| A single lost ping never grades loss worse than Fair | Working | Previously only under 50 probes, so a 1-of-62 gaming session read as Poor. |
| Elevated script exit 74 (adapter re-check after UAC refused) | Working | Now reported as "adapter changed" instead of "command failed (74)". |

## Gaming protection and targeted repairs (2026-10-30)

- Full scans, planning, speed tests, traceroute and active LAN discovery use a cancellation lease tied to Gaming Mode. Starting a game cancels work; it never resumes automatically. Passive device refresh and light telemetry remain available.
- All repairs, Undo and Auto-Heal detection are postponed while gaming. The game list is configurable; the default detects `cs2`. Detection polls every 5 seconds, so this is not a zero-impact guarantee for an unconfigured game or an already-started reconnect.
- Manual Windows repairs check again immediately before execution; elevated DHCP/reconnect scripts check configured game processes after UAC. A reconnect already started is allowed to finish re-enabling its adapter.
- DHCP renewal now targets only the active physical Ethernet/Wi-Fi adapter with APIPA or missing IPv4 configuration, and skips a usable IPv6 connection. A second-line adapter restart is offered only after a failed renewal for that same adapter within 15 minutes. It requires approval and UAC, changes no persistent adapter configuration, and cannot restore interrupted sessions.
- DNS-cache repair requires three consecutive problematic lookups, with TCP fallback for IP reachability when ping is blocked. It does not replace DNS servers or guarantee faster service.
- Cancellation or verification exceptions restore app settings when rollback exists. Nonzero command exit codes and adapter switches never count as improvement. Wildcard adapter names are rejected.
- The always-visible emergency button cancels tests/repairs and disables Auto-Heal. No registry, driver, firewall, router, proxy or Windows DNS-server changes were added.
- Release build and 184 automated tests pass. New disruptive repairs are tested with fakes, not applied to the user's live connection. The baseline feature evidence below retains its original live-test boundaries.

**Working** = implemented and exercised live on the development PC (plus automated tests where noted).
**Partially** = implemented and unit-tested, but with a stated limitation or not exercised live.
**Unsupported** = intentionally unavailable, with the reason. Nothing here is faked in the UI.

## Explain my numbers (metric engine)

| Feature | Status | Notes |
|---|---|---|
| One quality engine for every number (Excellent / Good / Fair / Poor / Critical + Unknown / Testing / Not measured / Inconclusive / Not enough data) | Working | `Core/Metrics`. Used by Overview, map, scan phases, rules, alerts, Monitor and Gaming, so all screens give the same verdict. |
| Bands per use profile (Browsing / Video calls / Competitive gaming), Wi-Fi-tolerant gateway bands | Working | Profile picker on the Overview. Bands come from `MetricPolicy`, not from user-specific values. |
| Minimum samples, single-loss cap, staleness → low confidence | Working | Verified live: early readings show "Not enough data" rather than "Excellent". |
| Evidence on each card (target, window, samples, source) and "what / is it good / what to do" text | Working | Sub-millisecond replies are shown as "<1 ms" everywhere. |
| Simple / Advanced view, "Explain like I'm new" | Working | Simple view (default) shows 4 cards, Advanced shows 8. |
| Network Health banner (overall verdict + confidence + basis) | Working | The overall verdict needs trustworthy evidence from the router or the target. |

## Diagnose & Fix

| Feature | Status | Notes |
|---|---|---|
| Plan in 4 groups (safe / needs confirmation / not fixable here / inconclusive), one approval + a separate Windows confirmation | Working | Verified live on a healthy network: the plan correctly showed nothing to fix and Apply stayed disabled. |
| App-local fixes (restart monitoring, resume monitoring, switch unreachable target, clear stale adapter, clear invalid manual gateway, reset DNS test name) | Partially | Full identify → validate → backup → apply → verify → keep/rollback pipeline, journal and Undo are unit-tested with fakes. Not applied live, because no problem existed to justify them. |
| `ipconfig /flushdns` | Partially | Offered only when DNS-specific evidence exists; runs through an allowlisted command runner. Not run live (no DNS problem was detected). |
| `ipconfig /renew` for one adapter | Partially | Offered only for an APIPA (169.254.x.x) address. Needs admin (UAC); a refused prompt is recorded as "elevation denied". Not run live. |
| Circuit breaker (30 min cooldown, 3 per fix and 6 in total per day, stops after 2 unhelpful attempts) | Working | Unit-tested. |
| Scan stays read-only | Working | The scan never changes anything; only an approved plan does. |

## Auto-Heal

| Feature | Status | Notes |
|---|---|---|
| Opt-in auto-heal with allowlist, 3-check confirmation, cooldown and daily limits, emergency stop, nothing disruptive while gaming | Partially | Off by default. App-local fixes only, never Windows or router changes. Unit-tested; not observed triggering live. |

## Connected Devices

| Feature | Status | Notes |
|---|---|---|
| Consent screen; Windows neighbor table (passive) | Working | Nothing is discovered before consent. Scope is the active adapter's private home subnet only. |
| mDNS / SSDP announcements, reverse DNS, one ping per known neighbor | Working | Verified live: router, this PC, a streaming device, a repeater and a phone were found, with sources listed. |
| Bounded deeper scan of the home subnet ("ask first") | Working | Only for /22 or smaller private subnets, rate-limited, never in Gaming Mode. No port scans. |
| Presence (Reachable now / Seen recently / Seen earlier), dedup by MAC, IP-move handling, IPv6 folding | Working | Fixed during live testing: the current IP no longer appears in "Earlier IPs". |
| Cautious type guess ("Likely …") with the reason it was guessed | Working | Based on announced services, UPnP device type and hostnames, never on a vendor database. |
| Local labels ("my device", favourite), masked MAC by default, CSV/JSON export, delete list | Working | Labels are your notes, not verified identity. |
| Devices on the map (logical links, no per-device traffic) | Working | Verified live, up to 12 devices. |
| New-device notice | Partially | Off by default; worded "not necessarily an intruder". Unit-tested only. |
| "Confirmed connected by the router" | Unsupported | The app does not log in to the router (no credentials are requested or stored), so it cannot read the router's lease list; shown as "Unavailable". |
| MAC vendor lookup, per-device bandwidth, Wi-Fi signal per device | Unsupported | No bundled vendor database; Windows cannot see other devices' traffic or link. |
| Blocking / kicking devices, changing Wi-Fi passwords | Unsupported | By design. |

## Other V4 fixes

| Feature | Status | Notes |
|---|---|---|
| Traceroute hops never overlap (staggered rows, minimum spacing) | Working | Tested up to 20 hops. |
| Virtual / VPN / system adapters separated from physical ones | Working | Hidden by default under Network & Router, with a toggle to show them. |
| Status text follows a language switch (Diagnose & Fix, Devices) | Working | Fixed during live testing. |
| Device names readable in the dark theme, aligned columns | Working | Fixed during live testing. |
| Arabic RTL for the new pages | Partially | Diagnose & Fix page verified in Arabic. The Overview and Devices visual check was stopped because a game was running in the foreground. Every string has an Arabic version (checked by a test). |
| Small window sizes / other DPI | Partially | Verified at 1400×900 and maximized on one monitor; narrow sizes and other DPI were not checked live. |

## Still unsupported (unchanged from 0.9.0)

Real in-game ping or game-server identity, router login, QoS/SQM, port forwarding, router reboot, DNS changes, per-process traffic, public IP, installer and code signing.
