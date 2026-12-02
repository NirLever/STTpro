using System.Runtime.ExceptionServices;
using STTpro.Core.Logging;

namespace STTpro.Core.Stt;

/// <summary>
/// How a transcription request survives a bad network. Each attempt has its own time limit; if
/// an attempt is slow, a second one is raced against it and the first answer wins; failed
/// attempts are retried on a fresh connection. Errors that retrying cannot fix (a refused key,
/// a bad request) are thrown at once.
/// </summary>
public sealed record SttRetryPolicy(
    int MaxAttempts,
    TimeSpan Deadline,
    Func<double, TimeSpan> HedgeAfter,
    Func<double, TimeSpan> AttemptTimeout,
    TimeSpan[] Backoff)
{
    /// <summary>For cloud APIs. gpt-4o-mini-transcribe measured 0.5–1.7s, whisper-1 1–2.8s.</summary>
    public static readonly SttRetryPolicy Cloud = new(
        MaxAttempts: 4,
        Deadline: TimeSpan.FromSeconds(40),
        HedgeAfter: seconds => TimeSpan.FromSeconds(Math.Clamp(1.5 + seconds * 0.1, 1.5, 6)),
        AttemptTimeout: seconds => TimeSpan.FromSeconds(Math.Clamp(10 + seconds * 0.5, 10, 30)),
        Backoff: new[] { 0.3, 1.0, 2.0 }.Select(TimeSpan.FromSeconds).ToArray());

    /// <summary>One attempt, nothing raced: for a local server, where a second request only queues.</summary>
    public static readonly SttRetryPolicy Single = new(
        1, Timeout.InfiniteTimeSpan, _ => Timeout.InfiniteTimeSpan, _ => Timeout.InfiniteTimeSpan,
        Array.Empty<TimeSpan>());

    /// <summary>Whether another attempt could succeed where this one failed.</summary>
    public static bool IsRetryable(Exception ex) => ex switch
    {
        ApiKeyRejectedException => false,
        HttpRequestException { StatusCode: null } => true, // no answer: DNS, TLS, reset, refused
        HttpRequestException { StatusCode: { } status } => (int)status is 408 or 409 or 425 or 429 or >= 500,
        TimeoutException or IOException => true,
        _ => false
    };

    /// <param name="attempt">Sends one request: the attempt number and a token that ends it.</param>
    /// <param name="audioSeconds">Length of the audio, which sets how long an answer may take.</param>
    public async Task<T> RunAsync<T>(
        Func<int, CancellationToken, Task<T>> attempt, double audioSeconds, CancellationToken ct = default)
    {
        var hedgeAfter = HedgeAfter(audioSeconds);
        var attemptTimeout = AttemptTimeout(audioSeconds);

        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(Deadline);

        var running = new Dictionary<Task<T>, CancellationTokenSource>();
        int started = 0;
        Exception? last = null;

        void Start()
        {
            int number = ++started;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
            cts.CancelAfter(attemptTimeout);
            running[RunOne(number, cts.Token)] = cts;
        }

        async Task<T> RunOne(int number, CancellationToken token)
        {
            try
            {
                return await attempt(number, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no answer within {attemptTimeout.TotalSeconds:F0}s");
            }
        }

        Exception GiveUp()
        {
            ct.ThrowIfCancellationRequested();
            if (last is HttpRequestException { StatusCode: not null }) return last;
            return new HttpRequestException(
                $"No answer from the transcription service after {started} attempt(s): {last?.Message ?? "timed out"}",
                last, null);
        }

        Start();
        try
        {
            while (true)
            {
                var hedge = started < MaxAttempts
                    ? Task.Delay(hedgeAfter, overall.Token)
                    : Task.Delay(Timeout.Infinite, overall.Token);
                var done = await Task.WhenAny(running.Keys.Cast<Task>().Append(hedge)).ConfigureAwait(false);

                if (done == hedge)
                {
                    if (hedge.IsCanceled) throw GiveUp(); // deadline passed, or the caller cancelled
                    FileLogger.Info($"No answer after {hedgeAfter.TotalSeconds:F1}s — racing a second request.");
                    Start();
                    continue;
                }

                var task = (Task<T>)done;
                running.Remove(task, out var finished);
                finished!.Dispose();
                if (task.IsCompletedSuccessfully) return task.Result;

                ct.ThrowIfCancellationRequested();
                // A cancelled attempt that we didn't cancel is the connect timeout giving up.
                var error = task.Exception?.InnerException ?? new TimeoutException("could not connect to the server");
                if (!IsRetryable(error)) ExceptionDispatchInfo.Throw(error);
                last = error;
                FileLogger.Info($"Transcription attempt failed ({error.GetType().Name}: {error.Message}).");

                if (started < MaxAttempts && !overall.IsCancellationRequested)
                {
                    if (running.Count == 0)
                    {
                        // Nothing else in flight: pause briefly so a network blip can pass.
                        try { await Task.Delay(Backoff[Math.Min(started - 1, Backoff.Length - 1)], overall.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw GiveUp(); }
                    }
                    Start();
                }
                else if (running.Count == 0)
                {
                    throw GiveUp();
                }
            }
        }
        finally
        {
            // Stop the requests that lost the race, and observe their errors.
            foreach (var (task, cts) in running)
            {
                cts.Cancel();
                _ = task.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, TaskScheduler.Default);
            }
        }
    }
}
