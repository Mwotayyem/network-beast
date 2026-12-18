using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using NetworkBeast.App.Services;
using NetworkBeast.App.ViewModels;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Actions;
using NetworkBeast.Core.Demo;
using NetworkBeast.Core.Devices;
using NetworkBeast.Core.Remediation;
using NetworkBeast.Infrastructure.Devices;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Monitoring;
using NetworkBeast.Infrastructure.Probes;
using NetworkBeast.Infrastructure.Router;
using NetworkBeast.Infrastructure.Storage;
using NetworkBeast.Infrastructure.Windows;

namespace NetworkBeast.App;

/// <summary>Composition root. No network activity happens before the window is shown; nothing is sent off the PC.</summary>
public partial class App : Application
{
    private ServiceProvider? _services;
    private Mutex? _singleInstance;
    private IAppLog _log = NullLog.Instance;
    private TrayService? _tray;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var paths = new AppPaths();
        // One instance per data folder (an isolated test folder gets its own instance).
        string mutexName = @"Local\NetworkBeast.SingleInstance." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(paths.Root.ToLowerInvariant())))[..16];
        _singleInstance = new Mutex(true, mutexName, out bool first);
        if (!first && !e.Args.Contains("--restarted"))
        {
            MessageBox.Show("NETWORK BEAST is already running.\nNETWORK BEAST يعمل بالفعل.", "NETWORK BEAST", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var log = new FileLog(paths.LogDirectory);
        _log = log;
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => _log.Error("Unhandled exception", ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { _log.Error("Unobserved task exception", ex.Exception); ex.SetObserved(); };

        var settingsStore = new JsonSettingsStore(paths.SettingsFile, log);
        var settings = new SettingsService(settingsStore, log);
        Localizer.SetLanguage(settings.Current.Language);
        ThemeService.Apply(settings.Current.Theme);
        bool demo = settings.Current.DemoMode;
        log.Info($"Starting NETWORK BEAST {AppInfo.Version}; demo={demo}");

        var services = new ServiceCollection();
        IClock clock = SystemClock.Instance;
        services.AddSingleton(clock);
        services.AddSingleton<IAppLog>(log);
        services.AddSingleton(paths);
        services.AddSingleton(settings);

        if (demo)
        {
            services.AddSingleton<INetworkInfoProvider>(new DemoNetworkProvider(clock));
            services.AddSingleton<IPingClient>(new DemoPingClient(clock));
            services.AddSingleton<IDnsProbe>(new DemoDnsProbe());
            services.AddSingleton<ITcpProbe>(new DemoTcpProbe(clock));
        }
        else
        {
            services.AddSingleton<INetworkInfoProvider>(new WindowsNetworkInfoProvider(clock, log));
            services.AddSingleton<IPingClient>(new SystemPingClient(clock));
            services.AddSingleton<IDnsProbe>(new SystemDnsProbe());
            services.AddSingleton<ITcpProbe>(new TcpConnectProbe(clock));
        }
        services.AddSingleton<ITraceRouteService>(sp => new TraceRouteService(sp.GetRequiredService<IPingClient>()));
        services.AddSingleton<IProcessQuery, ProcessQuery>();
        services.AddSingleton<IAppResourceMonitor>(new AppResourceMonitor(clock));
        services.AddSingleton<IRouterDiscovery>(new UpnpRouterDiscovery(clock, log));
        services.AddSingleton<ISpeedTester>(new HttpSpeedTester(clock));
        services.AddSingleton(sp => new LoadedLatencyTest(sp.GetRequiredService<ISpeedTester>(), sp.GetRequiredService<IPingClient>()));
        services.AddSingleton<IHistoryStore>(_ =>
        {
            IHistoryStore inner;
            try { inner = new SqliteHistoryStore(paths.HistoryDatabase); }
            catch (Exception ex) { log.Error("History database unavailable; using memory only", ex); inner = new InMemoryHistoryStore(); }
            // Demo/simulated data must never reach history.
            return new GuardedHistoryStore(inner, () => demo);
        });
        services.AddSingleton(sp => new MonitoringEngine(sp.GetRequiredService<INetworkInfoProvider>(), sp.GetRequiredService<IPingClient>(), sp.GetRequiredService<IDnsProbe>(),
            sp.GetRequiredService<IProcessQuery>(), sp.GetRequiredService<IHistoryStore>(), clock, () => settings.Current, sp.GetRequiredService<IAppResourceMonitor>(), log));
        services.AddSingleton(sp => new ScanOrchestrator(sp.GetRequiredService<INetworkInfoProvider>(), sp.GetRequiredService<IPingClient>(), sp.GetRequiredService<IDnsProbe>(),
            sp.GetRequiredService<ITcpProbe>(), clock));
        services.AddSingleton<ISafeAction>(new StartupRegistrationAction(Environment.ProcessPath ?? ""));
        services.AddSingleton<LiveMetrics>();

        // Connected devices (consent-gated in the UI; demo mode uses an empty neighbor table).
        services.AddSingleton<INeighborTable>(demo ? new EmptyNeighborTable() : new WindowsNeighborTable(log));
        services.AddSingleton<NetworkBeast.Core.Wireless.IWifiScanner>(demo ? new NetworkBeast.Core.Wireless.UnavailableWifiScanner(clock) : new NetworkBeast.Infrastructure.Wireless.WlanApiScanner(clock, log));
        services.AddSingleton<WifiEnvironmentViewModel>();
        services.AddSingleton(sp => new DeviceDiscoveryService(sp.GetRequiredService<INeighborTable>(), sp.GetRequiredService<IPingClient>(),
            demo ? null : new LanAnnouncementBrowser(clock, log), demo ? null : new SystemReverseNameResolver(), sp.GetRequiredService<IHistoryStore>(), clock, log));

        // Remediation: allowlisted commands only; Auto-Heal limited to app-local actions.
        services.AddSingleton<ICommandRunner>(new AllowlistedCommandRunner(log,
            () => settings.Current.GamingMode == Core.Models.GamingModePreference.Off ? [] : settings.Current.GameProcessNames));
        services.AddSingleton<IReadOnlyList<IFixAction>>(sp => FixCatalog.CreateAll(sp.GetRequiredService<IHistoryStore>()));
        services.AddSingleton(sp =>
        {
            var b = new FixCircuitBreaker(clock);
            try { b.Seed(sp.GetRequiredService<IHistoryStore>().GetFixAttempts(200)); } catch { }
            return b;
        });
        services.AddSingleton(sp => new RemediationPlanner(sp.GetRequiredService<IReadOnlyList<IFixAction>>(), log));
        services.AddSingleton(sp => new RemediationRunner(sp.GetRequiredService<IReadOnlyList<IFixAction>>(), sp.GetRequiredService<IHistoryStore>(), sp.GetRequiredService<FixCircuitBreaker>(), clock, log));
        services.AddSingleton(sp => new AutoHealController(sp.GetRequiredService<IReadOnlyList<IFixAction>>(), sp.GetRequiredService<RemediationRunner>(), sp.GetRequiredService<FixCircuitBreaker>(), log));
        services.AddSingleton<IFixEnvironment>(sp => new AppFixEnvironment(sp.GetRequiredService<MonitoringEngine>(), settings, sp.GetRequiredService<IPingClient>(),
            sp.GetRequiredService<IDnsProbe>(), sp.GetRequiredService<ITcpProbe>(), sp.GetRequiredService<ICommandRunner>(), sp.GetRequiredService<LiveMetrics>()));
        services.AddSingleton<DevicesViewModel>();
        services.AddSingleton<RemediationViewModel>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<NetworkMapViewModel>();
        services.AddSingleton<ScanSessionViewModel>();
        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<MonitorViewModel>();
        services.AddSingleton<GamingViewModel>();
        services.AddSingleton<ProfileViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton(sp => new SettingsViewModel(settings, sp.GetRequiredService<MonitoringEngine>(), sp.GetRequiredService<IHistoryStore>(),
            sp.GetRequiredService<DialogService>(), sp.GetRequiredService<ToastService>(), sp.GetRequiredService<ISafeAction>(), log, paths.Root, log.FilePath));
        services.AddSingleton<MainViewModel>();
        _services = services.BuildServiceProvider();

        var engine = _services.GetRequiredService<MonitoringEngine>();
        var main = _services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = main };
        MainWindow = window;

        _tray = new TrayService(window, () => settings.Current.MinimizeToTray, ExitApp);
        _services.GetRequiredService<ToastService>().TrayNotify = (t, m) => _tray.Notify(t, m);

        NetworkChange.NetworkAddressChanged += (_, _) => engine.RequestRefresh();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => engine.RequestRefresh();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        bool startHidden = e.Args.Contains("--autostart") && settings.Current.MinimizeToTray;
        if (!startHidden) window.Show();
        else _tray.HideToTray();

        engine.Start();
        main.Start();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _services?.GetService<MonitoringEngine>()?.NotifyResumed();
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log.Error("UI exception", e.Exception);
        e.Handled = true;
        MessageBox.Show($"{Localizer.Get("Error.Unexpected")}\n\n{e.Exception.GetType().Name}: {e.Exception.Message}", "NETWORK BEAST", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        try
        {
            if (_services is not null)
            {
                // MonitoringEngine is async-disposable. Stop its loops before disposing the history store.
                Task.Run(async () => await _services.DisposeAsync()).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex) { _log.Error("Shutdown error", ex); }
        _tray?.Dispose();
        _log.Info("Exited");
        try { _singleInstance?.ReleaseMutex(); } catch { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
