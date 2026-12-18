# Architecture

```
NetworkBeast.slnx
├─ src/NetworkBeast.Core            net10.0, no OS dependencies (fully unit-testable)
│  ├─ Models/            AdapterInfo, NetworkSnapshot, ProbeResult, ScanEvent/ScanReport, AppSettings
│  ├─ Abstractions/      INetworkInfoProvider, IPingClient, IDnsProbe, ITcpProbe, ITraceRouteService,
│  │                     IProcessQuery, ISettingsStore, IRouterDiscovery, ISpeedTester, IAppLog, IClock
│  ├─ Diagnostics/       RttStatistics, ThroughputCalculator, ActiveRouteSelector, HealthRules,
│  │                     ScanOrchestrator (6 phases), LoadedLatencyTest, RingBuffer
│  ├─ Topology/          TopologyBuilder, MapStateReducer, MapLayout, MotionPolicy,
│  │                     EdgeTrafficAnimationState, PulseTracker
│  ├─ Monitoring/        MonitoringEngine (snapshot / throughput / latency / game / housekeeping loops)
│  ├─ Gaming/            GameModeController (hysteresis), GameSessionTracker
│  ├─ History/           IHistoryStore, GuardedHistoryStore (demo isolation), HistoryAnalytics
│  ├─ Actions/           ISafeAction, SafeActionRunner (capture → apply → verify → rollback)
│  ├─ Export/ Privacy/   ReportExporter (CSV/JSON), Redactor (MAC / own-IP masking, log scrubbing)
│  ├─ Metrics/           MetricPolicy (bands per profile, minimum samples), MetricClassifier,
│  │                     HealthSummaryBuilder — the single source of every verdict in the UI
│  ├─ Devices/           LanScope, DeviceInventory (identity/dedup/presence), DeviceDiscoveryService,
│  │                     DnsMessage (minimal mDNS codec), INeighborTable/IAnnouncementBrowser/IDeviceStore
│  ├─ Remediation/       FixActions (8 evidence-gated fixes), RemediationPlanner, RemediationRunner,
│  │                     FixCircuitBreaker, AutoHealController, ICommandRunner/IFixEnvironment/IFixJournal
│  ├─ Localization/      Localizer + Catalog (English/Arabic string table, bidi helpers)
│  └─ Demo/              Simulated providers (off by default)
├─ src/NetworkBeast.Infrastructure  net10.0-windows
│  ├─ Windows/           WindowsNetworkInfoProvider, IpHelper (iphlpapi P/Invoke), StartupRegistrationAction
│  ├─ Probes/            SystemPingClient, SystemDnsProbe, TcpConnectProbe, TraceRouteService,
│  │                     ProcessQuery, AppResourceMonitor
│  ├─ Windows/ (V4)      AllowlistedCommandRunner (only `ipconfig /flushdns` and `ipconfig /renew "<adapter>"`)
│  ├─ Devices/           WindowsNeighborTable (GetIpNetTable2), LanAnnouncementBrowser (mDNS/SSDP),
│  │                     UpnpDescriptionReader, SystemReverseNameResolver
│  ├─ Storage/           AppPaths (NETWORKBEAST_DATA_DIR override), AtomicFile, JsonSettingsStore, FileLog,
│  │                     SqliteHistoryStore (WAL; schema v2 adds devices + fix_attempts)
│  └─ Router/            UpnpRouterDiscovery (opt-in, read-only), HttpSpeedTester (bounded)
├─ src/NetworkBeast.App             WPF, MVVM (CommunityToolkit.Mvvm), DI (Microsoft.Extensions.DependencyInjection)
│  ├─ App.xaml.cs        composition root, single instance, crash logging, NetworkChange + sleep/resume hooks
│  ├─ Controls/          NetworkMapView (node buttons) + MapRenderer (edges/particles/pulses), charts, Icon
│  ├─ ViewModels/        Main, NetworkMap, ScanSession, Overview, Metric, Remediation, Devices,
│  │                     Monitor, Gaming, Profile, History, Settings
│  ├─ Services/ (V4)     LiveMetrics (60 s window → assessments), AppFixEnvironment (fix ↔ app state)
│  ├─ Views/             one UserControl per page + onboarding; pages stay alive (visibility switch)
│  ├─ Themes/            Dark/Light palettes, control styles, original vector icons
│  └─ Services/          SettingsService, ThemeService, TrayService, UiClock
└─ tests/NetworkBeast.Tests          xUnit, artificial fixtures (10.20.30.0/24, documentation ranges)
```

## Data flow

1. `MonitoringEngine` owns background loops. It reads the snapshot (on start, on `NetworkChange`, every 30 s),
   adapter counters (→ `ThroughputCalculator` → `RateSample`), low-rate ICMP to gateway and target, and the
   process list (→ `GameModeController`). Samples go into bounded `RingBuffer`s; one-minute aggregates are
   flushed to history.
2. The UI does **not** react per sample: a `DispatcherTimer` (500 ms normal, 2 s gaming, 5 s minimized) reads
   engine state and updates view-models (coalesced updates).
3. `ScanOrchestrator.RunAsync` emits `ScanEvent`s for every real operation. `ScanSessionViewModel` marshals
   them to the UI thread, where `MapStateReducer` (pure) turns them into node/edge states and `PulseTracker`
   turns ProbeSent/ProbeReply into pulses. The renderer animates only what those events describe.
4. `MotionPolicy` decides Full / Reduced / Static from user preference, Windows animation setting, pause,
   Gaming Mode, minimized/hidden state and CPU back-off. `MapRenderer` subscribes to
   `CompositionTarget.Rendering` only while something moves in Full mode, capped at ~30 fps, with cached
   frozen pens/brushes and ≤ 24 particles + ≤ 8 pulses per frame.

## Honesty rules enforced in code

- Gateway comes from the routing table; a manual one is tagged `UserSupplied`.
- Router identity is Unknown unless user-supplied or UPnP-reported (each value carries its `Provenance`).
- Aggregate traffic particles are drawn only on edges with `CarriesAdapterTraffic` (PC↔adapter↔gateway).
- "Healthy" requires positive ICMP evidence to the target; ICMP-blocked targets are Inconclusive, not down.
- Simulated data cannot be persisted (`GuardedHistoryStore`).
- Every verdict comes from `MetricClassifier`; thin evidence gives "not enough data", never "Excellent".
- A fix is offered only when its own evidence check passes; it then runs validate → backup → apply →
  verify (same measurement before and after) → keep or roll back, and is journaled. Windows-scope fixes
  need a second confirmation; the command runner refuses anything outside its two-command allowlist.
- Device discovery is limited to `LanScope` (private, non-CGNAT, active interface; sweep only for /22 or
  smaller) and is forced passive in Gaming Mode.

## V4 flows

5. **Diagnose & Fix**: `RemediationViewModel` runs the normal scan, then `RemediationPlanner` asks each
   `IFixAction` for a candidate against the live `IFixEnvironment` and maps findings to advisories.
   Approved IDs go to `RemediationRunner`, which consults `FixCircuitBreaker` and writes each `FixAttempt`
   to `IFixJournal` (SQLite). `AutoHealController` reuses the same runner for allowlisted app-local fixes.
6. **Devices**: `DeviceDiscoveryService.RefreshAsync` gathers observations (neighbor table, announcements,
   reverse DNS, bounded pings), `DeviceInventory.Merge` folds them into records by MAC, and the result
   is saved through `IDeviceStore`; `TopologyBuilder.WithDevices` adds them to the map as logical links.
