using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwitchArchivist.Models;
using TwitchArchivist.Services.Twitch;

namespace TwitchArchivist.UnitTests.Services.Twitch;

public class TwitchAccessTokenRefreshServiceTests
{
    [Fact]
    public async Task RefreshServicePollsTokensOnTokenIntervalButLiveStateOnFallbackInterval()
    {
        var provider = new CountingAccessTokenProvider();
        var synchronizer = new CountingLiveStateSynchronizer();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateService(provider, synchronizer, clock, tokenIntervalSeconds: 1, liveStateIntervalSeconds: 60);

        await service.StartAsync(CancellationToken.None);
        await clock.WaitForPendingTimerAsync();

        await clock.AdvanceAndWaitForPendingTimerAsync(TimeSpan.FromSeconds(1));
        await clock.AdvanceAndWaitForPendingTimerAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, provider.AppCallCount);
        Assert.Equal(3, provider.UserCallCount);
        Assert.Equal(1, synchronizer.CallCount);

        await clock.AdvanceAndWaitForPendingTimerAsync(TimeSpan.FromSeconds(58));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, synchronizer.CallCount);
    }

    [Fact]
    public async Task RefreshServiceHonorsConfiguredLiveStateFallbackPollingInterval()
    {
        var provider = new CountingAccessTokenProvider();
        var synchronizer = new CountingLiveStateSynchronizer();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateService(provider, synchronizer, clock, tokenIntervalSeconds: 1, liveStateIntervalSeconds: 1);

        await service.StartAsync(CancellationToken.None);
        await clock.WaitForPendingTimerAsync();

        await clock.AdvanceAndWaitForPendingTimerAsync(TimeSpan.FromSeconds(1));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, synchronizer.CallCount);
    }

    private static TwitchAccessTokenRefreshService CreateService(
        CountingAccessTokenProvider provider,
        CountingLiveStateSynchronizer synchronizer,
        TimeProvider clock,
        int tokenIntervalSeconds,
        int liveStateIntervalSeconds) =>
        new(
            provider,
            synchronizer,
            Options.Create(new TwitchOptions
            {
                ClientId = "client-id",
                ClientSecret = "client-secret",
                AppAccessTokenRefreshPollingIntervalSeconds = tokenIntervalSeconds,
                LiveStateFallbackPollingIntervalSeconds = liveStateIntervalSeconds
            }),
            NullLogger<TwitchAccessTokenRefreshService>.Instance,
            clock);

    private sealed class CountingAccessTokenProvider : ITwitchAccessTokenProvider
    {
        public int AppCallCount { get; private set; }

        public int UserCallCount { get; private set; }

        public string? BuildUserAuthorizationUrl(string state, string redirectUri) => null;

        public Task ExchangeAuthorizationCodeAsync(string code, string redirectUri, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task<string?> GetAppAccessTokenAsync(CancellationToken cancellationToken)
        {
            AppCallCount++;
            return Task.FromResult<string?>("app-token");
        }

        public Task<string?> GetUserAccessTokenAsync(CancellationToken cancellationToken)
        {
            UserCallCount++;
            return Task.FromResult<string?>("user-token");
        }

        public Task<TwitchUserAuthorizationState> GetUserAuthorizationStateAsync(CancellationToken cancellationToken)
            => Task.FromResult(new TwitchUserAuthorizationState(false, false, "missing", null, false, null, null, null, null));

        public Task<TwitchUserAuthorizationState> ValidateUserAuthorizationAsync(CancellationToken cancellationToken)
            => Task.FromResult(new TwitchUserAuthorizationState(false, false, "missing", null, false, null, null, null, null));
    }

    private sealed class CountingLiveStateSynchronizer : ITwitchLiveStateSynchronizer
    {
        public int CallCount { get; private set; }

        public Task SynchronizeAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Manually advanced clock. Signals each time a timer is armed so tests can wait for the
    /// service loop to reach its next delay before advancing time again.
    /// </summary>
    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly SemaphoreSlim _timerArmed = new(0);
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public async Task WaitForPendingTimerAsync()
        {
            Assert.True(await _timerArmed.WaitAsync(WaitTimeout), "Timed out waiting for the service to schedule its next delay.");
        }

        public async Task AdvanceAndWaitForPendingTimerAsync(TimeSpan duration)
        {
            List<ManualTimer> dueTimers;
            lock (_gate)
            {
                _utcNow += duration;
                dueTimers = _timers.Where(timer => timer.DueUtc <= _utcNow).ToList();
                foreach (var timer in dueTimers)
                {
                    _timers.Remove(timer);
                }
            }

            foreach (var timer in dueTimers)
            {
                timer.Fire();
            }

            await WaitForPendingTimerAsync();
        }

        private void Schedule(ManualTimer timer, TimeSpan dueTime)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                timer.DueUtc = _utcNow + dueTime;
                _timers.Add(timer);
            }

            _timerArmed.Release();
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset DueUtc { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                owner.Schedule(this, dueTime);
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() => owner.Schedule(this, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
