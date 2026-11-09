namespace TwitchArchivist.Services.Twitch;

/// <summary>
/// Forces the active EventSub transport (direct websocket or conduit shards) to drop its
/// current connection state and establish a fresh connection immediately, bypassing retry backoff.
/// </summary>
public interface IEventSubReconnector
{
    /// <returns><see langword="true"/> when the new connection was established; otherwise <see langword="false"/>.</returns>
    Task<bool> ReconnectAsync(CancellationToken cancellationToken);
}
