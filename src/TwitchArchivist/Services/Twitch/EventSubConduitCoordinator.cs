using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TwitchArchivist.Models;
using TwitchArchivist.Persistence;
using TwitchArchivist.Persistence.Entities;

namespace TwitchArchivist.Services.Twitch;

public class EventSubConduitCoordinator(
    ITwitchHelixClient twitchHelixClient,
    IEventSubWebsocketClient websocketClientFactory,
    EventSubNotificationProcessor notificationProcessor,
    IServiceScopeFactory scopeFactory,
    RuntimeStatusStore runtimeStatusStore,
    IOptions<TwitchOptions> twitchOptions,
    ILogger<EventSubConduitCoordinator> logger,
    TimeProvider timeProvider) : IEventSubConduitCoordinator
{
    private static readonly Uri EventSubEndpoint = new("wss://eventsub.wss.twitch.tv/ws");
    private static readonly TimeSpan ShardDisconnectTimeout = TimeSpan.FromSeconds(10);
    private readonly Dictionary<int, IEventSubShardClient> _shardClients = [];
    private readonly SemaphoreSlim _sync = new(1, 1);

    // _enabled: the conduit should be running (set by Start/Restart, cleared by Stop).
    // _connected: the last full start completed. When enabled but not connected, reconcile re-runs the start.
    private bool _enabled;
    private bool _connected;
    private string? _lastShardAssignmentError;
    private DateTimeOffset? _lastRateLimitUtc;

    public event Action? RepairRequested;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            _enabled = true;
            if (_connected)
            {
                return;
            }

            await StartCoreAsync("conduit-connecting", cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            logger.LogInformation("Restarting EventSub conduit shard connections");
            _enabled = true;
            await DisconnectAllShardsAsync();
            await StartCoreAsync("conduit-reconnecting", cancellationToken);
            logger.LogInformation("EventSub conduit shard connections restarted");
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (!_enabled)
            {
                return;
            }

            if (!_connected)
            {
                logger.LogWarning("EventSub conduit is not connected; re-establishing shard connections");
                await StartCoreAsync("conduit-reconnecting", cancellationToken);
                logger.LogInformation("EventSub conduit shard connections re-established");
                return;
            }

            var configuredShardCount = Math.Max(1, twitchOptions.Value.EventSubConduitShardCount);
            var conduit = await ResolveExistingConduitAsync(cancellationToken);
            if (conduit is null)
            {
                logger.LogWarning("No persisted EventSub conduit found; re-establishing the conduit");
                await StartCoreAsync("conduit-reconnecting", cancellationToken);
                return;
            }

            var remoteConduit = (await twitchHelixClient.GetEventSubConduitsAsync(cancellationToken))
                .SingleOrDefault(x => string.Equals(x.Id, conduit.TwitchConduitId, StringComparison.Ordinal));
            if (remoteConduit is null)
            {
                logger.LogWarning("EventSub conduit {ConduitId} no longer exists on Twitch; re-establishing the conduit", conduit.TwitchConduitId);
                await StartCoreAsync("conduit-reconnecting", cancellationToken);
                return;
            }

            var shardsToRepair = new HashSet<int>();
            foreach (var remoteShard in remoteConduit.Shards)
            {
                if (!int.TryParse(remoteShard.ShardId, out var shardId))
                {
                    continue;
                }

                if (!string.Equals(remoteShard.Status, "enabled", StringComparison.OrdinalIgnoreCase))
                {
                    shardsToRepair.Add(shardId);
                    continue;
                }

                if (_shardClients.TryGetValue(shardId, out var shardClient))
                {
                    if (!shardClient.ConnectionState.IsConnected ||
                        !string.Equals(shardClient.SessionId, remoteShard.TransportSessionId, StringComparison.Ordinal))
                    {
                        shardsToRepair.Add(shardId);
                    }
                }
                else
                {
                    shardsToRepair.Add(shardId);
                }
            }

            foreach (var (shardId, shardClient) in _shardClients)
            {
                if (!shardClient.ConnectionState.IsConnected)
                {
                    shardsToRepair.Add(shardId);
                }
            }

            if (shardsToRepair.Count == 0 && _shardClients.Count == configuredShardCount)
            {
                runtimeStatusStore.UpdateEventSubConnectionState("conduit-connected");
                await UpdateRuntimeStatusAsync(conduit.TwitchConduitId, configuredShardCount, remoteConduit.Shards, cancellationToken);
                return;
            }

            if (shardsToRepair.Count == 0)
            {
                await UpdateRuntimeStatusAsync(conduit.TwitchConduitId, configuredShardCount, remoteConduit.Shards, cancellationToken);
                return;
            }

            var shardIdsText = string.Join(", ", shardsToRepair.Order());
            logger.LogWarning(
                "Repairing EventSub conduit {ConduitId} shards {ShardIds}",
                conduit.TwitchConduitId,
                shardIdsText);
            runtimeStatusStore.UpdateEventSubConnectionState("conduit-reconnecting");
            try
            {
                var repairedAssignments = new List<ConnectedShardAssignment>(shardsToRepair.Count);
                foreach (var shardId in shardsToRepair)
                {
                    repairedAssignments.Add(await ReplaceShardAsync(shardId, cancellationToken));
                }

                var untouchedShards = remoteConduit.Shards
                    .Where(x => !int.TryParse(x.ShardId, out var shardId) || !shardsToRepair.Contains(shardId))
                    .ToArray();
                await AssignShardsAsync(conduit, repairedAssignments, cancellationToken, untouchedShards);
            }
            catch
            {
                runtimeStatusStore.UpdateEventSubConnectionState("conduit-error");
                throw;
            }

            runtimeStatusStore.UpdateEventSubConnectionState("conduit-connected");
            logger.LogInformation(
                "Repaired EventSub conduit {ConduitId} shards {ShardIds}",
                conduit.TwitchConduitId,
                shardIdsText);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            _enabled = false;
            await DisconnectAllShardsAsync();
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task StartCoreAsync(string connectingState, CancellationToken cancellationToken)
    {
        try
        {
            runtimeStatusStore.UpdateEventSubConnectionState(connectingState);
            var configuredShardCount = Math.Max(1, twitchOptions.Value.EventSubConduitShardCount);
            var conduit = await EnsureConduitAsync(configuredShardCount, cancellationToken);
            var connectedShards = await EnsureShardClientsAsync(conduit, configuredShardCount, cancellationToken);
            await AssignShardsAsync(conduit, connectedShards, cancellationToken);

            _connected = true;
            runtimeStatusStore.UpdateEventSubConnectionState("conduit-connected");
        }
        catch
        {
            _connected = false;
            runtimeStatusStore.UpdateEventSubConnectionState("conduit-error");
            throw;
        }
    }

    private async Task DisconnectAllShardsAsync()
    {
        foreach (var shardClient in _shardClients.Values)
        {
            await DetachAndDisconnectShardAsync(shardClient);
        }

        _shardClients.Clear();
        _connected = false;
    }

    private async Task DetachAndDisconnectShardAsync(IEventSubShardClient shardClient)
    {
        shardClient.Disconnected -= OnShardDisconnectedAsync;
        shardClient.ShardDisabled -= OnShardDisabledAsync;
        shardClient.ErrorOccurred -= OnShardErrorAsync;
        shardClient.StreamOnline -= notificationProcessor.HandleStreamOnlineAsync;
        shardClient.StreamOffline -= notificationProcessor.HandleStreamOfflineAsync;

        // DisconnectAsync is not tied to a caller token, so any failure here (including an internal
        // cancellation or a close handshake that never completes on a dead socket) only means this
        // client failed to close. Swallow it so cleanup of the remaining shards and the coordinator
        // state reset always complete.
        try
        {
            await shardClient.DisconnectAsync().WaitAsync(ShardDisconnectTimeout);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to disconnect EventSub conduit shard client {ShardKey}", shardClient.ShardKey);
        }
    }

    private async Task<EventSubConduit> EnsureConduitAsync(int configuredShardCount, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var configuredConduitId = twitchOptions.Value.EventSubConduitId;
        var remoteConduits = await twitchHelixClient.GetEventSubConduitsAsync(cancellationToken);

        EventSubConduitRecord? remoteConduit = null;
        if (!string.IsNullOrWhiteSpace(configuredConduitId))
        {
            remoteConduit = remoteConduits.SingleOrDefault(x => string.Equals(x.Id, configuredConduitId, StringComparison.Ordinal));
        }

        remoteConduit ??= remoteConduits.SingleOrDefault();

        if (remoteConduit is null)
        {
            remoteConduit = await twitchHelixClient.CreateEventSubConduitAsync(configuredShardCount, cancellationToken);
        }
        else if (remoteConduit.ShardCount != configuredShardCount)
        {
            remoteConduit = await twitchHelixClient.UpdateEventSubConduitAsync(remoteConduit.Id, configuredShardCount, cancellationToken);
        }

        var now = timeProvider.GetUtcNow();
        var conduit = await dbContext.EventSubConduits
            .SingleOrDefaultAsync(x => x.TwitchConduitId == remoteConduit.Id, cancellationToken);

        if (conduit is null)
        {
            conduit = new EventSubConduit
            {
                TwitchConduitId = remoteConduit.Id,
                CreatedUtc = now
            };
            dbContext.EventSubConduits.Add(conduit);
        }

        conduit.ShardCount = configuredShardCount;
        conduit.UpdatedUtc = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        return conduit;
    }

    private async Task<EventSubConduit?> ResolveExistingConduitAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var configuredConduitId = twitchOptions.Value.EventSubConduitId;
        if (!string.IsNullOrWhiteSpace(configuredConduitId))
        {
            return await dbContext.EventSubConduits.SingleOrDefaultAsync(x => x.TwitchConduitId == configuredConduitId, cancellationToken);
        }

        var conduits = await dbContext.EventSubConduits.ToListAsync(cancellationToken);
        return conduits
            .OrderByDescending(x => x.UpdatedUtc)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault();
    }

    private async Task<IReadOnlyList<ConnectedShardAssignment>> EnsureShardClientsAsync(
        EventSubConduit conduit,
        int configuredShardCount,
        CancellationToken cancellationToken)
    {
        var assignments = new List<ConnectedShardAssignment>(configuredShardCount);

        for (var shardId = 0; shardId < configuredShardCount; shardId++)
        {
            if (_shardClients.TryGetValue(shardId, out var existingClient) &&
                existingClient.ConnectionState.IsConnected &&
                !string.IsNullOrWhiteSpace(existingClient.SessionId))
            {
                assignments.Add(new ConnectedShardAssignment(
                    shardId,
                    existingClient.SessionId!,
                    existingClient.ConnectionState.LastWelcomeUtc,
                    "enabled"));
                continue;
            }

            assignments.Add(await ReplaceShardAsync(shardId, cancellationToken));
        }

        return assignments;
    }

    private async Task<ConnectedShardAssignment> ReplaceShardAsync(int shardId, CancellationToken cancellationToken)
    {
        if (_shardClients.Remove(shardId, out var previousClient))
        {
            await DetachAndDisconnectShardAsync(previousClient);
        }

        var shardClient = websocketClientFactory.CreateShardClient(shardId.ToString());
        shardClient.Disconnected += OnShardDisconnectedAsync;
        shardClient.ShardDisabled += OnShardDisabledAsync;
        shardClient.ErrorOccurred += OnShardErrorAsync;
        shardClient.StreamOnline += notificationProcessor.HandleStreamOnlineAsync;
        shardClient.StreamOffline += notificationProcessor.HandleStreamOfflineAsync;
        _shardClients[shardId] = shardClient;

        var connected = await shardClient.ConnectAsync(EventSubEndpoint).WaitAsync(GetAssignmentTimeout(), cancellationToken);
        if (!connected)
        {
            throw new InvalidOperationException($"EventSub shard {shardClient.ShardKey} failed to open its websocket connection.");
        }

        var sessionId = await WaitForSessionIdAsync(shardClient, cancellationToken);

        return new ConnectedShardAssignment(shardId, sessionId, shardClient.ConnectionState.LastWelcomeUtc, "enabled");
    }

    private async Task AssignShardsAsync(
        EventSubConduit conduit,
        IReadOnlyList<ConnectedShardAssignment> connectedShards,
        CancellationToken cancellationToken,
        IReadOnlyList<EventSubConduitShardRecord>? untouchedShards = null)
    {
        try
        {
            var assignedShards = await twitchHelixClient.UpdateEventSubConduitShardsAsync(
                conduit.TwitchConduitId,
                connectedShards.Select(x => new EventSubConduitShardRecord(x.ShardId.ToString(), x.Status, x.TransportSessionId)).ToArray(),
                cancellationToken);

            _lastShardAssignmentError = null;
            await PersistShardAssignmentsAsync(conduit, conduit.ShardCount, connectedShards, assignedShards, cancellationToken);

            // Twitch only returns the shards in this update; on a partial repair, count the rest from the pre-repair state.
            IReadOnlyList<EventSubConduitShardRecord> statusShards = untouchedShards is null
                ? assignedShards
                : [.. untouchedShards, .. assignedShards];
            await UpdateRuntimeStatusAsync(conduit.TwitchConduitId, conduit.ShardCount, statusShards, cancellationToken);
        }
        catch (TwitchHelixRateLimitException)
        {
            _lastRateLimitUtc = timeProvider.GetUtcNow();
            _lastShardAssignmentError = "rate-limited";
            throw;
        }
        catch (Exception ex)
        {
            _lastShardAssignmentError = ex.Message;
            throw;
        }
    }

    private async Task UpdateRuntimeStatusAsync(
        string conduitId,
        int configuredShardCount,
        IReadOnlyList<EventSubConduitShardRecord> assignedShards,
        CancellationToken cancellationToken)
    {
        var activeShardCount = assignedShards.Count(x => string.Equals(x.Status, "enabled", StringComparison.OrdinalIgnoreCase));
        var disabledShardCount = assignedShards.Count - activeShardCount;
        runtimeStatusStore.UpdateEventSubConduitStatus(
            "conduit-websocket",
            conduitId,
            configuredShardCount,
            activeShardCount,
            disabledShardCount,
            _lastShardAssignmentError,
            runtimeStatusStore.EventSubLastSubscriptionReconcileError,
            _lastRateLimitUtc);

        await Task.CompletedTask;
    }

    private async Task<string> WaitForSessionIdAsync(IEventSubShardClient shardClient, CancellationToken cancellationToken)
    {
        var timeout = GetAssignmentTimeout();
        var startedAt = timeProvider.GetUtcNow();

        while (timeProvider.GetUtcNow() - startedAt < timeout)
        {
            if (!string.IsNullOrWhiteSpace(shardClient.SessionId))
            {
                return shardClient.SessionId;
            }

            await Task.Delay(25, cancellationToken);
        }

        throw new TimeoutException($"Timed out waiting for EventSub shard {shardClient.ShardKey} session id before assignment.");
    }

    private async Task PersistShardAssignmentsAsync(
        EventSubConduit conduit,
        int configuredShardCount,
        IReadOnlyList<ConnectedShardAssignment> connectedShards,
        IReadOnlyList<EventSubConduitShardRecord> assignedShards,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var persistedConduit = await dbContext.EventSubConduits
            .Include(x => x.Shards)
            .SingleAsync(x => x.Id == conduit.Id, cancellationToken);
        var now = timeProvider.GetUtcNow();

        persistedConduit.ShardCount = configuredShardCount;
        persistedConduit.UpdatedUtc = now;

        foreach (var connectedShard in connectedShards)
        {
            var assignedShard = assignedShards.SingleOrDefault(x => x.ShardId == connectedShard.ShardId.ToString());
            var shard = persistedConduit.Shards.SingleOrDefault(x => x.ShardId == connectedShard.ShardId);
            if (shard is null)
            {
                shard = new EventSubConduitShard
                {
                    ShardId = connectedShard.ShardId,
                    CreatedUtc = now
                };
                persistedConduit.Shards.Add(shard);
            }

            shard.TransportSessionId = assignedShard?.TransportSessionId ?? connectedShard.TransportSessionId;
            shard.Status = assignedShard?.Status ?? connectedShard.Status;
            shard.LastWelcomeUtc = connectedShard.LastWelcomeUtc;
            shard.LastAssignmentUtc = now;
            shard.UpdatedUtc = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private TimeSpan GetAssignmentTimeout()
        => TimeSpan.FromSeconds(Math.Max(1, twitchOptions.Value.EventSubConduitAssignmentTimeoutSeconds));

    private Task OnShardDisconnectedAsync(object? sender, EventSubDisconnectedEventArgs args)
    {
        logger.LogWarning(
            "EventSub conduit shard {ShardKey} disconnected (session {SessionId}); requesting an immediate repair",
            (sender as IEventSubShardClient)?.ShardKey,
            args.SessionId);
        runtimeStatusStore.UpdateEventSubConnectionState("conduit-shard-disconnected");
        RepairRequested?.Invoke();
        return Task.CompletedTask;
    }

    private Task OnShardDisabledAsync(object? sender, EventSubShardDisabledEventArgs args)
    {
        logger.LogWarning(
            "Twitch disabled EventSub conduit shard {ShardKey} (session {SessionId}); requesting an immediate repair",
            args.ShardKey,
            args.SessionId);
        runtimeStatusStore.UpdateEventSubConnectionState("conduit-shard-disabled");
        RepairRequested?.Invoke();
        return Task.CompletedTask;
    }

    private Task OnShardErrorAsync(object? sender, EventSubErrorEventArgs args)
    {
        logger.LogWarning(
            args.Exception,
            "EventSub conduit shard {ShardKey} reported a websocket error",
            (sender as IEventSubShardClient)?.ShardKey);
        return Task.CompletedTask;
    }

    private sealed record ConnectedShardAssignment(
        int ShardId,
        string TransportSessionId,
        DateTimeOffset? LastWelcomeUtc,
        string Status);
}
