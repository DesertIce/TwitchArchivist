using System.Threading.Channels;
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
    private static readonly TimeSpan RepairSettleDelay = TimeSpan.FromSeconds(1);
    private readonly TimeSpan _repairBaseDelay =TimeSpan.FromSeconds(Math.Max(1, twitchOptions.Value.EventSubRetryBaseDelaySeconds));

    // Capacity 1 + DropWrite: any number of shard disconnects collapse into a single pending repair request.
    private readonly Channel<bool> _repairRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _backgroundTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Created first so manual reconnects issued during startup are already scoped to the service lifetime.
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        conduitCoordinator.RepairRequested += OnRepairRequested;

        var startFailures = 0;
        try
        {
            await conduitCoordinator.StartAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep the service running (e.g. the network is down at boot); the maintenance loop retries the start with backoff.
            startFailures = 1;
            logger.LogError(ex, "Failed to start EventSub conduit; retrying during the next maintenance pass");
        }

        await EnsureSubscriptionsSafeAsync(cancellationToken);
        _backgroundTask = RunCleanupLoopAsync(startFailures, _cancellationTokenSource.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        conduitCoordinator.RepairRequested -= OnRepairRequested;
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

        // The restart tears down every shard before reconnecting, so it must not be abandoned halfway
        // when the caller (e.g. an HTTP request) goes away. Run it on the service lifetime token and
        // let the caller's token only stop the wait.
        var reconnectTask = ReconnectCoreAsync(_cancellationTokenSource?.Token ?? CancellationToken.None);
        try
        {
            return await reconnectTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !reconnectTask.IsCompleted)
        {
            logger.LogInformation("Manual EventSub conduit reconnect caller stopped waiting; the reconnect continues in the background");
            throw;
        }
    }

    private async Task<bool> ReconnectCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await conduitCoordinator.RestartAsync(cancellationToken);
            await EnsureSubscriptionsSafeAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Manual EventSub conduit reconnect canceled because the service is stopping");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Manual EventSub conduit reconnect failed; retrying during the next maintenance pass");
            OnRepairRequested();
            return false;
        }

        logger.LogInformation("Manual EventSub conduit reconnect completed");
        return true;
    }

    private void OnRepairRequested() => _repairRequests.Writer.TryWrite(true);

    private async Task RunCleanupLoopAsync(int initialFailures, CancellationToken cancellationToken)
    {
        var consecutiveFailures = initialFailures;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await WaitForNextPassAsync(consecutiveFailures, cancellationToken);
                await cleanupService.RunOnceAsync(cancellationToken);
                await EnsureSubscriptionsSafeAsync(cancellationToken);
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                logger.LogError(ex, "Failed during EventSub conduit maintenance loop");
            }
        }
    }

    /// <summary>
    /// Waits until the next maintenance pass is due:
    /// <list type="bullet">
    /// <item>Normally the reconcile interval, cut short by a shard repair request after a 1s settle delay
    /// so shards that drop together are repaired in one pass.</item>
    /// <item>After failed passes, an exponential backoff (base delay doubling, capped at the reconcile
    /// interval) that repair requests cannot shorten, so an ongoing outage cannot spin the loop.</item>
    /// </list>
    /// </summary>
    private async Task WaitForNextPassAsync(int consecutiveFailures, CancellationToken cancellationToken)
    {
        if (consecutiveFailures > 0)
        {
            await Task.Delay(GetFailureBackoff(consecutiveFailures), cancellationToken);
        }
        else
        {
            await WaitForIntervalOrRepairRequestAsync(cancellationToken);
        }

        // Disconnects reported before this pass starts are covered by it.
        while (_repairRequests.Reader.TryRead(out _))
        {
        }
    }

    private async Task WaitForIntervalOrRepairRequestAsync(CancellationToken cancellationToken)
    {
        var waitStartedAt = DateTimeOffset.UtcNow;
        Task completedTask;
        Task repairTask;
        using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var intervalTask = Task.Delay(_reconcileInterval, waitCts.Token);
            repairTask = _repairRequests.Reader.WaitToReadAsync(waitCts.Token).AsTask();
            completedTask = await Task.WhenAny(intervalTask, repairTask);
            await waitCts.CancelAsync();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (completedTask != repairTask)
        {
            return;
        }

        logger.LogInformation("EventSub conduit repair requested; running maintenance now");
        var remaining = _reconcileInterval - (DateTimeOffset.UtcNow - waitStartedAt);
        var settleDelay = RepairSettleDelay < remaining ? RepairSettleDelay : remaining;
        if (settleDelay > TimeSpan.Zero)
        {
            await Task.Delay(settleDelay, cancellationToken);
        }
    }

    private TimeSpan GetFailureBackoff(int consecutiveFailures)
    {
        var multiplier = Math.Pow(2, Math.Min(consecutiveFailures - 1, 16));
        return TimeSpan.FromTicks((long)Math.Min(_repairBaseDelay.Ticks * multiplier, _reconcileInterval.Ticks));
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
