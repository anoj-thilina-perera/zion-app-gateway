namespace Zion.AppGateway;

/// <summary>
/// Looks for another published version every few seconds. .NET's file watcher isn't used,
/// because it doesn't notice changes that another computer makes on a network share.
/// </summary>
public sealed class StoredRoutesWatcher(StoredRoutes routes, ILoggerFactory loggerFactory) : BackgroundService
{
    private readonly ILogger _log = loggerFactory.CreateLogger("Gateway.Config");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(routes.Interval);
        Task? look = null;
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                // A share that hangs keeps its thread, so there's never a second look at the same time.
                look = look is { IsCompleted: false } ? look : Task.Run(routes.Refresh, stoppingToken);
                await look.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken);
                if (routes.IsStorageDown)
                {
                    routes.IsStorageDown = false;
                    _log.LogInformation("The route storage {Folder} can be read again", routes.Store.Folder);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!routes.IsStorageDown)
                {
                    routes.IsStorageDown = true;
                    _log.LogWarning(
                        "The route storage {Folder} can't be read, so the gateway keeps its routes and tries again: {Problem}",
                        routes.Store.Folder, ex.Message);
                }
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
