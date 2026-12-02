using Serilog;
using Serilog.Events;

// Serilog настраивается до Host: логи работают и в консоли, и в Windows-сервисе.
var logConfig = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("System", LogEventLevel.Warning)
    .WriteTo.File(
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs/log-.txt"),
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        flushToDiskInterval: TimeSpan.FromSeconds(1));

if (Environment.UserInteractive)
{
    logConfig = logConfig.WriteTo.Console(
        theme: Serilog.Sinks.SystemConsole.Themes.AnsiConsoleTheme.Code,
        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}",
        restrictedToMinimumLevel: LogEventLevel.Debug);
}

Log.Logger = logConfig.CreateLogger();

try
{
    Log.Information(
        "=== TorHost starting === PID={Pid}, UserInteractive={UserInteractive}, BaseDirectory={BaseDirectory}, Args={Args}",
        Environment.ProcessId,
        Environment.UserInteractive,
        AppDomain.CurrentDomain.BaseDirectory,
        string.Join(" ", Environment.GetCommandLineArgs().Skip(1)));

    using var host = Host.CreateDefaultBuilder(args)
        .UseWindowsService()
        .ConfigureAppConfiguration((_, config) =>
        {
            config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        })
        .ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Debug);
            logging.AddFilter("Microsoft", LogLevel.Warning);
            logging.AddFilter("System", LogLevel.Warning);
            logging.AddSerilog(Log.Logger, dispose: false);
        })
        .ConfigureServices((context, services) =>
        {
            var settings = context.Configuration.GetSection("TorHost").Get<TorHostSettings>()
                ?? new TorHostSettings();

            var summary = string.Join(", ", settings.Services
                .Where(s => s.Enabled)
                .Select(s => $"{s.Name}:{s.HiddenServicePort}->{s.LocalAddress}:{s.LocalPort}"));
            Log.Information("Settings loaded: Services=[{Services}]", summary);

            services.AddSingleton(settings);
            services.AddSingleton<ServiceSelfCheck>();
            services.AddSingleton<TorHost>();
            services.AddHostedService<Worker>();
            services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));
        })
        .Build();

    if (Environment.UserInteractive)
    {
        var launchArgs = Environment.GetCommandLineArgs();
        const string serviceName = "TorHost";

#if !DEBUG
        if (!TorHostInstaller.IsServiceInstalled(serviceName) && launchArgs.Contains("-i"))
        {
            if (!TorHostInstaller.IsUserAdministrator())
            {
                Console.WriteLine("Administrator rights are required to install the service.");
                return;
            }
            TorHostInstaller.InstallService();
            TorHostInstaller.StartService(serviceName);
            return;
        }
        if (TorHostInstaller.IsServiceInstalled(serviceName) && launchArgs.Contains("-r"))
        {
            if (!TorHostInstaller.IsUserAdministrator())
            {
                Console.WriteLine("Administrator rights are required to install the service.");
                return;
            }
            TorHostInstaller.StopService(serviceName);
            TorHostInstaller.RemoveService();
            return;
        }
        if (TorHostInstaller.IsServiceInstalled(serviceName) && !TorHostInstaller.IsServiceRunning(serviceName))
        {
            TorHostInstaller.StartService(serviceName);
            return;
        }
#endif

        var service = host.Services.GetRequiredService<TorHost>();
        using var shutdownEvent = new ManualResetEventSlim(false);
        var shutdownReason = "console shutdown";

        void RequestShutdown(string reason)
        {
            shutdownReason = reason;
            try { Log.Information("Shutdown signal received: {Reason}", reason); }
            catch { }

            try { service.Stop(reason); }
            catch (Exception ex)
            {
                try { Log.Error(ex, "Failed to stop TorHost from shutdown handler"); }
                catch { }
            }
            finally { shutdownEvent.Set(); }
        }

        try { ConsoleExitHandler.Register(RequestShutdown); }
        catch (Exception ex) { Log.Warning(ex, "Failed to register console exit handler"); }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown("Ctrl+C / Ctrl+Break");
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => service.Stop("ProcessExit fallback");

        await host.StartAsync();
        service.Start();
        Log.Information("Running in console mode. Press Ctrl+C or close the window to stop.");

        shutdownEvent.Wait();
        service.Stop(shutdownReason);
        await host.StopAsync();
        Log.Information("Console host stopped.");
    }
    else
    {
        await host.RunAsync();
    }
}
catch (Exception ex)
{
    Log.Fatal(ex, "TorHost terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}
