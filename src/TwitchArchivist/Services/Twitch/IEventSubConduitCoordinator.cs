namespace TwitchArchivist.Services.Twitch;

public interface IEventSubConduitCoordinator
{
    /// <summary>
    /// Raised when a shard reports it lost its connection (or Twitch disabled it) and a reconcile pass
    /// should run as soon as possible instead of waiting for the regular maintenance interval.
    /// </summary>
    event Action? RepairRequested;

    Task StartAsync(CancellationToken cancellationToken);

    Task ReconcileAsync(CancellationToken cancellationToken);

    Task RestartAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}
