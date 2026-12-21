// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Douglas J. Cerrato (KB2UKA) and contributors.

using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.Hosting;
using SimpleHPSDR.Protocol2;
using SimpleHPSDR.Server;
using SimpleHPSDR.Server.Cat;
using SimpleHPSDR.Server.Diagnostics;
using SimpleHPSDR.Server.Tci;

namespace SimpleHPSDR.StationEngine;

internal enum StationEngineBindMode
{
    Loopback,
    Lan,
}

public partial class Program
{
    private const string CorsPolicyName = "SimpleHPSDRLocalAttach";
    internal const string StationAccessTokenEnvironmentVariable = "SIMPLEHPSDR_STATION_ACCESS_TOKEN";

    public static async Task<int> Main(string[] args)
    {
        // SimpleHPSDR: a worker planning part of the FFTW wisdom (started by
        // the engine itself); nothing else of the engine starts.
        if (args.Length > 0 && args[0] == SimpleHPSDR.Dsp.Wdsp.WdspWisdomParallel.WorkerArgument)
            return SimpleHPSDR.Dsp.Wdsp.WdspWisdomParallel.RunWorker(args);
        // SimpleHPSDR: a no-radio check of the DSP engine; nothing else starts.
        if (args.Length > 0 && args[0] == "--selftest-shared-retune")
            return SimpleHPSDR.Dsp.Wdsp.SharedRetuneSelfTest.Run(Console.Out);

        // Must run before any TX pacing starts — see RaiseTimerResolutionOnWindows.
        var timerResolution = RaiseTimerResolutionOnWindows();

        // Eager self-diagnostics: stamp the startup banner into the rolling
        // on-disk log BEFORE anything else can throw. The banner is the only
        // artifact that can prove WHICH engine build actually launched on an
        // operator's machine — without it, "no simplehpsdr-app.log" cannot distinguish
        // "the launcher ran an old cached engine" from "the new engine died
        // before its first framework log line". Best-effort: the sink never
        // throws into logging, so an unwritable log dir degrades to
        // in-memory-only rather than blocking launch.
        var diagnosticLogFileSink = new DiagnosticLogFileSink(PrefsDbPath.AppLogPath());
        EngineStartupLog.WriteBanner(diagnosticLogFileSink, args);

        WebApplication app;
        try
        {
            app = Build(args, diagnosticLogFileSink);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"StationEngine: {ex.Message}");
            Console.Error.WriteLine(
                "usage: StationEngine --port <1..65535> [--bind <loopback|lan>] " +
                "[--product-lan-https-port <1..65535>] [--lan-https-port <1..65535>] " +
                "[--native-audio-output <true|false>] [--receive-only <true|false>] [--supervise-pid <pid>]");
            diagnosticLogFileSink.Dispose();
            return 2;
        }
        catch (Exception ex)
        {
            EngineStartupLog.WriteFatal(diagnosticLogFileSink, "build", ex);
            diagnosticLogFileSink.Dispose();
            return 1;
        }

