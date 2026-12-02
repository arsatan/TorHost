public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly TorHost _torHost;

    public Worker(ILogger<Worker> logger, TorHost torHost)
    {
        _logger = logger;
        _torHost = torHost;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[WORKER] Starting TorHost services");
        _torHost.Start();
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[WORKER] Stopping TorHost services");
        _torHost.Stop("Windows service stop");
        return base.StopAsync(cancellationToken);
    }
}
