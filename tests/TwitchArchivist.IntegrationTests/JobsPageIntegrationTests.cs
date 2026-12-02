using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TwitchArchivist.Persistence;
using TwitchArchivist.Persistence.Entities;

namespace TwitchArchivist.IntegrationTests;

public partial class JobsPageIntegrationTests
{
    [Fact]
    public async Task ErrorColumnShowsFirstLineAndCollapsesFullError()
    {
        await using var factory = new IntegrationTestWebApplicationFactory();
        var login = $"error-target-{Guid.NewGuid():N}";
        var (failedJobId, _) = await SeedJobsAsync(factory, login);
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync($"/jobs?channel={login}");

        Assert.Contains("<span class=\"mono\">Unhandled exception. (Invalid VOD, deleted/expired VOD possibly?)</span>", page);
        Assert.Contains($"<details class=\"expandable job-error-details\" data-preserve-open-key=\"job-error-{failedJobId}\">", page);
        Assert.Contains("at TwitchDownloaderCore.VideoDownloader.DownloadAsyncImpl()</pre>", page);
    }

    [Fact]
    public async Task RetryButtonRequeuesFailedJob()
    {
        await using var factory = new IntegrationTestWebApplicationFactory();
        var login = $"retry-target-{Guid.NewGuid():N}";
        var (failedJobId, succeededJobId) = await SeedJobsAsync(factory, login);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var page = await client.GetStringAsync($"/jobs?channel={login}");

        var retryActions = RetryFormAction().Matches(page).Select(x => WebUtility.HtmlDecode(x.Groups["action"].Value)).ToList();
        var retryAction = Assert.Single(retryActions);
        Assert.Contains($"id={failedJobId}", retryAction);
        Assert.DoesNotContain($"id={succeededJobId}", retryAction);
        var token = AntiforgeryToken().Match(page).Groups["token"].Value;
        Assert.False(string.IsNullOrEmpty(token));

        var response = await client.PostAsync(
            retryAction,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("RetryStatus=queued", response.Headers.Location?.OriginalString);
        Assert.Contains($"Channel={login}", response.Headers.Location?.OriginalString);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var job = await dbContext.ArchiveJobs.SingleAsync(x => x.Id == failedJobId);
        Assert.Equal(ArchiveJobStatus.Pending, job.Status);
        Assert.Null(job.LastError);

        var redirectedPage = await client.GetStringAsync(response.Headers.Location);
        Assert.Contains($"Job {failedJobId} was queued for retry.", redirectedPage);
    }

    private static async Task<(int FailedJobId, int SucceededJobId)> SeedJobsAsync(
        IntegrationTestWebApplicationFactory factory,
        string login)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var channel = new ChannelConfiguration
        {
            TwitchLogin = login,
            TwitchUserId = "12345",
            OutputDirectory = Path.GetTempPath(),
            IsEnabled = true,
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1),
            UpdatedUtc = DateTimeOffset.UtcNow.AddDays(-1)
        };
        var failedJob = new ArchiveJob
        {
            ChannelConfiguration = channel,
            TriggerSource = "stream.offline",
            VodId = "2946616622",
            Status = ArchiveJobStatus.Failed,
            LastError = "Unhandled exception. (Invalid VOD, deleted/expired VOD possibly?)\r\n   at TwitchDownloaderCore.VideoDownloader.DownloadAsyncImpl()",
            CreatedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            StartedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            CompletedUtc = DateTimeOffset.UtcNow.AddMinutes(-59)
        };
        var succeededJob = new ArchiveJob
        {
            ChannelConfiguration = channel,
            TriggerSource = "stream.offline",
            VodId = "2944580709",
            Status = ArchiveJobStatus.Succeeded,
            CreatedUtc = DateTimeOffset.UtcNow.AddHours(-2)
        };

        dbContext.ArchiveJobs.AddRange(failedJob, succeededJob);
        await dbContext.SaveChangesAsync();
        return (failedJob.Id, succeededJob.Id);
    }

    [GeneratedRegex("<form method=\"post\" class=\"job-retry-form\" action=\"(?<action>[^\"]*handler=Retry[^\"]*)\"")]
    private static partial Regex RetryFormAction();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<token>[^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