        try
        {
            app.Logger.LogInformation("station-engine {Fragment}", timerResolution.ToLogFragment());
            await app.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            // The sink is still alive here (app disposal happens in finally),
            // so the crash lands in simplehpsdr-app.log before the process exits.
            EngineStartupLog.WriteFatal(diagnosticLogFileSink, "run", ex);
            return 1;
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Windows' default system timer resolution is ~15.6 ms, which floors the
    // Thread.Sleep waits used by the Protocol-2 TX-IQ sender and the paced TX
    // tail drain. At that granularity the sender can only feed the 192 kHz DUC
    // at ~380 packets/s instead of the required 800, starving the radio's TX
    // FIFO and delaying un-key. macOS and Linux already provide approximately
    // 1 ms resolution. timeBeginPeriod(1) raises the Windows process-wide
    // resolution for its lifetime; timeEndPeriod is deliberately omitted
    // because TX pacing needs the resolution until process exit, when Windows
    // restores the default.
    //
    // Starting with Windows 11, that 1 ms request is withdrawn when a
    // window-owning process is fully occluded, minimized, or otherwise
    // invisible or inaudible (the Zeus Link engine with an ASIO hidden
    // window qualifies — issue #3401). Raise() also opts out of that
    // throttle via SetProcessInformation(ProcessPowerThrottling). The P2
    // sender additionally uses a high-resolution waitable timer so pacing
    // stays ~1 ms even if the process-wide request is withdrawn again.
    internal static WindowsTimerResolutionResult RaiseTimerResolutionOnWindows() =>
        WindowsTimerResolution.Raise();

    /// <summary>Builds the standalone engine application; the caller owns its lifecycle.</summary>
    public static WebApplication Build(string[] args) => Build(args, diagnosticLogFileSink: null);

    /// <summary>
    /// Builds the application around a caller-provided on-disk log sink, so the
    /// process entry point can stamp the startup banner into the SAME sink
    /// instance before Build runs (DI still owns and disposes it). When
    /// <paramref name="diagnosticLogFileSink"/> is null a fresh sink is created
    /// at the default path.
    /// </summary>
    public static WebApplication Build(string[] args, DiagnosticLogFileSink? diagnosticLogFileSink)
    {
        var options = ParseOptions(args);
        var port = options.Port;
        var lanCertificate = options.LanHttpsPort is not null
            || options.ProductLanHttpsPort is not null
            ? LanCertificate.GetOrCreate()
            : null;
        var lanHttpsUrls = options.ProductLanHttpsPort is null
            ? []
            : BuildProductLanHttpsUrls(
                options.ProductLanHttpsPort,
                LanCertificate.GetLanIps());
        // A database import is staged by the live API and applied here before
        // DI constructs any store or opens either Station-owned LiteDB.
        UnifiedDatabaseBackup.ApplyPendingStationRestore();
        PrepareEnginePreferences();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Self-diagnostic log capture, mirroring the product host (SimpleHPSDRHost): a
        // singleton ring buffer retains the last ~4000 formatted log lines and a
        // rolling on-disk sink mirrors the same redacted lines to
        // DataDir/logs/simplehpsdr-app.log so the recent log SURVIVES an engine crash —
        // a Zeus Link tester whose engine dies before the panadapter paints
        // otherwise has no log to send. Best-effort: the sink never throws into
        // logging, so an unwritable log dir degrades to in-memory-only rather
        // than blocking launch.
        AudioDiagnosticLogging.Configure(builder.Logging);
        EventLogLogging.Configure(builder.Logging);
        var diagnosticLogBuffer = new DiagnosticLogBuffer();
        builder.Services.AddSingleton(diagnosticLogBuffer);
        var sink = diagnosticLogFileSink ?? new DiagnosticLogFileSink(PrefsDbPath.AppLogPath());
        // Register through a factory so DI owns and disposes the shared sink.
        builder.Services.AddSingleton<IDiagnosticLogFileSink>(_ => sink);
        builder.Services.AddSingleton<ILoggerProvider>(services =>
            new RingBufferLoggerProvider(
                diagnosticLogBuffer,
                services.GetRequiredService<IDiagnosticLogFileSink>()));

        // TCI shares Kestrel, so its persisted listener selection must be read
        // before the host is built. CAT owns its raw TCP listener but uses the
        // same startup-override contract for parity with the product host.
        var persistedTci = LoadPersistedTci();
        var tciSection = builder.Configuration.GetSection("Tci");
        var tciEnabled = tciSection.GetValue<bool>("Enabled");
        var tciBindAddress = tciSection.GetValue<string?>("BindAddress") ?? "127.0.0.1";
        var tciPort = tciSection.GetValue<int?>("Port") ?? 40001;
        if (persistedTci is not null)
        {
            tciEnabled = persistedTci.Enabled;
            tciBindAddress = persistedTci.BindAddress;
            tciPort = persistedTci.Port;
        }
        if (options.ReceiveOnly) tciEnabled = false;
        var tciListener = TciHostingExtensions.ResolveTciListener(
            tciEnabled,
            tciBindAddress,
            tciPort);
        var persistedCat = LoadPersistedCat();
        tciListener = StationControlPortConflict.YieldTciToCat(
            tciListener,
            StationControlPortConflict.EffectiveCat(
                builder.Configuration.GetSection("Cat"), persistedCat, options.ReceiveOnly));
        builder.Services.AddSingleton(tciListener);
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });
        // Stopping the radio and the audio devices together can take more than
        // 3 s; services left with a cancelled token then never stop cleanly
        // and the engine exits with a fatal "failed to stop" error.
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(options =>
            options.ShutdownTimeout = TimeSpan.FromSeconds(10));
        builder.WebHost.ConfigureKestrel(server =>
        {
            if (ListenOnAllInterfaces(options.BindMode, options.LanHttpsPort))
                server.ListenAnyIP(port);
            else
                server.Listen(IPAddress.Loopback, port);
            if (options.LanHttpsPort is { } httpsPort && lanCertificate is not null)
                server.ListenAnyIP(httpsPort, listener => listener.UseHttps(lanCertificate));
            server.ConfigureTciListener(tciListener);
        });

