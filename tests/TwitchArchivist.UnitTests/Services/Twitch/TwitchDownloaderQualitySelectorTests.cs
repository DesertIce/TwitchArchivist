using TwitchArchivist.Services.Twitch;

namespace TwitchArchivist.UnitTests.Services.Twitch;

public class TwitchDownloaderQualitySelectorTests
{
    [Fact]
    public void SelectBestAvailableQuality_IgnoresUnavailableSourceVariant()
    {
        // Real TwitchDownloaderCLI 1.56.6 `info --format M3U8` output for a VOD whose 1440p60 HEVC source
        // is listed only as unavailable media (requires a logged-in viewer). Note the missing comma after FRAME-RATE.
        const string m3u8 = """
            [STATUS] - Fetching Video Info [1/1]
            #EXTM3U
            #EXT-X-SESSION-DATA:DATA-ID="com.amazon.ivs.unavailable-media",VALUE="W3siU1RBQkxFLVZBUklBTlQtSUQiOiIxNDQwcDYwIn1d"
            #EXT-X-SESSION-DATA:DATA-ID="ORIGIN",VALUE="s3"
            #EXT-X-STREAM-INF:BANDWIDTH=7385383,CODECS="avc1.4D402A,mp4a.40.2",RESOLUTION=1920x1080,FRAME-RATE=57.520STABLE-VARIANT-ID="1080p60",IVS-NAME="1080p60",IVS-VARIANT-SOURCE="transcode"
            https://example.invalid/1080p60/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2998374,CODECS="avc1.4D401F,mp4a.40.2",RESOLUTION=1280x720,FRAME-RATE=54.472STABLE-VARIANT-ID="720p60",IVS-NAME="720p60",IVS-VARIANT-SOURCE="transcode"
            https://example.invalid/720p60/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=1293780,CODECS="avc1.4D401F,mp4a.40.2",RESOLUTION=852x480,FRAME-RATE=28.670STABLE-VARIANT-ID="480p30",IVS-NAME="480p",IVS-VARIANT-SOURCE="transcode"
            https://example.invalid/480p30/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=197075,CODECS="mp4a.40.2",STABLE-VARIANT-ID="audio_only",IVS-NAME="Audio Only",IVS-VARIANT-SOURCE="transcode"
            https://example.invalid/audio_only/index-dvr.m3u8
            #EXT-X-ENDLIST
            """;

        Assert.Equal("1080p60", TwitchDownloaderQualitySelector.SelectBestAvailableQuality(m3u8));
    }

    [Fact]
    public void SelectBestAvailableQuality_PrefersHigherFrameRateAtSameResolution()
    {
        const string m3u8 = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720,FRAME-RATE=30.000,STABLE-VARIANT-ID="720p30",IVS-NAME="720p"
            https://example.invalid/720p30/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3400000,RESOLUTION=1280x720,FRAME-RATE=60.000,STABLE-VARIANT-ID="720p60",IVS-NAME="720p60"
            https://example.invalid/720p60/index-dvr.m3u8
            """;

        Assert.Equal("720p60", TwitchDownloaderQualitySelector.SelectBestAvailableQuality(m3u8));
    }

    [Fact]
    public void SelectBestAvailableQuality_PrefersLandscapeOverPortraitVariants()
    {
        const string m3u8 = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1080x1920,FRAME-RATE=60.000,STABLE-VARIANT-ID="portrait1080p60",IVS-NAME="1080p60 portrait"
            https://example.invalid/portrait1080p60/index-dvr.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3400000,RESOLUTION=1280x720,FRAME-RATE=60.000,STABLE-VARIANT-ID="720p60",IVS-NAME="720p60"
            https://example.invalid/720p60/index-dvr.m3u8
            """;

        Assert.Equal("720p60", TwitchDownloaderQualitySelector.SelectBestAvailableQuality(m3u8));
    }

    [Fact]
    public void SelectBestAvailableQuality_UsesIvsNameWhenStableVariantIdIsMissing()
    {
        const string m3u8 = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=3400000,RESOLUTION=1280x720,FRAME-RATE=60.000,IVS-NAME="720p60"
            https://example.invalid/720p60/index-dvr.m3u8
            """;

        Assert.Equal("720p60", TwitchDownloaderQualitySelector.SelectBestAvailableQuality(m3u8));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Unhandled exception. System.AggregateException: One or more errors occurred.")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=197075,CODECS=\"mp4a.40.2\",STABLE-VARIANT-ID=\"audio_only\"\nhttps://example.invalid/audio_only/index-dvr.m3u8")]
    public void SelectBestAvailableQuality_ReturnsNullWithoutVideoVariants(string output)
    {
        Assert.Null(TwitchDownloaderQualitySelector.SelectBestAvailableQuality(output));
    }
}
