namespace TwitchArchivist.Services.Twitch;

public static class TwitchDownloaderFailureClassifier
{
    private const string InvalidVodMessage = "Invalid VOD, deleted/expired VOD possibly?";

    public static string ToUserFacingMessage(string vodId, string rawFailureDetail)
    {
        var detail = rawFailureDetail.Trim();
        if (IsForbiddenPlaylistFailure(detail))
        {
            return $"TwitchDownloader could not fetch the media playlist for VOD {vodId}. Twitch/CDN returned 403 Forbidden after the VOD was discovered. The VOD may be temporarily blocked for the selected CDN or quality, or it may require viewer authorization despite being visible in Twitch.";
        }

        if (IsVodInfoUnavailableFailure(detail))
        {
            return $"TwitchDownloader could not load video info for VOD {vodId}. If the VOD still plays on Twitch, the installed TwitchDownloaderCLI is likely out of date with Twitch's API; update it from Diagnostics and retry the job. Otherwise the VOD was deleted or made private.";
        }

        return detail;
    }

    public static bool IsForbiddenPlaylistFailure(string detail)
    {
        return detail.Contains("403 (Forbidden)", StringComparison.OrdinalIgnoreCase) &&
            detail.Contains("GetVideoPlaylist", StringComparison.Ordinal);
    }

    public static bool IsVodInfoUnavailableFailure(string detail)
    {
        return detail.Contains(InvalidVodMessage, StringComparison.Ordinal);
    }
}
