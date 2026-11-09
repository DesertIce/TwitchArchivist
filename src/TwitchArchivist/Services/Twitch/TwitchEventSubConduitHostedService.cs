using TwitchArchivist.Models;

namespace TwitchArchivist.Services.Twitch;

public class TwitchEventSubConduitHostedService(
    IEventSubConduitCoordinator conduitCoordinator,
    EventSubConduitCleanupService cleanupService,
    IEventSubSubscriptionSynchronizer subscriptionSynchronizer,
    ILogger<TwitchEventSubConduitHostedService> logger,
    Microsoft.Extensions.Options.IOptions<TwitchOptions> twitchOptions) : IHostedService, IEventSubReconnector
{
    private readonly TimeSpan _reconcileInterval = TimeSpan.FromSeconds(Math.Max(1, twitchOptions.Value.EventSubConduitReconcileIntervalSeconds));
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _backgroundTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await conduitCoordinator.StartAsync(cancellationToken);
        await EnsureSubscriptionsSafeAsync(cancellationToken);
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _backgroundTask = RunCleanupLoopAsync(_cancellationTokenSource.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cancellationTokenSource is not null)
        {
            await _cancellationTokenSource.CancelAsync();
        }

        if (_backgroundTask is not null)
        {
            try
            {
                await _backgroundTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await conduitCoordinator.StopAsync(cancellationToken);
    }

    public async Task<bool> ReconnectAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Manual EventSub conduit reconnect requested");
        try
        {
            await conduitCoordinator.RestartAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Manual EventSub conduit reconnect failed");
            return false;
        }

        await EnsureSubscriptionsSafeAsync(cancellationToken);
        logger.LogInformation("Manual EventSub conduit reconnect completed");
        return true;
    }

    private async Task RunCleanupLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_reconcileInterval, cancellationToken);
                await cleanupService.RunOnceAsync(cancellationToken);
                await EnsureSubscriptionsSafeAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed during EventSub conduit maintenance loop");
            }
        }
    }

    private async Task EnsureSubscriptionsSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await subscriptionSynchronizer.EnsureSubscriptionsAsync(string.Empty, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to reconcile EventSub conduit subscriptions for enabled channels");
        }
    }
}
