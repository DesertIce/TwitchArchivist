using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwitchArchivist.Models;
using TwitchArchivist.Persistence;
using TwitchArchivist.Persistence.Entities;
using TwitchArchivist.Services;
using TwitchArchivist.Services.Twitch;

namespace TwitchArchivist.UnitTests.Services.Twitch;

#pragma warning disable CS0067
public class TwitchEventSubConduitHostedServiceTests
{
    [Fact]
    public async Task ConduitShardStreamOfflineCreatesArchiveJob()
    {
        await using var database = await CreateDatabaseAsync();
        var now = DateTimeOffset.UtcNow;

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
            dbContext.ChannelConfigurations.Add(new ChannelConfiguration
            {
                TwitchLogin = "seretuscumbia",
                TwitchUserId = "29430843",
                OutputDirectory = Path.GetTempPath(),
                IsEnabled = true,
                CreatedUtc = now,
                UpdatedUtc = now
            });
            await dbContext.SaveChangesAsync();
        }

        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0"]);
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1);

        await coordinator.StartAsync(CancellationToken.None);
        var shardClient = Assert.Single(websocketFactory.CreatedShardClients);

        await shardClient.TriggerStreamOfflineAsync("seretuscumbia", "29430843");

        await using var verificationScope = database.Services.CreateAsyncScope();
        var verificationDbContext = verificationScope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var jobs = await verificationDbContext.ArchiveJobs.ToListAsync();

        Assert.Single(jobs);
    }

    [Fact]
    public async Task StartAsyncCreatesConduitAssignmentsAndPersistsShardState()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1"]);
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 2);
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            new CountingSubscriptionSynchronizer(),
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(1, helixClient.CreateConduitCallCount);
        Assert.Equal(0, helixClient.UpdateConduitCallCount);
        Assert.Equal(["session-0", "session-1"], helixClient.AssignedShards.OrderBy(x => x.ShardId).Select(x => x.TransportSessionId).ToArray());

        await using var scope = database.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var conduit = await dbContext.EventSubConduits.Include(x => x.Shards).SingleAsync();

        Assert.Equal("conduit-1", conduit.TwitchConduitId);
        Assert.Equal(2, conduit.ShardCount);
        Assert.Collection(
            conduit.Shards.OrderBy(x => x.ShardId),
            shard =>
            {
                Assert.Equal(0, shard.ShardId);
                Assert.Equal("session-0", shard.TransportSessionId);
                Assert.Equal("enabled", shard.Status);
                Assert.NotNull(shard.LastWelcomeUtc);
                Assert.NotNull(shard.LastAssignmentUtc);
            },
            shard =>
            {
                Assert.Equal(1, shard.ShardId);
                Assert.Equal("session-1", shard.TransportSessionId);
                Assert.Equal("enabled", shard.Status);
                Assert.NotNull(shard.LastWelcomeUtc);
                Assert.NotNull(shard.LastAssignmentUtc);
            });
    }

    [Fact]
    public async Task StartAsyncScalesExistingConduitToConfiguredShardCount()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedConduitAsync(database.Services, "conduit-1", shardCount: 1);
        var helixClient = new RecordingHelixClient(existingRemoteShardCount: 1);
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1", "session-2"]);
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 3);
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            new CountingSubscriptionSynchronizer(),
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(0, helixClient.CreateConduitCallCount);
        Assert.Equal(1, helixClient.UpdateConduitCallCount);
        Assert.Equal(3, helixClient.LastUpdatedShardCount);

        await using var scope = database.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var conduit = await dbContext.EventSubConduits.Include(x => x.Shards).SingleAsync();

        Assert.Equal(3, conduit.ShardCount);
        Assert.Equal(3, conduit.Shards.Count);
    }

    [Fact]
    public async Task StartAsyncEnsuresConduitSubscriptionsForEnabledChannels()
    {
        await using var database = await CreateDatabaseAsync();
        var now = DateTimeOffset.UtcNow;

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
            dbContext.ChannelConfigurations.Add(new ChannelConfiguration
            {
                TwitchLogin = "seretuscumbia",
                TwitchUserId = "29430843",
                OutputDirectory = Path.GetTempPath(),
                IsEnabled = true,
                CreatedUtc = now,
                UpdatedUtc = now
            });
            await dbContext.SaveChangesAsync();
        }

        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0"]);
        var subscriptionSynchronizer = new CountingSubscriptionSynchronizer();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1);
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            subscriptionSynchronizer,
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        await service.StartAsync(CancellationToken.None);

        Assert.True(subscriptionSynchronizer.CallCount >= 1);
        Assert.Contains(string.Empty, subscriptionSynchronizer.SessionIds);
    }

    [Fact]
    public async Task BackgroundLoopContinuesAfterTransientSubscriptionSyncFailure()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0"]);
        var subscriptionSynchronizer = new FlakySubscriptionSynchronizer();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1);
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            subscriptionSynchronizer,
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 1
            }));

        await service.StartAsync(CancellationToken.None);
        try
        {
            await subscriptionSynchronizer.SecondCallObserved.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.True(subscriptionSynchronizer.CallCount >= 2);
    }

    [Fact]
    public async Task ReconnectAsyncReplacesEveryShardConnectionAndReassignsConduit()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedConduitAsync(database.Services, "conduit-1", shardCount: 2);
        var helixClient = new RecordingHelixClient(existingRemoteShardCount: 2);
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1", "session-2", "session-3"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 2, runtimeStatusStore);
        var subscriptionSynchronizer = new CountingSubscriptionSynchronizer();
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            subscriptionSynchronizer,
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        await service.StartAsync(CancellationToken.None);
        var subscriptionCallsAfterStart = subscriptionSynchronizer.CallCount;

        var reconnected = await service.ReconnectAsync(CancellationToken.None);

        var originalClients = websocketFactory.CreatedShardClients.Take(2).ToArray();
        var originalDisconnectCounts = originalClients.Select(x => x.DisconnectCount).ToArray();
        await service.StopAsync(CancellationToken.None);

        Assert.True(reconnected);
        Assert.Equal(4, websocketFactory.CreatedShardClients.Count);
        Assert.Equal([1, 1], originalDisconnectCounts);
        Assert.Equal(["session-2", "session-3"], helixClient.AssignedShards.OrderBy(x => x.ShardId).Select(x => x.TransportSessionId).ToArray());
        Assert.Equal("conduit-connected", runtimeStatusStore.EventSubConnectionState);
        Assert.True(subscriptionSynchronizer.CallCount > subscriptionCallsAfterStart);
    }

    [Fact]
    public async Task ReconnectAsyncIgnoresLateDisconnectEventsFromReplacedShards()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1, runtimeStatusStore);

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.RestartAsync(CancellationToken.None);

        await websocketFactory.CreatedShardClients[0].TriggerDisconnectedAsync();

        Assert.Equal("conduit-connected", runtimeStatusStore.EventSubConnectionState);
    }

    [Fact]
    public async Task ReconnectAsyncReturnsFalseWhenConduitRestartFails()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var subscriptionSynchronizer = new CountingSubscriptionSynchronizer();
        var service = new TwitchEventSubConduitHostedService(
            new FailingRestartCoordinator(),
            CreateCleanupService(database.Services, helixClient),
            subscriptionSynchronizer,
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        var reconnected = await service.ReconnectAsync(CancellationToken.None);

        Assert.False(reconnected);
        Assert.Equal(0, subscriptionSynchronizer.CallCount);
    }

    [Fact]
    public async Task ReconnectAsyncFinishesRestartWhenCallerStopsWaiting()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1, runtimeStatusStore);
        var subscriptionSynchronizer = new CountingSubscriptionSynchronizer();
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient),
            subscriptionSynchronizer,
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60
            }));

        await service.StartAsync(CancellationToken.None);
        var subscriptionCallsAfterStart = subscriptionSynchronizer.CallCount;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        helixClient.GetConduitsGate = gate;
        using var caller = new CancellationTokenSource();

        var reconnect = service.ReconnectAsync(caller.Token);
        await helixClient.GetConduitsEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconnect);

        gate.SetResult();
        await WaitForAsync(() =>
            runtimeStatusStore.EventSubConnectionState == "conduit-connected" &&
            subscriptionSynchronizer.CallCount > subscriptionCallsAfterStart);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, websocketFactory.CreatedShardClients.Count);
        Assert.Equal("session-1", helixClient.AssignedShards.Single().TransportSessionId);
    }

    [Fact]
    public async Task MaintenanceLoopStartsConduitWhenInitialStartFails()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient
        {
            GetConduitsException = new HttpRequestException("No such host is known.")
        };
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1, runtimeStatusStore);
        var service = new TwitchEventSubConduitHostedService(
            coordinator,
            CreateCleanupService(database.Services, helixClient, coordinator),
            new CountingSubscriptionSynchronizer(),
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 1
            }));

        await service.StartAsync(CancellationToken.None);
        Assert.Equal("conduit-error", runtimeStatusStore.EventSubConnectionState);

        helixClient.GetConduitsException = null;
        try
        {
            await WaitForAsync(() => runtimeStatusStore.EventSubConnectionState == "conduit-connected");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal("session-0", helixClient.AssignedShards.Single().TransportSessionId);
    }

    [Fact]
    public async Task ShardDisconnectTriggersRepairBeforeReconcileInterval()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1, runtimeStatusStore);
        var service = CreateServiceWithMaintenance(database.Services, helixClient, coordinator);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await websocketFactory.CreatedShardClients[0].TriggerDisconnectedAsync();
            Assert.Equal("conduit-shard-disconnected", runtimeStatusStore.EventSubConnectionState);

            // The reconcile interval is 60s, so only the disconnect-triggered pass can repair the shard in time.
            await WaitForAsync(() =>
                runtimeStatusStore.EventSubConnectionState == "conduit-connected" &&
                helixClient.AssignedShards.SingleOrDefault()?.TransportSessionId == "session-1");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, websocketFactory.CreatedShardClients.Count);
    }

    [Fact]
    public async Task FailedTriggeredRepairRetriesWithBackoffBeforeReconcileInterval()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1"]);
        var runtimeStatusStore = new RuntimeStatusStore();
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 1, runtimeStatusStore);
        var service = CreateServiceWithMaintenance(database.Services, helixClient, coordinator);

        await service.StartAsync(CancellationToken.None);
        try
        {
            helixClient.GetConduitsException = new HttpRequestException("No such host is known.");
            await websocketFactory.CreatedShardClients[0].TriggerDisconnectedAsync();
            await WaitForAsync(() => helixClient.FailedGetConduitsCallCount > 0);

            // No further disconnect events arrive; the backoff retry alone must finish the repair.
            helixClient.GetConduitsException = null;
            await WaitForAsync(() =>
                runtimeStatusStore.EventSubConnectionState == "conduit-connected" &&
                helixClient.AssignedShards.SingleOrDefault()?.TransportSessionId == "session-1");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopAsyncCompletesCleanupWhenShardDisconnectIsCanceledInternally()
    {
        await using var database = await CreateDatabaseAsync();
        var helixClient = new RecordingHelixClient();
        var websocketFactory = new FakeEventSubWebsocketClient(["session-0", "session-1", "session-2", "session-3"]);
        var coordinator = CreateCoordinator(database.Services, helixClient, websocketFactory, shardCount: 2);

        await coordinator.StartAsync(CancellationToken.None);
        websocketFactory.CreatedShardClients[0].DisconnectException = new OperationCanceledException();

        await coordinator.StopAsync(CancellationToken.None);
        await coordinator.StartAsync(CancellationToken.None);

        Assert.Equal(1, websocketFactory.CreatedShardClients[1].DisconnectCount);
        Assert.Equal(4, websocketFactory.CreatedShardClients.Count);
        Assert.Equal(["session-2", "session-3"], helixClient.AssignedShards.OrderBy(x => x.ShardId).Select(x => x.TransportSessionId).ToArray());
    }

    private static EventSubConduitCoordinator CreateCoordinator(
        IServiceProvider services,
        ITwitchHelixClient helixClient,
        IEventSubWebsocketClient websocketClient,
        int shardCount,
        RuntimeStatusStore? runtimeStatusStore = null)
    {
        return new EventSubConduitCoordinator(
            helixClient,
            websocketClient,
            CreateNotificationProcessor(services),
            services.GetRequiredService<IServiceScopeFactory>(),
            runtimeStatusStore ?? new RuntimeStatusStore(),
            Options.Create(new TwitchOptions
            {
                EventSubConduitShardCount = shardCount,
                EventSubConduitAssignmentTimeoutSeconds = 1
            }),
            NullLogger<EventSubConduitCoordinator>.Instance,
            TimeProvider.System);
    }

    private static EventSubNotificationProcessor CreateNotificationProcessor(IServiceProvider services)
    {
        var archiveJobTriggerService = new ArchiveJobTriggerService(
            services.GetRequiredService<IServiceScopeFactory>(),
            new NoOpArchiveJobQueue(),
            NullLogger<ArchiveJobTriggerService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubRetryBaseDelaySeconds = 1,
                EventSubRetryMaxDelaySeconds = 2
            }),
            TimeProvider.System);

        return new EventSubNotificationProcessor(
            services.GetRequiredService<IServiceScopeFactory>(),
            archiveJobTriggerService,
            NullLogger<EventSubNotificationProcessor>.Instance,
            TimeProvider.System);
    }

    private static EventSubConduitCleanupService CreateCleanupService(
        IServiceProvider services,
        ITwitchHelixClient helixClient,
        IEventSubConduitCoordinator? coordinator = null)
        => new(
            helixClient,
            coordinator ?? new NoOpCoordinator(),
            services.GetRequiredService<IServiceScopeFactory>(),
            new RuntimeStatusStore(),
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubRetryBaseDelaySeconds = 1
            }),
            NullLogger<EventSubConduitCleanupService>.Instance,
            TimeProvider.System);

    private static async Task SeedConduitAsync(IServiceProvider services, string conduitId, int shardCount)
    {
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        dbContext.EventSubConduits.Add(new EventSubConduit
        {
            TwitchConduitId = conduitId,
            ShardCount = shardCount,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();
    }

    private static async Task<TestDatabase> CreateDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<TwitchArchivistDbContext>(options => options.UseSqlite(connection));

        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        await dbContext.Database.EnsureCreatedAsync();

        return new TestDatabase(provider, connection);
    }

    private static TwitchEventSubConduitHostedService CreateServiceWithMaintenance(
        IServiceProvider services,
        RecordingHelixClient helixClient,
        EventSubConduitCoordinator coordinator)
        => new(
            coordinator,
            CreateCleanupService(services, helixClient, coordinator),
            new CountingSubscriptionSynchronizer(),
            NullLogger<TwitchEventSubConduitHostedService>.Instance,
            Options.Create(new TwitchOptions
            {
                EventSubTransportMode = "conduit-websocket",
                EventSubConduitReconcileIntervalSeconds = 60,
                EventSubRetryBaseDelaySeconds = 1
            }));

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for condition.");
            await Task.Delay(25);
        }
    }

    private sealed class RecordingHelixClient(int existingRemoteShardCount = 0) : ITwitchHelixClient
    {
        private int _remoteShardCount = existingRemoteShardCount;
        private int _failedGetConduitsCallCount;

        public int FailedGetConduitsCallCount => Volatile.Read(ref _failedGetConduitsCallCount);

        public int CreateConduitCallCount { get; private set; }
        public int UpdateConduitCallCount { get; private set; }
        public int LastUpdatedShardCount { get; private set; }
        public List<EventSubConduitShardRecord> AssignedShards { get; } = [];
        public Exception? GetConduitsException { get; set; }
        public TaskCompletionSource? GetConduitsGate { get; set; }
        public TaskCompletionSource GetConduitsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> ResolveUserIdAsync(string twitchLogin, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TwitchChannelSearchResult>> SearchChannelsAsync(string query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TwitchLiveStreamState>> GetLiveStreamsByLoginsAsync(IReadOnlyList<string> twitchLogins, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ArchiveVodRecord?> GetLatestArchiveVodAsync(string broadcasterUserId, DateTimeOffset? createdAfterUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<EventSubSubscriptionRecord>> GetEventSubscriptionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteEventSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<IReadOnlyList<EventSubConduitRecord>> GetEventSubConduitsAsync(CancellationToken cancellationToken)
        {
            if (GetConduitsException is { } exception)
            {
                Interlocked.Increment(ref _failedGetConduitsCallCount);
                throw exception;
            }

            if (GetConduitsGate is { } gate)
            {
                GetConduitsEntered.TrySetResult();
                await gate.Task;
            }

            return _remoteShardCount > 0
                ? [new EventSubConduitRecord("conduit-1", _remoteShardCount, AssignedShards.ToArray())]
                : [];
        }

        public Task<EventSubConduitRecord> CreateEventSubConduitAsync(int shardCount, CancellationToken cancellationToken)
        {
            CreateConduitCallCount++;
            _remoteShardCount = shardCount;
            return Task.FromResult(new EventSubConduitRecord("conduit-1", shardCount, []));
        }

        public Task<EventSubConduitRecord> UpdateEventSubConduitAsync(string conduitId, int shardCount, CancellationToken cancellationToken)
        {
            UpdateConduitCallCount++;
            LastUpdatedShardCount = shardCount;
            _remoteShardCount = shardCount;
            return Task.FromResult(new EventSubConduitRecord(conduitId, shardCount, []));
        }

        public Task<IReadOnlyList<EventSubConduitShardRecord>> UpdateEventSubConduitShardsAsync(
            string conduitId,
            IReadOnlyList<EventSubConduitShardRecord> shards,
            CancellationToken cancellationToken)
        {
            AssignedShards.Clear();
            AssignedShards.AddRange(shards.Select(x => new EventSubConduitShardRecord(x.ShardId, "enabled", x.TransportSessionId)));
            return Task.FromResult<IReadOnlyList<EventSubConduitShardRecord>>(AssignedShards);
        }

        public Task<EventSubSubscriptionRecord> CreateStreamSubscriptionAsync(string subscriptionType, string broadcasterUserId, string sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<EventSubSubscriptionRecord> CreateConduitSubscriptionAsync(string subscriptionType, string broadcasterUserId, string conduitId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailingRestartCoordinator : IEventSubConduitCoordinator
    {
        public event Action? RepairRequested;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReconcileAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("restart failed");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoOpCoordinator : IEventSubConduitCoordinator
    {
        public event Action? RepairRequested;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReconcileAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeEventSubWebsocketClient(IReadOnlyList<string> sessionIds) : IEventSubWebsocketClient
    {
        private int _createIndex;
        public List<FakeEventSubShardClient> CreatedShardClients { get; } = [];

        public string? SessionId => null;
        public event Func<object?, EventSubConnectedEventArgs, Task>? Connected;
        public event Func<object?, EventSubDisconnectedEventArgs, Task>? Disconnected;
        public event Func<object?, EventSubReconnectedEventArgs, Task>? Reconnected;
        public event Func<object?, EventSubErrorEventArgs, Task>? ErrorOccurred;
        public event Func<object?, EventSubShardDisabledEventArgs, Task>? ShardDisabled;
        public event Func<object?, EventSubStreamOnlineEventArgs, Task>? StreamOnline;
        public event Func<object?, EventSubStreamOfflineEventArgs, Task>? StreamOffline;

        public IEventSubShardClient CreateShardClient(string shardKey)
        {
            var sessionId = sessionIds[_createIndex++];
            var shardClient = new FakeEventSubShardClient(shardKey, sessionId);
            CreatedShardClients.Add(shardClient);
            return shardClient;
        }

        public Task<bool> ConnectAsync(Uri endpoint) => throw new NotSupportedException();
        public Task<bool> ReconnectAsync() => throw new NotSupportedException();
        public Task<bool> DisconnectAsync() => Task.FromResult(true);
    }

    private sealed class FakeEventSubShardClient(string shardKey, string sessionId) : IEventSubShardClient
    {
        public string ShardKey { get; } = shardKey;
        public string? SessionId { get; private set; }
        public EventSubShardConnectionState ConnectionState { get; private set; } = new(null, false, null, null, null);

        public event Func<object?, EventSubConnectedEventArgs, Task>? Connected;
        public event Func<object?, EventSubDisconnectedEventArgs, Task>? Disconnected;
        public event Func<object?, EventSubReconnectedEventArgs, Task>? Reconnected;
        public event Func<object?, EventSubErrorEventArgs, Task>? ErrorOccurred;
        public event Func<object?, EventSubShardDisabledEventArgs, Task>? ShardDisabled;
        public event Func<object?, EventSubStreamOnlineEventArgs, Task>? StreamOnline;
        public event Func<object?, EventSubStreamOfflineEventArgs, Task>? StreamOffline;

        public async Task<bool> ConnectAsync(Uri endpoint)
        {
            SessionId = sessionId;
            ConnectionState = new EventSubShardConnectionState(SessionId, true, DateTimeOffset.UtcNow, null, null);
            if (Connected is not null)
            {
                await Connected.Invoke(this, new EventSubConnectedEventArgs(false, SessionId));
            }

            return true;
        }

        public int DisconnectCount { get; private set; }
        public Exception? DisconnectException { get; set; }

        public Task<bool> ReconnectAsync() => Task.FromResult(true);

        public Task<bool> DisconnectAsync()
        {
            DisconnectCount++;
            return DisconnectException is null
                ? Task.FromResult(true)
                : Task.FromException<bool>(DisconnectException);
        }

        public async Task TriggerDisconnectedAsync()
        {
            ConnectionState = ConnectionState with { IsConnected = false, LastDisconnectedUtc = DateTimeOffset.UtcNow };
            if (Disconnected is not null)
            {
                await Disconnected.Invoke(this, new EventSubDisconnectedEventArgs(SessionId));
            }
        }

        public async Task TriggerStreamOfflineAsync(string broadcasterUserLogin, string broadcasterUserId)
        {
            if (StreamOffline is not null)
            {
                await StreamOffline.Invoke(this, new EventSubStreamOfflineEventArgs(broadcasterUserLogin, broadcasterUserId));
            }
        }
    }

    private sealed class TestDatabase(IServiceProvider services, SqliteConnection connection) : IAsyncDisposable
    {
        public IServiceProvider Services { get; } = services;

        public async ValueTask DisposeAsync()
        {
            if (Services is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (Services is IDisposable disposable)
            {
                disposable.Dispose();
            }

            await connection.DisposeAsync();
        }
    }

    private sealed class NoOpArchiveJobQueue : IArchiveJobQueue
    {
        public ValueTask EnqueueAsync(int archiveJobId, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<int> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CountingSubscriptionSynchronizer : IEventSubSubscriptionSynchronizer
    {
        public int CallCount { get; private set; }
        public List<string> SessionIds { get; } = [];

        public Task EnsureSubscriptionsAsync(string sessionId, CancellationToken cancellationToken)
        {
            CallCount++;
            SessionIds.Add(sessionId);
            return Task.CompletedTask;
        }
    }

    private sealed class FlakySubscriptionSynchronizer : IEventSubSubscriptionSynchronizer
    {
        private readonly TaskCompletionSource<bool> _secondCallObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public Task SecondCallObserved => _secondCallObserved.Task;

        public Task EnsureSubscriptionsAsync(string sessionId, CancellationToken cancellationToken)
        {
            var callCount = Interlocked.Increment(ref _callCount);
            if (callCount == 1)
            {
                throw new InvalidOperationException("boom");
            }

            _secondCallObserved.TrySetResult(true);
            return Task.CompletedTask;
        }
    }
}
#pragma warning restore CS0067
