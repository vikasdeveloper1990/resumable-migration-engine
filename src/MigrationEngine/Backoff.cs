namespace MigrationEngine;

/// <summary>
/// Exponential backoff with jitter for throttled writes.
///
/// Delay for attempt n (0-based):
///   max(RetryAfter, base × 2^n), capped, then ±25% uniform jitter.
///
/// Two details matter and are easy to get wrong:
///  - RetryAfter is a FLOOR, not a suggestion. Retrying sooner than the
///    service asked for is how migration clients get throttled harder.
///  - Jitter is not decoration: without it, every worker that was throttled
///    at the same moment retries at the same moment and thunders the service
///    again (the "retry storm" problem).
/// </summary>
public sealed class BackoffPolicy
{
    private readonly Random _jitterRandom;

    public BackoffPolicy(int jitterSeed = 2026) => _jitterRandom = new Random(jitterSeed);

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(2);
    public int MaxAttempts { get; init; } = 10;

    /// <summary>Pure delay computation (no jitter) — directly unit-testable.</summary>
    public TimeSpan ComputeDelay(int attempt, TimeSpan retryAfter)
    {
        var exponential = BaseDelay.TotalMilliseconds * Math.Pow(2, attempt);
        var ms = Math.Max(retryAfter.TotalMilliseconds, exponential);
        return TimeSpan.FromMilliseconds(Math.Min(ms, MaxDelay.TotalMilliseconds));
    }

    /// <summary>Delay with ±25% jitter applied, never below the RetryAfter floor.</summary>
    public TimeSpan ComputeDelayWithJitter(int attempt, TimeSpan retryAfter)
    {
        var delay = ComputeDelay(attempt, retryAfter);
        var jitterFactor = 0.75 + _jitterRandom.NextDouble() * 0.5; // 0.75–1.25
        var jittered = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * jitterFactor);
        return jittered < retryAfter ? retryAfter : jittered;
    }
}

/// <summary>
/// Executes an operation, retrying on <see cref="ThrottledException"/> per
/// the <see cref="BackoffPolicy"/>. The sleep goes through an injectable
/// delayer so tests exercise the full retry path without actually waiting.
/// </summary>
public sealed class ThrottleRetryExecutor
{
    private readonly BackoffPolicy _policy;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayer;
    private readonly Action<string>? _log;

    public ThrottleRetryExecutor(
        BackoffPolicy policy,
        Func<TimeSpan, CancellationToken, Task>? delayer = null,
        Action<string>? log = null)
    {
        _policy = policy;
        _delayer = delayer ?? Task.Delay;
        _log = log;
    }

    public int ThrottleEvents { get; private set; }

    /// <summary>
    /// Runs <paramref name="operation"/> until it succeeds or attempts are
    /// exhausted. Returns false (instead of throwing) when the item should be
    /// recorded as failed and the pass should continue with the next item.
    /// </summary>
    public async Task<bool> TryExecuteAsync(Func<Task> operation, string itemId, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await operation();
                return true;
            }
            catch (ThrottledException ex)
            {
                ThrottleEvents++;
                if (attempt + 1 >= _policy.MaxAttempts)
                {
                    _log?.Invoke($"  ! {itemId}: still throttled after {_policy.MaxAttempts} attempts — recording as failed.");
                    return false;
                }
                var delay = _policy.ComputeDelayWithJitter(attempt, ex.RetryAfter);
                _log?.Invoke($"  ~ {itemId}: throttled (attempt {attempt + 1}), backing off {delay.TotalMilliseconds:0} ms.");
                await _delayer(delay, ct);
            }
        }
    }
}
