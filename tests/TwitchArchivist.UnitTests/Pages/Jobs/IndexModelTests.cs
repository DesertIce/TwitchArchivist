using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TwitchArchivist.Pages.Jobs;
using TwitchArchivist.Persistence;
using TwitchArchivist.Persistence.Entities;
using TwitchArchivist.Services.Twitch;

namespace TwitchArchivist.UnitTests.Pages.Jobs;

public class IndexModelTests
{
    [Fact]
    public async Task OnPostRetryAsync_ResetsFailedJobAndQueuesIt()
    {
        await using var database = await CreateDatabaseAsync();
        var jobId = await AddJobAsync(database, ArchiveJobStatus.Failed, vodId: "2946616622");
        var queue = new RecordingArchiveJobQueue();

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var model = CreateModel(scope, queue);
            model.Status = "Failed";
            model.Channel = "retry-target";

            var result = await model.OnPostRetryAsync(jobId);

            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal("/Jobs/Index", redirect.PageName);
            Assert.Equal("Failed", redirect.RouteValues?["Status"]);
            Assert.Equal("retry-target", redirect.RouteValues?["Channel"]);
            Assert.Equal(IndexModel.RetryStatusQueued, redirect.RouteValues?["RetryStatus"]);
            Assert.Equal(jobId, redirect.RouteValues?["RetriedJobId"]);
        }

        Assert.Equal([jobId], queue.EnqueuedJobIds);

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
            var job = await dbContext.ArchiveJobs.SingleAsync(x => x.Id == jobId);
            Assert.Equal(ArchiveJobStatus.Pending, job.Status);
            Assert.Null(job.LastError);
            Assert.Null(job.StartedUtc);
            Assert.Null(job.CompletedUtc);
            Assert.Equal("2946616622", job.VodId);
            Assert.Equal(@"D:\archive\retry-target\vod.mp4", job.OutputPath);
            Assert.Equal(1, job.AttemptCount);
        }
    }

    [Theory]
    [InlineData(ArchiveJobStatus.Succeeded, "2946616622")]
    [InlineData(ArchiveJobStatus.Running, "2946616622")]
    [InlineData(ArchiveJobStatus.Failed, null)]
    public async Task OnPostRetryAsync_RejectsJobsThatCannotBeRetried(ArchiveJobStatus status, string? vodId)
    {
        await using var database = await CreateDatabaseAsync();
        var jobId = await AddJobAsync(database, status, vodId);
        var queue = new RecordingArchiveJobQueue();

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var model = CreateModel(scope, queue);

            var result = await model.OnPostRetryAsync(jobId);

            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal(IndexModel.RetryStatusNotRetryable, redirect.RouteValues?["RetryStatus"]);
        }

        Assert.Empty(queue.EnqueuedJobIds);

        await using (var scope = database.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
            var job = await dbContext.ArchiveJobs.SingleAsync(x => x.Id == jobId);
            Assert.Equal(status, job.Status);
        }
    }

    [Theory]
    [InlineData("Unhandled exception. (Invalid VOD)\r\n   at Foo()\r\n   at Bar()", "Unhandled exception. (Invalid VOD)")]
    [InlineData("\n\n  first line  \nsecond line", "first line")]
    [InlineData("single line error", "single line error")]
    [InlineData("   ", "")]
    public void ErrorSummary_ReturnsFirstNonEmptyLine(string error, string expected)
    {
        Assert.Equal(expected, IndexModel.ErrorSummary(error));
    }

    [Fact]
    public async Task OnPostRetryAsync_QueuesJobOnlyOnceWhenSubmittedTwice()
    {
        await using var database = await CreateDatabaseAsync();
        var jobId = await AddJobAsync(database, ArchiveJobStatus.Failed, vodId: "2946616622");
        var queue = new RecordingArchiveJobQueue();

        for (var submission = 0; submission < 2; submission++)
        {
            await using var scope = database.Services.CreateAsyncScope();
            await CreateModel(scope, queue).OnPostRetryAsync(jobId);
        }

        Assert.Equal([jobId], queue.EnqueuedJobIds);
    }

    private static IndexModel CreateModel(AsyncServiceScope scope, IArchiveJobQueue queue) =>
        new(
            scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>(),
            queue,
            NullLogger<IndexModel>.Instance);

    private static async Task<int> AddJobAsync(TestDatabase database, ArchiveJobStatus status, string? vodId)
    {
        await using var scope = database.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TwitchArchivistDbContext>();
        var channel = new ChannelConfiguration
        {
            TwitchLogin = "retry-target",
            TwitchUserId = "12345",
            OutputDirectory = @"D:\archive\retry-target",
            IsEnabled = true,
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedUtc = DateTimeOffset.UtcNow.AddDays(-1)
        };
        var job = new ArchiveJob
        {
            ChannelConfiguration = channel,
            TriggerSource = "stream.offline",
            VodId = vodId,
            OutputPath = @"D:\archive\retry-target\vod.mp4",
            Status = status,
            AttemptCount = 1,
            LastError = "Invalid VOD, deleted/expired VOD possibly?",
            CreatedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            StartedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            CompletedUtc = DateTimeOffset.UtcNow.AddMinutes(-59)
        };

        dbContext.ArchiveJobs.Add(job);
        await dbContext.SaveChangesAsync();
        return job.Id;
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

    private sealed class TestDatabase(ServiceProvider services, SqliteConnection connection) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class RecordingArchiveJobQueue : IArchiveJobQueue
    {
        public List<int> EnqueuedJobIds { get; } = [];

        public ValueTask EnqueueAsync(int archiveJobId, CancellationToken cancellationToken)
        {
            EnqueuedJobIds.Add(archiveJobId);
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<int> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
