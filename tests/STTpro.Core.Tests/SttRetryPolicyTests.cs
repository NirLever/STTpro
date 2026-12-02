using System.Diagnostics;
using System.Net;
using STTpro.Core.Stt;

namespace STTpro.Core.Tests;

public class SttRetryPolicyTests
{
    /// <summary>The cloud policy's shape with short times, so tests run quickly.</summary>
    public static readonly SttRetryPolicy Fast = new(
        MaxAttempts: 4,
        Deadline: TimeSpan.FromSeconds(5),
        HedgeAfter: _ => TimeSpan.FromMilliseconds(300),
        AttemptTimeout: _ => TimeSpan.FromSeconds(1),
        Backoff: new[] { TimeSpan.FromMilliseconds(20) });

    private static Task<string> Hang(CancellationToken ct) =>
        Task.Delay(Timeout.Infinite, ct).ContinueWith<string>(_ => throw new OperationCanceledException(ct));

    private static HttpRequestException Dropped() =>
        new("An existing connection was forcibly closed by the remote host.");

    [Fact]
    public async Task FirstAnswer_IsUsed()
    {
        int calls = 0;
        var result = await Fast.RunAsync((_, _) => { calls++; return Task.FromResult("ok"); }, 5);
        Assert.Equal("ok", result);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SlowRequest_IsRacedBySecond_AndLoserIsCancelled()
    {
        var loserCancelled = new TaskCompletionSource();
        var watch = Stopwatch.StartNew();

        var result = await Fast.RunAsync(async (n, ct) =>
        {
            if (n == 1)
            {
                ct.Register(() => loserCancelled.TrySetResult());
                return await Hang(ct);
            }
            return "second";
        }, 5);

        Assert.Equal("second", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
        await loserCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DroppedConnections_AreRetried()
    {
        var result = await Fast.RunAsync((n, _) =>
            n < 3 ? Task.FromException<string>(Dropped()) : Task.FromResult($"attempt {n}"), 5);
        Assert.Equal("attempt 3", result);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ServerErrorsAndRateLimits_AreRetried(HttpStatusCode status)
    {
        var result = await Fast.RunAsync((n, _) =>
            n == 1 ? Task.FromException<string>(new HttpRequestException("x", null, status)) : Task.FromResult("ok"), 5);
        Assert.Equal("ok", result);
    }

    [Fact]
    public async Task HungAttempts_TimeOut_ThenRetry()
    {
        var policy = Fast with { HedgeAfter = _ => Timeout.InfiniteTimeSpan, AttemptTimeout = _ => TimeSpan.FromMilliseconds(200) };
        var result = await policy.RunAsync((n, ct) => n == 1 ? Hang(ct) : Task.FromResult("ok"), 5);
        Assert.Equal("ok", result);
    }

    [Fact]
    public async Task RejectedKey_IsNotRetried()
    {
        int calls = 0;
        await Assert.ThrowsAsync<ApiKeyRejectedException>(() => Fast.RunAsync<string>((_, _) =>
        {
            calls++;
            throw new ApiKeyRejectedException("no credits", HttpStatusCode.TooManyRequests);
        }, 5));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task BadRequest_IsNotRetried()
    {
        int calls = 0;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fast.RunAsync<string>((_, _) =>
        {
            calls++;
            throw new HttpRequestException("bad audio", null, HttpStatusCode.BadRequest);
        }, 5));
        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task NetworkDown_FailsAfterAllAttempts_AsConnectionFailure()
    {
        int calls = 0;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Fast.RunAsync<string>((_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new HttpRequestException("No such host is known.");
        }, 5));
        Assert.Equal(4, calls);
        Assert.Null(ex.StatusCode); // so FallbackSttProvider treats it as "unreachable"
        Assert.Contains("No such host", ex.Message);
    }

    [Fact]
    public async Task EverythingHangs_GivesUpByTheDeadline()
    {
        var policy = Fast with { Deadline = TimeSpan.FromMilliseconds(800), AttemptTimeout = _ => TimeSpan.FromSeconds(30) };
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => policy.RunAsync((_, ct) => Hang(ct), 5));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
        Assert.Null(ex.StatusCode);
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsFailure()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Fast.RunAsync((_, ct) => Hang(ct), 5, cts.Token));
    }

    [Fact]
    public async Task Single_MakesExactlyOneAttempt()
    {
        int calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => SttRetryPolicy.Single.RunAsync<string>((_, _) =>
        {
            calls++;
            throw Dropped();
        }, 5));
        Assert.Equal(1, calls);
    }
}