        builder.Services.Configure<JsonOptions>(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.Configure<TciOptions>(builder.Configuration.GetSection("Tci"));
        if (persistedTci is not null)
        {
            var pendingTci = persistedTci;
            builder.Services.PostConfigure<TciOptions>(options =>
            {
                options.Enabled = pendingTci.Enabled;
                options.BindAddress = pendingTci.BindAddress;
                options.Port = pendingTci.Port;
            });
        }
        builder.Services.Configure<CatOptions>(builder.Configuration.GetSection("Cat"));
        if (persistedCat is not null)
        {
            var pendingCat = persistedCat;
            builder.Services.PostConfigure<CatOptions>(options =>
            {
                options.Enabled = pendingCat.Enabled;
                options.BindAddress = pendingCat.BindAddress;
                options.Port = pendingCat.Port;
                options.AutoReport = pendingCat.AutoReport;
            });
        }
        if (options.ReceiveOnly)
        {
            builder.Services.PostConfigure<TciOptions>(value => value.Enabled = false);
            builder.Services.PostConfigure<CatOptions>(value => value.Enabled = false);
        }
        if (options.SupervisePid is { } ownerPid)
            builder.Services.AddSingleton<IHostedService>(services => new ReceiveOnlyOwnerMonitor(ownerPid, services.GetRequiredService<IHostApplicationLifetime>()));
        if (GcStatsLogger.Enabled)
            builder.Services.AddHostedService<GcStatsLogger>();
        var httpContextAccessor = new HttpContextAccessor();
        builder.Services.AddSingleton<IHttpContextAccessor>(httpContextAccessor);
        builder.Services.AddCors(cors => cors.AddPolicy(
            CorsPolicyName,
            policy => StationEngineEndpoints.ConfigureCors(
                policy,
                allowLanSameHost: ListenOnAllInterfaces(
                    options.BindMode,
                    options.LanHttpsPort),
                allowLanHttpsSameHost: options.LanHttpsPort is not null,
                requestHost: () => httpContextAccessor.HttpContext?.Request.Host.Host)));
        var p2AutoConnectEndpoint = Environment.GetEnvironmentVariable(
            P2AutoConnectService.EndpointEnvironmentVariable);
        builder.Services.AddStationEngine(new StationEngineHostingOptions(
            NativeAudioOutputEnabled: options.NativeAudioOutputEnabled,
            P2AutoConnectEndpoint: options.ReceiveOnly || string.IsNullOrWhiteSpace(p2AutoConnectEndpoint)
                ? null
                : p2AutoConnectEndpoint,
            LanHttpsUrls: lanHttpsUrls,
            ReceiveOnly: options.ReceiveOnly));
        // Windows only in effect. Grants this engine build its inbound firewall
        // rule once, without a prompt where it can, and never re-asks. Zeus Link
        // reinstalls the engine to a new version-scoped path on every update, so
        // the rule genuinely has to be re-pointed; see
        // docs/designs/windows-firewall-zero-prompt.md.
        if (!options.ReceiveOnly) builder.Services.AddWindowsFirewallStartupGrant();

        var app = builder.Build();
        if (options.BindMode == StationEngineBindMode.Lan && options.LanHttpsPort is null)
        {
            app.Logger.LogInformation(
                "station-engine --bind lan opens only the HTTP engine listener; " +
                "TCI and CAT retain their separately configured bind addresses " +
                "(default loopback)");
        }
        // First in the pipeline: a request with a foreign Host or Origin is
        // refused before CORS, the routes or the /ws upgrade see it.
        app.UseEngineRequestGuard(
            lanMode: options.BindMode == StationEngineBindMode.Lan,
            allowLanSameHost: ListenOnAllInterfaces(options.BindMode, options.LanHttpsPort),
            allowLanHttpsSameHost: options.LanHttpsPort is not null,
            tciPort: tciListener.IsActive ? tciPort : null);
        app.UseCors(CorsPolicyName);
        app.UseStationAccessTokenAuthorization(
            Environment.GetEnvironmentVariable(StationAccessTokenEnvironmentVariable),
            allRequests: options.ReceiveOnly);
        if (options.ReceiveOnly) app.Use(ReceiveOnlyRuntime.RestrictRequests);
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
        });
        app.UseTciServer(tciListener.IsActive, tciPort);

        AnchorWdspDataFiles(app);
        WireEngineBroadcasts(app);
        app.MapStationEngineEndpoints(
            allowLanSameHost: ListenOnAllInterfaces(
                options.BindMode,
                options.LanHttpsPort),
            allowLanHttpsSameHost: options.LanHttpsPort is not null);
        // SimpleHPSDR fork: no plugin or VST host. SimpleHPSDR's could install plugins
        // from its online registry and load DLLs and VST/AU effects from a folder.
        return app;
    }

    internal static int ParsePort(IReadOnlyList<string> args) => ParseOptions(args).Port;

    internal static StationEngineCommandLineOptions ParseOptions(IReadOnlyList<string> args)
    {
        int? port = null;
        int? lanHttpsPort = null;
        int? productLanHttpsPort = null;
        StationEngineBindMode? bindMode = null;
        bool? nativeAudioOutputEnabled = null;
        bool? receiveOnly = null;
        int? supervisePid = null;
        for (var index = 0; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--port":
                    if (port is not null)
                        throw new ArgumentException("--port may be specified only once");
                    if (++index >= args.Count
                        || !int.TryParse(args[index], out var parsed)
                        || parsed is < 1 or > 65_535)
                        throw new ArgumentException(
                            "--port requires an integer from 1 through 65535");
                    port = parsed;
                    break;
                case "--lan-https-port":
                    if (lanHttpsPort is not null)
                        throw new ArgumentException("--lan-https-port may be specified only once");
                    if (++index >= args.Count
                        || !int.TryParse(args[index], out var parsedHttpsPort)
                        || parsedHttpsPort is < 1 or > 65_535)
                        throw new ArgumentException(
                            "--lan-https-port requires an integer from 1 through 65535");
                    lanHttpsPort = parsedHttpsPort;
                    break;
                case "--product-lan-https-port":
                    if (productLanHttpsPort is not null)
                        throw new ArgumentException(
                            "--product-lan-https-port may be specified only once");
                    if (++index >= args.Count
                        || !int.TryParse(args[index], out var parsedProductHttpsPort)
                        || parsedProductHttpsPort is < 1 or > 65_535)
                        throw new ArgumentException(
                            "--product-lan-https-port requires an integer from 1 through 65535");
                    productLanHttpsPort = parsedProductHttpsPort;
                    break;
                case "--bind":
                    if (bindMode is not null)
                        throw new ArgumentException("--bind may be specified only once");
                    if (++index >= args.Count)
                        throw new ArgumentException("--bind requires loopback or lan");
                    bindMode = args[index] switch
                    {
                        "loopback" => StationEngineBindMode.Loopback,
                        "lan" => StationEngineBindMode.Lan,
                        _ => throw new ArgumentException("--bind requires loopback or lan"),
                    };
                    break;
                case "--receive-only":
                    if (receiveOnly is not null || ++index >= args.Count || !bool.TryParse(args[index], out var readOnly))
                        throw new ArgumentException("--receive-only requires true or false, specified once");
                    receiveOnly = readOnly;
                    break;
                case "--supervise-pid":
                    if (supervisePid is not null || ++index >= args.Count || !int.TryParse(args[index], out var ownerPid) || ownerPid <= 0)
                        throw new ArgumentException("--supervise-pid requires a positive process ID, specified once");
                    supervisePid = ownerPid;
                    break;
                case "--native-audio-output":
                    if (nativeAudioOutputEnabled is not null)
                        throw new ArgumentException(
                            "--native-audio-output may be specified only once");
                    if (++index >= args.Count || !bool.TryParse(args[index], out var enabled))
                        throw new ArgumentException(
                            "--native-audio-output requires true or false");
                    nativeAudioOutputEnabled = enabled;
                    break;
                default:
                    throw new ArgumentException($"unknown argument '{args[index]}'");
            }
        }

        var resolvedPort = port ?? throw new ArgumentException("--port is required");
        var resolvedBindMode = bindMode ?? StationEngineBindMode.Loopback;
        if (lanHttpsPort is not null && productLanHttpsPort is null)
            throw new ArgumentException(
                "--product-lan-https-port is required with --lan-https-port");
        if (lanHttpsPort is not null && resolvedBindMode != StationEngineBindMode.Lan)
            throw new ArgumentException("LAN HTTPS ports require --bind lan");
        if (productLanHttpsPort is not null
            && lanHttpsPort is null
            && resolvedBindMode != StationEngineBindMode.Loopback)
        {
            throw new ArgumentException(
                "A Product-only LAN HTTPS listener requires the station engine to remain loopback-only");
        }
        if (lanHttpsPort == resolvedPort)
            throw new ArgumentException("--lan-https-port must differ from --port");
        if (productLanHttpsPort == resolvedPort)
            throw new ArgumentException("--product-lan-https-port must differ from --port");
        if (lanHttpsPort is not null && lanHttpsPort == productLanHttpsPort)
            throw new ArgumentException(
                "--lan-https-port must differ from --product-lan-https-port");

        if (receiveOnly == true && (resolvedBindMode != StationEngineBindMode.Loopback || lanHttpsPort is not null || productLanHttpsPort is not null || nativeAudioOutputEnabled == true))
            throw new ArgumentException("Receive-only engines require loopback binding and no auxiliary listeners or native audio output.");
        if (supervisePid is not null && receiveOnly != true)
            throw new ArgumentException("--supervise-pid requires --receive-only true");

        return new StationEngineCommandLineOptions(
            Port: resolvedPort,
            BindMode: resolvedBindMode,
            LanHttpsPort: lanHttpsPort,
            ProductLanHttpsPort: productLanHttpsPort,
            NativeAudioOutputEnabled: nativeAudioOutputEnabled ?? false,
            ReceiveOnly: receiveOnly ?? false,
            SupervisePid: supervisePid);
    }

    internal static bool ListenOnAllInterfaces(
        StationEngineBindMode bindMode,
        int? lanHttpsPort = null) =>
        bindMode == StationEngineBindMode.Lan && lanHttpsPort is null;

    internal static IReadOnlyList<string> BuildProductLanHttpsUrls(
        int? productLanHttpsPort,
        IEnumerable<IPAddress> lanIps) =>
        productLanHttpsPort is { } port
            ? lanIps.Select(address => $"https://{address}:{port}").ToArray()
            : [];

    internal sealed record StationEngineCommandLineOptions(
        int Port,
        StationEngineBindMode BindMode,
        int? LanHttpsPort,
        int? ProductLanHttpsPort,
        bool NativeAudioOutputEnabled,
        bool ReceiveOnly = false,
        int? SupervisePid = null);

    internal static void PrepareEnginePreferences()
    {
        var enginePath = PrefsDbPath.EngineGet();
        if (!PrefsDbPath.EnsureUsable(enginePath))
            throw new InvalidOperationException(
                $"Station engine preferences are corrupt and unavailable at '{enginePath}'.");

        // Product stores (Kiwi, display, bundle) and the two migrations below
        // open simplehpsdr-prefs.db. Probe it before any of them do. A file moved
        // aside — page damage, or a wrong-shaped row the typed check below
        // rejects — is recreated by the stores; startup continues on the
        // original path. A corrupt file that cannot be moved cannot be opened,
        // so this session uses a throwaway product file instead.
        var productPath = PrefsDbPath.Get();
        if (!PrefsDbPath.EnsureUsable(productPath))
            productPath = FallBackFromUnmovableProductPrefs(productPath, enginePath);
        else if (PrefsCollectionShapeGuard.FindUnreadable(productPath) is { } unreadable)
        {
            // These three typed reads already run at every engine startup
            // (KiwiSdrService.ExecuteAsync, DisplaySettingsApplyService.StartAsync,
            // SpeTaurusWorker via ProductFeatureState). A throw there stops the
            // host, so only a file that cannot start today is moved. FindUnreadable
            // returns null when the read is clean, when the file is busy or
            // access-denied, or when the open itself failed — those are not moved.
            // The check opens a short-lived handle the way PrefsDbPath's probe does
            // and disposes it before the move — never a SharedLiteDatabase lease,
            // which would still be holding the file. No ILogger exists yet;
            // stderr is the same channel PrefsDbPath.Warn uses.
            Console.Error.WriteLine(
                $"prefs.guard '{unreadable.Name}' could not be read " +
                $"({unreadable.Error.GetType().Name}: {unreadable.Error.Message}). " +
                "Moving the product preferences file aside.");
            if (!PrefsDbPath.MoveCorruptAside(productPath, log: null))
                productPath = FallBackFromUnmovableProductPrefs(productPath, enginePath);
        }

        EnginePrefsDbMigration.RunIfNeeded(productPath, enginePath);
        AudioDevicePrefsMigration.RunIfNeeded(productPath, enginePath);
    }

    // EnsureUsable returned false: the product file is corrupt and could not
    // be moved. Mirror the desktop host (record a fatal log, keep launching)
    // without pointing SIMPLEHPSDR_PREFS_PATH at a temp directory. EngineGet follows
    // SIMPLEHPSDR_PREFS_PATH unless SIMPLEHPSDR_ENGINE_PREFS_PATH is set, and LogbookPath,
    // LogDir, CrashDir and VersionFloorPath all take their directory from
    // SIMPLEHPSDR_PREFS_PATH. Pin the engine file that was already resolved, then
    // put the throwaway product file in the directory those paths already
    // use — DataDir when SIMPLEHPSDR_PREFS_PATH is unset, otherwise that override's
    // directory — so the operator's station-engine.db, logbook and engine log
    // stay where they are.
    private static string FallBackFromUnmovableProductPrefs(string productPath, string enginePath)
    {
        var fatalLog = Path.Combine(
            Path.GetDirectoryName(productPath) ?? ".",
            "simplehpsdr-prefs-fatal.log");
        try
        {
            File.AppendAllText(
                fatalLog,
                $"{DateTime.UtcNow:o} prefs DB corrupt and locked at {productPath}; " +
                "close any other SimpleHPSDR instance or delete the file. " +
                "Running on temporary settings for this session.\n");
        }
        catch
        {
            // Best effort — never block launch on the log write.
        }

        Environment.SetEnvironmentVariable(PrefsDbPath.EnginePathEnvironmentVariable, enginePath);

        var env = Environment.GetEnvironmentVariable("SIMPLEHPSDR_PREFS_PATH");
        var anchor = string.IsNullOrEmpty(env)
            ? PrefsDbPath.DataDir
            : Path.GetDirectoryName(Path.GetFullPath(env)) ?? PrefsDbPath.DataDir;
        Directory.CreateDirectory(anchor);
        var fallback = Path.Combine(anchor, $"simplehpsdr-prefs-fallback-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("SIMPLEHPSDR_PREFS_PATH", fallback);
        Console.Error.WriteLine(
            $"prefs.guard falling back to temporary prefs DB at {fallback}; settings will not persist this session.");
        return fallback;
    }

    private static TciRuntimeConfig? LoadPersistedTci()
    {
        try
        {
            using var store = new TciConfigStore(NullLogger<TciConfigStore>.Instance);
            return store.Get();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"tci.config.bootstrap-load failed: {ex.Message}");
            return null;
        }
    }

    private static CatRuntimeConfig? LoadPersistedCat()
    {
        try
        {
            using var store = new CatConfigStore(NullLogger<CatConfigStore>.Instance);
            return store.Get();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"cat.config.bootstrap-load failed: {ex.Message}");
            return null;
        }
    }

    private static void AnchorWdspDataFiles(WebApplication app)
    {
        var baseDirectory = AppContext.BaseDirectory;
        Directory.SetCurrentDirectory(baseDirectory);
        app.Logger.LogInformation(
            "station-engine wdsp data cwd={Cwd} zetaHat.bin={ZetaState} calculus={CalculusState}",
            baseDirectory,
            File.Exists(Path.Combine(baseDirectory, "zetaHat.bin")) ? "present" : "missing",
            File.Exists(Path.Combine(baseDirectory, "calculus")) ? "present" : "missing");
    }

    private static void WireEngineBroadcasts(WebApplication app)
    {
        var hub = app.Services.GetRequiredService<StreamingHub>();
        var wisdom = app.Services.GetRequiredService<SimpleHPSDR.Dsp.Wdsp.WdspWisdomInitializer>();
        hub.SetWisdomPhase(wisdom.Phase);
        hub.SetWisdomStatus(wisdom.Status);
        wisdom.PhaseChanged += phase => hub.Broadcast(new SimpleHPSDR.Contracts.WisdomStatusFrame(phase, wisdom.Status));
        wisdom.StatusChanged += status => hub.Broadcast(new SimpleHPSDR.Contracts.WisdomStatusFrame(wisdom.Phase, status));

        var bandPlan = app.Services.GetRequiredService<BandPlanService>();
        bandPlan.PlanChanged += () => hub.BroadcastBandPlanChanged(bandPlan.CurrentRegion.Id);

    }
}

